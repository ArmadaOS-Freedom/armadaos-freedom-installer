using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using QCEDL.NET.USB;
using Qualcomm.EmergencyDownload.Transport;

namespace QCEDL.NET.Tests;

public sealed class WindowsQudTransportTests
{
    [Fact]
    public void ConstructorConfiguresQudHandleWithoutPurgingReceiveQueue()
    {
        var native = new FakeWindowsQudNativeApi { InitialDcbFlags = uint.MaxValue };

        using var transport = CreateTransport(native);

        const uint clearedFlags = (1 << 2) | (1 << 3) | (3 << 4) | (1 << 6) | (1 << 8) |
                                  (1 << 9) | (1 << 11) | (3 << 12) | (1 << 14);
        const uint enabledFlags = (1 << 0) | (1 << 4) | (1 << 12);
        var expectedFlags = (uint.MaxValue & ~clearedFlags) | enabledFlags;
        Assert.Equal(115200U, native.ConfiguredDcb.BaudRate);
        Assert.Equal((byte)8, native.ConfiguredDcb.ByteSize);
        Assert.Equal((byte)0, native.ConfiguredDcb.Parity);
        Assert.Equal((byte)0, native.ConfiguredDcb.StopBits);
        Assert.Equal(expectedFlags, native.ConfiguredDcb.Flags);
        Assert.Equal((64U * 1024, 64U * 1024), native.QueueSizes);
        Assert.Equal(0x0005U, native.PurgeFlags);
        Assert.Equal(uint.MaxValue, native.Timeouts[0].ReadIntervalTimeout);
        Assert.Equal(uint.MaxValue, native.Timeouts[0].ReadTotalTimeoutMultiplier);
        Assert.Equal(1000U, native.Timeouts[0].ReadTotalTimeoutConstant);
    }

    [Fact]
    public void ReadPendingOperationUsesPerCallTimeoutAndReturnsTransferredBytes()
    {
        var native = new FakeWindowsQudNativeApi
        {
            ReadStarted = false,
            ReadError = 997,
            Transferred = 3,
            ReadData = [0x01, 0x02, 0x03]
        };
        using var transport = CreateTransport(native);
        transport.TimeoutMilliseconds = 500;
        var buffer = new byte[8];

        var bytesRead = transport.Read(buffer, 0, buffer.Length);

        Assert.Equal(3, bytesRead);
        Assert.Equal(new byte[] { 0x01, 0x02, 0x03 }, buffer[..3]);
        Assert.Equal(750U, native.LastWaitTimeout);
        Assert.Equal(500U, native.Timeouts[^1].ReadTotalTimeoutConstant);
        Assert.Equal(["ReadFile", "Wait", "GetOverlappedResult(False)"], native.IoCalls);
    }

    [Fact]
    public void RepeatedReadsReuseUnchangedCommTimeouts()
    {
        var native = new FakeWindowsQudNativeApi();
        using var transport = CreateTransport(native);

        transport.TimeoutMilliseconds = 500;
        _ = transport.Read(new byte[8], 0, 8);
        _ = transport.Read(new byte[8], 0, 8);

        Assert.Equal(2, native.Timeouts.Count);
        Assert.Equal(500U, native.Timeouts[^1].ReadTotalTimeoutConstant);

        transport.TimeoutMilliseconds = 750;
        _ = transport.Read(new byte[8], 0, 8);

        Assert.Equal(3, native.Timeouts.Count);
        Assert.Equal(750U, native.Timeouts[^1].ReadTotalTimeoutConstant);
    }

    [Fact]
    public void ReadZeroBytesIsReportedAsTimeout()
    {
        var native = new FakeWindowsQudNativeApi { Transferred = 0 };
        using var transport = CreateTransport(native);

        _ = Assert.Throws<TimeoutException>(() => transport.Read(new byte[8], 0, 8));
    }

