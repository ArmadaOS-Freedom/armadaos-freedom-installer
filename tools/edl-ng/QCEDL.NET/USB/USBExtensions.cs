/*  WinUSBNet library
 *  (C) 2010 Thomas Bleeker (www.madwizard.org)
 *
 *  Licensed under the MIT license, see license.txt or:
 *  http://www.opensource.org/licenses/mit-license.php
 */

// Copyright (c) 2018, Rene Lergner - @Heathcliff74xda
//
// Permission is hereby granted, free of charge, to any person obtaining a
// copy of this software and associated documentation files (the "Software"),
// to deal in the Software without restriction, including without limitation
// the rights to use, copy, modify, merge, publish, distribute, sublicense,
// and/or sell copies of the Software, and to permit persons to whom the
// Software is furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING
// FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER
// DEALINGS IN THE SOFTWARE.

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using QCEDL.NET.Todo;

namespace QCEDL.NET.USB;

public readonly record struct UsbDeviceInfo(string? PathName, string BusName, int DevInst, string? PortName)
{
    public string? PhysicalDeviceObjectName { get; init; }
    public string? InterfaceTarget { get; init; }
}

public class UsbExtensions
{
    public static UsbDeviceInfo[] GetDeviceInfos(Guid id, bool includePhysicalName = false)
    {
        List<UsbDeviceInfo> deviceInfos = [];
        var deviceInfoSet = nint.Zero;
        try
        {
            deviceInfoSet = SetupDiGetClassDevs(
                ref id,
                nint.Zero,
                nint.Zero,
                DigcfPresent | DigcfDeviceinterface
            );
            if (deviceInfoSet == InvalidHandleValue)
            {
                var error = Marshal.GetLastWin32Error();
                return error != 0
                    ? throw new Win32Exception(error, "Failed to get device class info set.")
                    : [];
            }
            var memberIndex = 0;
            while (true)
            {
                SpDeviceInterfaceData deviceInterfaceData = new();
                deviceInterfaceData.CbSize = Marshal.SizeOf(deviceInterfaceData);
                var success = SetupDiEnumDeviceInterfaces(
                    deviceInfoSet,
                    nint.Zero,
                    ref id,
                    memberIndex,
                    ref deviceInterfaceData
                );
                if (!success)
                {
                    var lastError = Marshal.GetLastWin32Error();
                    if (lastError == ErrorNoMoreItems)
                    {
                        break;
                    }
                    Debug.WriteLine(
                        $"SetupDiEnumDeviceInterfaces failed with error: {lastError} for memberIndex: {memberIndex}"
                    );
                    memberIndex++;
                    continue;
                }
                var bufferSize = 0;

                SpDevinfoData da = new();
                da.CbSize = Marshal.SizeOf(da);

                success = SetupDiGetDeviceInterfaceDetail(
                    deviceInfoSet,
                    out deviceInterfaceData,
                    nint.Zero,
                    0,
                    ref bufferSize,
                    ref da
                );

                if (!success && Marshal.GetLastWin32Error() != ErrorInsufficientBuffer)
                {
                    Debug.WriteLine(
                        $"Failed to get interface details buffer size. Error: {Marshal.GetLastWin32Error()}"
                    );
                    memberIndex++;
                    continue;
                }

                if (bufferSize == 0)
                {
                    Debug.WriteLine("Buffer size for device interface detail is 0. Skipping.");
                    memberIndex++;
                    continue;
                }
                var detailDataBuffer = nint.Zero;
                try
                {
                    detailDataBuffer = Marshal.AllocHGlobal(bufferSize);
                    Marshal.WriteInt32(
                        detailDataBuffer,
                        nint.Size == 4 ? 4 + Marshal.SystemDefaultCharSize : 8
                    );
                    da.CbSize = Marshal.SizeOf(da);
                    success = SetupDiGetDeviceInterfaceDetail(
                        deviceInfoSet,
                        out deviceInterfaceData,
                        detailDataBuffer,
                        bufferSize,
                        ref bufferSize,
                        ref da
                    );
                    if (!success)
                    {
                        Debug.WriteLine(
                            $"Failed to get device interface details. Error: {Marshal.GetLastWin32Error()}"
                        );
                        memberIndex++;
                        continue;
                    }
                    nint pDevicePathName = new(detailDataBuffer.ToInt64() + 4);
                    var pathName = Marshal.PtrToStringUni(pDevicePathName);
                    var busName = GetBusName(pathName, deviceInfoSet, da);
                    var portName = GetPortName(deviceInfoSet, da);
                    deviceInfos.Add(new(pathName, busName, da.DevInst, portName)
                    {
                        InterfaceTarget = includePhysicalName ? GetInterfaceTarget(pathName) : null,
                        PhysicalDeviceObjectName = includePhysicalName
                            ? TryGetStringProperty(deviceInfoSet, da, new(new("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 16))
                            : null,
                    });
                }
                finally
                {
                    if (detailDataBuffer != nint.Zero)
                    {
                        Marshal.FreeHGlobal(detailDataBuffer);
                    }
                }
                memberIndex++;
            }
        }
        finally
        {
            if (deviceInfoSet != nint.Zero && deviceInfoSet != InvalidHandleValue)
            {
                // TODO: Check return value
                _ = SetupDiDestroyDeviceInfoList(deviceInfoSet);
            }
        }
        return [.. deviceInfos];
    }

    // Resolve the exact PnP interface in the global DOS namespace, never a reusable COM port alias.
    private static unsafe string? GetInterfaceTarget(string? interfacePath)
    {
        if (interfacePath?.StartsWith(@"\\?\", StringComparison.Ordinal) != true)
        {
            return null;
        }

        const int capacity = 2048;
        var targets = stackalloc char[capacity];
        var length = QueryDosDeviceW(@"Global\" + interfacePath[4..], targets, capacity);
        if (length is 0 or > capacity)
        {
            return null;
        }

        // QueryDosDevice returns the current mapping first, followed by possible old mappings.
        var end = new ReadOnlySpan<char>(targets, (int)length).IndexOf('\0');
        return end > 0 ? new string(targets, 0, end) : null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern unsafe uint QueryDosDeviceW(string name, char* targets, uint capacity);

    private static string GetBusName(string? _, nint deviceInfoSet, SpDevinfoData deviceInfoData)
    {
        return TryGetStringProperty(deviceInfoSet, deviceInfoData,
            new(new("540B947E-8B40-45BC-A8A2-6A0B894CBDA2"), 4)) ?? string.Empty;
    }

    private static string? TryGetStringProperty(nint deviceInfoSet, SpDevinfoData deviceInfoData, Devpropkey property)
    {
        try
        {
            return GetStringProperty(deviceInfoSet, deviceInfoData, property);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static unsafe string? GetPortName(nint deviceInfoSet, SpDevinfoData deviceInfoData)
    {
        var key = SetupDiOpenDevRegKey(deviceInfoSet, ref deviceInfoData, DicsFlagGlobal, 0, DiregDev,
            KeyQueryValue);
        if (key == InvalidHandleValue)
        {
            return null;
        }

        try
        {
            var value = new char[32];
            uint type = 0;
            var size = (uint)(value.Length * sizeof(char));
            fixed (char* valuePointer = value)
            {
                var status = RegQueryValueEx(key, "PortName", nint.Zero, ref type, valuePointer,
                    ref size);
                if (status != 0 || type != RegSz)
                {
                    return null;
                }

                var length = Array.IndexOf(value, '\0');
                return new(value, 0, length < 0 ? value.Length : length);
            }
        }
        finally
        {
            _ = RegCloseKey(key);
        }
    }

    // Heathcliff74
    // todo: is the queried data always available, or should we check ERROR_INVALID_DATA?
    private static string GetStringProperty(
        nint deviceInfoSet,
        SpDevinfoData deviceInfoData,
        Devpropkey property
    )
    {
        var buffer = GetProperty(deviceInfoSet, deviceInfoData, property, out var propertyType);
        if (propertyType != 0x00000012) // DEVPROP_TYPE_STRING
        {
            throw new TodoException("Invalid registry type returned for device property.");
        }

        // sizeof(char), 2 bytes, are removed to leave out the string terminator
        return Encoding.Unicode.GetString(buffer, 0, buffer.Length - sizeof(char));
    }

    // Heathcliff74
    private static byte[] GetProperty(
        nint deviceInfoSet,
        SpDevinfoData deviceInfoData,
        Devpropkey property,
        out uint propertyType
    )
    {
        var requiredSize = 0;

        if (
            !SetupDiGetDeviceProperty(
                deviceInfoSet,
                ref deviceInfoData,
                ref property,
                out propertyType,
                null,
                0,
                ref requiredSize,
                0
            )
            && Marshal.GetLastWin32Error() != ErrorInsufficientBuffer
        )
        {
            throw new Win32Exception("Failed to get buffer size for device registry property.");
        }

        var buffer = new byte[requiredSize];

        return !SetupDiGetDeviceProperty(
            deviceInfoSet,
            ref deviceInfoData,
            ref property,
            out propertyType,
            buffer,
            buffer.Length,
            ref requiredSize,
            0
        )
            ? throw new Win32Exception("Failed to get device registry property.")
            : buffer;
    }

    private const int DigcfPresent = 2;
    private const int DigcfDeviceinterface = 0X10;
    private const nint InvalidHandleValue = -1;
    private const int ErrorNoMoreItems = 259;
    private const int ErrorInsufficientBuffer = 122;
    private const uint DicsFlagGlobal = 1;
    private const uint DiregDev = 1;
    private const uint KeyQueryValue = 0x20019;
    private const uint RegSz = 1;

#pragma warning disable CS0649 // Field 'field' is never assigned to, and will always have its default value 'value'
    private struct SpDeviceInterfaceData
    {
        internal int CbSize;
        internal Guid InterfaceClassGuid;
        internal int Flags;
        internal nint Reserved;
    }

    private struct SpDevinfoData
    {
        internal int CbSize;
        internal Guid ClassGuid;
        internal int DevInst;
        internal nint Reserved;
    }
#pragma warning restore CS0649 // Field 'field' is never assigned to, and will always have its default value 'value'

    // Device Property
    [StructLayout(LayoutKind.Sequential)]
    private struct Devpropkey(Guid ifmtid, uint ipid)
    {
        public Guid FmtId = ifmtid;
        public uint Pid = ipid;
    }

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetupDiGetDeviceInterfaceDetail(
        nint deviceInfoSet,
        out SpDeviceInterfaceData deviceInterfaceData,
        nint deviceInterfaceDetailData,
        int deviceInterfaceDetailDataSize,
        ref int requiredSize,
        nint deviceInfoData
    );

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetupDiGetDeviceInterfaceDetail(
        nint deviceInfoSet,
        out SpDeviceInterfaceData deviceInterfaceData,
        nint deviceInterfaceDetailData,
        int deviceInterfaceDetailDataSize,
        ref int requiredSize,
        ref SpDevinfoData deviceInfoData
    );

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(
        nint deviceInfoSet,
        nint deviceInfoData,
        ref Guid interfaceClassGuid,
        int memberIndex,
        ref SpDeviceInterfaceData deviceInterfaceData
    );

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern int SetupDiDestroyDeviceInfoList(nint deviceInfoSet);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern nint SetupDiGetClassDevs(
        ref Guid classGuid,
        nint enumerator,
        nint hwndParent,
        int flags
    );

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceProperty(
        nint deviceInfoSet,
        ref SpDevinfoData deviceInfoData,
        ref Devpropkey propertyKey,
        out uint propertyType,
        byte[]? propertyBuffer,
        int propertyBufferSize,
        ref int requiredSize,
        uint flags
    );

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern nint SetupDiOpenDevRegKey(nint deviceInfoSet, ref SpDevinfoData deviceInfoData,
        uint scope, uint hwProfile, uint keyType, uint desiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern unsafe int RegQueryValueEx(nint key, string valueName, nint reserved, ref uint type,
        char* data, ref uint dataSize);

    [DllImport("advapi32.dll")]
    private static extern int RegCloseKey(nint key);
}
