using System.IO.Compression;

namespace Archiver.Core.Models;

public sealed record ArchiveOptions
{
    public IReadOnlyList<string> SourcePaths { get; init; } = [];

    /// <summary>
    /// T-F414: for each of <see cref="SourcePaths"/>, in the same order, how many of the last parts
    /// of its path name it in the archive: 1 is its own name, 2 keeps its parent folder
    /// (<c>C:\w\dir\sub</c> becomes <c>dir/sub/...</c>, 7-Zip's path as typed). Null names every
    /// source after itself. A count the path cannot give, or one source landing inside another's
    /// name, fails the call before anything is written.
    /// </summary>
    public IReadOnlyList<int>? SourceNameParts { get; init; }

    /// <summary>
    /// T-F410: asked for each entry with its name in the archive ('/' between parts, no trailing
    /// one) and whether it is a folder; false leaves a file out, or a folder with all it holds,
    /// a source itself included (7-Zip's <c>a -x</c>). Nothing is reported for it. Null keeps all.
    /// A source renamed for a clash (T-F30, T-F171) is asked about by its name before the rename.
    /// </summary>
    public Func<string, bool, bool>? EntryFilter { get; init; }

    public string DestinationFolder { get; init; } = string.Empty;
    /// <summary>Null auto-names the archive from <see cref="SourcePaths"/> (see ArchiveNaming.ResolveSingleArchiveName).</summary>
    public string? ArchiveName { get; init; }

    /// <summary>
    /// T-F221: a single archive's whole file name, used as given with no extension added (7-Zip's
    /// rule for a name the user typed); overrides <see cref="ArchiveName"/>. Null names it from
    /// ArchiveName plus the format's extension. Ignored by <see cref="ArchiveMode.SeparateArchives"/>.
    /// </summary>
    public string? ExactFileName { get; init; }
    public ArchiveMode Mode { get; init; } = ArchiveMode.SingleArchive;
    public ConflictBehavior OnConflict { get; init; } = ConflictBehavior.Skip;
    public bool OpenDestinationFolder { get; init; } = false;
    public CompressionLevel CompressionLevel { get; init; } = CompressionLevel.Optimal;
    public ArchiveContainerFormat Format { get; init; } = ArchiveContainerFormat.Zip;

    /// <summary>
    /// T-F342: the compression method of a <see cref="ArchiveContainerFormat.SevenZip"/> archive;
    /// other formats ignore it. <see cref="CompressionLevel"/> sets its level (Fastest 1, Optimal 6,
    /// SmallestSize 9); NoCompression stores, whatever the method.
    /// </summary>
    public SevenZipMethod SevenZipMethod { get; init; } = SevenZipMethod.Lzma2;

    /// <summary>
    /// T-F411: at most this many files are compressed at once by the ZIP engine (7-Zip's -mmt),
    /// up to 16; 0 or less follows the core count. The archive's bytes do not depend on it. T-F565:
    /// also the most threads tar.exe compresses xz and zstd with (CompressionThreads, which bounds
    /// them by memory too); xz and zstd written on one thread have other bytes than on more.
    /// </summary>
    public int MaxThreads { get; init; }

    /// <summary>
    /// T-F618: the most memory this creation takes, Pakko and its writer together; 0 or less is the
    /// default, 1 GiB (the user's choice, 2026-12-17). A larger value is the user lifting it (the
    /// wizard, or 7-Zip's -mmemuse), never above the machine's budget; the writer's job limit follows it.
    /// </summary>
    public long MemoryLimitBytes { get; init; }

    /// <summary>
    /// T-F411: the archive takes the newest modification time among the files and folders it
    /// holds, as read from disk (7-Zip's -stl), instead of the time it was written. A time that
    /// cannot be set leaves the written one. Ignored by <see cref="ArchiveMode.SeparateArchives"/>.
    /// </summary>
    public bool SetArchiveTimeFromNewestEntry { get; init; }

    /// <summary>
    /// T-F411: the ZIP engine also reads a file another program holds open for writing (7-Zip's
    /// -ssw); without it such a file is an error, as in 7-Zip. Each entry's size and CRC come from
    /// the bytes read, so the archive stays consistent; a stored entry read twice fails the
    /// archive if the file changed in between. tar.exe reads such files without being asked.
    /// </summary>
    public bool ReadFilesOpenForWriting { get; init; }

    /// <summary>
    /// T-F411: a source file the ZIP engine cannot read fails its whole archive, which is then not
    /// written - an existing one it would replace stays as it was (7-Zip's -sse). Without it such a
    /// file is an error and the rest is archived. tar.exe already writes no archive when it cannot
    /// read a file (measured), so the tar-family formats and 7z behave this way regardless.
    /// </summary>
    public bool StopOnUnreadableSource { get; init; }

