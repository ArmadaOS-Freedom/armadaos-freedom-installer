using System;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FreedomInstaller.Core;

/// <summary>A capture ZIP is private until its contents have been verified. GZip chunks are stored verbatim.</summary>
internal sealed class GlobalEdlPackageWriter : IDisposable
{
    private readonly FileStream _output;
    private readonly ZipArchive _zip;
    private readonly string _receiptPath;
    private bool _closed;
    private long _storedBytes;

    internal long StoredBytes => Interlocked.Read(ref _storedBytes);

    internal GlobalEdlPackageWriter(string directory, string fileName, string scratch)
    {
        FinalPath = Path.Combine(directory, fileName);
        PartialPath = FinalPath + ".partial";
        _receiptPath = Path.Combine(scratch, "completed-chunks.jsonl");
        _output = new FileStream(PartialPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        try
        {
            _zip = new ZipArchive(_output, ZipArchiveMode.Create, leaveOpen: true);
        }
        catch
        {
            _output.Dispose();
            throw;
        }
    }

    internal string FinalPath { get; }
    internal string PartialPath { get; }

    internal async Task AppendChunkAsync(string compressedPath, GlobalEdlChunk chunk, CancellationToken token)
    {
        long localHeaderOffset = _output.Position;
        await AppendFileAsync(compressedPath, chunk.FileName, token).ConfigureAwait(false);
        _output.Flush(flushToDisk: true);
        Interlocked.Exchange(ref _storedBytes, _output.Position);

        // The central directory is only written at the end. Persist the exact completed byte range so a
        // power loss cannot make already-captured blocks impossible to locate in the partial archive.
        var receipt = new
        {
            localHeaderOffset,
            // Seekable ZIP Store entries have no data descriptor; their final compressed bytes end here.
            dataOffset = checked(_output.Position - chunk.CompressedBytes),
            endOffset = _output.Position,
            chunk.FileName,
            chunk.CompressedBytes,
            chunk.CompressedSha256,
            chunk.RawBytes,
            chunk.RawSha256
        };
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(receipt);
        using FileStream journal = new(_receiptPath, FileMode.Append, FileAccess.Write, FileShare.Read);
        journal.Write(bytes);
        journal.WriteByte((byte)'\n');
        journal.Flush(flushToDisk: true);
    }

    internal async Task CompleteAsync(string scratch, CancellationToken token)
    {
        await AppendFileAsync(Path.Combine(scratch, "manifest.json"), "manifest.json", token).ConfigureAwait(false);
        await AppendFileAsync(Path.Combine(scratch, "manifest.json.sha256"), "manifest.json.sha256", token).ConfigureAwait(false);
        Close();
    }

    private async Task AppendFileAsync(string path, string name, CancellationToken token)
    {
        using FileStream source = new(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            128 * 1024, FileOptions.SequentialScan | FileOptions.Asynchronous);
        ZipArchiveEntry entry = _zip.CreateEntry(name, CompressionLevel.NoCompression);
        using Stream destination = entry.Open();
        await source.CopyToAsync(destination, 128 * 1024, token).ConfigureAwait(false);
    }

    private void Close()
    {
        if (_closed) return;
        _closed = true;
        try
        {
            _zip.Dispose();
            _output.Flush(flushToDisk: true);
            Interlocked.Exchange(ref _storedBytes, _output.Position);
        }
        finally
        {
            _output.Dispose();
        }
    }

    // If central-directory finalization fails while unwinding a capture error, preserve the original failure.
    // The partial file and flushed receipts stay available even when the central directory is absent.
    public void Dispose()
    {
        try { Close(); }
        catch (IOException) { }
    }
}
