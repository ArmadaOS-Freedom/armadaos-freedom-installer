using System;
using System.IO;
using System.Threading;

namespace FreedomInstaller.Core;

/// <summary>Retries only transient Windows sharing violations during local readback file validation.</summary>
internal static class ReadbackFileRetry
{
    private const int SharingViolationHResult = unchecked((int)0x80070020);
    private const int MaxRetries = 50;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(100);

    internal static T Execute<T>(Func<T> operation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);

        for (int attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                return operation();
            }
            catch (IOException error) when (error.HResult == SharingViolationHResult && attempt < MaxRetries)
            {
                if (cancellationToken.WaitHandle.WaitOne(RetryDelay))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }
            }
        }
    }
}
