using System.Globalization;
using System.Text;
using Qualcomm.EmergencyDownload.Layers.APSS.Firehose.Xml;
using Qualcomm.EmergencyDownload.Layers.APSS.Firehose.Xml.Elements;
using Qualcomm.EmergencyDownload.Transport;

namespace Qualcomm.EmergencyDownload.Layers.APSS.Firehose;

public enum UfsBootSelectionResult { AlreadyVerified, SetVerified, SetAccepted }

public static class UfsBootSelection
{
    public static UfsBootSelectionResult SelectBootUnit(this QualcommFirehose firehose, int unit)
    {
        if (unit is not (1 or 2))
        {
            throw new ArgumentOutOfRangeException(nameof(unit));
        }

        var before = ReadEnabledBootUnit(firehose);
        if (before == unit)
        {
            return UfsBootSelectionResult.AlreadyVerified;
        }

        var command = FormattableString.Invariant($"<?xml version=\"1.0\" ?><data><setbootablestoragedrive value=\"{unit}\" /></data>");
        firehose.Transport.SendData(Encoding.UTF8.GetBytes(command));
        ReadAcknowledgement(firehose, "UFS boot unit selection", null);
        if (before is null)
        {
            return UfsBootSelectionResult.SetAccepted;
        }

        var after = ReadEnabledBootUnit(firehose);
        return after == unit ? UfsBootSelectionResult.SetVerified
            : throw new InvalidDataException($"UFS boot unit readback was {after?.ToString(CultureInfo.InvariantCulture) ?? "unavailable"}, expected {unit}.");
    }

    private static int? ReadEnabledBootUnit(QualcommFirehose firehose)
    {
        var query = QualcommFirehoseXml.BuildCommandPacket([QualcommFirehoseXmlPackets.GetStorageInfoPacket(StorageType.Ufs, 0, 0)]);
        firehose.Transport.SendData(Encoding.UTF8.GetBytes(query));
        int? enabled = null;
        ReadAcknowledgement(firehose, "UFS storage information", log =>
        {
            // bBootLunID describes the addressed unit and bBootEnable is a device capability.
            // Neither is the currently selected bBootLunEn device attribute.
            var field = log.StartsWith("INFO:", StringComparison.Ordinal) ? log[5..].Trim() : log.Trim();
            const string name = "bBootLunEn";
            if (!field.StartsWith(name, StringComparison.Ordinal))
            {
                return;
            }
            var rest = field[name.Length..].TrimStart();
            if (rest.Length == 0 || rest[0] is not (':' or '='))
            {
                return;
            }
            var value = rest[1..].Trim();
            var hex = value.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
            if (!int.TryParse(hex ? value[2..] : value, hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None,
                    CultureInfo.InvariantCulture, out var observed) || observed is < 0 or > 2)
            {
                throw new InvalidDataException("Invalid UFS bBootLunEn attribute.");
            }
            if (enabled.HasValue && enabled.Value != observed)
            {
                throw new InvalidDataException("Conflicting UFS bBootLunEn attributes.");
            }
            enabled = observed;
        });
        return enabled;
    }

    private static void ReadAcknowledgement(QualcommFirehose firehose, string operation, Action<string>? observeLog)
    {
        while (true)
        {
            var frames = firehose.GetFirehoseResponseDataPayloads(waitTilFooter: true);
            if (frames.Length == 0)
            {
                throw new IOException($"No response to {operation}.");
            }
            var acknowledged = false;
            foreach (var frame in frames)
            {
                if (frame.Log?.Value is { } log)
                {
                    observeLog?.Invoke(log);
                }
                if (frame.Response is not { } reply)
                {
                    continue;
                }
                if (acknowledged || reply.Value != "ACK" || reply.RawMode)
                {
                    throw new IOException($"Unexpected response to {operation}: {reply.Value} (raw mode: {reply.RawMode}).");
                }
                acknowledged = true;
            }
            if (acknowledged)
            {
                return;
            }
        }
    }
}
