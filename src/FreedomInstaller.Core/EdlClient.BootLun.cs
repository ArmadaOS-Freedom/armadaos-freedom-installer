using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace FreedomInstaller.Core;

internal sealed record EdlBootLunEvidence(int TargetLun, bool SettingSent, bool ReadbackVerified);

public sealed partial class EdlClient
{
    internal async Task<EdlBootLunEvidence> SelectBootLunAsync(int lun, CancellationToken cancellationToken = default)
    {
        if (lun is not (1 or 2))
            throw new ArgumentOutOfRangeException(nameof(lun), "UFS boot selection requires boot unit 1 or 2.");
        RequireSessionAndGeometry(lun);
        string serial = EnsureCurrentEndpointIdentity();
        var command = new ProcessCommand(Toolchain.ClientPath,
            BuildArguments("select-boot-lun", Invariant(lun), "--expected-bus-serial", serial), ProbeInitialTimeout);
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            ProcessResult result = await _runner.RunAsync(command, cancellationToken).ConfigureAwait(false);
            string[] lines = SplitLines(result);
            ThrowIfCommandFailed(result, lines);
            ThrowIfHardError(lines);
            ReadSelectedBusSerial(lines, serial);
            var pattern = new Regex(@"^(?:\d{2}:\d{2}:\d{2}\.\d{3} )?\[INFO\]\s+ARMADA_BOOT_UNIT_V1 target=(?<target>[12]) state=(?<state>already-verified|set-verified|set-accepted)$",
                RegexOptions.CultureInvariant);
            Match[] evidence = lines.Select(line => pattern.Match(line.Trim())).Where(match => match.Success).ToArray();
            if (evidence.Length != 1 || evidence[0].Groups["target"].Value != lun.ToString(CultureInfo.InvariantCulture))
                throw new InvalidDataException("The boot unit command returned no unambiguous result for the requested UFS boot unit.");
            string state = evidence[0].Groups["state"].Value;
            return new EdlBootLunEvidence(lun, state != "already-verified", state != "set-accepted");
        }
        catch (Exception exception)
        {
            ClearSessionProof();
            throw new IOException($"Could not confirm UFS boot unit {lun}: {exception.Message}", exception);
        }
    }
}
