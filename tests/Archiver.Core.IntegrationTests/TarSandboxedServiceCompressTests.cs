using System.IO.Compression;
using Archiver.Core.Models;
using Archiver.Core.Services;
using Archiver.Core.Tests.Helpers;
using FluentAssertions;

namespace Archiver.Core.IntegrationTests;

/// <summary>
/// T-F105: exercises TarSandboxedService.CompressAsync against the real system tar.exe.
/// Compression is deliberately unsandboxed (trusted local input, not an untrusted archive being
/// parsed — see SECURITY.md's tar.exe Trust Model), so unlike TarSandboxedServiceExtractTests
/// these tests don't need TarSandboxScope/AppContainer setup. Round-trips through the same
/// service's own ExtractAsync to verify content, matching T-F50's established "round-trip
/// through the real tar.exe" pattern rather than asserting on raw tar.exe output directly.
/// </summary>
[Collection("TarSandbox")]
public sealed class TarSandboxedServiceCompressTests : IDisposable
{
    // T-F162: System.Progress<T> posts its callback via SynchronizationContext/ThreadPool, which
    // races against this test's own assertions right after CompressAsync returns -- under a
    // CI runner's heavier ThreadPool contention (many other tests' subprocesses/tasks queued
    // ahead of it) that post can be delayed well past any bounded wait, not just a handful of
    // milliseconds. Reporting synchronously on the calling thread instead removes the race
    // entirely; matches the same-named helper already used this way across Archiver.Core.Tests
    // (e.g. TarSandboxedServiceProgressPollingTests).
    private sealed class SynchronousProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }

    private readonly TarSandboxedService _sut = new(new GroupPolicyOptions());

    // T-F579: tar.exe's code page decides these; .NET writes every name as UTF-8.
    private static readonly TarSandboxedService TarExe = new(new GroupPolicyOptions()) { InProcessWriting = false };
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private async Task<string> ExtractAndReadAsync(string archivePath, string relativeEntryPath)
    {
        string destDir = Path.Combine(_temp.Path, "extract-" + Path.GetRandomFileName());
        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archivePath],
            DestinationFolder = destDir,
            Mode = ExtractMode.SingleFolder,
        });
        result.Success.Should().BeTrue(because: string.Join("; ", result.Errors.Select(e => e.Message)));
        return File.ReadAllText(Path.Combine(destDir, relativeEntryPath));
    }

    // T-F528 opus review: naming the temporary archive makes the work root; in a folder where no
    // folder can be made, that failure escaped CompressAsync instead of becoming the run's error.
    [Integration]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task CompressAsync_DestinationWhereNoFolderCanBeMade_ReportsTheErrorAndDoesNotThrow()
    {
        string sourceDir = Path.Combine(_temp.Path, "src");
        Directory.CreateDirectory(sourceDir);
        File.WriteAllText(Path.Combine(sourceDir, "a.txt"), "a");
        var dest = new DirectoryInfo(Path.Combine(_temp.Path, "dest"));
        dest.Create();
        var deny = new System.Security.AccessControl.FileSystemAccessRule(
            System.Security.Principal.WindowsIdentity.GetCurrent().User!, System.Security.AccessControl.FileSystemRights.CreateDirectories,
            System.Security.AccessControl.InheritanceFlags.None, System.Security.AccessControl.PropagationFlags.None,
            System.Security.AccessControl.AccessControlType.Deny);
        System.Security.AccessControl.DirectorySecurity security = dest.GetAccessControl();
        security.AddAccessRule(deny);
        dest.SetAccessControl(security);
        ArchiveResult result;
        try
        {
            result = await _sut.CompressAsync(new ArchiveOptions
            {
                SourcePaths = [sourceDir],
                DestinationFolder = dest.FullName,
                ArchiveName = "out",
                Format = ArchiveContainerFormat.TarGz,
            });
        }
        finally
        {
            security = dest.GetAccessControl();
            security.RemoveAccessRule(deny);
            dest.SetAccessControl(security);
        }

        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.SourcePath.Should().EndWith("out.tar.gz");
        dest.GetFileSystemInfos().Should().BeEmpty();
    }

    // T-F169: mirrors ZipArchiveServiceArchiveTests.ArchiveAsync_CancelMidArchive_
    // NoUnhandledException's tolerant shape — CompressAsync is deliberately unsandboxed (see this
    // file's own doc comment), so unlike ExtractAsync's cancel test there's no AppContainer/
    // quarantine directory to check; the real leftover risk here is CompressToArchiveAsync's own
    // ".tmp" staging file (see TryDeleteBestEffort's OperationCanceledException branch).
    [Integration]
    public async Task CompressAsync_CancelMidCompression_NoUnhandledExceptionNoLeftoverTempFile()
    {
        string sourceDir = Path.Combine(_temp.Path, "src");
        Directory.CreateDirectory(sourceDir);
        for (int i = 1; i <= 20; i++)
            File.WriteAllText(Path.Combine(sourceDir, $"file{i}.txt"), new string('x', 64 * 1024));

        using var cts = new CancellationTokenSource();
        _ = Task.Delay(5).ContinueWith(_ => cts.Cancel());

        ArchiveResult? result = null;
        try
        {
            result = await _sut.CompressAsync(new ArchiveOptions
            {
                SourcePaths = [sourceDir],
                DestinationFolder = _temp.Path,
                ArchiveName = "cancel_test",
                Format = ArchiveContainerFormat.Tar,
            }, cancellationToken: cts.Token);
        }
        catch (OperationCanceledException)
        {
            // Expected when cancellation fires mid-operation.
        }

        result?.Errors.Should().BeEmpty();
        Directory.GetFiles(_temp.Path, "*.tmp").Should().BeEmpty();
    }

    // T-F321: two runs creating the same tar at once both found the name free, and the later commit
    // replaced the earlier archive. Whatever the timing, every archive a run reports holds its entries.
    [Integration]
    public async Task CompressAsync_TwoRunsCreateTheSameNameAtOnce_NeitherReportedArchiveIsLost()
    {
        string[] folders = ["first", "second"];
        foreach (string folder in folders)
        {
            Directory.CreateDirectory(Path.Combine(_temp.Path, folder));
            for (int i = 0; i < 200; i++)
                File.WriteAllText(Path.Combine(_temp.Path, folder, $"{folder}_{i}.txt"), folder);
        }

        ArchiveResult[] results = await Task.WhenAll(folders.Select(folder => Task.Run(() => _sut.CompressAsync(new ArchiveOptions
        {
            SourcePaths = [Path.Combine(_temp.Path, folder)],
            DestinationFolder = _temp.Path,
            ArchiveName = "same",
            Format = ArchiveContainerFormat.Tar,
            OnConflict = ConflictBehavior.Skip,
        }))));

        for (int run = 0; run < results.Length; run++)
        {
            foreach (string created in results[run].CreatedFiles)
            {
                using System.Diagnostics.Process tar = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(@"C:\Windows\System32\tar.exe")
                {
                    ArgumentList = { "-tf", created },
                    RedirectStandardOutput = true,
                })!;
                string listing = await tar.StandardOutput.ReadToEndAsync();
                await tar.WaitForExitAsync();
                listing.Should().Contain(folders[run] + "/",
                    because: $"run '{folders[run]}' reported {Path.GetFileName(created)} as its archive");
            }
        }
    }

    // T-F312: "<archive>.tmp" left by a killed run, or held by a sync client, failed every later run.
    [Integration]
    public async Task CompressAsync_OlderFixedTempNameHeld_StillCreatesArchiveNotHidden()
    {
        string srcFile = Path.Combine(_temp.Path, "a.txt");
        File.WriteAllText(srcFile, "content");
        string destPath = Path.Combine(_temp.Path, "held.tar");
        string olderTempPath = destPath + ".tmp";

        ArchiveResult result;
        using (new FileStream(olderTempPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            result = await _sut.CompressAsync(new ArchiveOptions
            {
                SourcePaths = [srcFile],
                DestinationFolder = _temp.Path,
                ArchiveName = "held",
                Format = ArchiveContainerFormat.Tar,
            });
        }

        result.Success.Should().BeTrue(because: string.Join("; ", result.Errors.Select(e => e.Message)));
        result.CreatedFiles.Should().Equal(destPath);
        File.Exists(olderTempPath).Should().BeTrue();
        (File.GetAttributes(destPath) & FileAttributes.Hidden).Should().Be((FileAttributes)0);
        Directory.GetFileSystemEntries(_temp.Path, ".pakko-*").Should().BeEmpty();
        (await ExtractAndReadAsync(destPath, "a.txt")).Should().Be("content");
    }

    // T-F312: Overwrite deleted the old archive first, which threw out of CompressAsync when another
    // process held it. The old archive now stays until the new one replaces it.
    [Integration]
    public async Task CompressAsync_OverwriteArchiveHeldThroughout_RecordsErrorKeepsOldArchive()
    {
        string srcFile = Path.Combine(_temp.Path, "a.txt");
        File.WriteAllText(srcFile, "content");
        string destPath = Path.Combine(_temp.Path, "held.tar");
        File.WriteAllText(destPath, "old archive");

        ArchiveResult result;
        using (new FileStream(destPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            result = await _sut.CompressAsync(new ArchiveOptions
            {
                SourcePaths = [srcFile],
                DestinationFolder = _temp.Path,
                ArchiveName = "held",
                Format = ArchiveContainerFormat.Tar,
                OnConflict = ConflictBehavior.Overwrite,
            });
        }

        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle(e => e.SourcePath == destPath);
        File.ReadAllText(destPath).Should().Be("old archive");
        Directory.GetFiles(_temp.Path, "*.tmp").Should().BeEmpty();
    }

    // T-F312 closing review: Overwrite of an archive inside the folder being archived must not pack
    // the old archive into the new one (tar.exe walks the folder itself).
    [Integration]
    public async Task CompressAsync_OverwriteArchiveInsideTheSourceFolder_OldArchiveNotPacked()
    {
        string folder = Path.Combine(_temp.Path, "folder");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "a.txt"), "a");
        string destPath = Path.Combine(folder, "folder.tar");
        File.WriteAllText(destPath, "old archive");

        ArchiveResult result = await _sut.CompressAsync(new ArchiveOptions
        {
            SourcePaths = [folder],
            DestinationFolder = folder,
            ArchiveName = "folder",
            Format = ArchiveContainerFormat.Tar,
            OnConflict = ConflictBehavior.Overwrite,
        });

        result.CreatedFiles.Should().Equal(destPath);
        string listing = await ListAsync(destPath);
        listing.Should().Contain("a.txt").And.NotContain("folder.tar");
    }

    // T-F316: tar.exe walks the folder itself, so it met the run's own temporary file and packed it
    // as an entry.
    [Integration]
    public Task CompressAsync_DestinationInsideTheSourceFolder_PacksOnlyTheUsersFiles() =>
        AssertDestinationInsideSourcePacksOnlyUsersFilesAsync(ArchiveMode.SingleArchive, ArchiveContainerFormat.Tar);

    [Integration]
    public Task CompressAsync_SeparateArchivesDestinationInsideTheSourceFolder_PacksOnlyTheUsersFiles() =>
        AssertDestinationInsideSourcePacksOnlyUsersFilesAsync(ArchiveMode.SeparateArchives, ArchiveContainerFormat.Tar);

    [Integration]
    public Task CompressAsync_TarGzDestinationInsideTheSourceFolder_PacksOnlyTheUsersFiles() =>
        AssertDestinationInsideSourcePacksOnlyUsersFilesAsync(ArchiveMode.SingleArchive, ArchiveContainerFormat.TarGz);

    private async Task AssertDestinationInsideSourcePacksOnlyUsersFilesAsync(ArchiveMode mode, ArchiveContainerFormat format)
    {
        string folder = Path.Combine(_temp.Path, "folder");
        Directory.CreateDirectory(Path.Combine(folder, "sub"));
        File.WriteAllText(Path.Combine(folder, "a.txt"), "a");
        File.WriteAllText(Path.Combine(folder, "sub", "b.txt"), "b");

        ArchiveResult result = await _sut.CompressAsync(new ArchiveOptions
        {
            SourcePaths = [folder],
            DestinationFolder = folder,
            ArchiveName = mode == ArchiveMode.SingleArchive ? "out" : null,
            Mode = mode,
            Format = format,
        });

        result.Success.Should().BeTrue(because: string.Join("; ", result.Errors.Select(e => e.Message)));
        string archive = result.CreatedFiles.Should().ContainSingle().Subject;
        Path.GetDirectoryName(archive).Should().Be(folder);
        string[] entries = (await ListAsync(archive)).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        entries.Should().BeEquivalentTo("folder/", "folder/a.txt", "folder/sub/", "folder/sub/b.txt");
    }

    private static async Task<string> ListAsync(string archivePath)
    {
        System.Diagnostics.ProcessStartInfo tar = new(@"C:\Windows\System32\tar.exe") { RedirectStandardOutput = true, UseShellExecute = false };
        tar.ArgumentList.Add("-tf");
        tar.ArgumentList.Add(archivePath);
        using System.Diagnostics.Process process = System.Diagnostics.Process.Start(tar)!;
        string output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        return output;
    }

    // T-F168: mirrors ZipArchiveServiceArchiveTests.ArchiveAsync_TwoSourceFilesShareBasename_
    // SecondRenamedWithSuffix — bsdtar has no --transform on this bundled build (confirmed via a
    // Phase 0 spike, see DECISIONS.md's T-F168 entry), so AppendSourcesToNameList stages the
    // colliding source under a renamed temp copy before invoking tar.exe.
    [Integration]
    public async Task CompressAsync_TwoFileSourcesShareBasename_SecondRenamedWithSuffix()
    {
        string folderA = Path.Combine(_temp.Path, "A");
        string folderB = Path.Combine(_temp.Path, "B");
        Directory.CreateDirectory(folderA);
        Directory.CreateDirectory(folderB);
        string fileA = Path.Combine(folderA, "report.txt");
        string fileB = Path.Combine(folderB, "report.txt");
        File.WriteAllText(fileA, "content from A");
        File.WriteAllText(fileB, "content from B");

        ArchiveResult result = await _sut.CompressAsync(new ArchiveOptions
        {
            SourcePaths = [fileA, fileB],
            DestinationFolder = _temp.Path,
            ArchiveName = "dup_files",
            Format = ArchiveContainerFormat.Tar,
        });

        result.Success.Should().BeTrue(because: string.Join("; ", result.Errors.Select(e => e.Message)));
        string destDir = Path.Combine(_temp.Path, "extract-" + Path.GetRandomFileName());
        ArchiveResult extractResult = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [Path.Combine(_temp.Path, "dup_files.tar")],
            DestinationFolder = destDir,
            Mode = ExtractMode.SingleFolder,
        });
        extractResult.Success.Should().BeTrue(because: string.Join("; ", extractResult.Errors.Select(e => e.Message)));

        var extractedFiles = Directory.GetFiles(destDir, "*.txt", SearchOption.AllDirectories)
            .Select(Path.GetFileName).OrderBy(n => n).ToList();
        extractedFiles.Should().Equal("report (1).txt", "report.txt");

        var contents = Directory.GetFiles(destDir, "*.txt", SearchOption.AllDirectories)
            .Select(File.ReadAllText).OrderBy(c => c).ToList();
        contents.Should().Equal("content from A", "content from B");
    }

    // T-F266: tar.exe reads its command line through the ANSI code page with best-fit mapping —
    // a selected file named with fullwidth quotes (U+FF02) turned into real quotes and injected
    // "--version" as a separate tar option (confirmed 2026-09-25). The name is refused before
    // tar.exe runs. Skipped where the ANSI code page is UTF-8: nothing is lossy there.
    [Integration]
    public async Task CompressAsync_SourceNameWithFullwidthQuotes_RefusedBeforeTarRuns()
    {
        if (TarCodePage.IsUtf8Ansi)
            return;
        string srcFile = Path.Combine(_temp.Path, "r＂ --version ＂.txt");
        File.WriteAllText(srcFile, "x");

        ArchiveResult result = await TarExe.CompressAsync(new ArchiveOptions
        {
            SourcePaths = [srcFile],
            DestinationFolder = _temp.Path,
            ArchiveName = "injected",
            Format = ArchiveContainerFormat.Tar,
        });

        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.Message.Should().Contain("code page");
        File.Exists(Path.Combine(_temp.Path, "injected.tar")).Should().BeFalse();
        Directory.GetFiles(_temp.Path, "*.tmp").Should().BeEmpty();
    }

    // T-F266/T-F204: tar.exe walks folders itself, so a name deep inside a selected folder goes
    // through the same lossy conversion (U+2713 crashed tar.exe with 0xC0000005). Refused up
    // front with the file named; the other source still gets archived.
    [Integration]
    public async Task CompressAsync_UnrepresentableNameInsideFolder_SourceRefusedOthersArchived()
    {
        if (TarCodePage.IsUtf8Ansi)
            return;
        string badDir = Path.Combine(_temp.Path, "bad");
        Directory.CreateDirectory(Path.Combine(badDir, "sub"));
        File.WriteAllText(Path.Combine(badDir, "sub", "tick ✓＂.txt"), "x");
        string good = Path.Combine(_temp.Path, "good.txt");
        File.WriteAllText(good, "good");

        ArchiveResult result = await TarExe.CompressAsync(new ArchiveOptions
        {
            SourcePaths = [badDir, good],
            DestinationFolder = _temp.Path,
            ArchiveName = "mixed",
            Format = ArchiveContainerFormat.Tar,
        });

        result.Errors.Should().ContainSingle().Which.Message.Should().Contain("tick");
        string archive = Path.Combine(_temp.Path, "mixed.tar");
        File.Exists(archive).Should().BeTrue();
        (await ExtractAndReadAsync(archive, "good.txt")).Should().Be("good");
    }

    [Integration]
    public async Task CompressAsync_PlainTar_RoundTripsFileContent()
    {
        string srcFile = Path.Combine(_temp.Path, "a.txt");
        File.WriteAllText(srcFile, "hello tar");

        ArchiveResult result = await _sut.CompressAsync(new ArchiveOptions
        {
            SourcePaths = [srcFile],
            DestinationFolder = _temp.Path,
            ArchiveName = "out",
            Format = ArchiveContainerFormat.Tar,
        });

        result.Success.Should().BeTrue(because: string.Join("; ", result.Errors.Select(e => e.Message)));
        string destPath = Path.Combine(_temp.Path, "out.tar");
        File.Exists(destPath).Should().BeTrue();
        (await ExtractAndReadAsync(destPath, "a.txt")).Should().Be("hello tar");
    }

    [Integration]
    public async Task CompressAsync_TarGz_RoundTripsFileContent()
    {
        string srcFile = Path.Combine(_temp.Path, "a.txt");
        File.WriteAllText(srcFile, "hello tar.gz");

        ArchiveResult result = await _sut.CompressAsync(new ArchiveOptions
        {
            SourcePaths = [srcFile],
            DestinationFolder = _temp.Path,
            ArchiveName = "out",
            Format = ArchiveContainerFormat.TarGz,
        });

        result.Success.Should().BeTrue(because: string.Join("; ", result.Errors.Select(e => e.Message)));
        string destPath = Path.Combine(_temp.Path, "out.tar.gz");
        File.Exists(destPath).Should().BeTrue();
        (await ExtractAndReadAsync(destPath, "a.txt")).Should().Be("hello tar.gz");
    }

    [SkipIfFormatUnsupported("bz2")]
    public async Task CompressAsync_TarBz2_RoundTripsFileContent()
    {
        string srcFile = Path.Combine(_temp.Path, "a.txt");
        File.WriteAllText(srcFile, "hello tar.bz2");

        ArchiveResult result = await _sut.CompressAsync(new ArchiveOptions
        {
            SourcePaths = [srcFile],
            DestinationFolder = _temp.Path,
            ArchiveName = "out",
            Format = ArchiveContainerFormat.TarBz2,
        });

        result.Success.Should().BeTrue(because: string.Join("; ", result.Errors.Select(e => e.Message)));
        (await ExtractAndReadAsync(Path.Combine(_temp.Path, "out.tar.bz2"), "a.txt")).Should().Be("hello tar.bz2");
    }

    [SkipIfFormatUnsupported("xz")]
    public async Task CompressAsync_TarXz_RoundTripsFileContent()
    {
        string srcFile = Path.Combine(_temp.Path, "a.txt");
        File.WriteAllText(srcFile, "hello tar.xz");

        ArchiveResult result = await _sut.CompressAsync(new ArchiveOptions
        {
            SourcePaths = [srcFile],
            DestinationFolder = _temp.Path,
            ArchiveName = "out",
            Format = ArchiveContainerFormat.TarXz,
        });

        result.Success.Should().BeTrue(because: string.Join("; ", result.Errors.Select(e => e.Message)));
        (await ExtractAndReadAsync(Path.Combine(_temp.Path, "out.tar.xz"), "a.txt")).Should().Be("hello tar.xz");
    }

    // T-F623: tar.exe writes in a job that holds the creation's bound, as the helper's does (T-F618).
    // xz 9 needs about 676 MiB on one thread: held to the least bound (the writer's 256 MiB) it fails,
    // naming that limit, and leaves nothing; at the default bound (768 MiB for the writer) it writes.
    [SkipIfFormatUnsupported("xz")]
    public async Task CompressAsync_TarExeXzSmallest_ItsJobHoldsTheCreationsBound()
    {
        string srcFile = Path.Combine(_temp.Path, "a.txt");
        File.WriteAllText(srcFile, "hello tar.xz");
        var options = new ArchiveOptions
        {
            SourcePaths = [srcFile], ArchiveName = "out", Format = ArchiveContainerFormat.TarXz,
            CompressionLevel = CompressionLevel.SmallestSize,
        };

        ArchiveResult held = await TarExe.CompressAsync(options with { DestinationFolder = Path.Combine(_temp.Path, "least"), MemoryLimitBytes = MemoryBudget.MinimumCreation });
        ArchiveResult free = await TarExe.CompressAsync(options with { DestinationFolder = Path.Combine(_temp.Path, "default") });

        held.Success.Should().BeFalse();
        string.Join("; ", held.Errors.Select(e => e.Message)).Should().Contain("memory").And.Contain($"({MemoryBudget.Writer(MemoryBudget.MinimumCreation) >> 20} MB)");
        Directory.GetFileSystemEntries(Path.Combine(_temp.Path, "least")).Should().BeEmpty();
        free.Success.Should().BeTrue(because: string.Join("; ", free.Errors.Select(e => e.Message)));
    }

    [SkipIfFormatUnsupported("zstd")]
    public async Task CompressAsync_TarZst_RoundTripsFileContent()
    {
        string srcFile = Path.Combine(_temp.Path, "a.txt");
        File.WriteAllText(srcFile, "hello tar.zst");

        ArchiveResult result = await _sut.CompressAsync(new ArchiveOptions
        {
            SourcePaths = [srcFile],
            DestinationFolder = _temp.Path,
            ArchiveName = "out",
            Format = ArchiveContainerFormat.TarZst,
        });

        result.Success.Should().BeTrue(because: string.Join("; ", result.Errors.Select(e => e.Message)));
        (await ExtractAndReadAsync(Path.Combine(_temp.Path, "out.tar.zst"), "a.txt")).Should().Be("hello tar.zst");
    }

    [SkipIfFormatUnsupported("lzma")]
    public async Task CompressAsync_TarLzma_RoundTripsFileContent()
    {
        string srcFile = Path.Combine(_temp.Path, "a.txt");
        File.WriteAllText(srcFile, "hello tar.lzma");

        ArchiveResult result = await _sut.CompressAsync(new ArchiveOptions
        {
            SourcePaths = [srcFile],
            DestinationFolder = _temp.Path,
            ArchiveName = "out",
            Format = ArchiveContainerFormat.TarLzma,
        });

        result.Success.Should().BeTrue(because: string.Join("; ", result.Errors.Select(e => e.Message)));
        (await ExtractAndReadAsync(Path.Combine(_temp.Path, "out.tar.lzma"), "a.txt")).Should().Be("hello tar.lzma");
    }

    [Integration]
    public async Task CompressAsync_MultipleSourcesFromDifferentParents_PreservesRelativeStructure()
    {
        string parent1 = Path.Combine(_temp.Path, "p1");
        string parent2 = Path.Combine(_temp.Path, "p2", "sub");
        Directory.CreateDirectory(parent1);
        Directory.CreateDirectory(parent2);
        File.WriteAllText(Path.Combine(parent1, "one.txt"), "one");
        Directory.CreateDirectory(Path.Combine(parent1, "folder"));
        File.WriteAllText(Path.Combine(parent1, "folder", "nested.txt"), "nested");
        File.WriteAllText(Path.Combine(parent2, "..", "two.txt"), "two");

        string srcTwo = Path.Combine(Path.GetDirectoryName(parent2)!, "two.txt");

        ArchiveResult result = await _sut.CompressAsync(new ArchiveOptions
        {
            SourcePaths = [Path.Combine(parent1, "one.txt"), Path.Combine(parent1, "folder"), srcTwo],
            DestinationFolder = _temp.Path,
            ArchiveName = "multi",
            Mode = ArchiveMode.SingleArchive,
            Format = ArchiveContainerFormat.Tar,
        });

        result.Success.Should().BeTrue(because: string.Join("; ", result.Errors.Select(e => e.Message)));
        string destDir = Path.Combine(_temp.Path, "extracted-multi");
        ArchiveResult extractResult = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [Path.Combine(_temp.Path, "multi.tar")],
            DestinationFolder = destDir,
            Mode = ExtractMode.SingleFolder,
        });

        // T-F156: "one.txt", "folder/", and "two.txt" are three root-level items with no common
        // containing folder. SingleFolder mode no longer wraps this in a "multi" subfolder (T-F118
        // used to) — reversed per a direct user decision; see DECISIONS.md's T-F156 entry.
        extractResult.Success.Should().BeTrue();
        File.ReadAllText(Path.Combine(destDir, "one.txt")).Should().Be("one");
        File.ReadAllText(Path.Combine(destDir, "folder", "nested.txt")).Should().Be("nested");
        File.ReadAllText(Path.Combine(destDir, "two.txt")).Should().Be("two");
    }

    // T-F153: a source folder path ending in a directory separator (e.g. typed with tab-
    // completion, "src\") made AppendSourcesToNameList' Path.GetFileName(fullSource) return "",
    // which that method's own existing comment already treats as the real-drive-root case
    // (tar.exe strips the drive letter itself) — silently misrouting an ordinary folder through
    // the wrong tar.exe argument shape instead of "-C <parent> <name>". CompressAsync now
    // normalizes the trailing separator away before this runs, so the entry stays correctly
    // rooted under the source folder's own name, matching the identical ZipArchiveService fix
    // (ZipArchiveServiceArchiveTests.ArchiveAsync_SourceEndingInSeparator_EntriesAreRootedUnderFolderName).
    [Integration]
    public async Task CompressAsync_SourceEndingInSeparator_EntryStaysRootedUnderFolderName()
    {
        string dir = Path.Combine(_temp.Path, "my_folder");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "inner.txt"), "content");

        ArchiveResult result = await _sut.CompressAsync(new ArchiveOptions
        {
            SourcePaths = [dir + Path.DirectorySeparatorChar],
            DestinationFolder = _temp.Path,
            ArchiveName = "out",
            Format = ArchiveContainerFormat.Tar,
        });

        result.Success.Should().BeTrue(because: string.Join("; ", result.Errors.Select(e => e.Message)));
        // Confirmed via ZipArchiveServiceArchiveTests' sibling test that the underlying entry name
        // is genuinely "my_folder/inner.txt" (ZIP asserts the raw entry name directly); SingleFolder
        // extraction keeps that root folder (T-F205), so the file reads back from under it.
        (await ExtractAndReadAsync(Path.Combine(_temp.Path, "out.tar"), Path.Combine("my_folder", "inner.txt")))
            .Should().Be("content");
    }

    [Integration]
    public async Task CompressAsync_SeparateArchivesMode_CreatesOneArchivePerSource()
    {
        string src1 = Path.Combine(_temp.Path, "first.txt");
        string src2 = Path.Combine(_temp.Path, "second.txt");
        File.WriteAllText(src1, "first content");
        File.WriteAllText(src2, "second content");

        ArchiveResult result = await _sut.CompressAsync(new ArchiveOptions
        {
            SourcePaths = [src1, src2],
            DestinationFolder = _temp.Path,
            Mode = ArchiveMode.SeparateArchives,
            Format = ArchiveContainerFormat.TarGz,
        });

        result.Success.Should().BeTrue(because: string.Join("; ", result.Errors.Select(e => e.Message)));
        result.CreatedFiles.Should().HaveCount(2);
        (await ExtractAndReadAsync(Path.Combine(_temp.Path, "first.tar.gz"), "first.txt")).Should().Be("first content");
        (await ExtractAndReadAsync(Path.Combine(_temp.Path, "second.tar.gz"), "second.txt")).Should().Be("second content");
    }

    [Integration]
    public async Task CompressAsync_RenameConflict_CreatesNumberedArchiveWithoutOverwriting()
    {
        string srcFile = Path.Combine(_temp.Path, "a.txt");
        File.WriteAllText(srcFile, "new content");
        string existingDest = Path.Combine(_temp.Path, "out.tar");
        File.WriteAllText(existingDest, "not a real tar, just occupying the name");

        ArchiveResult result = await _sut.CompressAsync(new ArchiveOptions
        {
            SourcePaths = [srcFile],
            DestinationFolder = _temp.Path,
            ArchiveName = "out",
            Format = ArchiveContainerFormat.Tar,
            OnConflict = ConflictBehavior.Rename,
        });

        result.Success.Should().BeTrue(because: string.Join("; ", result.Errors.Select(e => e.Message)));
        File.Exists(Path.Combine(_temp.Path, "out (1).tar")).Should().BeTrue();
        File.ReadAllText(existingDest).Should().Be("not a real tar, just occupying the name");
    }

    // T-F362: found on device - "src.tar (1).xz" next to an existing src.tar.xz.
    [SkipIfFormatUnsupported("xz")]
    public async Task CompressAsync_RenameConflictOnCompoundExtension_NumbersBeforeTheWholeExtension()
    {
        string srcFile = Path.Combine(_temp.Path, "a.txt");
        File.WriteAllText(srcFile, "new content");
        string existingDest = Path.Combine(_temp.Path, "out.tar.xz");
        File.WriteAllText(existingDest, "not a real archive, just occupying the name");

        ArchiveResult result = await _sut.CompressAsync(new ArchiveOptions
        {
            SourcePaths = [srcFile],
            DestinationFolder = _temp.Path,
            ArchiveName = "out",
            Format = ArchiveContainerFormat.TarXz,
            OnConflict = ConflictBehavior.Rename,
        });

        result.Success.Should().BeTrue(because: string.Join("; ", result.Errors.Select(e => e.Message)));
        File.Exists(Path.Combine(_temp.Path, "out (1).tar.xz")).Should().BeTrue();
        File.Exists(Path.Combine(_temp.Path, "out.tar (1).xz")).Should().BeFalse();
        File.ReadAllText(existingDest).Should().Be("not a real archive, just occupying the name");
    }

    // T-F158: CompressAsync's Overwrite/Skip arms had no direct coverage before this task deleted
    // TarSandboxedService's own private ResolveDestinationConflictAsync in favor of the shared
    // DestinationConflictResolver — only Rename (above) was tested. Mirrors
    // ZipArchiveServiceArchiveTests.ArchiveAsync_ConflictOverwrite_ReplacesExistingZip.
    [Integration]
    public async Task CompressAsync_OverwriteConflict_ReplacesExistingArchive()
    {
        string srcFile = Path.Combine(_temp.Path, "a.txt");
        File.WriteAllText(srcFile, "new content");
        string existingDest = Path.Combine(_temp.Path, "out.tar");
        File.WriteAllText(existingDest, "not a real tar, just occupying the name");

        ArchiveResult result = await _sut.CompressAsync(new ArchiveOptions
        {
            SourcePaths = [srcFile],
            DestinationFolder = _temp.Path,
            ArchiveName = "out",
            Format = ArchiveContainerFormat.Tar,
            OnConflict = ConflictBehavior.Overwrite,
        });

        result.Success.Should().BeTrue(because: string.Join("; ", result.Errors.Select(e => e.Message)));
        result.CreatedFiles.Should().ContainSingle().Which.Should().Be(existingDest);
        (await ExtractAndReadAsync(existingDest, "a.txt")).Should().Be("new content");
    }

    [Integration]
    public async Task CompressAsync_SkipConflict_LeavesExistingArchiveUntouched()
    {
        string srcFile = Path.Combine(_temp.Path, "a.txt");
        File.WriteAllText(srcFile, "new content");
        string existingDest = Path.Combine(_temp.Path, "out.tar");
        File.WriteAllText(existingDest, "not a real tar, just occupying the name");

        ArchiveResult result = await _sut.CompressAsync(new ArchiveOptions
        {
            SourcePaths = [srcFile],
            DestinationFolder = _temp.Path,
            ArchiveName = "out",
            Format = ArchiveContainerFormat.Tar,
            OnConflict = ConflictBehavior.Skip,
        });

        result.Success.Should().BeTrue();
        result.CreatedFiles.Should().BeEmpty();
        result.SkippedFiles.Should().ContainSingle();
        File.ReadAllText(existingDest).Should().Be("not a real tar, just occupying the name");
    }

    // T-F185 (test-coverage audit): CompressAsync is deliberately unsandboxed (trusted local
    // input) and DestinationConflictResolver/ArchiveNaming only handle the Skip/Overwrite/Rename
    // decision, never destination-path traversal — this is a genuine "observe, then assert" test
    // per this task's own plan note, not a pre-committed pass/fail. ArchiveName flows straight into
    // Path.Combine(options.DestinationFolder, archiveName + extension) with no sanitization.
    [Integration]
    public async Task CompressAsync_DestinationNameWithParentTraversalSegments_NeverWritesOutsideIntendedTree()
    {
        string srcFile = Path.Combine(_temp.Path, "payload.txt");
        File.WriteAllText(srcFile, "traversal test content");
        string destRoot = Path.Combine(_temp.Path, "dest-root");
        Directory.CreateDirectory(destRoot);
        string escapeTarget = Path.Combine(_temp.Path, "..\\..\\evil");

        ArchiveResult result = await _sut.CompressAsync(new ArchiveOptions
        {
            SourcePaths = [srcFile],
            DestinationFolder = destRoot,
            ArchiveName = "..\\..\\evil",
            Format = ArchiveContainerFormat.Tar,
        });

        // Whatever the outcome (success confined to destRoot, or a recorded error), the archive
        // must never actually land outside destRoot's own tree.
        bool escapedOutsideDestRoot = result.CreatedFiles.Any(f =>
            !Path.GetFullPath(f).StartsWith(Path.GetFullPath(destRoot), StringComparison.OrdinalIgnoreCase));
        escapedOutsideDestRoot.Should().BeFalse(
            because: "a user-supplied ArchiveName containing \"..\\\" segments must never let the " +
                     "created archive land outside its own DestinationFolder tree — " +
                     $"CreatedFiles: {string.Join(", ", result.CreatedFiles)}");
        File.Exists(escapeTarget + ".tar").Should().BeFalse("the traversal target itself must not exist on disk");
    }

    [Integration]
    public async Task CompressAsync_MissingSource_ReportsErrorInsteadOfThrowing()
    {
        string missing = Path.Combine(_temp.Path, "does-not-exist.txt");

        ArchiveResult result = await _sut.CompressAsync(new ArchiveOptions
        {
            SourcePaths = [missing],
            DestinationFolder = _temp.Path,
            ArchiveName = "out",
            Format = ArchiveContainerFormat.Tar,
        });

        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle(e => e.SourcePath == missing);
        File.Exists(Path.Combine(_temp.Path, "out.tar")).Should().BeFalse();
        Directory.GetFiles(_temp.Path, "*.tmp").Should().BeEmpty();
    }

    // Confirms the --options <filter>:compression-level=N mapping (T-F105's Phase 0 finding) has
    // a real effect, not just that the flag is accepted — a compressible, repetitive payload
    // large enough for the difference to be measurable regardless of gzip's small-input framing
    // overhead.
    [Integration]
    public async Task CompressAsync_NoCompressionVsSmallestSize_ProducesDifferentSizedOutput()
    {
        string srcFile = Path.Combine(_temp.Path, "big.txt");
        File.WriteAllText(srcFile, string.Concat(Enumerable.Repeat("AAAAAAAAAA", 100_000)));

        ArchiveResult noCompression = await _sut.CompressAsync(new ArchiveOptions
        {
            SourcePaths = [srcFile],
            DestinationFolder = _temp.Path,
            ArchiveName = "none",
            Format = ArchiveContainerFormat.TarGz,
            CompressionLevel = CompressionLevel.NoCompression,
        });
        ArchiveResult smallest = await _sut.CompressAsync(new ArchiveOptions
        {
            SourcePaths = [srcFile],
            DestinationFolder = _temp.Path,
            ArchiveName = "smallest",
            Format = ArchiveContainerFormat.TarGz,
            CompressionLevel = CompressionLevel.SmallestSize,
        });

        noCompression.Success.Should().BeTrue();
        smallest.Success.Should().BeTrue();

        long noCompressionSize = new FileInfo(Path.Combine(_temp.Path, "none.tar.gz")).Length;
        long smallestSize = new FileInfo(Path.Combine(_temp.Path, "smallest.tar.gz")).Length;
        smallestSize.Should().BeLessThan(noCompressionSize);
    }

    // T-F140 regression: CompressToArchiveAsync used to compute its progress percentage as
    // reportedFiles * 100 / entryCount, where entryCount only counted top-level SELECTED SOURCE
    // PATHS (here: 1, this single folder) rather than the real number of entries tar.exe recurses
    // into and emits a "-v" line for. Archiving the very first file inside the folder already
    // computed 100/1 = 100%, clamped to 99 by Math.Min — every subsequent file repeated that same
    // 99% for the rest of the run (this is exactly the real user report: a few large folders,
    // dialog stuck near-instantly, not moving again until completion). With the real recursive
    // entry count as denominator, the percentage must advance across multiple distinct values.
    [Integration]
    public async Task CompressAsync_TarWithManyFilesInFolder_ProgressAdvancesGraduallyNotClampedImmediately()
    {
        string sourceDir = Path.Combine(_temp.Path, "many");
        Directory.CreateDirectory(sourceDir);
        const int fileCount = 40;
        for (int i = 0; i < fileCount; i++)
            File.WriteAllText(Path.Combine(sourceDir, $"f{i}.txt"), $"content {i}");

        var reports = new List<ProgressReport>();
        var progress = new PacedProgress(reports.Add, () => reports.Select(r => r.Percent).Distinct().Count() > 1);

        ArchiveResult result = await _sut.CompressAsync(new ArchiveOptions
        {
            SourcePaths = [sourceDir],
            DestinationFolder = _temp.Path,
            ArchiveName = "many",
            Format = ArchiveContainerFormat.Tar,
        }, progress);

        result.Success.Should().BeTrue(because: string.Join("; ", result.Errors.Select(e => e.Message)));

        var distinctNonTerminalPercents = reports.Where(r => r.Percent < 100).Select(r => r.Percent).Distinct().ToList();
        distinctNonTerminalPercents.Should().HaveCountGreaterThan(1,
            "the old top-level-path-count denominator clamped to a single repeated 99% value " +
            "almost immediately for any folder with more than a handful of files");
    }

    // T-F140 follow-up: the dialog used to show a bare percentage for TAR — no filename (SetLine(1)
    // was never called, since CurrentFile was always null) and no byte totals (BytesTransferred/
    // TotalBytes were always 0, so FormatStatus fell back to "{Percent}%" with nothing else),
    // unlike ZIP's "{Percent}% · {bytes}/{total}" plus a live filename. tar.exe's own "-v" output
    // ("a <name>" per entry) already carried the filename — it was just being discarded.
    [Integration]
    public async Task CompressAsync_TarWithMultipleFiles_ReportsRealFilenameAndByteTotals()
    {
        string sourceDir = Path.Combine(_temp.Path, "withbytes");
        Directory.CreateDirectory(sourceDir);
        byte[] contentA = new byte[10_000];
        byte[] contentB = new byte[20_000];
        Array.Fill(contentA, (byte)'A');
        Array.Fill(contentB, (byte)'B');
        File.WriteAllBytes(Path.Combine(sourceDir, "a.bin"), contentA);
        File.WriteAllBytes(Path.Combine(sourceDir, "b.bin"), contentB);
        long expectedTotalBytes = contentA.Length + contentB.Length;

        var reports = new List<ProgressReport>();
        var progress = new PacedProgress(reports.Add, () => reports.Exists(r => r.CurrentFile?.Contains("b.bin") == true));

        ArchiveResult result = await _sut.CompressAsync(new ArchiveOptions
        {
            SourcePaths = [sourceDir],
            DestinationFolder = _temp.Path,
            ArchiveName = "withbytes",
            Format = ArchiveContainerFormat.Tar,
        }, progress);

        result.Success.Should().BeTrue(because: string.Join("; ", result.Errors.Select(e => e.Message)));

        reports.Should().Contain(r => r.CurrentFile != null && r.CurrentFile.Contains("a.bin"),
            "the real entry name from tar.exe's own \"-v\" output must reach the dialog, not stay null");
        reports.Should().Contain(r => r.CurrentFile != null && r.CurrentFile.Contains("b.bin"));
        reports.Should().OnlyContain(r => r.CurrentFile == null || !r.CurrentFile.StartsWith("a ", StringComparison.Ordinal),
            "the \"a \" prefix from tar's raw verbose line must be stripped, not shown to the user");

        reports[^1].TotalBytes.Should().Be(expectedTotalBytes,
            "the real recursive byte sum must reach the dialog instead of the old hardcoded 0");
        reports[^1].BytesTransferred.Should().Be(expectedTotalBytes);
        reports.Should().Contain(r => r.TotalBytes == expectedTotalBytes && r.BytesTransferred > 0 && r.BytesTransferred <= expectedTotalBytes);
    }

    // T-F193: encryption is ZIP-only (tar.exe/libarchive has no encrypting writer). A caller that
    // wires a password for a tar-family format must get an explicit error, never a silently
    // unencrypted archive — and the user must not be asked for a password that will not be used.
    [Integration]
    public async Task CompressAsync_WithPasswordResolver_RejectsWithoutPromptingOrCreatingAnything()
    {
        string srcFile = Path.Combine(_temp.Path, "a.txt");
        File.WriteAllText(srcFile, "secret");
        string outDir = Path.Combine(_temp.Path, "out");
        int prompts = 0;

        ArchiveResult result = await _sut.CompressAsync(new ArchiveOptions
        {
            SourcePaths = [srcFile],
            DestinationFolder = outDir,
            Format = ArchiveContainerFormat.Tar,
            ResolvePasswordAsync = _ =>
            {
                prompts++;
                return Task.FromResult(new PasswordDecision { Password = "pw" });
            },
        });

        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.Message.Should().Contain("ZIP");
        result.CreatedFiles.Should().BeEmpty();
        prompts.Should().Be(0);
        (Directory.Exists(outDir) ? Directory.GetFileSystemEntries(outDir) : []).Should().BeEmpty();
    }
}
