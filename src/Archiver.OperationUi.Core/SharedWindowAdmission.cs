using Archiver.OperationUi.Protocol;
using Microsoft.Win32.SafeHandles;

namespace Archiver.OperationUi.Core;

/// <summary>
/// T-F642 decision 4: who the shared window lets in. <c>CurrentUserOnly</c> keeps other users out, not other programs
/// of the same user (step 0, <c>docs/DECISIONS.md</c>): only Archiver.Shell.exe from this exe's own folder gets a byte,
/// so no other program can put a forged password prompt in Pakko's window.
/// </summary>
public static class SharedWindowAdmission
{
    public const string ShellProgram = "Archiver.Shell.exe";

    /// <summary>The check <c>Program</c> gives the server (a test reads the source).</summary>
    public static bool IsShell(SafePipeHandle pipe) => IsProgramIn(pipe, AppContext.BaseDirectory, ShellProgram);

    public static bool IsProgramIn(SafePipeHandle pipe, string directory, string program) =>
        PipePeer.IsProgram(PipePeer.ClientImage(pipe), Path.Combine(directory, program));
}
