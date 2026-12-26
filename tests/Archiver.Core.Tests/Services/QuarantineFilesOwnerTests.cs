using System.Text.RegularExpressions;
using FluentAssertions;

namespace Archiver.Core.Tests.Services;

// T-F463: every disk call that reaches a name tar.exe wrote in the quarantine goes through
// Archiver.Core.Services.Sandbox.QuarantineFiles, which asks for it by its literal name (\\?\).
// Asked for without the prefix, or normalized by Path.GetFullPath/GetRelativePath, "d " is "d" and
// "a.txt." is "a.txt": T-F460 fixed eight such calls and #169's review found two more, one a false
// Clean. Every other disk call in the files that handle the quarantine is listed below with why it
// never sees a tar.exe-written name, and counted: one more of the same text is a new call to judge.
public sealed partial class QuarantineFilesOwnerTests
{
    private static readonly string RepoRoot = FindRepoRoot();
    private static readonly string ServicesDir = Path.Combine(RepoRoot, "src", "Archiver.Core", "Services");
    private const string Owner = "Sandbox/QuarantineFiles.cs";
    private static readonly string[] QuarantineClasses = ["TarSandboxedService", "AntivirusScanService"];

    private static readonly (string File, string Call, int Count, string Why)[] Allowed =
    [
        ("TarSandboxedService.cs", "Directory.Exists(options.DestinationFolder)", 1, "the destination, a path Pakko chose"),
        ("TarSandboxedService.cs", "Directory.CreateDirectory(destDir)", 1, "the destination, a path Pakko chose"),
        ("TarSandboxedService.cs", "new FileInfo(archivePath)", 1, "the archive itself"),
        ("TarSandboxedService.cs", "Directory.Exists(actualDest)", 1, "the destination, a path Pakko chose"),
        ("TarSandboxedService.cs", "Path.GetRelativePath(actualDest, landedPath)", 1, "the destination, a path Pakko chose"),
        ("TarSandboxedService.cs", "Path.GetFullPath(Path.Combine(actualDest, relative))", 1, "the destination, a path Pakko chose"),
        ("Sandbox/TarExeReader.cs", "Path.GetRelativePath(plan.ActualDest, Path.GetFullPath(Path.Combine(plan.ActualDest, relative)))", 1, "the destination, a path Pakko chose"),
        ("Sandbox/TarExeReader.cs", "Path.GetFullPath(Path.Combine(plan.ActualDest, relative))", 1, "the destination, a path Pakko chose"),
        ("TarSandboxedService.cs", "Directory.CreateDirectory(Path.Combine(staging.Path, folder))", 1, "the staging folder, Pakko's names (T-F575)"),
        ("TarSandboxedService.cs", "Path.GetFullPath(Path.Combine(actualDest, folder))", 1, "the destination, a path Pakko chose (T-F575's claim)"),
        ("TarSandboxedService.cs", "Path.GetFullPath(Path.Combine(actualDest, relativePath))", 1, "the destination, a path Pakko chose; the trim it makes is detected right after (trimmedHere)"),
        ("TarSandboxedService.cs", "Directory.CreateDirectory(Path.GetDirectoryName(stagedFilePath)!)", 1, "the staging folder, Pakko's names"),
        ("TarSandboxedService.cs", "File.Exists(stagedFilePath)", 1, "the staging folder, Pakko's names (T-F655)"),
        ("TarSandboxedService.cs", "File.Exists(archivePath)", 1, "the archive itself"),
        ("TarSandboxedService.cs", "Directory.CreateDirectory(Path.GetDirectoryName(stagedPath)!)", 2, "the staging folder, Pakko's names (T-F655); and creation's staging folder, Pakko's name"),
        ("TarSandboxedService.cs", "File.Delete(stagedPath)", 1, "an earlier copy this archive staged, by the registry's word (T-F655)"),
        ("TarSandboxedService.cs", "new FileStream(stagedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 0, FileOptions.SequentialScan)", 1, "the staging folder: .NET's file, new, where the commit takes it (T-F655)"),
        ("TarSandboxedService.cs", "ArchiveEntrySecurity.MarkAndSetTime(file, file.Name, listed.ModifiedUtc, plan.Motw, context.MotwMode)", 1, "the staging folder: the file .NET just wrote there (T-F655)"),
        ("TarSandboxedService.cs", "ArchiveEntrySecurity.TryMarkKeepingTime(run.Plan.Motw, stagedFilePath, run.Context.MotwMode)", 1, "the staging folder, under the destination name already checked for a trim (trimmedHere)"),
        ("TarSandboxedService.cs", "QuarantineAcl.CarriesSandboxSecurity(stagedFilePath)", 1, "the staging folder, under the destination name already checked for a trim (trimmedHere)"),
        ("TarSandboxedService.cs", "QuarantineAcl.InheritFromParent(stagedFilePath)", 1, "the staging folder, under the destination name already checked for a trim (trimmedHere)"),
        ("TarSandboxedService.cs", "ArchiveEntrySecurity.IsReparsePoint(sourcePath)", 1, "a source the user chose (creation)"),
        ("TarSandboxedService.cs", "File.Exists(destPath)", 2, "the archive being created"),
        ("TarSandboxedService.cs", "Directory.Exists(path)", 2, "a source the user chose (creation)"),
        ("TarSandboxedService.cs", "File.Exists(sourcePath)", 2, "a source the user chose (creation)"),
        ("TarSandboxedService.cs", "Directory.Exists(sourcePath)", 3, "a source the user chose (creation)"),
        ("TarSandboxedService.cs", "File.Exists(tempPath)", 1, "the archive being created, in its temp name"),
        ("TarSandboxedService.cs", "Directory.Exists(collisionStagingDir)", 1, "creation's staging folder, Pakko's name"),
        ("TarSandboxedService.cs", "File.WriteAllBytes(excludeListPath, TarCommandLineEncoding.EncodeLines(excludePatterns))", 1, "creation's exclude list, Pakko's name"),
        ("TarSandboxedService.cs", "File.Exists(path)", 2, "a source the user chose (creation); and a best-effort delete of creation's own temp file"),
        ("TarSandboxedService.cs", "Directory.Delete(junction, recursive: false)", 1, "creation's staging junction, Pakko's name"),
        ("TarSandboxedService.cs", "Directory.Delete(stagingDir, recursive: true)", 1, "creation's staging folder, Pakko's name"),
        ("TarSandboxedService.cs", "File.Delete(path)", 1, "creation's own temp file"),
        ("TarSandboxedService.cs", "Path.GetFullPath(sourcePath)", 1, "a source the user chose (creation)"),
        ("TarSandboxedService.cs", "Directory.Exists", 1, "a method group over the sources the user chose (creation)"),
        ("TarSandboxedService.cs", "Directory.Exists(fullSource)", 2, "a source the user chose (creation)"),
        ("TarSandboxedService.cs", "new DirectoryInfo(root)", 1, "a source the user chose (creation) (a drive root)"),
        ("TarSandboxedService.cs", "Path.GetFullPath(path)", 1, "a source the user chose (creation)"),
        ("TarSandboxedService.cs", "FileCopy.Copy(fullSource, stagedPath, overwrite: false, cancellationToken)", 1, "a source the user chose (creation); whether a source named \"a.txt \" survives this is open (docs/TASKS.md, T-F463 note)"),
        ("TarSandboxedService.cs", "File.GetAttributes(path)", 1, "a source the user chose (creation) (size estimate)"),
        ("TarSandboxedService.cs", "new FileInfo(path)", 1, "a source the user chose (creation) (size estimate)"),
        ("AntivirusScanService.cs", "File.OpenRead(archivePath)", 1, "the archive itself"),
        ("Sandbox/SandboxedProcessLauncher.cs", "new FileStream(stdOutRead, FileAccess.Read)", 1, "a handle, not a path"),
        ("Sandbox/SandboxedProcessLauncher.cs", "new FileStream(stdErrRead, FileAccess.Read)", 1, "a handle, not a path"),
        ("Sandbox/SandboxedProcessLauncher.cs", "new(stdInWrite, FileAccess.Write, bufferSize: 0)", 1, "a handle, not a path"),
        ("TarSandboxedService.HelperCreation.cs", "Path.GetFullPath(sourcePath)", 1, "a source the user chose (creation, T-F576)"),
        ("TarSandboxedService.HelperCreation.cs", "Path.GetFullPath(path)", 1, "this run's own paths: the work root and the destination (T-F576)"),
        ("TarSandboxedService.HelperCreation.cs", "Directory.Exists(Root)", 1, "a source the user chose, gone since the walk (creation, T-F390, T-F576)"),
        ("TarSandboxedService.HelperCreation.cs", "File.Exists(Root)", 1, "a source the user chose, gone since the walk (creation, T-F390, T-F576)"),
        ("Sandbox/AppContainerProfile.cs", "Directory.Delete(temp)", 1, "a new sandbox profile's empty temporary folder, replaced by the 7z spool's link (T-F576)"),
        ("Sandbox/AppContainerProfile.cs", "Path.GetFullPath(folder)", 1, "the 7z spool in the work root, a Pakko-named folder (T-F576)"),
        ("Sandbox/AppContainerProfile.cs", "new DirectoryInfo(TempFolderOf(profileName))", 1, "a sandbox profile's temporary folder; only its link is removed (T-F576)"),
        ("Sandbox/TarSandboxScope.cs", "QuarantineAcl.GrantModify(folder, _sid)", 1, "the 7z writer's spool, a Pakko-named folder in the work root (T-F576)"),
        ("TarSandboxedService.HelperCreation.cs", "Directory.Exists(fullSource)", 1, "a source the user chose (creation, T-F576)"),
        ("TarSandboxedService.HelperCreation.cs", "File.GetLastWriteTimeUtc(source.Root)", 1, "a source file the user chose, its time in the archive (T-F576)"),
        ("Sandbox/HelperWriter.cs", "new FileStream(archivePath, FileMode.CreateNew, FileAccess.Write, FileShare.None)", 1, "the archive being created, in its temp name in the work root (T-F576)"),
        ("Sandbox/HelperWriter.cs", "new FileStream(path, FileMode.Open, FileAccess.Read, sourceShare, 1, FileOptions.SequentialScan)", 1, "a source file the user chose, fed to the helper (T-F576)"),
        ("Sandbox/HelperWriter.cs", "new($\"'{item.FilePath}' changed while it was being archived.\")", 1, "an exception, not the disk"),
        ("Sandbox/HelperDecompression.cs", "new FileStream(readEnd, FileAccess.Read, 1 << 16, isAsync: false)", 1, "the read end of the pipe the helper decompresses into, no path (T-F622)"),
        ("Sandbox/HelperDecompression.cs", "new(text, inner)", 1, "an exception, not the disk"),
        ("Sandbox/SevenZipStreamWriter.cs", "new FileStream(archivePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16)", 1, "the archive being created, in its temp name in the work root (T-F616)"),
        ("Sandbox/FirstPassCopy.cs", "new FileStream(root.NewFile(\"tar\", \"\"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 0, FileOptions.DeleteOnClose)", 1, "the decompressed tar kept for the second pass, a Pakko-named file in the work root, deleted on close (T-F656)"),
        ("Sandbox/HelperBzip2Chunks.cs", "new FileStream(_newChunkFile(), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose)", 1, "one bzip2 chunk the helper writes, a Pakko-named file in the work root, deleted on close (T-F624)"),
        ("Sandbox/SevenZipStreamWriter.cs", "new(0, 0, 0)", 1, "an empty LZMA2 result, not the disk (T-F616)"),
        ("Sandbox/SevenZipStreamWriter.cs", "File.Delete(spooled)", 1, "the helper's xz, the plain header and its xz in the 7z spool, Pakko-named files in the work root (T-F616, T-F629)"),
        ("Sandbox/SevenZipStreamWriter.cs", "new FileStream(headerPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16)", 1, "the plain 7z header in the spool, a Pakko-named file in the work root (T-F629)"),
        ("Sandbox/SevenZipStreamWriter.cs", "new FileStream(headerPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1)", 1, "the plain 7z header read back to feed the helper (T-F629)"),
        ("Sandbox/XzLzma2Reader.cs", "File.OpenHandle(xzPath, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.SequentialScan)", 1, "the helper's xz in the 7z spool, a Pakko-named file in the work root (T-F616)"),
        ("Sandbox/XzLzma2Reader.cs", "new(\"The archive helper's xz stream is not what Pakko asked for: \" + what + \".\")", 1, "an exception, not the disk"),
        ("Sandbox/HelperWriterProbe.cs", "File.Delete(archive)", 1, "the writer probe's tar, a Pakko-named file in the temp folder (T-F576)"),
        ("Sandbox/TarSandboxScope.cs", "QuarantineAcl.CreatePrivateFolder(SandboxParentDirectory)", 1, "the sandbox parent folder, Pakko's name, private (T-F628)"),
        ("Sandbox/TarSandboxScope.cs", "Directory.Exists(SandboxParentDirectory)", 1, "the sandbox parent folder, Pakko's name (T-F628)"),
        ("Sandbox/TarSandboxScope.cs", "QuarantineAcl.MakePrivateIfTrusted(SandboxParentDirectory)", 1, "the sandbox parent folder an older Pakko made, given the private DACL (T-F628)"),
        ("Sandbox/QuarantineLocation.cs", "Path.GetFullPath(destination)", 1, "the destination, a path Pakko chose (T-F524)"),
        ("Sandbox/QuarantineLocation.cs", "Directory.Exists(folder)", 1, "the destination's folders, a path Pakko chose (T-F524)"),
        ("Sandbox/QuarantineLocation.cs", "new(() => PathIdentity.VolumeOf(Path.GetTempPath())?.VolumeRoot is { } temp && PathIdentity.VolumeOf(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))?.VolumeRoot is { } profile ? [temp, profile] : null)", 1, "the volumes of %TEMP% and the profile, asked once (T-F524)"),
        ("Sandbox/TarSandboxScope.cs", "QuarantineAcl.CreatePrivateFolder(root)", 2, "a quarantine root next to the destination (T-F524) or under %TEMP% (T-F628), Pakko's name"),
        ("Sandbox/TarSandboxScope.cs", "new DirectoryInfo(root)", 1, "a quarantine root next to the destination, Pakko's name (T-F524)"),
        ("Sandbox/TarSandboxScope.cs", "Directory.Exists(HelperRoot)", 1, "the helper's folder under %TEMP%, Pakko's name (T-F524, T-F546)"),
        ("Sandbox/TarSandboxScope.cs", "Directory.Delete(HelperRoot, recursive: true)", 1, "the helper's folder under %TEMP%, Pakko's name (T-F524, T-F546)"),
        ("Sandbox/TarSandboxScope.cs", "QuarantineAcl.GrantTraverseListReadAttributes(quarantineRoot, sid)", 1, "a Pakko-named folder or file at the quarantine root"),
        ("Sandbox/TarSandboxScope.cs", "QuarantineAcl.GrantModify(outDir, sid)", 1, "a Pakko-named folder or file at the quarantine root"),
        ("Sandbox/TarSandboxScope.cs", "QuarantineAcl.GrantModify(firstDir, _sid)", 1, "a Pakko-named folder or file at the quarantine root"),
        ("Sandbox/TarSandboxScope.cs", "QuarantineAcl.GrantReadExecute(folder, _sid)", 3, "a Pakko-named folder or file at the quarantine root"),
        ("Sandbox/TarSandboxScope.cs", "new(SweepStaleProfiles, LazyThreadSafetyMode.PublicationOnly)", 1, "the registry's AppContainer profiles (T-F523), not a path"),
        ("Sandbox/TarSandboxScope.cs", "QuarantineAcl.Revoke(folder, _sid)", 1, "a Pakko-named folder at the quarantine root; Windows takes the inherited entry off what is below it (T-F474)"),
        ("Sandbox/TarSandboxScope.cs", "Directory.CreateDirectory(outDir)", 2, "a Pakko-named folder or file at the quarantine root (the second: T-F526's move to %TEMP%)"),
        ("Sandbox/TarSandboxScope.cs", "QuarantineAcl.GrantTraverseListReadAttributes(root, _sid)", 1, "a quarantine root under %TEMP%, Pakko's name (T-F526)"),
        ("Sandbox/TarSandboxScope.cs", "QuarantineAcl.GrantModify(outDir, _sid)", 1, "a Pakko-named folder at the quarantine root (T-F526)"),
        ("Sandbox/QuarantineAcl.cs", "new($\"{Marshal.GetPInvokeErrorMessage(error)} : '{path}'\", unchecked((int)0x80070000) | error)", 1, "an exception, not the disk"),
        ("Sandbox/TarSandboxScope.cs", "Directory.Delete(quarantineRoot, recursive: true)", 1, "the quarantine root; .NET deletes names such as \"d \" and \"a.txt.\" below it (measured)"),
        ("Sandbox/TarSandboxScope.cs", "new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read)", 1, "the archive itself"),
        ("Sandbox/TarSandboxScope.cs", "Directory.CreateDirectory(firstDir)", 1, "a Pakko-named folder or file at the quarantine root"),
        ("Sandbox/TarSandboxScope.cs", "Directory.CreateDirectory(folder)", 3, "a Pakko-named folder or file at the quarantine root"),
        ("Sandbox/TarSandboxScope.cs", "File.WriteAllBytes(Path.Combine(QuarantineRoot, relativePath), TarCommandLineEncoding.EncodeLines(lines, CommandLinePage))", 1, "a Pakko-named folder or file at the quarantine root"),
        ("Sandbox/TarSandboxScope.cs", "new FileStream(ReopenArchive(), FileAccess.Read)", 2, "a handle, not a path (the archive)"),
        ("Sandbox/TarSandboxScope.cs", "File.WriteAllBytesAsync(Path.Combine(QuarantineRoot, relative), SelectionBytes(selection), cancellationToken)", 1, "a Pakko-named folder or file at the quarantine root"),
        ("Sandbox/TarSandboxScope.cs", "new FileStream(helper, FileMode.Open, FileAccess.Read, FileShare.Read)", 1, "the archive helper's copy in bin, a Pakko-named file, held from its hash to the helper's end"),
        ("Sandbox/TarSandboxScope.cs", "File.WriteAllBytes(copy, bytes)", 1, "the archive helper's copy in bin, a Pakko-named file"),
        ("Sandbox/TarSandboxScope.cs", "File.ReadAllBytes(helperSource)", 1, "the archive helper beside Pakko's own binaries, not the quarantine"),
        ("Sandbox/ArchiveintGate.cs", "File.Exists(_helperPath)", 1, "the archive helper beside Pakko's own binaries, not the quarantine"),
        ("Sandbox/ArchiveintGate.cs", "File.Exists(ArchiveintPath)", 1, "a system DLL, not the quarantine"),
        ("Sandbox/ArchiveintGate.cs", "new(NativeMachineOfThisProcess, PeMachineOf, TarSignatureVerifier.Verify)", 1, "the gate's host checks, a record of three delegates; nothing is opened here"),
        ("Sandbox/ArchiveintGate.cs", "new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)", 1, "the archive helper beside Pakko's own binaries, its PE header (T-F562), not the quarantine"),
        ("Sandbox/ArchiveintGate.cs", "File.WriteAllBytesAsync(archive, new byte[1024], cancellationToken)", 1, "the probe's empty tar, a Pakko-named file in the temp folder"),
        ("Sandbox/ArchiveintGate.cs", "File.Delete(archive)", 1, "the probe's empty tar, a Pakko-named file in the temp folder"),
        ("Sandbox/ArchiveHelperOutput.cs", "new(what)", 1, "an exception, not the disk"),
        ("Sandbox/TarSignatureVerifier.cs", "File.OpenHandle(filePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete)", 1, "tar.exe and its DLLs"),
        ("Sandbox/TarExeReader.cs", "new(allNames.Where(n => n.EndsWith('/')).Select(n => EntryDiskName.AsPakkoWrites(n.TrimEnd('/'))), StringComparer.OrdinalIgnoreCase)", 1, "a HashSet of entry names, not the disk"),
        ("Sandbox/TarExeReader.cs", "new(fileEntries.Where(e => which(e.Name)).Select(e => EntryDiskName.AsTarExeWrites(EntryDiskName.StripLeadingDotSlash(e.Name))), StringComparer.OrdinalIgnoreCase)", 1, "a HashSet of entry names, not the disk"),
        ("TarSandboxedService.cs", "new(ownPaths.Select(path => SubstDrive.Resolve(Path.GetFullPath(path))), StringComparer.OrdinalIgnoreCase)", 1, "a HashSet of sources the user chose (creation), not the disk"),
        ("Sandbox/ProcessEnvironmentBlock.cs", "new((string)variable.Key, (string?)variable.Value ?? \"\")", 1, "an environment variable pair, not the disk"),
        ("Sandbox/SandboxedProcessLauncher.cs", "new(-1)", 1, "a pseudo-handle, not a path"),
        ("Sandbox/TarNames.cs", "new(TarNameTrust.Faithful, null)", 1, "a verdict value, not the disk"),
        ("Sandbox/TarSignatureVerifier.cs", "new(\"00AAC56B-CD44-11D0-8CC2-00C04FC295EE\")", 1, "a Guid, not the disk"),
        ("Sandbox/TarSignatureVerifier.cs", "new(\"F750E6C3-38EE-11D1-85E5-00C04FC295EE\")", 1, "a Guid, not the disk"),
        ("Sandbox/TarSignatureVerifier.cs", "new(-1)", 1, "a handle value, not a path"),
        ("Sandbox/JobWriteLimit.cs", "new(job, declaredBytes, stdErrRead)", 1, "the write limit of a tar.exe run (T-F561), not the disk"),
        ("Sandbox/DotNetTarReader.cs", "new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.SequentialScan)", 1, "the archive itself, held against writes for the session (T-F579)"),
        ("Sandbox/DotNetTarReader.cs", "new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.SequentialScan)", 1, "out\\<index>, a Pakko-named file in .NET's work folder for the antivirus scan: no name from the archive (T-F579)"),
    ];

