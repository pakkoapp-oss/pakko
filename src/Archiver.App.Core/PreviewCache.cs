namespace Archiver.App.Core;

/// <summary>
/// T-F97: temp folders for Archive Browser file previews, in App.Core because previewing is a pure
/// App-layer concern. T-F252: each process deletes its own (<see cref="ProcessTempFolders"/>).
/// </summary>
public static class PreviewCache
{
    private static readonly ProcessTempFolders _folders = new(
        Path.GetTempPath(), "PakkoPreview_", olderRoot: Path.Combine(Path.GetTempPath(), "PakkoPreview"));

    /// <summary>Creates a fresh scope directory for one previewed file and returns its path.</summary>
    public static string CreateScope() => _folders.CreateScope();

    /// <summary>
    /// Deletes this process's preview scopes. Best-effort — a file still open in the OS handler
    /// that previewed it blocks deletion; <see cref="SweepStale"/> at the next start removes it.
    /// </summary>
    public static void DeleteOwn() => _folders.DeleteOwn();

    /// <summary>Deletes preview folders left by Pakko processes that no longer run.</summary>
    public static void SweepStale() => _folders.SweepStale();
}