    [Fact]
    public void ReadWaitTimeoutCancelsAndDrainsOperation()
    {
        var native = new FakeWindowsQudNativeApi { WaitResult = 258 };
        using var transport = CreateTransport(native);

        _ = Assert.Throws<TimeoutException>(() => transport.Read(new byte[8], 0, 8));

        Assert.Equal(["ReadFile", "Wait", "CancelIoEx", "GetOverlappedResult(True)"], native.IoCalls);
    }

    [Fact]
    public void ReadImmediateNativeFailurePreservesWin32Error()
    {
        var native = new FakeWindowsQudNativeApi { ReadStarted = false, ReadError = 5 };
        using var transport = CreateTransport(native);

        var exception = Assert.Throws<IOException>(() => transport.Read(new byte[8], 0, 8));

        Assert.Equal(5, exception.Data["Win32Error"]);
    }

    [Fact]
    public void WriteImmediateNativeFailurePreservesWin32Error()
    {
        var native = new FakeWindowsQudNativeApi { WriteStarted = false, WriteError = 87 };
        using var transport = CreateTransport(native);

        var exception = Assert.Throws<IOException>(() => transport.Write(new byte[8], 0, 8));

        Assert.Equal(87, exception.Data["Win32Error"]);
    }

    [Fact]
    public void WaitFailurePreservesWin32Error()
    {
        var native = new FakeWindowsQudNativeApi { WaitResult = uint.MaxValue, WaitError = 6 };
        using var transport = CreateTransport(native);

        var exception = Assert.Throws<IOException>(() => transport.Read(new byte[8], 0, 8));

        Assert.Equal(6, exception.Data["Win32Error"]);
    }

    [Fact]
    public void GetOverlappedResultFailurePreservesWin32Error()
    {
        var native = new FakeWindowsQudNativeApi
        {
            GetOverlappedResultSucceeded = false,
            GetOverlappedResultError = 995
        };
        using var transport = CreateTransport(native);

        var exception = Assert.Throws<IOException>(() => transport.Read(new byte[8], 0, 8));

        Assert.Equal(995, exception.Data["Win32Error"]);
    }

    [Fact]
    public void WriteUsesOneOverlappedRequestAndReturnsPartialCount()
    {
        var native = new FakeWindowsQudNativeApi { Transferred = 2 };
        using var transport = CreateTransport(native);
        transport.TimeoutMilliseconds = 1234;

        var bytesWritten = transport.Write([1, 2, 3, 4], 0, 4);

        Assert.Equal(2, bytesWritten);
        Assert.Equal(1234U, native.LastWaitTimeout);
        Assert.Equal(["WriteFile", "Wait", "GetOverlappedResult(False)"], native.IoCalls);
    }

    [Fact]
    public void DisposeIsIdempotentAndRejectsFurtherIo()
    {
        var native = new FakeWindowsQudNativeApi();
        var transport = CreateTransport(native);

        transport.Dispose();
        transport.Dispose();

        _ = Assert.Throws<ObjectDisposedException>(() => transport.Read(new byte[1], 0, 1));
    }

    [Fact]
    public void NativeLayoutsMatchWindowsStructures()
    {
        Assert.Equal(28, Marshal.SizeOf<Dcb>());
        Assert.Equal(20, Marshal.SizeOf<CommTimeouts>());
        Assert.Equal(nint.Size == 8 ? 32 : 20, Marshal.SizeOf<QudOverlapped>());
    }

