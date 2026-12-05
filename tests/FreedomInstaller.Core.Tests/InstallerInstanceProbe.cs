using System;
using System.Threading.Tasks;
using FreedomInstaller.Core;

namespace FreedomInstaller.Core.Tests;

// VSTest loads the test assembly directly. Launching it with dotnet also gives each probe its own
// OS process, mutex lifetime, and pipe client without starting a desktop or touching a device.
internal static class InstallerInstanceProbe
{
    private static async Task<int> Main(string[] args)
    {
        if (args.Length == 0) return 0;
        if (args.Length != 3 || args[0] != "--instance-probe" || !Guid.TryParseExact(args[1], "N", out _) ||
            args[2] is not ("idle" or "busy" or "handoff" or "immediate" or "delayed-close" or "short-timeout"))
            return 2;

        var deferredClose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeout = TimeSpan.FromSeconds(args[2] is "delayed-close" or "short-timeout" ? 2 : 12);
        using var instance = new InstallerSingleInstance("AFt." + args[1][..12], timeout);
        Console.WriteLine("Ready");
        if (await Console.In.ReadLineAsync() != "enter") return 2;

        var pending = instance.EnterAsync(async () =>
        {
            if (args[2] == "immediate") return true;
            Console.WriteLine("Choose");
            return await Console.In.ReadLineAsync() == "replace";
        }, waitForPreviousExit: args[2] == "handoff");

        if (args[2] == "handoff") Console.WriteLine("Waiting");
        var result = await pending;
        if (result == InstanceStartResult.Started)
        {
            instance.Listen(async token =>
            {
                Console.WriteLine("CloseRequested");
                if (args[2] == "delayed-close")
                {
                    await deferredClose.Task;
                    Console.WriteLine(token.IsCancellationRequested ? "CloseSuppressed" : "ClosedLate");
                    return !token.IsCancellationRequested;
                }

                return args[2] != "busy";
            });
        }
        Console.WriteLine(result);
        if (result == InstanceStartResult.Started && args[2] == "delayed-close")
        {
            if (await Console.In.ReadLineAsync() != "dispatch") return 2;
            deferredClose.SetResult();
        }
        if (result == InstanceStartResult.Started && await Console.In.ReadLineAsync() != "exit")
            return 2;
        return 0;
    }
}
