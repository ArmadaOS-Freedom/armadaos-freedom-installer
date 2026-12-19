using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FreedomInstaller.Core;
using Xunit;

namespace FreedomInstaller.Core.Tests;

public sealed partial class GlobalEdlBackupRestoreTests
{
    [Fact]
    public async Task Restore_writes_all_regions_before_starting_unified_content_readback()
    {
        var (set, plan, runner) = await PrepareDeferredRestoreAsync();
        using (set)
        using (plan)
        {
            GlobalEdlRestoreResult result = await GlobalEdlRestore.ExecuteAsync(plan, plan.ConfirmationId);

            Assert.True(result.Success, result.Error);
            Assert.True(result.AllWritesCompleted);
            Assert.True(result.InitializationQueued);
            AssertNoContentReadbackBetweenFirstAndLastWrite(runner);
            Assert.Empty(Directory.GetFiles(plan.WorkDirectory, "*.raw", SearchOption.AllDirectories));
            Assert.Empty(Directory.GetFiles(plan.WorkDirectory, "*.readback.bin", SearchOption.AllDirectories));
        }
    }

    [Fact]
    public async Task Restore_unified_readback_failure_reports_all_writes_completed()
    {
        var (set, plan, runner) = await PrepareDeferredRestoreAsync();
        using (set)
        using (plan)
        {
            runner.CorruptNextReadback = true;
            GlobalEdlRestoreResult result = await GlobalEdlRestore.ExecuteAsync(plan, plan.ConfirmationId);

            Assert.False(result.Success);
            Assert.True(result.AllWritesCompleted);
            Assert.Null(result.InitializationQueued);
            Assert.Equal("readback-partition", result.FailedStage);
            Assert.Equal(ExpectedWriteCount(plan), runner.Writes.Count);
            Assert.Contains(
                runner.Writes,
                write => string.Equals(Path.GetFileName(write.Path), "bcb-overlay.bin", StringComparison.Ordinal));
            AssertNoContentReadbackBetweenFirstAndLastWrite(runner);
        }
    }

    [Fact]
    public async Task Restore_write_failure_does_not_claim_all_writes_completed()
    {
        var (set, plan, runner) = await PrepareDeferredRestoreAsync();
        using (set)
        using (plan)
        {
            runner.FailNextWrite = true;
            GlobalEdlRestoreResult result = await GlobalEdlRestore.ExecuteAsync(plan, plan.ConfirmationId);

            Assert.False(result.Success);
            Assert.False(result.AllWritesCompleted);
            Assert.NotEqual("readback-partition", result.FailedStage);
            Assert.True(runner.Writes.Count < ExpectedWriteCount(plan));
        }
    }

    private async Task<(GlobalEdlBackupSet Set, GlobalEdlRestorePlan Plan, GlobalEdlTestRunner Runner)>
        PrepareDeferredRestoreAsync()
    {
        (GlobalEdlTestDevice device, string caseDir) = Case(gen5: false);
        (GlobalEdlTestRunner backupRunner, _, EdlClient backupClient) = NewClient(device, gen5: false);
        string backupParent = Path.Combine(caseDir, "backup");
        Directory.CreateDirectory(backupParent);
        var set = await GlobalEdlBackup.CreateAsync(backupClient, backupParent);
        Assert.Empty(backupRunner.Writes);

        device.CorruptAllNonUserdata();
        (GlobalEdlTestRunner restoreRunner, _, EdlClient restoreClient) = NewClient(device, gen5: false);
        string restoreParent = Path.Combine(caseDir, "restore");
        Directory.CreateDirectory(restoreParent);
        var plan = await GlobalEdlRestore.PrepareAsync(restoreClient, set, restoreParent);
        return (set, plan, restoreRunner);
    }

    private static int ExpectedWriteCount(GlobalEdlRestorePlan plan) =>
        plan.Regions.Sum(region => region.Chunks.Count) + 1;

    private static void AssertNoContentReadbackBetweenFirstAndLastWrite(GlobalEdlTestRunner runner)
    {
        int firstWrite = runner.Commands.FindIndex(command => command.Arguments[0] == "write-sector");
        int lastWrite = runner.Commands.FindLastIndex(command => command.Arguments[0] == "write-sector");
        Assert.True(firstWrite >= 0, "the restore must issue device writes");
        Assert.True(lastWrite > firstWrite, "the restore must include GPT and BCB writes");

        var prematureReadbacks = runner.Commands
            .Skip(firstWrite + 1)
            .Take(lastWrite - firstWrite - 1)
            .Where(command => command.Arguments[0] == "read-sector")
            .ToArray();
        Assert.Empty(prematureReadbacks);
        Assert.Contains(runner.Commands.Skip(lastWrite + 1), command => command.Arguments[0] == "read-sector");
    }
}
