using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using FreedomInstaller.Core;
using Xunit;

namespace FreedomInstaller.Core.Tests;

public sealed partial class GlobalEdlBackupRestoreTests
{
    [Theory]
    [InlineData(false, true, false, false)]
    [InlineData(true, true, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(true, true, true, false)]
    [InlineData(true, true, false, true)]
    public async Task Restore_confirms_UFS_target_before_overlaying_the_wipe_request(
        bool gen5, bool reports, bool reject, bool ignoreChange)
    {
        var (device, caseDir) = Case(gen5);
        byte[] neutralMisc = device.SnapshotPartition("misc");
        neutralMisc[40] = 0x52; // The BCB status field is outside command/recovery.
        neutralMisc[1500] = 0xA3;
        byte[] archivedMisc = (byte[])neutralMisc.Clone();
        Encoding.ASCII.GetBytes("boot-recovery").CopyTo(archivedMisc, 0);
        Encoding.ASCII.GetBytes("recovery\n--wipe_data\n--reason=previous-request\n").CopyTo(archivedMisc, 64);
        long miscStart = device.Partition("misc").StartSector;
        device.Write(0, miscStart, archivedMisc);
        var (_, _, backupClient) = NewClient(device, gen5);
        using var archive = await GlobalEdlBackup.CreateAsync(backupClient, caseDir);
        device.Write(0, miscStart, new byte[neutralMisc.Length]);
        var (runner, _, client) = NewClient(device, gen5);
        int target = gen5 ? 2 : 1;
        runner.BootLun = gen5 ? 1 : 2;
        runner.ReportsBootLun = reports;
        runner.RejectBootLun = reject;
        runner.IgnoreBootLunChange = ignoreChange;
        using var plan = await GlobalEdlRestore.PrepareAsync(client, archive, caseDir);
        Assert.Equal(gen5 ? "b" : "a", plan.TargetSlot);
        Assert.Equal(target, plan.TargetBootLun);

        var result = await GlobalEdlRestore.ExecuteAsync(plan, plan.ConfirmationId);
        Assert.All(runner.Commands.Where(command => command.Arguments[0] is "read-sector" or "write-sector" or "select-boot-lun"),
            command =>
            {
                int option = command.Arguments.ToList().IndexOf("--expected-bus-serial");
                Assert.True(option >= 0);
                Assert.Equal(archive.Identity.BusSerialHex, command.Arguments[option + 1]);
            });
        var journal = JsonNode.Parse(File.ReadAllText(plan.JournalPath))!;
        var stagedMisc = journal["entries"]!.AsArray().Single(entry =>
            entry!["role"]!.GetValue<string>() == plan.MiscRegion.Role && entry["offsetBytes"]!.GetValue<long>() == 0)!;
        Assert.Equal(Sha256Hex(archivedMisc), stagedMisc["archivedRawSha256"]!.GetValue<string>(), ignoreCase: true);
        Assert.Equal(Sha256Hex(neutralMisc), stagedMisc["rawSha256"]!.GetValue<string>(), ignoreCase: true);
        if (reject || ignoreChange)
        {
            Assert.Null(stagedMisc["readbackSha256"]);
            Assert.False(result.AllWritesCompleted);
            Assert.False(result.Success);
            Assert.Equal("select-boot-lun", result.FailedStage);
            Assert.False(result.InitializationQueued);
            Assert.Equal("select-boot-lun", journal["stage"]!.GetValue<string>());
            Assert.False(journal["initializationQueued"]!.GetValue<bool>());
            Assert.Equal(neutralMisc, device.SnapshotPartition("misc"));
        }
        else
        {
            Assert.True(result.Success, result.Error);
            Assert.Equal(target, runner.BootLun);
            Assert.Equal(reports, result.BootLunReadbackVerified);
            Assert.True(journal["bootLunConfirmed"]!.GetValue<bool>());
            Assert.Equal(reports, journal["bootLunReadbackVerified"]!.GetValue<bool>());
            Assert.True(journal["initializationQueued"]!.GetValue<bool>());
            byte[] restored = device.SnapshotPartition("misc");
            Assert.Equal(Sha256Hex(restored), stagedMisc["readbackSha256"]!.GetValue<string>(), ignoreCase: true);
            Assert.True(result.AllWritesCompleted);
            Assert.StartsWith("boot-recovery\0", Encoding.ASCII.GetString(restored, 0, 32));
            Assert.StartsWith("recovery\n--wipe_data\n--reason=armada-global-restore\n\0", Encoding.ASCII.GetString(restored, 64, 768));
            Assert.Equal(neutralMisc[32..64], restored[32..64]);
            Assert.Equal(neutralMisc[832..], restored[832..]);
        }

        Assert.Equal(0, runner.ResetCount);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(false, "FFFFFFFF")]
    [InlineData(true, null)]
    [InlineData(true, "FFFFFFFF")]
    public async Task Restore_sends_no_writes_if_the_opened_device_cannot_be_bound(bool swapAtFirstWrite, string? otherSerial)
    {
        var (device, caseDir) = Case(false);
        var (_, _, source) = NewClient(device, false);
        using var archive = await GlobalEdlBackup.CreateAsync(source, caseDir);
        var (runner, _, client) = NewClient(device, false);
        using var plan = await GlobalEdlRestore.PrepareAsync(client, archive, caseDir);

        runner.OpenedBusSerial = verb => swapAtFirstWrite && verb != "write-sector"
            ? runner.BusSerialHex : otherSerial;
        var result = await GlobalEdlRestore.ExecuteAsync(plan, plan.ConfirmationId);

        Assert.False(result.Success);
        Assert.Contains("restore-device-identity-unconfirmed:", result.Error);
        Assert.Empty(runner.Writes);
        Assert.False(result.InitializationQueued);
        Assert.DoesNotContain(runner.Commands, command => command.Arguments[0] == "select-boot-lun");
        Assert.Equal(0, runner.ResetCount);
        Assert.Equal(swapAtFirstWrite, runner.Commands.Any(command => command.Arguments[0] == "write-sector"));
    }

    [Fact]
    public async Task Bcb_readback_failure_after_UFS_selection_reports_unknown_initialization_state()
    {
        var (device, caseDir) = Case(false);
        var (_, _, backupClient) = NewClient(device, false);
        using var archive = await GlobalEdlBackup.CreateAsync(backupClient, caseDir);
        var (runner, _, client) = NewClient(device, false);
        runner.BootLun = 2;
        using var plan = await GlobalEdlRestore.PrepareAsync(client, archive, caseDir);
        runner.RejectRead = (lun, start, count) =>
            runner.BootLun == plan.TargetBootLun && lun == 0 && start == device.Partition("misc").StartSector && count == 1;

        var result = await GlobalEdlRestore.ExecuteAsync(plan, plan.ConfirmationId);
        Assert.False(result.Success);
        Assert.True(result.AllWritesCompleted);
        Assert.Equal("initialize-android", result.FailedStage);
        Assert.True(result.BootLunReadbackVerified);
        Assert.Null(result.InitializationQueued);
        Assert.StartsWith("boot-recovery\0", Encoding.ASCII.GetString(device.SnapshotPartition("misc"), 0, 32));
    }

    [Theory]
    [InlineData("a", "_b")]
    [InlineData(null, null)]
    public async Task Ambiguous_or_conflicting_archived_slot_is_rejected_without_writes(string? gptSlot, string? miscSlot)
    {
        var device = new GlobalEdlTestDevice(activeSlot: gptSlot);
        if (miscSlot is not null)
        {
            byte[] misc = device.SnapshotPartition("misc");
            BootSlotControlTests.ControlBlock(miscSlot).CopyTo(misc, 2048);
            device.Write(0, device.Partition("misc").StartSector, misc);
        }
        var dir = NewCaseDir(false);
        var (_, _, source) = NewClient(device, false);
        using var archive = await GlobalEdlBackup.CreateAsync(source, dir);
        var (runner, _, client) = NewClient(device, false);
        var ex = await Assert.ThrowsAsync<InvalidDataException>(() => GlobalEdlRestore.PrepareAsync(client, archive, dir));
        Assert.Contains("boot-slot-control-invalid", ex.Message);
        Assert.Empty(runner.Writes);
    }
}
