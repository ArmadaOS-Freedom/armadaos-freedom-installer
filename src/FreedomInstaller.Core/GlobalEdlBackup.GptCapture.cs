using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FreedomInstaller.Core;

public static partial class GlobalEdlBackup
{
    private sealed record CapturedGptCopy(byte[] Bytes, string File, long Sectors, bool ReadFailed = false);

    // Always retain a readable header even if that copy is corrupt. Never infer a partition address
    // from an unchecked header or forge the other GPT copy to make a snapshot restorable.
    private static async Task<CapturedGptCopy> CaptureGptCopyAsync(EdlClient client, EdlGeometry geometry,
        bool primary, string workDirectory, string logDirectory, CancellationToken token)
    {
        int lun = geometry.Lun;
        int size = geometry.SectorSize;
        long sectors = geometry.TotalSectors;
        string side = primary ? "primary" : "backup";
        string prefix = Path.Combine(workDirectory, $"gpt-lun{lun}-{side}");
        long headCount = primary ? 2 : 1;
        string headPath = prefix + "-header.bin";
        var read = await client.ReadAsync(lun, primary ? 0 : sectors - 1, headCount, headPath, null,
            CaptureLogPath(logDirectory, lun, "header-" + side), token).ConfigureAwait(false);
        CaptureExpectRead(read, headCount * size, side);
        byte[] head = CaptureReadAllBytes(headPath, headCount * size);
        long count;
        try
        {
            var h = CaptureDecodeHeader(head.AsSpan(primary ? size : 0, size), size, primary,
                primary ? 1 : sectors - 1, primary ? sectors - 1 : 1, sectors);
            count = primary ? checked(h.EntryLba + h.ArraySectors) : sectors - h.EntryLba;
            if (count <= headCount || count > CaptureMaxGptFragmentBytes / size)
                return new(head, headPath, headCount);
        }
        catch (Exception ex) when (ex is InvalidDataException or OverflowException)
        {
            return new(head, headPath, headCount);
        }
        string path = prefix + ".bin";
        try
        {
            var full = await client.ReadAsync(lun, primary ? 0 : sectors - count, count, path, null,
                CaptureLogPath(logDirectory, lun, "gpt-" + side), token).ConfigureAwait(false);
            CaptureExpectRead(full, count * size, side);
            return new(CaptureReadAllBytes(path, count * size), path, count);
        }
        catch (Exception error) when (EdlClient.IsTransferFailure(error))
        {
            return new(head, headPath, headCount, ReadFailed: true);
        }
    }

    private static GptTable? DecodeCaptureTable(byte[]? primary, byte[]? backup,
        int size, long bytes, out bool hasMatchingPair, out IReadOnlyList<GptPartition> disputed,
        out GlobalEdlGptSource source)
    {
        hasMatchingPair = false;
        source = GlobalEdlGptSource.Unavailable;
        disputed = Array.Empty<GptPartition>();
        if (primary is not null && backup is not null)
        {
            try
            {
                var matched = OriginalGptImporter.Parse(primary, backup, size, bytes);
                hasMatchingPair = true;
                source = GlobalEdlGptSource.MatchingPair;
                return matched;
            }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException or FormatException or OverflowException) { }
        }

        GptTable? Decode(byte[]? copy, bool main)
        {
            if (copy is null) return null;
            try { return OriginalGptImporter.ParseCaptureCopy(copy, main, size, bytes); }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException or FormatException or OverflowException) { return null; }
        }
        var a = Decode(primary, true);
        var b = Decode(backup, false);
        if (a is null)
        {
            if (b is not null) source = GlobalEdlGptSource.BackupOnly;
            return b;
        }
        if (b is null)
        {
            source = GlobalEdlGptSource.PrimaryOnly;
            return a;
        }
        source = GlobalEdlGptSource.AgreedEntries;

        var byNumber = b.Partitions.ToDictionary(part => part.Number);
        var agreed = new List<GptPartition>();
        foreach (var p in a.Partitions)
        {
            if (byNumber.TryGetValue(p.Number, out var q) && q.StartSector == p.StartSector &&
                q.SectorCount == p.SectorCount && q.Name == p.Name && q.TypeGuid == p.TypeGuid &&
                q.PartUuid == p.PartUuid && q.Attributes == p.Attributes)
                agreed.Add(p);
        }
        var numbers = agreed.Select(p => p.Number).ToHashSet();
        disputed = a.Partitions.Concat(b.Partitions).Where(p => !numbers.Contains(p.Number))
            .DistinctBy(p => (p.Number, p.Name)).ToArray();
        return new GptTable(null, size, bytes, a.DiskGuid, Math.Max(a.FirstUsableSector, b.FirstUsableSector),
            Math.Min(a.LastUsableSector, b.LastUsableSector), agreed,
            OriginalGptImporter.ComputeSourceFingerprint(primary!, backup!, size, bytes));
    }

    // Device command failures may affect only one range. Independently prove the original endpoint and
    // anchor geometry still answer before reading any other region. Identity/protocol proof errors stay fatal.
    private static async Task ConfirmCaptureEndpointAsync(EdlClient client, EdlGeometry anchor,
        string workDirectory, CancellationToken token)
    {
        string proof = Path.Combine(workDirectory, $"rebind-{Guid.NewGuid():N}.bin");
        var evidence = await client.ProbeRawGeometryAsync(anchor.Lun, false, proof, token).ConfigureAwait(false);
        if (evidence.Geometry != anchor)
            throw new InvalidOperationException("The standby geometry probe disagrees with the original device.");
        File.Delete(proof);
    }
}
