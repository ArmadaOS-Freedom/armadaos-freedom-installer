using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace FreedomInstaller.Core;

public static partial class GlobalEdlBackup
{
    internal static bool IsFat32PackageFormat(string? format) =>
        format?.ToUpperInvariant() is "FAT32" or "FAT" or "MSDOS" or "MSDOSFS" or "VFAT";

    internal static string? BackupDestinationVolumeFormat(string directory)
    {
        if (!Path.IsPathFullyQualified(directory) || !Directory.Exists(directory)) return null;
        string selected = Path.GetFullPath(directory);
        // Unix DriveInfo calls statfs on this exact path, including mounts and links under /Volumes.
        if (!OperatingSystem.IsWindows()) return new DriveInfo(selected).DriveFormat;

        // Windows DriveInfo normalizes its input to a drive letter. A folder mount or UNC destination
        // must be resolved by Windows before querying the filesystem at that mount point.
        var mount = new StringBuilder(32768);
        var format = new StringBuilder(256);
        if (!GetVolumePathName(selected, mount, (uint)mount.Capacity)) return null;
        return GetVolumeInformation(mount.ToString(), IntPtr.Zero, 0, IntPtr.Zero, IntPtr.Zero,
            IntPtr.Zero, format, (uint)format.Capacity) ? format.ToString() : null;
    }

    [DllImport("kernel32.dll", EntryPoint = "GetVolumePathNameW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathName(string path, StringBuilder mountPoint, uint mountPointChars);

    [DllImport("kernel32.dll", EntryPoint = "GetVolumeInformationW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformation(string root, IntPtr volumeLabel, uint volumeLabelChars,
        IntPtr serialNumber, IntPtr maxComponentLength, IntPtr flags, StringBuilder fileSystemName, uint fileSystemNameChars);
}
