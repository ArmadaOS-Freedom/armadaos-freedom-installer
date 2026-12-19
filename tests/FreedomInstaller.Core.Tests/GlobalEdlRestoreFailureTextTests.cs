using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using FreedomInstaller.App;
using FreedomInstaller.Core;
using Xunit;

namespace FreedomInstaller.Core.Tests;

public sealed partial class GlobalEdlBackupRestoreTests
{
    [Theory]
    [InlineData("ordinary", "缺少 9008 备份清单", "no 9008 backup manifest")]
    [InlineData("unreadable", "无法读取 ZIP", "ZIP directory could not be read")]
    [InlineData("missing", "缺少必需文件", "required backup file is missing")]
    [InlineData("checksum", "清单的校验值", "manifest checksum is invalid")]
    [InlineData("chunk", "分区数据未通过校验", "Partition data in the backup failed verification")]
    public async Task Restore_source_errors_explain_the_actual_failure_in_both_languages(
        string problem, string chinese, string english)
    {
        var dir = NewCaseDir(false);
        string path = Path.Combine(dir, "chosen.zip");
        if (problem == "chunk")
        {
            var (_, _, client) = NewClient(new GlobalEdlTestDevice(), false);
            using (var captured = await GlobalEdlBackup.CreateAsync(client, dir))
                File.Copy(captured.DirectoryPath, path);
            using var zip = ZipFile.Open(path, ZipArchiveMode.Update);
            var original = zip.Entries.First(e => e.Name.EndsWith(".gz", StringComparison.OrdinalIgnoreCase));
            string name = original.Name;
            original.Delete();
            using var damaged = zip.CreateEntry(name).Open();
            damaged.WriteByte(42);
        }
        else if (problem == "unreadable")
        {
            await File.WriteAllBytesAsync(path, new byte[] { 0, 1, 2 });
        }
        else
        {
            using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
            string name = problem == "ordinary" ? "images/system.img" : "manifest.json";
            using (var file = zip.CreateEntry(name).Open()) file.WriteByte(123);
            if (problem == "checksum")
            {
                using var sidecar = zip.CreateEntry("manifest.json.sha256").Open();
                sidecar.Write(new byte[64]);
            }
        }
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => GlobalEdlBackup.OpenAsync(path));
        CheckRestoreFailureText(error, chinese, english);
    }

    [Theory]
    [InlineData("a", "_b", "指向不同的 A/B 槽位", "point to different A/B slots")]
    [InlineData(null, null, "缺少有效的启动槽位记录", "invalid, or inconsistent boot slot records")]
    public async Task Restore_preparation_explains_why_slot_selection_failed(
        string? gptSlot, string? miscSlot, string chinese, string english)
    {
        var device = new GlobalEdlTestDevice(activeSlot: gptSlot);
        if (miscSlot is not null)
        {
            byte[] misc = device.SnapshotPartition("misc");
            BootSlotControlTests.ControlBlock(miscSlot).CopyTo(misc, 2048);
            device.Write(0, device.Partition("misc").StartSector, misc);
        }
        var dir = NewCaseDir(false);
        var (_, _, client) = NewClient(device, false);
        using var backup = await GlobalEdlBackup.CreateAsync(client, dir);
        var (restore, _, target) = NewClient(device, false);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => GlobalEdlRestore.PrepareAsync(target, backup, dir));
        CheckRestoreFailureText(error, chinese, english);
        Assert.Empty(restore.Writes);
    }

    [Theory]
    [InlineData("write-sector outcome unknown: restore-device-identity-unconfirmed: the serial changed", "创建这份备份", "original tablet")]
    [InlineData("Could not confirm UFS boot unit 2: no reply", "启动单元", "storage boot unit")]
    [InlineData("The readback of 'boot_a' does not hash to the written bytes.", "写入的数据与备份一致", "data written to the tablet")]
    public void Restore_execution_shows_a_localized_reason_and_preserves_the_journal(string reason, string chinese, string english)
    {
        var text = new UiText(UiText.ChineseLanguage);
        var message = new UiMessage("Dynamic.Global.Status.RestoreUncertain", reason);
        Assert.Contains(chinese, text.FormatForDisplay(message));
        Assert.DoesNotContain(reason, text.FormatForDisplay(message));
        Assert.Contains(reason, text.Format(message));
        text.SetLanguage(UiText.EnglishLanguage);
        Assert.Contains(english, text.FormatForDisplay(message));
    }

    [Theory]
    [InlineData("readback-partition")]
    [InlineData("readback-gpt")]
    [InlineData("initialize-android")]
    public void Unified_readback_failure_explains_all_writes_completed_in_both_languages(string stage)
    {
        var result = new GlobalEdlRestoreResult(
            false,
            true,
            Array.Empty<string>(),
            "readback verification failed",
            "records")
        {
            AllWritesCompleted = true,
            FailedStage = stage,
            InitializationQueued = null,
        };

        UiMessage? message = UiText.GlobalRestoreUnifiedVerificationFailure(result);

        Assert.NotNull(message);
        var text = new UiText(UiText.ChineseLanguage);
        string chinese = text.FormatForDisplay(message);
        Assert.Contains("全部写入平板", chinese);
        Assert.Contains("统一回读校验失败", chinese);
        Assert.Contains("尚未", chinese);
        Assert.Contains("重启", chinese);
        Assert.Contains("双系统可能仍然存在", chinese);
        text.SetLanguage(UiText.EnglishLanguage);
        string english = text.FormatForDisplay(message);
        Assert.Contains("written to the tablet", english, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("unified readback verification failed", english, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("not rebooted", english, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("dual-boot", english, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Write_stage_failure_does_not_use_the_all_writes_completed_message()
    {
        var result = new GlobalEdlRestoreResult(
            false,
            true,
            Array.Empty<string>(),
            "write failed",
            "records")
        {
            AllWritesCompleted = false,
            FailedStage = "write-partition",
            InitializationQueued = false,
        };

        Assert.Null(UiText.GlobalRestoreUnifiedVerificationFailure(result));
    }

    [Fact]
    public void Completion_bookkeeping_failure_is_not_mislabeled_as_readback_failure()
    {
        var result = new GlobalEdlRestoreResult(
            false,
            true,
            Array.Empty<string>(),
            "journal write failed",
            "records")
        {
            AllWritesCompleted = true,
            FailedStage = "completed",
            InitializationQueued = true,
        };

        Assert.Null(UiText.GlobalRestoreUnifiedVerificationFailure(result));
    }

    private static void CheckRestoreFailureText(Exception error, string chinese, string english)
    {
        var status = new UiMessage("Dynamic.Global.Status.RestorePrepareFailed", error);
        var text = new UiText(UiText.ChineseLanguage);
        Assert.Contains(chinese, text.FormatForDisplay(status));
        Assert.DoesNotContain(error.Message, text.FormatForDisplay(status));
        Assert.Contains(error.Message, text.Format(status));
        text.SetLanguage(UiText.EnglishLanguage);
        Assert.Contains(english, text.FormatForDisplay(status));
    }
}
