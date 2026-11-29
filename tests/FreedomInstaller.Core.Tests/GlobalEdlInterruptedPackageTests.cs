using System;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FreedomInstaller.Core;
using Xunit;

namespace FreedomInstaller.Core.Tests;

public sealed class GlobalEdlInterruptedPackageTests
{
    [Fact]
    public async Task Flushed_receipt_locates_gzip_before_the_central_directory_is_written()
    {
        var root = Directory.CreateTempSubdirectory("global-edl-zip-");
        try
        {
            string gzipPath = Path.Combine(root.FullName, "lun0-part.gz");
            byte[] expected = "system image bytes"u8.ToArray();
            using (var file = File.Create(gzipPath))
            using (var gzip = new GZipStream(file, CompressionLevel.Fastest))
                gzip.Write(expected);

            byte[] gzipBytes = File.ReadAllBytes(gzipPath);
            var chunk = new GlobalEdlChunk
            {
                FileName = "lun0-part.gz",
                CompressedBytes = gzipBytes.Length,
                CompressedSha256 = Convert.ToHexString(SHA256.HashData(gzipBytes)),
                RawBytes = expected.Length,
                RawSha256 = Convert.ToHexString(SHA256.HashData(expected))
            };
            var work = Directory.CreateDirectory(Path.Combine(root.FullName, "backup.zip.work"));
            using var writer = new GlobalEdlPackageWriter(root.FullName, "backup.zip", work.FullName);
            await writer.AppendChunkAsync(gzipPath, chunk, CancellationToken.None);

            Assert.False(File.Exists(writer.FinalPath));
            using var receipt = JsonDocument.Parse(File.ReadAllText(Path.Combine(work.FullName, "completed-chunks.jsonl")));
            using var source = new FileStream(writer.PartialPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            source.Position = receipt.RootElement.GetProperty("dataOffset").GetInt64();
            byte[] recovered = new byte[gzipBytes.Length];
            source.ReadExactly(recovered);
            Assert.Equal(receipt.RootElement.GetProperty("endOffset").GetInt64(), source.Position);
            Assert.Equal(gzipBytes, recovered);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(recovered)), receipt.RootElement.GetProperty("CompressedSha256").GetString());
            // Simulate a power loss halfway through recording the following block. The first full receipt and its
            // compressed data are readable in the software while the normal restore path remains unavailable.
            File.AppendAllText(Path.Combine(work.FullName, "completed-chunks.jsonl"), "{\"localHeaderOff");
            var inspected = await GlobalEdlBackup.TryInspectPartialAsync(writer.PartialPath);
            Assert.NotNull(inspected);
            Assert.Equal(chunk.FileName, Assert.Single(inspected.Chunks).FileName);
            Assert.Equal(expected.Length, inspected.RawBytes);
            var selectedWork = await GlobalEdlBackup.TryInspectPartialAsync(work.FullName + Path.DirectorySeparatorChar);
            Assert.Equal(chunk.FileName, Assert.Single(Assert.IsType<GlobalEdlInterruptedBackup>(selectedWork).Chunks).FileName);
            using var output = new MemoryStream();
            await inspected.CopyVerifiedChunkAsync(chunk.FileName, output);
            Assert.Equal(expected, output.ToArray());
            await Assert.ThrowsAnyAsync<Exception>(() => GlobalEdlBackup.OpenAsync(writer.PartialPath));

            // The same malformed bytes become a corrupt durable record once terminated.
            File.AppendAllText(Path.Combine(work.FullName, "completed-chunks.jsonl"), "\n");
            var badReceipt = await Assert.ThrowsAsync<InvalidDataException>(() =>
                GlobalEdlBackup.TryInspectPartialAsync(writer.PartialPath));
            Assert.Contains("invalid completed-block record", badReceipt.Message);

            // A syntactically complete JSON object still needs its LF commit marker. The second object is
            // a duplicate, so this also proves it was ignored before name and offset validation.
            string record = receipt.RootElement.GetRawText();
            File.WriteAllText(Path.Combine(work.FullName, "completed-chunks.jsonl"), record + "\n" + record);
            var uncommitted = await GlobalEdlBackup.TryInspectPartialAsync(writer.PartialPath);
            Assert.NotNull(uncommitted);
            Assert.Single(uncommitted.Chunks);

            var legacy = new GlobalEdlManifest { SchemaVersion = 2, State = "partial" };
            legacy.Regions.Add(new GlobalEdlRegion { Chunks = new() { chunk } });
            await GlobalEdlBackup.WriteManifestAsync(root.FullName, legacy, CancellationToken.None);
            string legacyWork = Directory.CreateDirectory(Path.Combine(root.FullName, "old.zip.work")).FullName;
            File.Copy(gzipPath, Path.Combine(legacyWork, chunk.FileName));
            await GlobalEdlBackup.WriteManifestAsync(legacyWork, legacy, CancellationToken.None);
            var partialLegacy = await GlobalEdlBackup.TryInspectPartialAsync(legacyWork + Path.DirectorySeparatorChar);
            Assert.Equal(chunk.FileName, Assert.Single(Assert.IsType<GlobalEdlInterruptedBackup>(partialLegacy).Chunks).FileName);

            var old = await GlobalEdlBackup.TryInspectPartialAsync(root.FullName);
            Assert.NotNull(old);
            Assert.Single(old.Chunks);
            using var oldOutput = new MemoryStream();
            await old.CopyVerifiedChunkAsync(chunk.FileName, oldOutput);
            Assert.Equal(expected, oldOutput.ToArray());
            // A block altered after inspection cannot leak even a partial result through the recovery API.
            File.WriteAllText(gzipPath, "corrupt");
            using var badOutput = new MemoryStream();
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => old.CopyVerifiedChunkAsync(chunk.FileName, badOutput));
            Assert.Contains(chunk.FileName, error.Message);
            Assert.Equal(0, badOutput.Length);
            await Assert.ThrowsAsync<InvalidDataException>(() => GlobalEdlBackup.TryInspectPartialAsync(root.FullName));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
