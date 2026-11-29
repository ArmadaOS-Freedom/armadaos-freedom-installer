using System;
using System.Collections.Generic;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FreedomInstaller.Core;

public sealed record GlobalEdlInterruptedChunk(string FileName, long RawBytes, long CompressedBytes);

/// <summary>Verified blocks from an interrupted capture. This result cannot be passed to the restore workflow.</summary>
public sealed class GlobalEdlInterruptedBackup
{
    internal sealed record Location(string Path, long? Offset, GlobalEdlChunk Chunk);
    private readonly IReadOnlyDictionary<string, Location> _locations;

    internal GlobalEdlInterruptedBackup(Dictionary<string, Location> locations)
    {
        _locations = locations;
        Chunks = Array.AsReadOnly(locations.Values.Select(x =>
            new GlobalEdlInterruptedChunk(x.Chunk.FileName, x.Chunk.RawBytes, x.Chunk.CompressedBytes)).ToArray());
    }

    public IReadOnlyList<GlobalEdlInterruptedChunk> Chunks { get; }
    public long RawBytes => Chunks.Sum(chunk => chunk.RawBytes);
    public long CompressedBytes => Chunks.Sum(chunk => chunk.CompressedBytes);

    /// <summary>Read one completed block. Release bytes to the caller only after both digests have passed again.</summary>
    public async Task CopyVerifiedChunkAsync(string fileName, Stream destination, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (!_locations.TryGetValue(fileName, out var location))
            throw new InvalidDataException("The requested block is not recorded in this backup.");
        using var bytes = new MemoryStream(checked((int)location.Chunk.RawBytes));
        await GlobalEdlBackup.VerifyInterruptedChunkAsync(location, bytes, token).ConfigureAwait(false);
        bytes.Position = 0;
        await bytes.CopyToAsync(destination, token).ConfigureAwait(false);
    }
}

public static partial class GlobalEdlBackup
{
    /// <summary>Inspect interrupted captures only. Completed backups continue through the normal verification path.</summary>
    public static async Task<GlobalEdlInterruptedBackup?> TryInspectPartialAsync(string path, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        path = ResolveInterruptedSource(path);
        if (!Directory.Exists(path))
            return path.EndsWith(".zip.partial", StringComparison.OrdinalIgnoreCase)
                ? await InspectInterruptedAsync(path, token).ConfigureAwait(false)
                : null;
        using var source = new GlobalEdlArchiveSource(path);
        source.Pin(ManifestFileName);
        var bytes = await source.ReadSmallAsync(ManifestFileName, MaxManifestBytes, token).ConfigureAwait(false);
        return DeserializeManifest(bytes).State == CaptureStatePartial
            ? await InspectInterruptedAsync(path, token).ConfigureAwait(false)
            : null;
    }

