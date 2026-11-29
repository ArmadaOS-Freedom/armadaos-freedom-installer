using System.CommandLine;
using QCEDL.CLI.Core;
using QCEDL.CLI.Helpers;
using Qualcomm.EmergencyDownload.Layers.APSS.Firehose;

namespace QCEDL.CLI.Commands;

internal static class SelectBootLunCommand
{
    public static Command Create(GlobalOptionsBinder binder)
    {
        var unit = new Argument<int>("unit", "UFS boot unit (1 or 2).");
        var serial = new Option<string>("--expected-bus-serial", "Bound device serial, eight hexadecimal digits.") { IsRequired = true };
        var command = new Command("select-boot-lun", "Select the UFS boot unit on a serial-bound recovery device.") { unit, serial };
        command.SetHandler(ExecuteAsync, binder, unit, serial);
        return command;
    }

    private static Task<int> ExecuteAsync(GlobalOptionsBinder options, int unit, string serial)
    {
        return CommandExecutor.RunAsync("select-boot-lun", async () =>
        {
            if (unit is not (1 or 2) || string.IsNullOrEmpty(serial))
            {
                throw new ArgumentException("Invalid UFS boot unit or expected device serial.");
            }
            using var manager = EdlManager.ForRecoveryCommand(options, serial);
            await manager.EnsureFirehoseModeAsync();
            var state = manager.Firehose.SelectBootUnit(unit) switch
            {
                UfsBootSelectionResult.AlreadyVerified => "already-verified",
                UfsBootSelectionResult.SetVerified => "set-verified",
                UfsBootSelectionResult.SetAccepted => "set-accepted",
                _ => throw new InvalidOperationException("Unexpected boot unit selection result."),
            };
            Logging.Log($"ARMADA_BOOT_UNIT_V1 target={unit} state={state}");
            return 0;
        });
    }
}