    [Fact]
    public void PublicConstructorRejectsNonWindowsPlatforms()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        _ = Assert.Throws<PlatformNotSupportedException>(() => new WindowsQudTransport("COM1"));
    }

    private static readonly UsbDeviceInfo RecoveryDevice = new(@"\\?\USB#VID_05C6&PID_9008#slot", "QUSB_BULK_SN:ABCD1234", 42, "COM5")
    {
        PhysicalDeviceObjectName = @"\Device\00000042",
    };

    [Fact]
    public void BoundRestoreVerifiesTheActualHandleBeforeConfiguringIt()
    {
        var api = new FakeWindowsQudNativeApi { OpenedName = RecoveryDevice.PhysicalDeviceObjectName! };
        var binding = new QudRecoveryBinding(RecoveryDevice, "abcd1234", () => RecoveryDevice);

        using var transport = new WindowsQudTransport(RecoveryDevice.PathName!, api, false, binding);

        Assert.Equal(RecoveryDevice.PathName, api.OpenedPath);
        Assert.Same(api.OpenedHandle, api.QueriedHandle);
        Assert.NotEmpty(api.Timeouts);
        Assert.Empty(api.IoCalls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NamedDriverObjectMustStayBoundToTheExactPnpInterface(bool sameTarget)
    {
        var selected = RecoveryDevice with { InterfaceTarget = @"\Device\QCSER001" };
        var current = selected with { InterfaceTarget = sameTarget ? selected.InterfaceTarget : @"\Device\QCSER002" };
        var api = new FakeWindowsQudNativeApi { OpenedName = selected.InterfaceTarget! };
        var binding = new QudRecoveryBinding(selected, "ABCD1234", () => current);
        if (sameTarget)
        {
            using var verified = new WindowsQudTransport(selected.PathName!, api, false, binding);
            Assert.NotEmpty(api.Timeouts);
        }
        else
        {
            _ = Assert.Throws<IOException>(() => new WindowsQudTransport(selected.PathName!, api, false, binding));
            Assert.True(api.OpenedHandle!.IsClosed);
            Assert.Empty(api.Timeouts);
        }
        Assert.Empty(api.IoCalls);
    }

    [Theory]
    [InlineData("different handle")]
    [InlineData("no handle name")]
    [InlineData("changed PDO")]
    [InlineData("missing PDO")]
    [InlineData("changed instance")]
    [InlineData("changed path")]
    [InlineData("changed serial")]
    [InlineData("ambiguous serial")]
    [InlineData("missing interface")]
    public void UnprovenQudHandleClosesBeforeConfigurationOrIo(string condition)
    {
        var api = new FakeWindowsQudNativeApi
        {
            OpenedName = condition switch
            {
                "different handle" => @"\Device\00000099",
                "no handle name" => string.Empty,
                _ => RecoveryDevice.PhysicalDeviceObjectName!,
            },
        };
        var binding = new QudRecoveryBinding(RecoveryDevice, "ABCD1234", () => condition switch
        {
            "changed PDO" => RecoveryDevice with { PhysicalDeviceObjectName = @"\Device\00000099" },
            "missing PDO" => RecoveryDevice with { PhysicalDeviceObjectName = null },
            "changed instance" => RecoveryDevice with { DevInst = 43 },
            "changed path" => RecoveryDevice with { PathName = @"\\?\USB#other" },
            "changed serial" => RecoveryDevice with { BusName = "QUSB_BULK_SN:ABCD1235" },
            "ambiguous serial" => RecoveryDevice with { BusName = "QUSB_BULK_SN:ABCD1234_SN:ABCD1234" },
            "missing interface" => throw new IOException("The interface is no longer present."),
            _ => RecoveryDevice,
        });

        var error = Assert.Throws<IOException>(() => new WindowsQudTransport(RecoveryDevice.PathName!, api, false, binding));

        Assert.StartsWith("restore-device-identity-unconfirmed:", error.Message, StringComparison.Ordinal);
        Assert.Same(api.OpenedHandle, api.QueriedHandle);
        Assert.True(api.OpenedHandle!.IsClosed);
        Assert.Empty(api.Timeouts);
        Assert.Empty(api.IoCalls);
        Assert.Equal(0U, api.PurgeFlags);
    }

    private static WindowsQudTransport CreateTransport(FakeWindowsQudNativeApi native)
    {
        return new("\\\\.\\COM5", native, false);
    }
}

internal sealed class FakeWindowsQudNativeApi : IWindowsQudNativeApi
{
    internal uint InitialDcbFlags { get; init; }
    internal Dcb ConfiguredDcb { get; private set; }
    internal List<CommTimeouts> Timeouts { get; } = [];
    internal (uint Input, uint Output) QueueSizes { get; private set; }
    internal uint PurgeFlags { get; private set; }
    internal bool ReadStarted { get; init; } = true;
    internal int ReadError { get; init; }
    internal bool WriteStarted { get; init; } = true;
    internal int WriteError { get; init; }
    internal byte[] ReadData { get; init; } = [];
    internal uint WaitResult { get; init; }
    internal int WaitError { get; init; }
    internal uint Transferred { get; init; } = 1;
    internal bool GetOverlappedResultSucceeded { get; init; } = true;
    internal int GetOverlappedResultError { get; init; }
    internal uint LastWaitTimeout { get; private set; }
    internal List<string> IoCalls { get; } = [];

    internal string OpenedName { get; init; } = string.Empty;
    internal string? OpenedPath { get; private set; }
    internal SafeFileHandle? OpenedHandle { get; private set; }
    internal SafeFileHandle? QueriedHandle { get; private set; }

    public string GetDeviceObjectName(SafeFileHandle handle)
    {
        QueriedHandle = handle;
        return OpenedName;
    }

    public SafeFileHandle CreateFile(string path, uint desiredAccess, uint shareMode, uint creationDisposition,
        uint flagsAndAttributes, out int error)
    {
        error = 0;
        OpenedPath = path;
        OpenedHandle = new(new(1), false);
        return OpenedHandle;
    }

    public SafeWaitHandle CreateEvent(bool manualReset, bool initialState, out int error)
    {
        error = 0;
        return new(new(2), false);
    }

    public bool GetCommState(SafeFileHandle handle, ref Dcb dcb, out int error)
    {
        dcb.Flags = InitialDcbFlags;
        error = 0;
        return true;
    }

    public bool SetCommState(SafeFileHandle handle, in Dcb dcb, out int error)
    {
        ConfiguredDcb = dcb;
        error = 0;
        return true;
    }

    public bool SetCommTimeouts(SafeFileHandle handle, in CommTimeouts timeouts, out int error)
    {
        Timeouts.Add(timeouts);
        error = 0;
        return true;
    }

    public bool SetupComm(SafeFileHandle handle, uint inputQueueSize, uint outputQueueSize, out int error)
    {
        QueueSizes = (inputQueueSize, outputQueueSize);
        error = 0;
        return true;
    }

    public bool PurgeComm(SafeFileHandle handle, uint flags, out int error)
    {
        PurgeFlags = flags;
        error = 0;
        return true;
    }

    public bool ReadFile(SafeFileHandle handle, nint buffer, uint count, nint overlapped, out int error)
    {
        IoCalls.Add("ReadFile");
        if (ReadData.Length > 0)
        {
            Marshal.Copy(ReadData, 0, buffer, Math.Min(ReadData.Length, checked((int)count)));
        }

        error = ReadError;
        return ReadStarted;
    }

    public bool WriteFile(SafeFileHandle handle, nint buffer, uint count, nint overlapped, out int error)
    {
        IoCalls.Add("WriteFile");
        error = WriteError;
        return WriteStarted;
    }

    public uint WaitForSingleObject(SafeWaitHandle handle, uint timeoutMilliseconds, out int error)
    {
        IoCalls.Add("Wait");
        LastWaitTimeout = timeoutMilliseconds;
        error = WaitError;
        return WaitResult;
    }

    public bool CancelIoEx(SafeFileHandle handle, nint overlapped, out int error)
    {
        IoCalls.Add("CancelIoEx");
        error = 0;
        return true;
    }

    public bool GetOverlappedResult(SafeFileHandle handle, nint overlapped, bool wait, out uint transferred,
        out int error)
    {
        IoCalls.Add($"GetOverlappedResult({wait})");
        transferred = Transferred;
        error = GetOverlappedResultError;
        return GetOverlappedResultSucceeded;
    }
}
