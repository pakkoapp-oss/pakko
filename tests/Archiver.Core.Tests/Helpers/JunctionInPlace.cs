using System.Runtime.InteropServices;
using Archiver.Core.Services;
using Microsoft.Win32.SafeHandles;

namespace Archiver.Core.Tests.Helpers;

/// <summary>T-F659: makes an existing empty folder a junction, as an account that may write in it can, even
/// while another handle has it open.</summary>
internal static partial class JunctionInPlace
{
    private const uint WriteAttributes = 0x0100;
    private const uint ListDirectory = 1;
    private const uint ShareReadWrite = 3;
    private const uint ShareAll = 7;
    private const uint OpenExisting = 3;
    private const uint BackupSemantics = 0x02000000;
    private const uint OpenReparsePoint = 0x00200000;
    private const uint SetReparsePoint = 0x000900A4;

    public static void Make(string folder, string target)
    {
        byte[] data = DirectoryJunction.BuildMountPointData(target);
        using SafeFileHandle handle = CreateFileW(folder, WriteAttributes, ShareAll, 0, OpenExisting, BackupSemantics | OpenReparsePoint, 0);
        if (handle.IsInvalid || !DeviceIoControl(handle, SetReparsePoint, data, data.Length, 0, 0, out _, 0))
            throw new IOException(Marshal.GetLastPInvokeErrorMessage());
    }

    /// <summary>Opens <paramref name="folder"/> without letting it be deleted.</summary>
    public static SafeFileHandle Hold(string folder)
    {
        SafeFileHandle handle = CreateFileW(folder, ListDirectory, ShareReadWrite, 0, OpenExisting, BackupSemantics, 0);
        return handle.IsInvalid ? throw new IOException(Marshal.GetLastPInvokeErrorMessage()) : handle;
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string fileName, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(SafeFileHandle device, uint code, [In] byte[] input, int inputLength, nint output, int outputLength, out int returned, nint overlapped);
}
