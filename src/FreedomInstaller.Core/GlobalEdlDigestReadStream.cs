using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace FreedomInstaller.Core;

/// <summary>Hashes exactly the compressed bytes consumed by the gzip decoder, even on non-seekable ZIP entries.</summary>
internal sealed class GlobalEdlDigestReadStream(Stream input, IncrementalHash hash) : Stream
{
    internal long BytesRead { get; private set; }

    public override bool CanRead => true;
    public override bool CanWrite => false;
    public override bool CanSeek => false;

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        int read = input.Read(buffer);
        Record(buffer[..read]);
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
    {
        int read = await input.ReadAsync(buffer, token).ConfigureAwait(false);
        Record(buffer.Span[..read]);
        return read;
    }

    private void Record(ReadOnlySpan<byte> bytes)
    {
        hash.AppendData(bytes);
        BytesRead = checked(BytesRead + bytes.Length);
    }

    public override long Position
    {
        get => BytesRead;
        set => throw new NotSupportedException();
    }
    public override long Length => throw new NotSupportedException();
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}