namespace Archiver.Core.IO;

/// <summary>
/// T-F654: the folder Pakko's own files lie in. <see cref="AppContext.BaseDirectory"/> is where the
/// exe was started from: for a symbolic link to <c>pakko.exe</c>, such as winget's in
/// <c>WinGet\Links</c>, the link's folder. What lies there is not Pakko's and is never run.
/// </summary>
internal static class ProgramFolder
{
    public static string Own { get; } = Of(Environment.ProcessPath, AppContext.BaseDirectory);

    /// <summary><paramref name="baseDirectory"/>, or the folder of the exe that <paramref name="processPath"/>
    /// links to. A process outside its base directory is a host (dotnet.exe): its own links say nothing.</summary>
    internal static string Of(string? processPath, string baseDirectory)
    {
        if (Path.GetDirectoryName(processPath) is not { } started || !IsSameFolder(started, baseDirectory))
            return baseDirectory;
        try
        {
            if (!File.GetAttributes(processPath!).HasFlag(FileAttributes.ReparsePoint))
                return baseDirectory;
            return Path.GetDirectoryName(PathIdentity.Resolve(processPath!)?.FinalPath) ?? baseDirectory;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return baseDirectory; // Where the link leads cannot be read: the folder it was before T-F654.
        }
    }

    private static bool IsSameFolder(string left, string right) =>
        string.Equals(Path.TrimEndingDirectorySeparator(left), Path.TrimEndingDirectorySeparator(right), StringComparison.OrdinalIgnoreCase);
}
