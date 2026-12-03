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
            args[2] is not ("idle" or "busy" or "handoff" or "immediate"))
            return 2;

        using var instance = new InstallerSingleInstance("AFt." + args[1][..12], TimeSpan.FromSeconds(12));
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
            instance.Listen(() =>
            {
                Console.WriteLine("CloseRequested");
                return Task.FromResult(args[2] != "busy");
            });
        }
        Console.WriteLine(result);
        if (result == InstanceStartResult.Started && await Console.In.ReadLineAsync() != "exit")
            return 2;
        return 0;
    }
}
