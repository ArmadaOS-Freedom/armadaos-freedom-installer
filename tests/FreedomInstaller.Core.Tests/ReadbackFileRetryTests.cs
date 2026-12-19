using System;
using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace FreedomInstaller.Core.Tests;

public sealed class ReadbackFileRetryTests
{
    private const int SharingViolationHResult = unchecked((int)0x80070020);

    private static readonly MethodInfo VerifyReadFileMethod = typeof(EdlClient).GetMethod(
        "VerifyReadFile",
        BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("EdlClient.VerifyReadFile was not found.");

    [Fact]
    public void Transient_sharing_violations_retry_then_validate_real_file()
    {
        string directory = NewCaseDirectory();
        try
        {
            string path = Path.Combine(directory, "readback.bin");
            byte[] payload = [0, 1, 2, 3, 127, 128, 254, 255];
            File.WriteAllBytes(path, payload);
            string expectedSha = Convert.ToHexString(SHA256.HashData(payload));
            int attempts = 0;

            string actualSha = ReadbackFileRetry.Execute(
                () =>
                {
                    attempts++;
                    if (attempts <= 2)
                    {
                        throw new TestIOException(SharingViolationHResult);
                    }

                    using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.None);
                    return Convert.ToHexString(SHA256.HashData(stream));
                },
                CancellationToken.None);

            Assert.Equal(expectedSha, actualSha);
            Assert.Equal(3, attempts);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Persistent_sharing_violation_stops_after_bounded_retries()
    {
        var failure = new TestIOException(SharingViolationHResult);
        int attempts = 0;

        TestIOException error = Assert.Throws<TestIOException>(
            () => ReadbackFileRetry.Execute<int>(
                () =>
                {
                    attempts++;
                    throw failure;
                },
                CancellationToken.None));

        Assert.Same(failure, error);
        Assert.Equal(51, attempts);
    }

    [Fact]
    public void Other_io_errors_are_not_retried()
    {
        var failure = new TestIOException(unchecked((int)0x80070005));
        int attempts = 0;

        TestIOException error = Assert.Throws<TestIOException>(
            () => ReadbackFileRetry.Execute<int>(
                () =>
                {
                    attempts++;
                    throw failure;
                },
                CancellationToken.None));

        Assert.Same(failure, error);
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task VerifyReadFile_retries_a_real_transient_Windows_file_lock()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // Windows sharing leases are not emulated by the Linux offline run.
        }

        string directory = NewCaseDirectory();
        FileStream? locker = null;
        Task? release = null;
        try
        {
            string path = Path.Combine(directory, "readback.bin");
            byte[] payload = new byte[2 * 4096];
            for (int index = 0; index < payload.Length; index++)
            {
                payload[index] = (byte)((index * 31) + 7);
            }

            File.WriteAllBytes(path, payload);
            string expectedSha = Convert.ToHexString(SHA256.HashData(payload));
            locker = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            release = Task.Run(async () =>
            {
                await Task.Delay(250);
                locker.Dispose();
            });

            EdlReadEvidence? evidence = null;
            try
            {
                evidence = InvokeVerifyReadFile(path, payload.Length);
            }
            finally
            {
                locker.Dispose();
                await release;
            }

            Assert.NotNull(evidence);
            Assert.Equal(payload.Length, evidence.Length);
            Assert.Equal(expectedSha, evidence.Sha256);
        }
        finally
        {
            locker?.Dispose();
            if (release is not null)
            {
                await release;
            }

            Directory.Delete(directory, recursive: true);
        }
    }

    private static EdlReadEvidence InvokeVerifyReadFile(string path, int payloadBytes)
    {
        var geometry = new EdlGeometry(0, 4096, 1024);
        var command = new ProcessResult(0, string.Empty, string.Empty);
        object[] arguments = VerifyReadFileMethod.GetParameters().Length == 7
            ? [geometry, 0L, 2L, (long)payloadBytes, path, command, CancellationToken.None]
            : [geometry, 0L, 2L, (long)payloadBytes, path, command];

        try
        {
            return (EdlReadEvidence)(VerifyReadFileMethod.Invoke(null, arguments)
                ?? throw new InvalidOperationException("VerifyReadFile returned null."));
        }
        catch (TargetInvocationException error) when (error.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(error.InnerException).Throw();
            throw;
        }
    }

    private static string NewCaseDirectory()
    {
        string path = Path.Combine(
            Path.GetTempPath(),
            "freedom-readback-retry-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private sealed class TestIOException : IOException
    {
        internal TestIOException(int hResult)
            : base("Simulated local file IO failure.")
        {
            HResult = hResult;
        }
    }
}
