using System;
using System.ComponentModel;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using FreedomInstaller.Core;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace FreedomInstaller.Core.Tests;

public sealed partial class GlobalEdlBackupRestoreTests
{
    [Fact]
    public async Task MovedZip64ReadsAndRestoresPayloadsBeyondFourGiB()
    {
        var (device, directory) = Case(gen5: false);
        var (_, _, capture) = NewClient(device, gen5: false);
        string original;
        using (var created = await GlobalEdlBackup.CreateAsync(capture, directory))
            original = created.DirectoryPath;

        var expected = device.SnapshotPartition("super");
        string large = Path.Combine(directory, "offsets.zip");
        using (var source = ZipFile.OpenRead(original))
        using (var output = File.Create(large))
        {
            if (OperatingSystem.IsWindows() &&
                !DeviceIoControl(output.SafeFileHandle, 0x900C4 /* FSCTL_SET_SPARSE */,
                    IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
            foreach (var entry in source.Entries.OrderBy(e => e.FullName == "manifest.json" ? 0 : 1))
            {
                if (entry.FullName != "manifest.json" && output.Position < uint.MaxValue)
                    output.Position = (long)uint.MaxValue + 4097;
                using var input = entry.Open();
                using var target = zip.CreateEntry(entry.FullName, CompressionLevel.NoCompression).Open();
                await input.CopyToAsync(target);
            }
        }

        var moved = Path.Combine(Directory.CreateDirectory(Path.Combine(directory, "moved")).FullName, "renamed.zip");
        File.Move(large, moved);
        Assert.True(new FileInfo(moved).Length > uint.MaxValue);
        device.CorruptAllNonUserdata();
        var (_, _, restore) = NewClient(device, gen5: false);
        using var backup = await GlobalEdlBackup.OpenAsync(moved);
        using var plan = await GlobalEdlRestore.PrepareAsync(restore, backup, directory);
        var result = await GlobalEdlRestore.ExecuteAsync(plan, plan.ConfirmationId);
        Assert.True(result.Success, result.Error);
        Assert.Equal(expected, device.SnapshotPartition("super"));
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, IntPtr input, uint inputLength,
        IntPtr output, uint outputLength, out uint returned, IntPtr overlapped);
}
