using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using FreedomInstaller.Core;
using Xunit;

namespace FreedomInstaller.Core.Tests;

public sealed partial class GlobalEdlBackupRestoreTests
{
    [Fact]
    public async Task Published_backup_can_be_moved_and_restored_directly()
    {
        (GlobalEdlTestDevice device, string caseDir) = Case(false);
        (_, _, EdlClient client) = NewClient(device, false);
        string output = Directory.CreateDirectory(Path.Combine(caseDir, "output")).FullName;
        string original;
        using (var captured = await GlobalEdlBackup.CreateAsync(client, output))
        {
            original = captured.DirectoryPath;
            Assert.True(File.Exists(original));
            Assert.Equal(".zip", Path.GetExtension(original));
        }
        string moved = Path.Combine(caseDir, "renamed.zip");
        File.Move(original, moved);
        Assert.Empty(Directory.EnumerateFileSystemEntries(output));
        var super = device.SnapshotPartition("super");
        device.CorruptAllNonUserdata();
        (_, _, EdlClient restoreClient) = NewClient(device, false);
        using var opened = await GlobalEdlBackup.OpenAsync(moved);
        string restore = Directory.CreateDirectory(Path.Combine(caseDir, "restore-evidence")).FullName;
        using var plan = await GlobalEdlRestore.PrepareAsync(restoreClient, opened, restore);
        var result = await GlobalEdlRestore.ExecuteAsync(plan, plan.ConfirmationId);
        Assert.True(result.Success, result.Error);
        Assert.Equal(super, device.SnapshotPartition("super"));
    }

    [Fact]
    public async Task Restore_reads_nonempty_entries_beyond_four_gib()
    {
        // Posix holes exercise real 64-bit ZIP offsets with tiny physical storage in the offline Linux job.
        if (!OperatingSystem.IsLinux()) return;
        (GlobalEdlTestDevice device, string caseDir) = Case(true);
        (_, _, EdlClient client) = NewClient(device, true);
        string parent = Directory.CreateDirectory(Path.Combine(caseDir, "capture")).FullName;
        string zip64Path = Path.Combine(caseDir, "wide-offsets.zip");
        using (var original = await GlobalEdlBackup.CreateAsync(client, parent))
        using (var reader = ZipFile.OpenRead(original.DirectoryPath))
        using (FileStream sparse = File.OpenWrite(zip64Path))
        {
            sparse.Position = (long)uint.MaxValue + 48;
            using ZipArchive target = new(sparse, ZipArchiveMode.Create, leaveOpen: true);
            foreach (ZipArchiveEntry e in reader.Entries)
            {
                var destEntry = target.CreateEntry(e.FullName, CompressionLevel.NoCompression);
                using Stream input = e.Open();
                using Stream output = destEntry.Open();
                await input.CopyToAsync(output);
            }
        }
        Assert.True(new FileInfo(zip64Path).Length > uint.MaxValue);
        var expected = device.SnapshotPartition("super");
        device.CorruptAllNonUserdata();
        (_, _, EdlClient restoreClient) = NewClient(device, true);
        using var opened = await GlobalEdlBackup.OpenAsync(zip64Path);
        using var plan = await GlobalEdlRestore.PrepareAsync(restoreClient, opened, caseDir);
        var result = await GlobalEdlRestore.ExecuteAsync(plan, plan.ConfirmationId);
        Assert.True(result.Success, result.Error);
        Assert.Equal(expected, device.SnapshotPartition("super"));
    }

    [Theory]
    [InlineData("../manifest.json")]
    [InlineData(@"..\manifest.json")]
    [InlineData("MANIFEST.JSON")]
    public async Task Zip_rejects_unsafe_and_duplicate_entry_names(string invalidName)
    {
        (_, string caseDir) = Case(false);
        string zip = Path.Combine(caseDir, "invalid.zip");
        using (ZipArchive archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            archive.CreateEntry("manifest.json");
            archive.CreateEntry(invalidName);
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => GlobalEdlBackup.OpenAsync(zip));
    }
}