    /// <summary>
    /// T-F06: invoked once per conflicting destination path when <see cref="OnConflict"/> is
    /// <see cref="ConflictBehavior.Ask"/>. Null (e.g. Archiver.Shell, or a test that doesn't wire
    /// it) falls back to Skip — see ConflictResolver.
    /// </summary>
    public Func<ConflictInfo, Task<ConflictDecision>>? ResolveConflictAsync { get; init; }

    /// <summary>
    /// T-F193: when set, the ZIP is password-protected with WinZip AES-256 (AE-2) — every file
    /// entry, never directory entries. Invoked once per call, before any destination conflict is
    /// resolved, with <see cref="PasswordPurpose.Encrypt"/>. A cancelled (null), empty, non-ASCII
    /// or longer-than-99-character answer fails the call without creating anything (7-Zip's own
    /// creation rule — it cannot open anything else). Tar-family formats and 7z have no encrypting
    /// writer: setting this for them is an error, never a silently unencrypted archive.
    /// </summary>
    public Func<PasswordPromptInfo, Task<PasswordDecision>>? ResolvePasswordAsync { get; init; }

    /// <summary>
    /// T-F275: PAR2 recovery data written next to each created archive, as a percent of its
    /// slices (1-100); 0 writes none. It is computed over the finished archive's bytes, so an
    /// encrypted ZIP is protected as ciphertext. Refused under the DisableRecoveryData policy.
    /// </summary>
    public int RecoveryPercent { get; init; }

    /// <summary>
    /// T-F578: pauses the run where ZIP moves bytes (reading sources, compressing, writing the
    /// archive); null: no pause. Other formats and the PAR2 step do not await it, and their progress
    /// reports <see cref="ProgressReport.CanPause"/> false.
    /// </summary>
    public PauseGate? Pause { get; init; }

    /// <summary>
    /// T-F606: the archive is written into this stream once, from start to end (a pipe), instead of
    /// a file in <see cref="DestinationFolder"/>: no temp file, no commit, no conflict. Only for the
    /// options <see cref="Interfaces.IArchiveCreationRouter.WritesToStreamAsync"/> accepts; others
    /// are an error. A run that fails part way leaves the stream without a central directory. The
    /// caller owns the stream.
    /// </summary>
    public Stream? OutputStream { get; init; }

    /// <summary>
    /// T-F603: each archive is tested, as Test archive tests it, before it is put in place; one that
    /// fails is not kept, and an archive it would replace stays. Honoured by
    /// <see cref="Interfaces.IArchiveCreationRouter"/>, as <see cref="RecoveryPercent"/> is; Group
    /// Policy TestCreatedArchives turns it on for every run. Refused with <see cref="OutputStream"/>.
    /// </summary>
    public bool TestArchive { get; init; }

    /// <summary>T-F603: the router's test of a written temporary archive, run just before its commit;
    /// null when nothing is tested.</summary>
    internal ArchiveTest? TestBeforeCommit { get; init; }

    /// <summary>T-F603, tests: called with the temporary archive's path once it is written, before it is tested.</summary>
    internal Action<string>? AfterWrittenBeforeTest { get; init; }
}

/// <summary>T-F603: tests the temporary archive at <paramref name="tempPath"/>, to be committed as
/// <paramref name="destPath"/> and written with <paramref name="password"/> (null: none); throws an
/// <see cref="IOException"/> naming why it failed.</summary>
internal delegate Task ArchiveTest(string tempPath, string destPath, string? password, CancellationToken cancellationToken);

/// <summary>Whether multiple source items produce one archive or one archive each.</summary>
public enum ArchiveMode
{
    /// <summary>All sources go into a single archive.</summary>
    SingleArchive,

    /// <summary>Each source item gets its own archive.</summary>
    SeparateArchives
}

/// <summary>How a destination conflict is resolved.</summary>
public enum ConflictBehavior
{
    /// <summary>Overwrite the existing item.</summary>
    Overwrite,

    /// <summary>Leave the existing item untouched.</summary>
    Skip,

    /// <summary>
    /// On extraction: renames per-file inside a merged existing folder — this does NOT mean
    /// "always create a fresh whole folder." For shell-only "always fresh" behavior, use
    /// ExtractOptions.SeparateFolderName instead.
    /// </summary>
    Rename,

    /// <summary>Ask the caller via <see cref="ArchiveOptions.ResolveConflictAsync"/>/ExtractOptions.ResolveConflictAsync.</summary>
    Ask,

    /// <summary>
    /// T-F411, on extraction only (7-Zip's -aot): the file already there is renamed, numbered as
    /// <see cref="Rename"/> numbers, and the extracted one takes its name. Done in the commit, one
    /// file at a time: a file that cannot be moved in leaves the existing one under its own name.
    /// Two entries of one archive with the same name: the later one is renamed itself, as with
    /// <see cref="Rename"/>. On archive creation it is treated as <see cref="Rename"/>.
    /// </summary>
    RenameExisting,
}
