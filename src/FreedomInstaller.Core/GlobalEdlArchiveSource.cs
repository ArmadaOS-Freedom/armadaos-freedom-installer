using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FreedomInstaller.Core;

/// <summary>Owns the open files of a directory backup or the single handle to a packaged backup.</summary>
internal sealed class GlobalEdlArchiveSource : IDisposable
{
    private readonly Dictionary<string, FileStream> _files = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ZipArchiveEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _readLock = new(1, 1);
    private FileStream? _package;
    private ZipArchive? _zip;

    internal GlobalEdlArchiveSource(string path, string? publishedPath = null)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new ArgumentException("An absolute backup path is required.", nameof(path));

        var inputPath = Path.GetFullPath(path);
        SourcePath = publishedPath is null ? inputPath : Path.GetFullPath(publishedPath);
        if (publishedPath is null && Directory.Exists(SourcePath))
        {
            GlobalEdlBackup.RequireDirectory(SourcePath);
            return;
        }
        if (!File.Exists(inputPath))
            throw new DirectoryNotFoundException($"The backup '{SourcePath}' does not exist.");
        if (!string.Equals(Path.GetExtension(SourcePath), ".zip", StringComparison.OrdinalIgnoreCase))
            throw GlobalEdlRestoreProblem.WrongPackage.Error("Select a completed 9008 backup ZIP or a legacy backup folder.");

        try
        {
            _package = OpenPlainFile(inputPath, publishedPath is null ? FileShare.Read : FileShare.Read | FileShare.Delete);
            _zip = new ZipArchive(_package, ZipArchiveMode.Read, leaveOpen: true);
            if (!_zip.Entries.Any(e => e.FullName.Equals("manifest.json", StringComparison.OrdinalIgnoreCase)
                || e.FullName.Equals("manifest.json.sha256", StringComparison.OrdinalIgnoreCase)))
                throw GlobalEdlRestoreProblem.WrongPackage.Error("The ZIP contains no 9008 backup manifest or checksum.");
            foreach (ZipArchiveEntry entry in _zip.Entries)
            {
                if (!GlobalEdlBackup.IsSimpleFileName(entry.FullName) || !_entries.TryAdd(entry.FullName, entry))
                    throw GlobalEdlRestoreProblem.InvalidEntries.Error($"The backup ZIP has an unsafe or duplicate entry '{entry.FullName}'.");
            }
        }
        catch (InvalidDataException exception)
        {
            GlobalEdlRestoreProblem.UnreadableZip.Mark(exception);
            Dispose();
            throw;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal string SourcePath { get; }
    internal bool IsZip => _zip != null;

    internal void Pin(string name)
    {
        if (!GlobalEdlBackup.IsSimpleFileName(name))
            throw new InvalidDataException($"The backup entry '{name}' is not a plain file name.");
        if (IsZip)
        {
            if (!_entries.ContainsKey(name))
                throw GlobalEdlRestoreProblem.MissingEntry.Error($"The backup ZIP is missing '{name}'.");
            return;
        }
        if (!_files.ContainsKey(name))
            _files.Add(name, OpenPlainFile(Path.Combine(SourcePath, name)));
    }

    internal void PinChunks(IReadOnlyList<string> names)
    {
        HashSet<string>? claimed = IsZip ? new(_entries.Comparer) : null;
        foreach (string name in names)
        {
            Pin(name);
            if (claimed is not null && !claimed.Add(name))
                throw GlobalEdlRestoreProblem.InvalidEntries.Error($"Multiple manifest references select the same ZIP entry '{name}'.");
        }
        // The manifest and its checksum were pinned before these .gz entries.
        if (claimed is not null && _entries.Count != claimed.Count + 2)
            throw GlobalEdlRestoreProblem.InvalidEntries.Error("The backup ZIP carries entries outside the verified manifest.");
    }

    // ZipArchive entry streams share the same seek position. Serialize readers, including callers
    // that concurrently prepare more than one operation on the same verified set.
    internal async Task<T> ReadAsync<T>(string name, Func<Stream, long, Task<T>> read, CancellationToken token)
    {
        await _readLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (IsZip)
            {
                ZipArchiveEntry entry = _entries[name];
                using Stream stream = entry.Open();
                return await read(stream, entry.Length).ConfigureAwait(false);
            }
            FileStream file = _files[name];
            file.Position = 0;
            return await read(file, file.Length).ConfigureAwait(false);
        }
        finally
        {
            _readLock.Release();
        }
    }

    internal Task<byte[]> ReadSmallAsync(string name, int maximumBytes, CancellationToken token)
    {
        return ReadAsync(name, async (stream, length) =>
        {
            if (length <= 0 || length > maximumBytes)
                throw new InvalidDataException($"The backup entry '{name}' has an invalid length.");
            byte[] bytes = new byte[(int)length];
            await stream.ReadExactlyAsync(bytes.AsMemory(), token).ConfigureAwait(false);
            if (stream.ReadByte() != -1)
                throw new InvalidDataException($"The backup entry '{name}' is larger than its declared length.");
            return bytes;
        }, token);
    }

    private static FileStream OpenPlainFile(string path, FileShare share = FileShare.Read)
    {
        FileInfo info = new(path);
        if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            throw GlobalEdlRestoreProblem.MissingEntry.Error($"The backup entry '{info.Name}' is missing or is a reparse point.");
        return new FileStream(path, FileMode.Open, FileAccess.Read, share, 4096, FileOptions.None);
    }

    public void Dispose()
    {
        _zip?.Dispose();
        _package?.Dispose();
        foreach (FileStream file in _files.Values)
            file.Dispose();
        _readLock.Dispose();
    }
}