    /// <summary>Verify committed blocks in a .zip.partial and its adjacent .zip.work, or a schema-1/2 partial directory.</summary>
    public static async Task<GlobalEdlInterruptedBackup> InspectInterruptedAsync(string path, CancellationToken token = default)
    {
        path = ResolveInterruptedSource(path);
        var locations = new Dictionary<string, GlobalEdlInterruptedBackup.Location>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(path) && path.EndsWith(".zip.partial", StringComparison.OrdinalIgnoreCase))
        {
            string work = RequireDirectory(path[..^".partial".Length] + ".work");
            using var archive = OpenInterruptedFile(path);
            string journalPath = Path.Combine(work, "completed-chunks.jsonl");
            if (File.Exists(journalPath))
            {
                using var journal = OpenInterruptedFile(journalPath);
                long journalLength = journal.Length;
                if (journalLength > MaxManifestBytes * 4L)
                    throw new InvalidDataException("The capture journal exceeds the backup schema size limit.");
                // Only the LF written after a complete JSON record commits that record. Reading a bounded
                // snapshot also avoids interpreting a concurrent append as part of this inspection.
                byte[] records = new byte[checked((int)journalLength)];
                await journal.ReadExactlyAsync(records.AsMemory(), token).ConfigureAwait(false);
                long previousEnd = 0;
                int next = 0;
                while (next < records.Length)
                {
                    token.ThrowIfCancellationRequested();
                    int newline = Array.IndexOf(records, (byte)'\n', next);
                    if (newline < 0) break;
                    var line = records.AsMemory(next, newline - next);
                    next = newline + 1;
                    try
                    {
                        using var receipt = JsonDocument.Parse(line);
                        var entry = receipt.RootElement;
                        var chunk = new GlobalEdlChunk
                        {
                            FileName = entry.GetProperty("FileName").GetString() ?? string.Empty,
                            RawBytes = entry.GetProperty("RawBytes").GetInt64(),
                            CompressedBytes = entry.GetProperty("CompressedBytes").GetInt64(),
                            RawSha256 = entry.GetProperty("RawSha256").GetString() ?? string.Empty,
                            CompressedSha256 = entry.GetProperty("CompressedSha256").GetString() ?? string.Empty,
                        };
                        long start = entry.GetProperty("localHeaderOffset").GetInt64();
                        long offset = entry.GetProperty("dataOffset").GetInt64();
                        long end = entry.GetProperty("endOffset").GetInt64();
                        if (start < previousEnd || offset <= start || end <= offset || end > archive.Length ||
                            end - offset != chunk.CompressedBytes)
                            throw new InvalidDataException("The completed block is outside its recorded ZIP byte range.");
                        AddInterruptedLocation(locations, new(path, offset, chunk));
                        previousEnd = end;
                    }
                    catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
                    {
                        throw new InvalidDataException("The interrupted backup contains an invalid completed-block record.", ex);
                    }
                }
            }
        }
        else
        {
            using var source = new GlobalEdlArchiveSource(RequireDirectory(path));
            source.Pin(ManifestFileName);
            byte[] bytes = await source.ReadSmallAsync(ManifestFileName, MaxManifestBytes, token).ConfigureAwait(false);
            var manifest = DeserializeManifest(bytes);
            if (manifest.State != CaptureStatePartial || manifest.SchemaVersion is not (1 or 2))
                throw new InvalidDataException("Select an interrupted backup directory.");
            // These are individually hashed blocks, not a restorable manifest. An interrupted manifest/sidecar
            // replacement can leave an older sidecar; integrity is checked on each compressed and raw block.
            if (manifest.Regions is null)
                throw new InvalidDataException("The interrupted backup has no partition list.");
            foreach (GlobalEdlRegion region in manifest.Regions)
            {
                if (region?.Chunks is null) throw new InvalidDataException("The interrupted backup has an invalid partition.");
                foreach (GlobalEdlChunk chunk in region.Chunks)
                {
                    if (chunk is null || !IsSimpleFileName(chunk.FileName))
                        throw new InvalidDataException("The interrupted backup has an invalid block name.");
                    AddInterruptedLocation(locations, new(Path.Combine(path, chunk.FileName), null, chunk));
                }
            }
        }
        foreach (var location in locations.Values)
            await VerifyInterruptedChunkAsync(location, null, token).ConfigureAwait(false);
        return new GlobalEdlInterruptedBackup(locations);
    }

    private static string ResolveInterruptedSource(string path)
    {
        if (!Path.IsPathFullyQualified(path))
            throw new ArgumentException("An absolute backup path is required.", nameof(path));
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!path.EndsWith(".zip.work", StringComparison.OrdinalIgnoreCase) || !Directory.Exists(path))
            return path;
        RequireDirectory(path);
        string partial = path[..^".work".Length] + ".partial";
        // A legacy backup directory can have any name, including one ending in .zip.work.
        return File.Exists(partial) || !File.Exists(Path.Combine(path, ManifestFileName)) ? partial : path;
    }

    private static void AddInterruptedLocation(Dictionary<string, GlobalEdlInterruptedBackup.Location> locations,
        GlobalEdlInterruptedBackup.Location location)
    {
        var chunk = location.Chunk;
        if (!IsSimpleFileName(chunk.FileName) || !chunk.FileName.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) ||
            chunk.RawBytes is <= 0 or > ChunkBytes || chunk.CompressedBytes is <= 0 or > ChunkBytes + 1048576 ||
            !IsDigest(chunk.RawSha256) || !IsDigest(chunk.CompressedSha256) || !locations.TryAdd(chunk.FileName, location))
            throw new InvalidDataException("Invalid or duplicate block in the interrupted backup.");
    }

    internal static async Task VerifyInterruptedChunkAsync(GlobalEdlInterruptedBackup.Location location, Stream? output,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            await VerifyInterruptedBytesAsync(location, output, token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is InvalidDataException or IOException)
        {
            throw new InvalidDataException($"Cannot verify completed block '{location.Chunk.FileName}': {error.Message}", error);
        }
    }

    private static async Task VerifyInterruptedBytesAsync(GlobalEdlInterruptedBackup.Location location, Stream? output,
        CancellationToken token)
    {
        using var file = OpenInterruptedFile(location.Path);
        var chunk = location.Chunk;
        if (location.Offset is not long offset)
        {
            await VerifyChunkBytesAsync(file, file.Length, chunk, output, token).ConfigureAwait(false);
            return;
        }
        if (offset > file.Length - chunk.CompressedBytes)
            throw new InvalidDataException("The interrupted backup is shorter than its durable record.");
        using var map = MemoryMappedFile.CreateFromFile(file, null, 0, MemoryMappedFileAccess.Read,
            HandleInheritability.None, leaveOpen: true);
        using var view = map.CreateViewStream(offset, chunk.CompressedBytes, MemoryMappedFileAccess.Read);
        await VerifyChunkBytesAsync(view, view.Length, chunk, output, token).ConfigureAwait(false);
    }

    private static FileStream OpenInterruptedFile(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("The interrupted backup is missing a regular file.");
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
    }
}
