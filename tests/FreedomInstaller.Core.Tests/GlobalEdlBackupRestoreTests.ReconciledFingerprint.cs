using System;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace FreedomInstaller.Core.Tests;

public sealed partial class GlobalEdlBackupRestoreTests
{
    [Fact]
    public async Task Reconciled_GPT_fingerprint_tracks_both_copies_and_geometry_after_reopen()
    {
        const int lun = 1;
        const int sectorSize = GlobalEdlTestDevice.SectorSize;
        var device = new GlobalEdlTestDevice(gen5: false);
        byte[] disk = device.Disks[lun];
        var original = OriginalGptImporter.Parse(disk, disk, sectorSize, disk.Length);

        async Task<string> CaptureWithConflict(string renamed)
        {
            var partitions = device.Partitions[lun].Select(p => p.Name == renamed
                ? new GptPartitionSpec(p.Number, "changed", p.TypeGuid, p.PartUuid,
                    p.StartSector, p.SectorCount, p.Attributes) : p).ToArray();
            var altered = new GptImage(sectorSize, disk.Length, original.DiskGuid,
                original.FirstUsableSector, original.LastUsableSector, partitions);
            byte[] back = altered.BuildBackupFragment()[^(2 * sectorSize)..];
            back.CopyTo(disk, disk.Length - back.Length);
            byte[] front = disk[..(3 * sectorSize)];

            var (_, _, client) = NewClient(device, false);
            using var capture = await GlobalEdlBackup.CreateAsync(client, NewCaseDir(false));
            var table = capture.Tables[lun];
            Assert.Equal(GlobalEdlGptSource.AgreedEntries, capture.GptSources[lun]);
            Assert.DoesNotContain(table.Partitions, p => p.Name == renamed);
            string fingerprint = table.SourceFingerprint;
            Assert.Equal(OriginalGptImporter.ComputeSourceFingerprint(front, back, sectorSize, disk.Length),
                fingerprint);
            Assert.NotEqual(OriginalGptImporter.ComputeSourceFingerprint(front, back, 512, disk.Length),
                fingerprint);
            Assert.NotEqual(OriginalGptImporter.ComputeSourceFingerprint(front, back, sectorSize, disk.Length + sectorSize),
                fingerprint);

            string path = capture.DirectoryPath;
            capture.Dispose();
            using var reopened = await GlobalEdlBackup.OpenAsync(path);
            Assert.Equal(fingerprint, reopened.Tables[lun].SourceFingerprint);
            return fingerprint;
        }

        string first = await CaptureWithConflict("extra_lun1");
        string second = await CaptureWithConflict("xbl_a");
        Assert.NotEqual(first, second);
        disk[0] ^= 1; // The primary fragment includes the protective MBR.
        Assert.NotEqual(second, await CaptureWithConflict("xbl_a"));
    }
}
