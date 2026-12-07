namespace Archiver.Core.Services.Zip;

internal enum FileWorkKind { File, DirectoryPlaceholder }

/// <summary>
/// One unit of work produced by <see cref="WorkItemEnumerator"/> in the exact deterministic
/// order (T-F31/T-F32) the final ZIP's entries must be written in. For a
/// <see cref="FileWorkKind.DirectoryPlaceholder"/> (T-F66 empty-folder entries) <see cref="SourcePath"/>
/// is the folder, never read: only an error about its name names it (T-F584).
/// </summary>
internal readonly record struct FileWorkItem(
    string SourcePath,
    string EntryName,
    FileWorkKind Kind,
    long FileSize,
    DateTime LastWriteTime);
