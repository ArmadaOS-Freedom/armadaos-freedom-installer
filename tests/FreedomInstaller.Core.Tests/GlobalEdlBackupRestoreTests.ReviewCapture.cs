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
    public async Task Selection_uses_exact_roles_even_if_the_caller_considers_an_entire_LUN_equal()
    {
        var (device, directory) = Case(false);
        var (runner, _, client) = NewClient(device, false);
        static string Lun(string role) => role[..role.IndexOf('_')];
        var byLun = EqualityComparer<string>.Create(
            (left, right) => left is not null && right is not null && Lun(left) == Lun(right),
            role => StringComparer.Ordinal.GetHashCode(Lun(role)));
        using var set = await GlobalEdlBackup.CreateAsync(client, directory, selectPartitions: (choices, _) =>
        {
            var returned = new HashSet<string>(byLun) { choices.Single(choice => choice.Name == "super").Role };
            Assert.Contains(choices.Single(choice => choice.Name == "misc").Role, returned, byLun);
            return Task.FromResult<IReadOnlySet<string>>(returned);
        });
        Assert.Equal("super", Assert.Single(RegionNames(ReadPackageManifest(set.DirectoryPath))));
        var misc = device.Partition("misc");
        Assert.DoesNotContain(runner.Reads, read => read.Lun == 0 &&
            Overlaps(read.StartSector, read.SectorCount, misc.StartSector, misc.SectorCount));
        Assert.Empty(runner.Writes);
    }

    [Fact]
    public async Task Scratch_cleanup_failure_preserves_the_partition_read_error_and_continues()
    {
        var (device, directory) = Case(false);
        var (runner, _, client) = NewClient(device, false);
        var failed = device.Partition("super");
        runner.RejectRead = (lun, start, _) =>
        {
            if (lun != 0 || start != failed.StartSector) return false;
            // File.Delete cannot remove a directory, including when tests run as root on Unix.
            Directory.CreateDirectory(runner.Commands[^1].Arguments[3]);
            return true;
        };
        using var set = await GlobalEdlBackup.CreateAsync(client, directory);
        Assert.Contains(set.CaptureIssues, issue => issue.Code == "read-failed" && issue.PartitionName == "super");
        var names = RegionNames(ReadPackageManifest(set.DirectoryPath));
        Assert.DoesNotContain("super", names);
        Assert.Contains("modem", names);
        Assert.Empty(runner.Writes);
    }

    [Theory]
    [InlineData("FAT32", true)]
    [InlineData("msdos", true)]
    [InlineData("msdosfs", true)]
    [InlineData("VFAT", true)]
    [InlineData("FAT", true)]
    [InlineData("exFAT", false)]
    [InlineData("apfs", false)]
    [InlineData("NTFS", false)]
    [InlineData(null, false)]
    public void Package_limit_uses_the_filesystem_format(string? format, bool limited)
    {
        Assert.Equal(limited, GlobalEdlBackup.IsFat32PackageFormat(format));
    }

    [Fact]
    public void Volume_format_comes_from_the_selected_folder_mount()
    {
        // Linux /proc and macOS /dev are separate mounts available without mounting a test disk.
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        var (mount, folder) = OperatingSystem.IsLinux() ? ("/proc", "/proc/self") : ("/dev", "/dev/fd");
        string expected = new DriveInfo(mount).DriveFormat;
        Assert.NotEqual(new DriveInfo("/").DriveFormat, expected);
        Assert.Equal(expected, GlobalEdlBackup.BackupDestinationVolumeFormat(folder));
    }
}
