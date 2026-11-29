using System;
using FreedomInstaller.Core;

namespace FreedomInstaller.App;

internal sealed partial class UiText
{
    private static UiMessage GlobalRestoreFailure(GlobalEdlRestoreProblem reason) =>
        new("Dynamic.Global.Error." + reason);

    // The restore journal returns the original diagnostic string when execution stops.
    internal static UiMessage? GlobalRestoreExecutionFailure(string key, object? argument)
    {
        if (key is not ("Dynamic.Global.Status.RestoreUncertain" or "Dynamic.Global.Status.RestoreNotStarted"))
            return null;
        string? diagnostic = argument is Exception error ? error.Message : argument as string;
        if (diagnostic is null) return null;
        if (diagnostic.StartsWith("Could not confirm UFS boot unit ", StringComparison.Ordinal))
            return new("Dynamic.Global.Error.BootUnitUnconfirmed");
        if (diagnostic.Contains("readback", StringComparison.OrdinalIgnoreCase))
            return new("Dynamic.Global.Error.ReadbackMismatch");
        return null;
    }
}
