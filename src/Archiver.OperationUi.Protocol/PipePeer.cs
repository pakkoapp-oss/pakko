using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Archiver.OperationUi.Protocol;

/// <summary>
/// T-F642: which program is on the other end of a connected named pipe. <c>PipeOptions.CurrentUserOnly</c> keeps other
/// users out and nothing more: any process of the same user can add an instance of the shared window's pipe or connect
/// to it (DECISIONS, T-F642 step 0). Shell talks only to <c>Archiver.OperationUi.exe</c> beside it, the window only to
/// <c>Archiver.Shell.exe</c> beside it, checked on every connection.
/// </summary>
public static partial class PipePeer
{
    private const uint ProcessQueryLimitedInformation = 0x1000;

    // A path up to the longest a long-path-aware process may run from.
    private const int MostPathChars = 32_767;

    /// <summary>The full path of the program on the client end, seen from the server; null when there is none.</summary>
    public static string? ClientImage(SafePipeHandle pipe) => Image(pipe, client: true);

    /// <summary>The full path of the program on the server end, seen from the client; null when there is none.</summary>
    public static string? ServerImage(SafePipeHandle pipe) => Image(pipe, client: false);

    /// <summary>
    /// Whether <paramref name="image"/> is exactly <paramref name="expected"/>, case aside. No normalization: the system
    /// reports a running program's path whole, so a spelling with <c>..</c> in it is someone else's.
    /// </summary>
    public static bool IsProgram(string? image, string expected) =>
        !string.IsNullOrEmpty(image) && string.Equals(image, expected, StringComparison.OrdinalIgnoreCase);

    private static string? Image(SafePipeHandle pipe, bool client)
    {
        if (!PeerId(pipe, client, out uint id))
            return null;
        using SafeProcessHandle process = OpenProcess(ProcessQueryLimitedInformation, inheritHandle: false, id);
        if (process.IsInvalid)
            return null;
        // The open handle keeps the id from being reused; the pipe still alive with the same id means the process
        // looked at is still the peer, not a newer one that got a dead peer's id.
        if (!PeerId(pipe, client, out uint again) || again != id || !PeekNamedPipe(pipe, 0, 0, 0, out _, 0))
            return null;

        return ImagePath(process);
    }

    private static unsafe string? ImagePath(SafeProcessHandle process)
    {
        char[] buffer = new char[MostPathChars];
        uint length = (uint)buffer.Length;
        fixed (char* name = buffer)
        {
            return QueryFullProcessImageNameW(process, 0, name, ref length) ? new string(name, 0, (int)length) : null;
        }
    }

    private static bool PeerId(SafePipeHandle pipe, bool client, out uint id) =>
        client ? GetNamedPipeClientProcessId(pipe, out id) : GetNamedPipeServerProcessId(pipe, out id);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PeekNamedPipe(SafePipeHandle pipe, nint buffer, uint bufferSize, nint bytesRead, out uint totalBytesAvailable, nint bytesLeftThisMessage);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial SafeProcessHandle OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, char* exeName, ref uint size);
}
