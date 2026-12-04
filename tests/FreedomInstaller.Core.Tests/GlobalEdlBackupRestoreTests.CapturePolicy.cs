using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace FreedomInstaller.Core.Tests;

public sealed partial class GlobalEdlBackupRestoreTests
{
    [Fact]
    public async Task Selected_regions_make_a_verified_subset_that_cannot_restore_or_probe_the_device()
    {
        var (device, dir) = Case(false);
        var (runner, _, client) = NewClient(device, false);
        using var created = await GlobalEdlBackup.CreateAsync(client, dir, selectPartitions: (choices, _) =>
        {
            Assert.DoesNotContain(choices, item => BackupPartitionPolicy.IsExcluded(item.Name));
            Assert.Contains(choices, item => item.Name == "boot_a" && item.SelectedByDefault);
            return Task.FromResult<IReadOnlySet<string>>(choices.Where(item => item.Name == "super")
                .Select(item => item.Role).ToHashSet(StringComparer.Ordinal));
        });
        string path = created.DirectoryPath;
        created.Dispose();
        using var reopened = await GlobalEdlBackup.OpenAsync(path);
        Assert.Equal("super", Assert.Single(RegionNames(ReadPackageManifest(path))));
        Assert.Contains("incomplete-partition-coverage", reopened.RestoreLimitations);
        Assert.Contains(reopened.CaptureIssues, issue => issue.Code == "not-selected" && issue.PartitionName == "boot_a");
        int operations = runner.Commands.Count;
        await Assert.ThrowsAsync<InvalidOperationException>(() => GlobalEdlRestore.PrepareAsync(client, reopened, dir));
        Assert.Equal(operations, runner.Commands.Count);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public async Task One_missing_LUN_does_not_discard_other_proven_LUNs(int missing)
    {
        var (device, dir) = Case(false);
        var (runner, _, client) = NewClient(device, false);
        runner.RejectRead = (lun, _, _) => lun == missing;
        using var set = await GlobalEdlBackup.CreateAsync(client, dir);
        Assert.Contains("incomplete-gpt", set.RestoreLimitations);
        Assert.Equal(GlobalEdlGptSource.Unavailable, set.GptSources[missing]);
        Assert.Contains(set.CaptureIssues, item => item.Code == "gpt-unavailable" && item.Lun == missing);
        Assert.Contains("modem", RegionNames(ReadPackageManifest(set.DirectoryPath)));
        Assert.DoesNotContain(set.Manifest.Luns, lun => lun.Lun == missing);
        Assert.Empty(runner.Writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Corrupt_GPT_retains_bounded_regions_from_valid_copies_only(bool bothBad)
    {
        var (device, dir) = Case(false);
        var (runner, _, client) = NewClient(device, false);
        byte[] disk = device.Disks[1];
        disk[GlobalEdlTestDevice.SectorSize] ^= 0xff;
        if (bothBad) disk[^GlobalEdlTestDevice.SectorSize] ^= 0xff;
        using var set = await GlobalEdlBackup.CreateAsync(client, dir);
        Assert.Contains("incomplete-gpt", set.RestoreLimitations);
        Assert.Equal(bothBad ? GlobalEdlGptSource.Unavailable : GlobalEdlGptSource.BackupOnly, set.GptSources[1]);
        Assert.Contains(set.CaptureIssues, issue => issue.Code == "gpt-unavailable" && issue.Lun == 1);
        var names = RegionNames(ReadPackageManifest(set.DirectoryPath));
        Assert.Contains("modem", names);
        Assert.Equal(!bothBad, names.Contains("xbl_a"));
        Assert.Empty(runner.Writes);
    }

    [Fact]
    public async Task Conflicting_valid_GPTs_preserve_both_copies_but_capture_only_undisputed_partitions()
    {
        var (device, dir) = Case(false);
        var (runner, _, client) = NewClient(device, false);
        var disk = device.Disks[1];
        int size = GlobalEdlTestDevice.SectorSize;
        var table = OriginalGptImporter.Parse(disk, disk, size, disk.Length);
        var partitions = device.Partitions[1].Select(part => part.Name == "extra_lun1"
            ? new GptPartitionSpec(part.Number, "other_label", part.TypeGuid, part.PartUuid, part.StartSector,
                part.SectorCount, part.Attributes) : part).ToArray();
        var altered = new GptImage(size, disk.Length, table.DiskGuid, table.FirstUsableSector, table.LastUsableSector, partitions);
        altered.BuildBackupFragment().AsSpan()[^(2 * size)..].CopyTo(disk.AsSpan()[^(2 * size)..]);

        using var set = await GlobalEdlBackup.CreateAsync(client, dir);
        Assert.Contains("incomplete-gpt", set.RestoreLimitations);
        Assert.Equal(GlobalEdlGptSource.AgreedEntries, set.GptSources[1]);
        Assert.Contains(set.CaptureIssues, item => item.Code == "gpt-conflict" && item.PartitionName == "extra_lun1");
        Assert.Contains(set.CaptureIssues, item => item.Code == "gpt-conflict" && item.PartitionName == "other_label");
        var names = RegionNames(ReadPackageManifest(set.DirectoryPath));
        Assert.Contains("xbl_a", names);
        Assert.DoesNotContain("extra_lun1", names);
        Assert.DoesNotContain("other_label", names);
        Assert.Empty(runner.Writes);
    }

    [Fact]
    public async Task Failed_second_chunk_preserves_the_verified_prefix_and_other_partitions()
    {
        var (device, dir) = Case(false, multiChunkSuper: true);
        var (runner, _, client) = NewClient(device, false);
        GptPartitionSpec super = device.Partition("super");
        long failAt = super.StartSector + GlobalEdlBackup.ChunkBytes / GlobalEdlTestDevice.SectorSize;
        runner.RejectRead = (lun, start, _) => lun == 0 && start == failAt;
        using var set = await GlobalEdlBackup.CreateAsync(client, dir);
        Assert.Contains("capture-read-failure", set.RestoreLimitations);
        Assert.Contains(set.CaptureIssues, issue => issue.Code == "read-failed" && issue.PartitionName == "super");
        var manifest = ReadPackageManifest(set.DirectoryPath);
        var saved = Assert.Single(Chunks(PayloadRegion(manifest, "super")));
        Assert.Equal((long)GlobalEdlBackup.ChunkBytes, saved["rawBytes"]!.GetValue<long>());
        Assert.Contains("modem", RegionNames(manifest));
        Assert.Empty(runner.Writes);
    }

    [Fact]
    public async Task Failed_partition_is_recorded_and_other_partitions_remain_readable()
    {
        var (device, dir) = Case(false);
        var (runner, _, client) = NewClient(device, false);
        GptPartitionSpec bad = device.Partition("super");
        runner.RejectRead = (lun, start, _) => lun == 0 && start == bad.StartSector;
        using var set = await GlobalEdlBackup.CreateAsync(client, dir);
        Assert.Contains("capture-read-failure", set.RestoreLimitations);
        Assert.Contains(set.CaptureIssues, issue => issue.Code == "read-failed" && issue.PartitionName == "super");
        var names = RegionNames(ReadPackageManifest(set.DirectoryPath));
        Assert.DoesNotContain("super", names);
        Assert.Contains("boot_a", names);
        Assert.Empty(runner.Writes);
    }

    [Fact]
    public async Task Losing_the_bound_endpoint_during_a_partition_read_stops_the_archive()
    {
        var (device, dir) = Case(false);
        var (runner, _, client) = NewClient(device, false);
        bool unplugged = false;
        runner.RejectRead = (lun, start, _) => unplugged |= lun == 0 && start == device.Partition("super").StartSector;
        await Assert.ThrowsAsync<InvalidOperationException>(() => GlobalEdlBackup.CreateAsync(client, dir));
        Assert.True(unplugged);
        Assert.Empty(Directory.GetFiles(dir, "*.zip"));
        Assert.Empty(runner.Writes);
    }

    [Fact]
    public async Task Stock_eligibility_accepts_userdata_case_and_unused_tail_sectors()
    {
        var (device, dir) = Case(false);
        var (_, _, client) = NewClient(device, false);
        byte[] disk = device.Disks[0];
        int size = GlobalEdlTestDevice.SectorSize;
        var table = OriginalGptImporter.Parse(disk[..(3 * size)], disk[^(2 * size)..], size, disk.Length);
        var partitions = device.Partitions[0].Select(part => part.Name == "userdata"
            ? new GptPartitionSpec(part.Number, "UserData", part.TypeGuid, part.PartUuid, part.StartSector,
                part.SectorCount - 2, part.Attributes) : part).ToArray();
        var gpt = new GptImage(size, disk.Length, table.DiskGuid, table.FirstUsableSector, table.LastUsableSector, partitions);
        gpt.BuildPrimaryFragment().AsSpan(0, 3 * size).CopyTo(disk);
        gpt.BuildBackupFragment().AsSpan()[^(2 * size)..].CopyTo(disk.AsSpan()[^(2 * size)..]);
        using var set = await GlobalEdlBackup.CreateAsync(client, dir);
        Assert.True(set.CanRestoreAndroid);
    }
}
