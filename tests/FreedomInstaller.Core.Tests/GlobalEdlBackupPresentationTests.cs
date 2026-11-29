using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FreedomInstaller.App;
using Xunit;

namespace FreedomInstaller.Core.Tests;

public sealed partial class GlobalEdlBackupRestoreTests
{
    private sealed class CaptureSamples : IProgress<GlobalEdlProgress>
    {
        public List<GlobalEdlProgress> Values { get; } = new();
        public void Report(GlobalEdlProgress value) => Values.Add(value);
    }

    [Fact]
    public async Task Backup_progress_keeps_raw_reads_and_actual_archive_size_separate_through_verification()
    {
        var (device, dir) = Case(false);
        // The backup table on LUN 1 is damaged. Partition addresses must come from its primary table.
        device.Disks[1][^GlobalEdlTestDevice.SectorSize] ^= 0xff;
        var (runner, _, client) = NewClient(device, false);
        var progress = new CaptureSamples();
        using var set = await GlobalEdlBackup.CreateAsync(client, dir, progress);
        Assert.Empty(runner.Writes);
        Assert.Equal(GlobalEdlGptSource.PrimaryOnly, set.GptSources[1]);
        var snapshots = progress.Values.Select(p => Assert.IsType<GlobalEdlCaptureStatistics>(p.Capture)).ToArray();
        Assert.Contains(snapshots, s => s.EstimatedRawBytes == set.RawBytes && s.PackageBytes == 0);
        Assert.Contains(snapshots, s => s.ReadBytes > 0 && s.ReadBytes < set.RawBytes && s.PackageBytes > 0);
        Assert.True(snapshots.Zip(snapshots.Skip(1), (p, q) =>
            p.ReadBytes <= q.ReadBytes && p.PackageBytes <= q.PackageBytes).All(value => value));
        var final = snapshots[^1];
        Assert.Equal(set.RawBytes, final.ReadBytes);
        Assert.Equal(new FileInfo(set.DirectoryPath).Length, final.PackageBytes);
        Assert.True(final.AvailableBytes > 0);
    }

    [Theory]
    [InlineData("zh-CN", "A", 1)]
    [InlineData("zh-CN", "B", 2)]
    [InlineData("en", "A", 1)]
    [InlineData("en", "B", 2)]
    public void Restore_screen_renders_source_wipe_and_observed_boot_result(string language, string slot, int lun)
    {
        var text = new UiText(language);
        bool chinese = language == UiText.ChineseLanguage;
        foreach (string source in new[] { @"D:\Backups\stock.zip", @"D:\Backups\legacy" })
        {
            string summary = text.GetForDisplay("Dynamic.Global.Restore.Summary",
                "TB323FU", "00112233", 12, "48 MiB", "32 GiB", "records", slot, lun, source);
            string confirm = text.GetForDisplay("Dynamic.Global.Dialog.ConfirmRestore",
                "TB323FU", "00112233", 12, "48 MiB", "32 GiB", "records", "85%", slot, lun, source);
            foreach (var message in new[] { summary, confirm })
            {
                Assert.Contains(source, message);
                Assert.Contains(chinese ? $"启动槽：{slot}" : $"boot slot: {slot}", message);
                Assert.Contains(chinese ? $"启动单元 {lun}" : $"boot unit {lun}", message);
                Assert.Contains(chinese ? "清空安卓和 Linux" : "Android and Linux personal data", message);
            }
        }

        string acknowledged = text.GetForDisplay("Dynamic.Global.Restore.BootUnitAccepted", slot, lun);
        string verified = text.GetForDisplay("Dynamic.Global.Restore.BootUnitVerified", slot, lun);
        Assert.Contains(chinese ? "未返回" : "did not report", acknowledged);
        Assert.Contains(chinese ? "读回" : "verified by readback", verified);
        Assert.DoesNotContain(chinese ? "读回" : "verified by readback", acknowledged);
        Assert.Contains(slot, acknowledged);
        Assert.Contains(lun.ToString(), verified);
    }
}
