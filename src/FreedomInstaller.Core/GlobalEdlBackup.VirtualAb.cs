using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace FreedomInstaller.Core;

public static partial class GlobalEdlBackup
{
    // The modern AOSP virtual_ab_message is the exact 64 bytes at offset 32768 inside misc.
    private const int GlobalVabMessageOffset = 32768;
    private const int GlobalVabMessageBytes = 64;
    private const int GlobalVabMinimumMiscBytes = GlobalVabMessageOffset + GlobalVabMessageBytes;
    private const string GlobalVabPartitionName = "misc";

    private const string GlobalVabUnconfirmedPrefix = "global-backup-android-update-unconfirmed:";
    private const string GlobalVabUnconfirmedMessage =
        "Cannot confirm Android update is complete; finish Android update and reboot Android before creating this backup.";

    /// <summary>
    /// Accepts only a well-formed virtual_ab_message whose status is exactly
    /// <see cref="BootVirtualAbState.Completed"/>. A zero, short, malformed or truncated header is never
    /// treated as Completed; every other state is refused with the stable
    /// <c>global-backup-android-update-unconfirmed:</c> prefix.
    /// </summary>
    internal static void RequireGlobalVabCompleted(ReadOnlySpan<byte> message)
    {
        var parsed = BootVirtualAbControl.ParseMessageBytes(message);

        if (!parsed.IsFormatValid || parsed.State != BootVirtualAbState.Completed)
        {
            throw new InvalidDataException(GlobalVabUnconfirmedPrefix + " " + GlobalVabUnconfirmedMessage);
        }
    }

    /// <summary>
    /// Proves the Completed virtual_ab_message from the archive's own misc region before the
    /// partition verification loop can hand out a restore set. Only the first misc chunk is decompressed;
    /// the sink keeps the 64 message bytes and discards every other byte, so no 64 MiB buffer is held.
    /// Read-only: no temporary file is created inside the backup directory.
    /// </summary>
    internal static async Task RequireArchiveVirtualAbCompletedAsync(
        GlobalEdlArchiveSource source,
        GlobalEdlManifest manifest,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        token.ThrowIfCancellationRequested();

        GlobalEdlRegion? miscRegion = null;
        foreach (GlobalEdlRegion region in manifest.Regions)
        {
            if (region.Lun != 0 ||
                !string.Equals(region.Kind, PartitionKind, StringComparison.Ordinal) ||
                !string.Equals(region.PartitionName, GlobalVabPartitionName, StringComparison.Ordinal))
            {
                continue;
            }

            if (miscRegion is not null)
            {
                throw GlobalVabUnconfirmed("the archive carries more than one LUN0 misc partition region.");
            }

            miscRegion = region;
        }

        if (miscRegion is null)
        {
            throw GlobalVabUnconfirmed("the archive carries no LUN0 misc partition region.");
        }

        if (miscRegion.Chunks is null || miscRegion.Chunks.Count == 0)
        {
            throw GlobalVabUnconfirmed("the archive's misc region carries no chunks.");
        }

        GlobalEdlChunk first = miscRegion.Chunks[0];
        if (first.OffsetBytes != 0 || first.RawBytes < GlobalVabMinimumMiscBytes)
        {
            throw GlobalVabUnconfirmed("the archive's misc region does not begin with the virtual A/B message window.");
        }

        using GlobalVabWindowSink sink = new();
        await VerifyChunkAsync(source, first, sink, token).ConfigureAwait(false);

        if (!sink.IsWindowComplete)
        {
            throw GlobalVabUnconfirmed("the archive's misc chunk ended before the virtual A/B message window.");
        }

        RequireGlobalVabCompleted(sink.Window);
    }

    private static InvalidDataException GlobalVabUnconfirmed(string detail)
    {
        return new InvalidDataException(GlobalVabUnconfirmedPrefix + " " + detail);
    }

    /// <summary>
    /// Write-only sink that keeps exactly the 64 bytes [32768, 32832) of a decompressed misc chunk and
    /// silently discards every other byte while tracking the raw position.
    /// </summary>
    private sealed class GlobalVabWindowSink : Stream
    {
        private readonly byte[] _window = new byte[GlobalVabMessageBytes];
        private long _position;
        private int _covered;

        internal bool IsWindowComplete => _covered >= GlobalVabMessageBytes;

        internal ReadOnlySpan<byte> Window => _window;

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => _position;

        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            WriteCore(new ReadOnlySpan<byte>(buffer, offset, count));
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            WriteCore(buffer);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
        {
            WriteCore(buffer.Span);
            return default;
        }

        private void WriteCore(ReadOnlySpan<byte> data)
        {
            long start = _position;
            long end = checked(start + data.Length);
            long windowStart = GlobalVabMessageOffset;
            long windowEnd = windowStart + GlobalVabMessageBytes;

            long copyStart = Math.Max(start, windowStart);
            long copyEnd = Math.Min(end, windowEnd);
            if (copyEnd > copyStart)
            {
                int sourceOffset = (int)(copyStart - start);
                int destinationOffset = (int)(copyStart - windowStart);
                int count = (int)(copyEnd - copyStart);
                data.Slice(sourceOffset, count).CopyTo(_window.AsSpan(destinationOffset, count));

                int covered = (int)(copyEnd - windowStart);
                if (covered > _covered)
                {
                    _covered = covered;
                }
            }

            _position = end;
        }
    }
}
