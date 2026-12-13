using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Archiver.Core.IO;

/// <summary>
/// T-F596: the NTFS "Compressed" attribute of a folder Pakko writes an archive in. Windows compresses
/// every byte written there with LZNT1 in the kernel: one 208 MB archive took 26 s instead of 10, and
/// on finished ZIP archives it saved 0.04 % (the user's choice, 2026-12-13: an archive is written
/// without it).
/// </summary>
internal static partial class NtfsCompression
{
    private const uint FsctlSetCompression = 0x9C040;
    private const ushort CompressionFormatNone = 0;
    private const uint FileReadData = 0x1;
    private const uint FileWriteData = 0x2;
    private const uint FileShareAll = 0x7;
    private const uint OpenExisting = 3;
    private const uint BackupSemantics = 0x02000000;

    /// <summary>
    /// Turns the attribute off on <paramref name="folder"/>, so what is made in it afterwards is not
    /// compressed. Best-effort: a folder that has no such attribute, or a volume that has none (FAT,
    /// exFAT, ReFS, a share), stays as it is, and the archive is only slower.
    /// </summary>
    internal static void TurnOffFor(string folder)
    {
        try
        {
            if (!File.GetAttributes(folder).HasFlag(FileAttributes.Compressed))
                return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return; // best-effort: the role that writes there next reports a folder it cannot use
        }
        using SafeFileHandle handle = CreateFile(Archiver.Core.Services.InputPaths.Literal(Path.GetFullPath(folder)), FileReadData | FileWriteData, FileShareAll, 0, OpenExisting, BackupSemantics, 0);
        if (handle.IsInvalid)
            return; // best-effort: the archive is written compressed, as before
        _ = DeviceIoControl(handle, // best-effort, as above: false leaves the archive compressed, as before
            FsctlSetCompression, [CompressionFormatNone], sizeof(ushort), IntPtr.Zero, 0, out _, IntPtr.Zero);
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle CreateFile(string fileName, uint desiredAccess, uint shareMode, nint securityAttributes,
        uint creationDisposition, uint flagsAndAttributes, nint templateFile);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(SafeFileHandle device, uint ioControlCode, [In] ushort[] inBuffer, int inBufferSize,
        IntPtr outBuffer, int outBufferSize, out int bytesReturned, IntPtr overlapped);
}
