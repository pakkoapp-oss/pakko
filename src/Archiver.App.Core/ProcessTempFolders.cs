using Archiver.Core.IO;

namespace Archiver.App.Core;

/// <summary>
/// T-F252: this process's %TEMP% folders of one kind. Pakko is multi-process by design (T-F88), so a
/// window deletes only what it made; <see cref="SweepStale"/> removes what processes that are gone left
/// (a crash or a kill leaves previewed plaintext behind). T-F659: each scope is a private folder directly
/// in %TEMP% (<see cref="TempOwner.NewPrivateFolder"/>).
/// </summary>
public sealed class ProcessTempFolders
{
    private static readonly TimeSpan UnownedMaxAge = TimeSpan.FromDays(1);

    private readonly string _parent;
    private readonly string _prefix;
    private readonly string _olderRoot;
    private readonly Lock _gate = new();
    private readonly List<string> _made = [];

    /// <summary>Folders named with <paramref name="prefix"/> in <paramref name="parent"/>;
    /// <paramref name="olderRoot"/> is the folder v1.14.3 and older kept them under, swept too.</summary>
    public ProcessTempFolders(string parent, string prefix, string olderRoot)
    {
        _parent = parent;
        _prefix = prefix;
        _olderRoot = olderRoot;
    }

    /// <summary>Makes a new scope and returns its path. Throws <see cref="IOException"/> or
    /// <see cref="UnauthorizedAccessException"/>.</summary>
    public string CreateScope()
    {
        string folder = TempOwner.NewPrivateFolder(_parent, _prefix);
        lock (_gate)
            _made.Add(folder);
        return folder;
    }

    /// <summary>Deletes one scope. Best-effort: a file still open in the app that previews it blocks it,
    /// and a later sweep retries.</summary>
    public void DeleteScope(string folder)
    {
        lock (_gate)
        {
            if (TempOwner.TryRemove(folder))
                _made.Remove(folder);
        }
    }

    /// <summary>Deletes every scope this process made. Best-effort, never throws.</summary>
    public void DeleteOwn()
    {
        lock (_gate)
            _made.RemoveAll(TempOwner.TryRemove);
    }

    /// <summary>Deletes the scopes of processes that no longer run. Best-effort.</summary>
    public void SweepStale()
    {
        TempOwner.SweepStaleInTemp(_parent, _prefix, UnownedMaxAge);
        TempOwner.SweepProcessFoldersInTemp(_olderRoot);
    }
}
