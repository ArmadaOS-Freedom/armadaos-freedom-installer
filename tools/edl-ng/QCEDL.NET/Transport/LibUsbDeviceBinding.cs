namespace Qualcomm.EmergencyDownload.Transport;

internal static class LibUsbDeviceBinding
{
    // The verified object is the exact open handle subsequently used for bulk I/O.
    internal static T OpenSingle<T>(
        IEnumerable<T> matches,
        Action<T> open,
        Func<T, string?> readProduct,
        Action<T> close,
        string expectedSerial) where T : class
    {
        var candidates = matches.Take(2).ToArray();
        if (candidates.Length != 1)
        {
            throw new IOException("A serial-bound operation requires exactly one matching USB device.");
        }

        var device = candidates[0];
        open(device);
        try
        {
            var product = readProduct(device);
            return MatchesExpectedSerial(product, expectedSerial)
                ? device
                : throw new IOException("The open USB device did not report the single expected bus serial.");
        }
        catch
        {
            close(device);
            throw;
        }
    }

    internal static bool MatchesExpectedSerial(string? product, string expectedSerial)
    {
        var tokens = product?.Split('_')
            .Where(token => token.StartsWith("SN:", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        return expectedSerial.Length == 8 && expectedSerial.All(Uri.IsHexDigit) &&
            tokens is { Length: 1 } &&
            string.Equals(tokens[0][3..], expectedSerial, StringComparison.OrdinalIgnoreCase);
    }
}
