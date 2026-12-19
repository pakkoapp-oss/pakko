using System.Runtime.InteropServices;
using Archiver.Core.Services;

namespace Archiver.Core.IO;

/// <summary>
/// T-F634: <see cref="File.Copy(string, string, bool)"/> that stops on cancel inside a file, where File.Copy
/// reads a large one to its end. The same Windows call, so streams, times and attributes are copied alike.
/// </summary>
internal static partial class FileCopy
{
    private const uint FailIfExists = 1;
    private const int ErrorAccessDenied = 5;
    private const int ErrorRequestAborted = 1235;

    private sealed class CancelFlag
    {
        public int Value;
    }

    /// <summary>Both paths are full. A cancelled copy leaves no destination file. Throws
    /// <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/> when the file cannot be copied.</summary>
    public static void Copy(string source, string destination, bool overwrite, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var cancel = new CancelFlag();
        using CancellationTokenRegistration registration = cancellationToken.Register(() => Volatile.Write(ref cancel.Value, 1));
        if (CopyFileEx(InputPaths.Literal(source), InputPaths.Literal(destination), 0, 0, ref cancel.Value, overwrite ? 0 : FailIfExists))
            return;
        int error = Marshal.GetLastPInvokeError();
        if (error == ErrorRequestAborted)
            cancellationToken.ThrowIfCancellationRequested();
        string message = Marshal.GetPInvokeErrorMessage(error);
        throw error == ErrorAccessDenied
            ? new UnauthorizedAccessException(message)
            : new IOException(message, unchecked((int)0x80070000) | error);
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CopyFileExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CopyFileEx(string source, string destination, nint progressRoutine, nint data, ref int cancel, uint flags);
}