    [Fact]
    public void DiskCalls_OutsideTheOwner_AreOnlyTheListedOnes()
    {
        var found = new Dictionary<(string File, string Call), int>();
        foreach (string file in ScannedFiles())
            foreach (string call in Calls(Code(file)))
                found[(file, call)] = found.GetValueOrDefault((file, call)) + 1;
        Dictionary<(string File, string Call), int> allowed = Allowed.ToDictionary(a => (a.File, a.Call), a => a.Count);

        string[] unlisted = [.. found.Where(f => f.Value > allowed.GetValueOrDefault(f.Key))
            .Select(f => $"{f.Key.File}: {f.Key.Call} x{f.Value}")];
        string[] stale = [.. allowed.Where(a => a.Value > found.GetValueOrDefault(a.Key))
            .Select(a => $"{a.Key.File}: {a.Key.Call} x{a.Value}")];

        string.Join(Environment.NewLine, unlisted).Should().BeEmpty("a quarantine path goes through Sandbox/QuarantineFiles (docs/DECISIONS.md, T-F463); any other disk call is listed here with why");
        string.Join(Environment.NewLine, stale).Should().BeEmpty("a listed call that is gone leaves room for a new one with the same text");
    }

    [Fact]
    public void LongPathPrefix_IsSpelledOnlyByTheOwner()
    {
        string[] offenders = [.. ScannedFiles().SelectMany(file => Code(file).Split('\n')
            .Where(line => LiteralCall().IsMatch(line) || LongPathPrefix().IsMatch(line) || line.Contains(@"""\\\\?\\", StringComparison.Ordinal))
            .Select(line => $"{file}: {line.Trim()}"))];

        string.Join(Environment.NewLine, offenders).Should().BeEmpty("only Sandbox/QuarantineFiles adds the long-path prefix (T-F463)");
    }

    [Fact]
    public void Scan_SeesTheOwner()
    {
        // Guards the scan itself: if the owner's own calls stop matching, the tests above pass vacuously.
        Calls(Code(Owner)).Should().Contain(call => call.StartsWith("Directory.", StringComparison.Ordinal));
        Calls(Code(Owner)).Should().Contain(call => call.StartsWith("File.", StringComparison.Ordinal));
        Code(Owner).Should().Contain(@"@""\\?\");
        TopLevelFiles().Should().BeEquivalentTo(["TarSandboxedService.cs", "TarSandboxedService.HelperCreation.cs", "AntivirusScanService.cs"]);
    }

    [Fact]
    public void Scan_CoversEveryFileThatReachesTheQuarantine()
    {
        string[] scanned = [.. ScannedFiles().Append(Owner)];
        string[] reaching = [.. Directory.EnumerateFiles(ServicesDir, "*.cs", SearchOption.AllDirectories)
            .Where(f => QuarantineUser().IsMatch(File.ReadAllText(f)))
            .Select(f => Path.GetRelativePath(ServicesDir, f).Replace(Path.DirectorySeparatorChar, '/'))];

        reaching.Should().BeSubsetOf(scanned, "a file that uses QuarantineFiles or TarSandboxScope can reach a quarantine path");
    }

    // Every Services file that declares a part of a class handling the quarantine, so a split into
    // partial files or a move does not take code out of the scan.
    private static IEnumerable<string> TopLevelFiles() =>
        Directory.EnumerateFiles(ServicesDir, "*.cs")
            .Where(f => QuarantineClasses.Any(c => Regex.IsMatch(File.ReadAllText(f), $@"\bclass\s+{c}\b")))
            .Select(Path.GetFileName)
            .OfType<string>();

    private static IEnumerable<string> ScannedFiles() =>
        TopLevelFiles()
            .Concat(Directory.EnumerateFiles(Path.Combine(ServicesDir, "Sandbox"), "*.cs").Select(f => "Sandbox/" + Path.GetFileName(f)))
            .Where(f => f != Owner);

    // The file without its comment lines, so a remark about Directory.EnumerateFiles is not a call.
    private static string Code(string file) =>
        string.Join('\n', File.ReadAllLines(Path.Combine(ServicesDir, file.Replace('/', Path.DirectorySeparatorChar)))
            .Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal)));

    // Each call from its name to its closing parenthesis, joined across lines, spaces collapsed; a
    // method group as it is.
    private static IEnumerable<string> Calls(string code)
    {
        foreach (Match match in DiskCall().Matches(code))
        {
            if (!match.Value.EndsWith('('))
            {
                yield return match.Value;
                continue;
            }
            int depth = 1;
            int end = match.Index + match.Length;
            while (end < code.Length && depth > 0)
            {
                depth += code[end] switch { '(' => 1, ')' => -1, _ => 0 };
                end++;
            }
            string call = Spaces().Replace(code[match.Index..end], " ");
            yield return call.Replace("( ", "(", StringComparison.Ordinal).Replace(" )", ")", StringComparison.Ordinal);
        }
    }

    // A call; a method group (.Any(Directory.Exists)), which has no parenthesis of its own; an explicit
    // construction of a FileInfo, DirectoryInfo or FileStream; every target-typed construction with
    // arguments, since its type is not in the text (as a ternary branch, a lambda body, an argument);
    // Path's normalizing calls; the Core helpers that touch a path on disk themselves (T-F463 review: a quarantine path handed to one is as unguarded as a direct call).
    [GeneratedRegex(@"\b(?:Directory|File|FileCopy)\.\w+\(|\b(?:Directory|File)\.(?>\w+)(?!\s*\()|\bnew\s+(?:FileInfo|DirectoryInfo|FileStream)\(|\bnew\s*\((?!\s*\))|\bPath\.(?:GetRelativePath|GetFullPath|Exists)\(|\bArchiveEntrySecurity\.(?:IsReparsePoint(?:OrUnknown)?|TryPropagateMotw|TryMarkKeepingTime|TryWriteMotw|MarkAndSetTime)\(|\bQuarantineAcl\.\w+\(")]
    private static partial Regex DiskCall();

    // The prefix as a verbatim string, interpolated or not: @"\\?\", @$"\\?\", $@"\\?\".
    [GeneratedRegex(@"(?:@\$?|\$@)""\\\\\?\\")]
    private static partial Regex LongPathPrefix();

    [GeneratedRegex(@"\b(?:QuarantineFiles\.|TarSandboxScope\b)")]
    private static partial Regex QuarantineUser();

    [GeneratedRegex(@"\bLiteral\(")]
    private static partial Regex LiteralCall();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    private static string FindRepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "windows-archiver-wrapper.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found above " + AppContext.BaseDirectory);
    }
}
