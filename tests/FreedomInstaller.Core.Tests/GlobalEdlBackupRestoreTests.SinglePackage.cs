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
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => GlobalEdlBackup.OpenAsync(zip));
        Assert.Equal(GlobalEdlRestoreProblem.InvalidEntries, error.Data[typeof(GlobalEdlRestoreProblem)]);
    }

    [Theory]
    [InlineData(1, "count", "exactly six LUNs")]
    [InlineData(2, "count", "exactly six LUNs")]
    [InlineData(1, "order", "ordered 0 through 5")]
    [InlineData(2, "order", "ordered 0 through 5")]
    [InlineData(1, "geometry", "unsupported sector size")]
    [InlineData(2, "geometry", "unsupported sector size")]
    public async Task Legacy_archive_requires_six_ordered_luns_with_valid_geometry(int schema, string change, string reason)
    {
        var (device, dir) = Case(false);
        var (_, _, client) = NewClient(device, false);
        var (folder, manifestPath) = await CreateDisposedAsync(client, dir);
        var manifest = ReadManifest(manifestPath);
        manifest["schemaVersion"] = schema;
        var luns = manifest["luns"]!.AsArray();
        switch (change)
        {
            case "count": luns.RemoveAt(5); break;
            case "order": luns[4]!["lun"] = 5; break;
            case "geometry": luns[4]!["sectorSize"] = 1024; break;
        }
        SaveManifest(folder, manifestPath, manifest);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => GlobalEdlBackup.OpenAsync(folder));
        Assert.Equal(GlobalEdlRestoreProblem.InvalidManifest, error.Data[typeof(GlobalEdlRestoreProblem)]);
        Assert.Contains(reason, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Legacy_folder_uses_literal_filenames_on_a_case_sensitive_volume()
    {
        var (device, dir) = Case(false);
        var (_, _, client) = NewClient(device, false);
        var (folder, manifestPath) = await CreateDisposedAsync(client, dir);
        var manifest = ReadManifest(manifestPath);
        var chunks = Regions(manifest).SelectMany(Chunks).Take(2).ToArray();
        string[] names = { "system-a.gz", "System-a.gz" };
        for (int index = 0; index < names.Length; index++)
        {
            string path = Path.Combine(folder, names[index]);
            if (index == 1 && File.Exists(path)) return; // This volume has case-insensitive names.
            File.Move(Path.Combine(folder, chunks[index]["fileName"]!.GetValue<string>()), path);
            chunks[index]["fileName"] = names[index];
        }
        SaveManifest(folder, manifestPath, manifest);
        using var verified = await GlobalEdlBackup.OpenAsync(folder);
        Assert.True(verified.CanRestoreAndroid);
    }

    [Fact]
    public async Task A_case_alias_cannot_hide_an_unreferenced_entry_in_a_backup_zip()
    {
        var (device, dir) = Case(false);
        var (_, _, client) = NewClient(device, false);
        var (folder, manifestPath) = await CreateDisposedAsync(client, dir);
        var manifest = ReadManifest(manifestPath);
        var chunks = Regions(manifest).SelectMany(Chunks).Take(2).ToArray();
        File.Move(Path.Combine(folder, chunks[0]["fileName"]!.GetValue<string>()), Path.Combine(folder, "first.gz"));
        chunks[0]["fileName"] = "first.gz";
        chunks[1]["fileName"] = "First.gz"; // Its original file remains in the ZIP, masking the alias in a count-only check.
        SaveManifest(folder, manifestPath, manifest);
        string zip = Path.Combine(dir, "alias.zip");
        ZipFile.CreateFromDirectory(folder, zip);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => GlobalEdlBackup.OpenAsync(zip));
        Assert.Equal(GlobalEdlRestoreProblem.InvalidEntries, error.Data[typeof(GlobalEdlRestoreProblem)]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65)]
    public async Task Sidecar_length_failure_is_reported_as_a_manifest_checksum_error(int length)
    {
        var (_, dir) = Case(false);
        string zip = Path.Combine(dir, "checksum.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            using (var manifest = archive.CreateEntry("manifest.json").Open()) manifest.WriteByte(123);
            using var sidecar = archive.CreateEntry("manifest.json.sha256").Open();
            sidecar.Write(new byte[length]);
        }
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => GlobalEdlBackup.OpenAsync(zip));
        Assert.Equal(GlobalEdlRestoreProblem.ManifestChecksum, error.Data[typeof(GlobalEdlRestoreProblem)]);
    }

    [Theory]
    [InlineData(null, 0, false)]
    [InlineData(null, 3, false)]
    [InlineData("ARMADA_BOOT", 3, true)]
    public async Task Missing_gpt_and_observed_non_stock_layout_are_distinct(string? linuxPartition, int missingLun, bool nonStock)
    {
        var (device, dir) = Case(false, linuxName: linuxPartition);
        var (runner, _, client) = NewClient(device, false);
        runner.RejectRead = (lun, _, _) => lun == missingLun;
        using var backup = await GlobalEdlBackup.CreateAsync(client, dir);
        Assert.Contains("incomplete-gpt", backup.RestoreLimitations);
        Assert.Equal(nonStock, backup.RestoreLimitations.Contains("non-stock-layout"));
        Assert.False(backup.CanRestoreAndroid);
    }
}