using System.Formats.Tar;
using System.IO.Compression;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Archiver.Core.Models;
using Archiver.Core.Services;
using Archiver.Core.Services.Sandbox;
using Archiver.Core.Tests.Helpers;
using FluentAssertions;
using static Archiver.Core.IntegrationTests.HelperReaderTests;

namespace Archiver.Core.IntegrationTests;

/// <summary>
/// T-F655: what a user gets from every archive Pakko's own process writes to disk - ZIP and the eight
/// tar formats .NET reads - in one table, so the way a file takes to the destination can change and what
/// lands there cannot. Written against the code before T-F655. Each tar row asserts that .NET read it;
/// T-F658: "helper" is a tar the archive helper reads, as it reads a 7z or a RAR.
/// Damage differs by design: a ZIP entry fails alone (T-F230), a tar as a whole.
/// </summary>
[Collection("TarSandbox")]
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class ExtractionPathTableTests : IDisposable
{
    private static readonly DateTime Time2001 = new(2001, 9, 9, 1, 46, 40, DateTimeKind.Utc);
    private static readonly DateTime Time2010 = new(2010, 5, 6, 7, 8, 10, DateTimeKind.Utc);
    private const string Mark = "[ZoneTransfer]\r\nZoneId=3\r\n";

    private const string ByHelper = "helper";

    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private string Dest => Path.Combine(_temp.Path, "out");

    public static TheoryData<string> Tars => [.. TarFormats()];

    public static TheoryData<string> All => [.. TarFormats(), "zip"];

    public static TheoryData<string, ConflictBehavior> AllByMode => Cross(ConflictBehavior.Overwrite, ConflictBehavior.Skip, ConflictBehavior.Rename, ConflictBehavior.RenameExisting);

    public static TheoryData<string, MotwMode> AllByMark => Cross(MotwMode.AllFiles, MotwMode.UnsafeExtensionsOnly, MotwMode.Disabled);

    // Only the codecs the helper decompresses here (Windows 10's archiveint.dll lacks most of them).
    private static IEnumerable<string> TarFormats() =>
        ((string Name, ArchiveFormat Format)[])[("-J", ArchiveFormat.Xz), ("-j", ArchiveFormat.Bz2), ("--lzma", ArchiveFormat.Lzma), ("--lzip", ArchiveFormat.Lzip), ("-Z", ArchiveFormat.Compress)]
            is var codecs ? ["tar", "gz", "zst", .. codecs.Where(c => HelperDecompressesAvailability.Decompresses(c.Format)).Select(c => c.Name), ByHelper] : [];

    private static TheoryData<string, T> Cross<T>(params T[] values)
    {
        var data = new TheoryData<string, T>();
        foreach (string format in (string[])[.. TarFormats(), "zip"])
            foreach (T value in values)
                data.Add(format, value);
        return data;
    }

    // --- What lands ---

    // T-F660: what the App does with one file after the warning about its type.
    [Theory]
    [MemberData(nameof(All))]
    public async Task OneSelectedFile_IntoAGivenFolder_NoFolderOfTheArchivesNameIsAdded(string format)
    {
        string archive = await ArchiveAsync(format, new("run.cmd", "A"), new("b.txt", "B"));

        ArchiveResult result = await ExtractAsync(archive, options => options with { SelectedEntryPaths = ["run.cmd"] });

        result.Errors.Should().BeEmpty();
        Tree().Should().Equal("run.cmd=A");
    }

    [Theory]
    [MemberData(nameof(All))]
    public async Task EveryKindOfEntry_LandsWithItsContentAndTime_AndNothingElseIsLeft(string format)
    {
        string archive = await ArchiveAsync(format,
            new("r/", null), new("r/empty/", null), new("r/a.txt", "A"), new("r/none.txt", ""), new("r/d/e/big.bin", Big), new("r/d/b.txt", "B", Time2010));

        ArchiveResult result = await ExtractAsync(archive);

        result.Errors.Should().BeEmpty();
        Tree().Should().Equal("r/", "r/a.txt=A", "r/d/", "r/d/b.txt=B", "r/d/e/", "r/d/e/big.bin=" + Big, "r/empty/", "r/none.txt=");
        File.GetLastWriteTimeUtc(At("r/a.txt")).Should().Be(Time2001);
        File.GetLastWriteTimeUtc(At("r/d/b.txt")).Should().Be(Time2010);
        Directory.GetLastWriteTimeUtc(At("r/empty")).Should().Be(Time2001);
        Directory.GetLastWriteTimeUtc(At("r")).Should().Be(Time2001);
        result.Sources.Should().ContainSingle().Which.Outcome.Should().Be(SourceOutcome.Completed);
        NothingLeft(archive);
    }

    [Theory]
    [MemberData(nameof(All))]
    public async Task SeparateFolders_OneRoot_IsNotRepeated(string format)
    {
        string archive = await ArchiveAsync(format, new("r/", null), new("r/a.txt", "A"), new("r/d/b.txt", "B"));

        ArchiveResult result = await ExtractAsync(archive, o => o with { Mode = ExtractMode.SeparateFolders });

        result.Errors.Should().BeEmpty();
        string root = Directory.GetDirectories(Dest).Should().ContainSingle().Which;
        File.ReadAllText(Path.Combine(root, "a.txt")).Should().Be("A");
        File.ReadAllText(Path.Combine(root, "d", "b.txt")).Should().Be("B");
        NothingLeft(archive);
    }

    // One name twice, over a file that is there: each mode's own rule, in archive order.
    [Theory]
    [MemberData(nameof(AllByMode))]
    public async Task ARepeatedName_OverAFileThatIsThere_FollowsTheMode(string format, ConflictBehavior mode)
    {
        string archive = await ArchiveAsync(format, new("x.txt", "first"), new("y.txt", "Y"), new("x.txt", "second"));
        Directory.CreateDirectory(Dest);
        File.WriteAllText(At("x.txt"), "old");

        ArchiveResult result = await ExtractAsync(archive, o => o with { OnConflict = mode });

        result.Errors.Should().BeEmpty();
        Tree().Should().Equal(mode switch
        {
            ConflictBehavior.Overwrite => ["x.txt=second", "y.txt=Y"],
            ConflictBehavior.Skip => ["x.txt=old", "y.txt=Y"],
            ConflictBehavior.Rename => ["x (1).txt=first", "x (2).txt=second", "x.txt=old", "y.txt=Y"],
            _ => (string[])["x (1).txt=second", "x (2).txt=old", "x.txt=first", "y.txt=Y"],
        });
        NothingLeft(archive);
    }

    [Theory]
    [MemberData(nameof(All))]
    public async Task TheQuestion_ComparesWithWhatTheArchiveSays(string format)
    {
        string archive = await ArchiveAsync(format, new("x.txt", "first"), new("y.txt", "Y"), new("z.txt", "Z"));
        Directory.CreateDirectory(Dest);
        foreach (string name in (string[])["x.txt", "y.txt", "z.txt"])
            File.WriteAllText(At(name), "old");
        var asked = new List<ConflictInfo>();

        ArchiveResult result = await ExtractAsync(archive, o => o with
        {
            OnConflict = ConflictBehavior.Ask,
            ResolveConflictAsync = info =>
            {
                asked.Add(info);
                return Task.FromResult(new ConflictDecision { Resolution = asked.Count switch { 1 => ConflictResolution.Overwrite, 2 => ConflictResolution.Skip, _ => ConflictResolution.Rename } });
            },
        });

        result.Errors.Should().BeEmpty();
        result.UserSkippedEntryCount.Should().Be(1);
        Tree().Should().Equal("x.txt=first", "y.txt=old", "z (1).txt=Z", "z.txt=old");
        asked.Select(i => (Path.GetFileName(i.ExistingPath), i.IncomingSize, i.IncomingModified?.UtcDateTime))
            .Should().Equal(("x.txt", 5L, Time2001), ("y.txt", 1L, Time2001), ("z.txt", 1L, Time2001));
        result.Sources.Single().Outcome.Should().Be(SourceOutcome.Partial);
        NothingLeft(archive);
    }

    [Theory]
    [MemberData(nameof(All))]
    public async Task ASelectionOrAFilter_GivesOnlyIt(string format)
    {
        string archive = await ArchiveAsync(format, new("r/a.txt", "A"), new("r/d/b.txt", "B"), new("r/d/c.bin", "C"), new("e/", null));

        await ExtractAsync(archive, o => o with { SelectedEntryPaths = ["r/d"], EntryFilter = (name, folder) => folder || name.EndsWith(".txt", StringComparison.Ordinal) });

        Tree().Should().Equal("r/", "r/d/", "r/d/b.txt=B");
    }

    [Theory]
    [MemberData(nameof(AllByMark))]
    public async Task TheDownloadMark_FollowsThePolicy_AndTheTimeStays(string format, MotwMode mode)
    {
        string archive = await ArchiveAsync(format, new("a.txt", "A"), new("d/run.exe", "R"), new("none.exe", ""));
        File.WriteAllText(archive + ":Zone.Identifier", Mark);

        ArchiveResult result = await ExtractAsync(archive, policy: new GroupPolicyOptions { MotwMode = mode });

        result.Errors.Should().BeEmpty();
        foreach (string name in (string[])["a.txt", "d/run.exe", "none.exe"])
        {
            bool marked = mode == MotwMode.AllFiles || (mode == MotwMode.UnsafeExtensionsOnly && name.EndsWith(".exe", StringComparison.Ordinal));
            File.Exists(At(name) + ":Zone.Identifier").Should().Be(marked, name);
            if (marked)
                File.ReadAllText(At(name) + ":Zone.Identifier").Should().Be(Mark);
            File.GetLastWriteTimeUtc(At(name)).Should().Be(Time2001, name);
        }
    }

    // A name Windows writes as another's, and one that differs by case: neither loses a file in silence.
    [Theory]
    [MemberData(nameof(All))]
    public async Task NamesThatMeetOnDisk_AreKeptApart_OrFollowTheMode(string format)
    {
        string archive = await ArchiveAsync(format, new("a.txt", "plain"), new("a.txt.", "dot"), new("B.txt", "upper"), new("b.txt", "lower"));

        ArchiveResult result = await ExtractAsync(archive, o => o with { OnConflict = ConflictBehavior.Overwrite });

        result.Errors.Should().BeEmpty();
        // A tar's replaced file takes the later entry's spelling, a ZIP's keeps the earlier one's.
        Tree().Should().BeEquivalentTo("a (1).txt=dot", "a.txt=plain", format == "zip" ? "B.txt=lower" : "b.txt=lower");
        result.Sources.Single().Outcome.Should().Be(SourceOutcome.Partial, "B.txt's first copy is gone");
    }

    [Theory]
    [MemberData(nameof(All))]
    public async Task AFileWhereAFolderMustBe_FailsOnlyWhatIsUnderIt(string format)
    {
        string archive = await ArchiveAsync(format, new("x", "file"), new("x/y.txt", "under"), new("z.txt", "Z"));

        ArchiveResult result = await ExtractAsync(archive);

        ArchiveError error = result.Errors.Should().ContainSingle().Which;
        error.Text!.Code.Should().Be(MessageCode.CannotExtractEntry);
        error.Message.Should().Contain("y.txt").And.NotContain(Archiver.Core.IO.WorkRoot.Prefix, "the work folder is nobody's business");
        Tree().Should().Equal("x=file", "z.txt=Z");
        result.Sources.Single().Outcome.Should().Be(SourceOutcome.Partial);
        NothingLeft(archive);
    }

    // A folder of the user's in a file's place: reported, the folder stays, the rest lands.
    [Theory]
    [MemberData(nameof(All))]
    public async Task AFolderAlreadyInAFilesPlace_IsReported(string format)
    {
        string archive = await ArchiveAsync(format, new("x.txt", "X"), new("y.txt", "Y"));
        Directory.CreateDirectory(At("x.txt"));

        ArchiveResult result = await ExtractAsync(archive);

        result.Errors.Should().ContainSingle().Which.Text!.Code.Should().Be(MessageCode.DestinationIsAFolder);
        Tree().Should().Equal("x.txt/", "y.txt=Y");
        NothingLeft(archive);
    }

    [Theory]
    [MemberData(nameof(All))]
    public async Task Files_TakeTheDestinationsPermissions(string format)
    {
        string archive = await ArchiveAsync(format, new("a.txt", "A"), new("d/b.txt", "B"));
        Directory.CreateDirectory(At("d"));
        var guests = new SecurityIdentifier(WellKnownSidType.BuiltinGuestsSid, null);
        DirectorySecurity security = new DirectoryInfo(Dest).GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(guests, FileSystemRights.Read,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(Dest).SetAccessControl(security);
        File.WriteAllText(At("d/made here.txt"), "reference");

        ArchiveResult result = await ExtractAsync(archive);

        result.Errors.Should().BeEmpty();
        string expected = Rules(At("d/made here.txt"));
        expected.Should().Contain(guests.Value);
        Rules(At("a.txt")).Should().Be(expected);
        Rules(At("d/b.txt")).Should().Be(expected);
    }

    [Theory]
    [MemberData(nameof(All))]
    public async Task ANameDeeperThanMaxPath_Lands(string format)
    {
        string deep = string.Join('/', Enumerable.Repeat(new string('d', 60), 5)) + "/f.txt";
        string archive = await ArchiveAsync(format, new Item(deep, "deep"));

        ArchiveResult result = await ExtractAsync(archive, o => o with { SelectedEntryPaths = [deep] });

        result.Errors.Should().BeEmpty();
        File.ReadAllText(At(deep)).Should().Be("deep");
    }

    // --- What does not ---

    [Theory]
    [MemberData(nameof(Tars))]
    public async Task ATarWithAnUnsafeEntry_WritesNothing(string format)
    {
        foreach (TarEntry bad in (TarEntry[])[
            new PaxTarEntry(TarEntryType.RegularFile, "../evil.txt"), new PaxTarEntry(TarEntryType.RegularFile, "ok.txt:stream"),
            new PaxTarEntry(TarEntryType.SymbolicLink, "link") { LinkName = "ok.txt" }, new PaxTarEntry(TarEntryType.HardLink, "hard") { LinkName = "ok.txt" },
            new PaxTarEntry(TarEntryType.Fifo, "pipe")])
        {
            string archive = Pack(format, w =>
            {
                w.WriteEntry(TarFile(new Item("ok.txt", "O")));
                w.WriteEntry(bad);
            });

            ArchiveResult result = await ExtractAsync(archive);

            result.Errors.Should().ContainSingle(bad.Name).Which.SourcePath.Should().Be(archive);
            Tree().Should().BeEmpty(bad.Name);
            NothingLeft(archive);
        }
    }

    [Theory]
    [MemberData(nameof(All))]
    public async Task CancelledWhileWriting_LeavesNothing(string format)
    {
        string archive = await ArchiveAsync(format, [.. Enumerable.Range(0, 6).Select(i => new Item($"f{i}.bin", Big))]);
        using var cancel = new CancellationTokenSource();
        bool wrote = false;
        var progress = new SyncProgress(report =>
        {
            if (report.BytesTransferred <= 0 || report.BytesTransferred >= report.TotalBytes)
                return;
            wrote = true;
            cancel.Cancel();
        });

        Func<Task> extract = () => ExtractAsync(archive, progress: progress, token: cancel.Token);

        await extract.Should().ThrowAsync<OperationCanceledException>();
        wrote.Should().BeTrue();
        Tree().Should().BeEmpty();
        NothingLeft(archive);
    }

    // T-F655: each file is written once, under the name it will have, in the staging folder the commit
    // renames; no copy of it is first made under a number and then moved.
    [Theory]
    [MemberData(nameof(All))]
    public async Task EachFile_IsWrittenOnce_WhereTheCommitTakesIt(string format)
    {
        string archive = await ArchiveAsync(format, [.. Enumerable.Range(0, 6).Select(i => new Item($"d/f{i}.bin", Big))]);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var progress = new SyncProgress(_ => seen.UnionWith(WorkFiles().Select(Path.GetFileName)!));

        ArchiveResult result = await ExtractAsync(archive, progress: progress);

        result.Errors.Should().BeEmpty();
        // T-F656: beside them only the one decompressed tar the second pass reads ("tar-<guid>").
        seen.RemoveWhere(name => name.StartsWith("tar-", StringComparison.Ordinal)).Should().Be(
            format is "-J" or "-j" or "--lzma" or "--lzip" or "-Z" ? 1 : 0);
        seen.Should().NotBeEmpty().And.OnlyContain(name => name.StartsWith('f'));
    }

    // An antivirus takes a file out of the work folder: the user is told, the rest lands, and the
    // archive is not one "delete after operation" may delete.
    [Theory]
    [MemberData(nameof(All))]
    public async Task AFileThatVanishedBeforeTheCommit_IsAnError(string format)
    {
        string archive = await ArchiveAsync(format, [.. Enumerable.Range(0, 6).Select(i => new Item($"d/f{i}.bin", Big))]);
        bool taken = false;
        // Paced until taken, so the next file's first bytes are reported with this one closed.
        var progress = new PacedProgress(_ =>
        {
            foreach (string file in WorkFiles().Where(_ => !taken))
            {
                try
                {
                    File.Delete(file);
                    taken = true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // still being written: the next one
                }
            }
        }, () => taken);

        ArchiveResult result = await ExtractAsync(archive, progress: progress);

        taken.Should().BeTrue();
        ArchiveError error = result.Errors.Should().ContainSingle().Which;
        error.Text!.Code.Should().Be(MessageCode.CannotExtractEntry);
        error.Message.Should().Contain("f").And.NotContain(Archiver.Core.IO.WorkRoot.Prefix);
        Directory.GetFiles(Dest, "*", SearchOption.AllDirectories).Should().HaveCount(5);
        result.Sources.Single().Outcome.Should().Be(SourceOutcome.Partial);
    }

    // A transient failure: the first copy of a name cannot be made, a later one lands. That copy did replace the
    // earlier archive's file, so the earlier archive is not whole and may not be deleted.
    [Theory]
    [MemberData(nameof(Tars))]
    public async Task ALaterCopyAfterOneThatCouldNotBeMade_StillReplacesTheEarlierArchivesFile(string format)
    {
        string first = await ArchiveAsync(format, new("x.txt", "first"), new("1.txt", "1"));
        string second = await ArchiveAsync(format, new("x.txt", "lost"), new("x.txt", "second"));

        ArchiveResult result = await ExtractWithTheFirstFileBlockedAsync([first, second], "x.txt");

        result.Errors.Should().ContainSingle().Which.Text!.Code.Should().Be(MessageCode.CannotExtractEntry);
        Tree().Should().Equal("1.txt=1", "x.txt=second");
        result.Sources.Select(s => s.Outcome).Should().Equal(SourceOutcome.Partial, SourceOutcome.Partial);
    }

    [Theory]
    [MemberData(nameof(Tars))]
    public async Task AFileThatCouldNotBeMade_LeavesItsNameToTheNextArchive(string format)
    {
        string first = await ArchiveAsync(format, new("x.txt", "lost"), new("q.txt", "Q"));
        string second = await ArchiveAsync(format, new("x.txt", "second"), new("2.txt", "2"));
        Directory.CreateDirectory(Dest);
        File.WriteAllText(At("q.txt"), "old");

        ArchiveResult result = await ExtractWithTheFirstFileBlockedAsync([first, second], "q.txt");

        result.Errors.Should().ContainSingle().Which.Text!.Code.Should().Be(MessageCode.CannotExtractEntry);
        Tree().Should().Equal("2.txt=2", "q.txt=Q", "x.txt=second");
        result.Sources.Select(s => s.Outcome).Should().Equal(SourceOutcome.Partial, SourceOutcome.Completed);
    }

    // Every question comes before the first file is written: the first one puts a folder where x.txt, the first
    // file, is to be made, and pauses the run. Once x.txt has failed the run waits at the gate; the folder goes.
    private async Task<ArchiveResult> ExtractWithTheFirstFileBlockedAsync(string[] archives, string askedAbout)
    {
        var gate = new PauseGate();
        string? blocker = null;
        Task<ArchiveResult> extract = ExtractAsync(archives[0], o => o with
        {
            ArchivePaths = archives,
            OnConflict = ConflictBehavior.Ask,
            Pause = gate,
            ResolveConflictAsync = info =>
            {
                Path.GetFileName(info.ExistingPath).Should().Be(askedAbout);
                if (blocker is null)
                {
                    string staging = Directory.GetDirectories(_temp.Path, Archiver.Core.IO.WorkRoot.Prefix + "*", SearchOption.AllDirectories)
                        .SelectMany(work => Directory.GetDirectories(work, "x-*")).Single();
                    blocker = Path.Combine(staging, "x.txt");
                    Directory.CreateDirectory(blocker);
                    gate.Pause();
                }
                return Task.FromResult(new ConflictDecision { Resolution = ConflictResolution.Overwrite });
            },
        });
        while (!extract.IsCompleted && gate.WaitingCount == 0)
            await Task.Delay(10);
        if (blocker is not null)
            Directory.Delete(blocker);
        gate.Resume();
        return await extract;
    }

    // An entry's folder spelled by the 8.3 name of a folder that is there: one folder, and the file in it is met.
    [Theory]
    [MemberData(nameof(AllByMode))]
    public async Task AFolderByItsShortName_IsTheFolderThatIsThere(string format, ConflictBehavior mode)
    {
        Directory.CreateDirectory(At("LongFolderName"));
        if (!Directory.Exists(At("LONGFO~1")))
            return; // the volume makes no 8.3 names
        File.WriteAllText(At("LongFolderName/x.txt"), "old");
        string archive = await ArchiveAsync(format, new("LONGFO~1/x.txt", "new"), new("LONGFO~1/y.txt", "Y"));

        ArchiveResult result = await ExtractAsync(archive, o => o with { OnConflict = mode });

        result.Errors.Should().BeEmpty();
        Tree().Should().Equal(mode switch
        {
            ConflictBehavior.Overwrite => ["LongFolderName/", "LongFolderName/x.txt=new", "LongFolderName/y.txt=Y"],
            ConflictBehavior.Skip => ["LongFolderName/", "LongFolderName/x.txt=old", "LongFolderName/y.txt=Y"],
            ConflictBehavior.Rename => ["LongFolderName/", "LongFolderName/x (1).txt=new", "LongFolderName/x.txt=old", "LongFolderName/y.txt=Y"],
            _ => (string[])["LongFolderName/", "LongFolderName/x (1).txt=old", "LongFolderName/x.txt=new", "LongFolderName/y.txt=Y"],
        });
        result.Sources.Single().Outcome.Should().Be(mode == ConflictBehavior.Skip ? SourceOutcome.Partial : SourceOutcome.Completed);
    }

    // The destination itself spelled by a short name, as %TEMP% is for a long user name.
    [Theory]
    [MemberData(nameof(All))]
    public async Task ADestinationByItsShortName_IsWrittenAsAnyOther(string format)
    {
        Directory.CreateDirectory(At("LongFolderName"));
        if (!Directory.Exists(At("LONGFO~1")))
            return; // the volume makes no 8.3 names
        string archive = await ArchiveAsync(format, new("a.txt", "A"), new("d/b.txt", "B"), new("a.txt", "second"));

        ArchiveResult result = await ExtractAsync(archive, o => o with { DestinationFolder = At("LONGFO~1/new"), OnConflict = ConflictBehavior.Rename });

        result.Errors.Should().BeEmpty();
        result.SkippedFiles.Should().BeEmpty();
        Tree().Should().Equal("LongFolderName/", "LongFolderName/new/", "LongFolderName/new/a (1).txt=second", "LongFolderName/new/a.txt=A",
            "LongFolderName/new/d/", "LongFolderName/new/d/b.txt=B");
        result.Sources.Single().Outcome.Should().Be(SourceOutcome.Completed);
    }

    [Theory]
    [MemberData(nameof(All))]
    public async Task AFileReplacedThroughAShortFolderName_LeavesTheEarlierArchiveNotWhole(string format)
    {
        Directory.CreateDirectory(At("LongFolderName"));
        if (!Directory.Exists(At("LONGFO~1")))
            return; // the volume makes no 8.3 names
        string first = await ArchiveAsync(format, new("LongFolderName/x.txt", "first"), new("1.txt", "1"));
        string second = await ArchiveAsync(format, new("LONGFO~1/x.txt", "second"), new("2.txt", "2"));

        ArchiveResult result = await ExtractAsync(first, o => o with { ArchivePaths = [first, second], OnConflict = ConflictBehavior.Overwrite });

        result.Errors.Should().BeEmpty();
        File.ReadAllText(At("LongFolderName/x.txt")).Should().Be("second");
        result.Sources.Select(s => s.Outcome).Should().Equal(SourceOutcome.Partial, SourceOutcome.Completed);
    }

    // Pause is offered while empty files are written, so it stops them; the bar goes by their count.
    [Theory]
    [MemberData(nameof(Tars))]
    public async Task OnlyEmptyFiles_PauseStopsThem_AndTheBarMoves(string format)
    {
        string archive = await ArchiveAsync(format, [.. Enumerable.Range(0, 300).Select(i => new Item($"f{i}.txt", ""))]);
        var gate = new PauseGate();
        bool paused = false;
        var percents = new List<int>();
        var progress = new PacedProgress(report =>
        {
            percents.Add(report.Percent);
            if (paused || WorkFiles().Length == 0)
                return;
            gate.Pause();
            paused = true;
        }, () => paused);

        Task<ArchiveResult> extract = Task.Run(() => ExtractAsync(archive, o => o with { Pause = gate }, progress: progress));
        while (!extract.IsCompleted && gate.WaitingCount == 0)
            await Task.Delay(10);
        bool waited = !extract.IsCompleted;
        int atPause = WorkFiles().Length;
        gate.Resume();
        ArchiveResult result = await extract;

        paused.Should().BeTrue();
        waited.Should().BeTrue("a paused run stops at the next file");
        atPause.Should().BeInRange(1, 299);
        result.Errors.Should().BeEmpty();
        Directory.GetFiles(Dest).Should().HaveCount(300);
        percents.Should().BeInAscendingOrder();
        percents[^1].Should().Be(100);
    }

    // The bar never goes back and ends at 100, empty files among the others.
    [Theory]
    [MemberData(nameof(All))]
    public async Task TheBar_GoesForwardToItsEnd(string format)
    {
        string archive = await ArchiveAsync(format, [.. Enumerable.Range(0, 30).Select(i => new Item($"f{i}.txt", i % 3 == 0 ? "" : Noise(20_000, i)))]);
        var percents = new List<int>();

        await ExtractAsync(archive, progress: new SyncProgress(report => percents.Add(report.Percent)));

        percents.Should().BeInAscendingOrder();
        percents[^1].Should().Be(100);
    }

    // --- Several archives in one folder ---

    [Theory]
    [MemberData(nameof(AllByMode))]
    public async Task TwoArchivesOfOneName_FollowTheMode(string format, ConflictBehavior mode)
    {
        string first = await ArchiveAsync(format, new("x.txt", "first"), new("1.txt", "1"));
        string second = await ArchiveAsync(format, new("x.txt", "second"), new("2.txt", "2"));

        ArchiveResult result = await ExtractAsync(first, o => o with { ArchivePaths = [first, second], OnConflict = mode });

        result.Errors.Should().BeEmpty();
        Tree().Should().Equal(mode switch
        {
            ConflictBehavior.Overwrite => ["1.txt=1", "2.txt=2", "x.txt=second"],
            ConflictBehavior.Skip => ["1.txt=1", "2.txt=2", "x.txt=first"],
            ConflictBehavior.Rename => ["1.txt=1", "2.txt=2", "x (1).txt=second", "x.txt=first"],
            _ => (string[])["1.txt=1", "2.txt=2", "x (1).txt=first", "x.txt=second"],
        });
        result.Sources[0].Outcome.Should().Be(mode == ConflictBehavior.Overwrite ? SourceOutcome.Partial : SourceOutcome.Completed);
        result.Sources[1].Outcome.Should().Be(mode == ConflictBehavior.Skip ? SourceOutcome.Partial : SourceOutcome.Completed);
    }

    // --- Harness ---

    private static readonly string Big = string.Concat(Enumerable.Range(0, 200_000).Select(i => (char)('a' + ((i * 7) ^ (i >> 5)) % 26))) + "\n";

    // Past the compression-ratio question, which a run of one letter raises.
    private static string Noise(int bytes, int seed)
    {
        byte[] data = new byte[bytes];
        new Random(seed).NextBytes(data);
        return Convert.ToHexString(data);
    }

    private sealed record Item(string Name, string? Content, DateTime? Time = null);

    private string At(string name) => Path.Combine(Dest, name.Replace('/', Path.DirectorySeparatorChar));

    // Every folder ("d/") and file ("d/a=content"), in ordinal order.
    private string[] Tree() => !Directory.Exists(Dest) ? [] : [.. new DirectoryInfo(Dest).EnumerateFileSystemInfos("*", SearchOption.AllDirectories)
        .Select(item => Path.GetRelativePath(Dest, item.FullName).Replace('\\', '/') + (item is FileInfo ? "=" + File.ReadAllText(item.FullName) : "/"))
        .Order(StringComparer.Ordinal)];

    private string[] WorkFiles() => [.. Directory.GetDirectories(_temp.Path, Archiver.Core.IO.WorkRoot.Prefix + "*", SearchOption.AllDirectories)
        .SelectMany(folder => Directory.GetFiles(folder, "*", SearchOption.AllDirectories))];

    // Neither the work folder nor anything else beside the destination and the archives.
    private void NothingLeft(string archive) =>
        Directory.GetFileSystemEntries(_temp.Path).Where(e => e != Dest && e != Path.GetDirectoryName(archive)).Should().BeEmpty();

    private static string Rules(string file) => string.Join("; ", new FileInfo(file).GetAccessControl()
        .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
        .Select(r => $"{r.IdentityReference} {r.AccessControlType} {r.FileSystemRights} inherited={r.IsInherited}").Order(StringComparer.Ordinal));

    private async Task<ArchiveResult> ExtractAsync(string archive, Func<ExtractOptions, ExtractOptions>? with = null,
        GroupPolicyOptions? policy = null, IProgress<ProgressReport>? progress = null, CancellationToken token = default)
    {
        var options = new ExtractOptions { ArchivePaths = [archive], DestinationFolder = Dest, Mode = ExtractMode.SingleFolder };
        options = with?.Invoke(options) ?? options;
        policy ??= new GroupPolicyOptions();
        return archive.EndsWith(".zip", StringComparison.Ordinal)
            ? await new ZipArchiveService(policy).ExtractAsync(options, progress, token).WaitAsync(TimeSpan.FromMinutes(2), CancellationToken.None)
            : await new TarSandboxedService(policy) { Helper = SharedSetup, InProcessReading = !IsForHelper(archive) }.ExtractAsync(options, progress, token).WaitAsync(TimeSpan.FromMinutes(2), CancellationToken.None);
    }

    private async Task<string> ArchiveAsync(string format, params Item[] items)
    {
        if (format == "zip")
            return Zip(items);
        string archive = Pack(format, w =>
        {
            foreach (Item item in items)
                w.WriteEntry(TarFile(item));
        });
        using ISandboxedArchiveReader reader = await ISandboxedArchiveReader.OpenAsync(
            archive, needsOutputDir: false, new ReaderChoice(null, format == ByHelper ? null : ThisTarExe, SharedSetup), CancellationToken.None);
        reader.GetType().Should().Be(format == ByHelper ? typeof(HelperReader) : typeof(DotNetTarReader), "the table is about what this reader reads");
        return archive;
    }

    private string NewFolder()
    {
        string folder = Path.Combine(_temp.Path, "archives");
        Directory.CreateDirectory(folder);
        return folder;
    }

    private string Zip(Item[] items)
    {
        string path = Path.Combine(NewFolder(), Guid.NewGuid().ToString("N")[..8] + ".zip");
        using ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (Item item in items)
        {
            ZipArchiveEntry entry = zip.CreateEntry(item.Name, CompressionLevel.Fastest);
            entry.LastWriteTime = new DateTimeOffset(item.Time ?? Time2001).ToLocalTime();
            if (item.Content is null)
                continue;
            using Stream stream = entry.Open();
            stream.Write(Encoding.UTF8.GetBytes(item.Content));
        }
        return path;
    }

    private static PaxTarEntry TarFile(Item item)
    {
        var entry = new PaxTarEntry(item.Content is null ? TarEntryType.Directory : TarEntryType.RegularFile, item.Name)
        {
            ModificationTime = new DateTimeOffset(item.Time ?? Time2001),
        };
        if (item.Content is { Length: > 0 } content)
            entry.DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content));
        return entry;
    }

    private static bool IsForHelper(string archive) => Path.GetFileName(archive).StartsWith(ByHelper, StringComparison.Ordinal);

    private string Pack(string format, Action<TarWriter> fill)
    {
        string path = Path.Combine(NewFolder(), (format == ByHelper ? ByHelper : "") + Guid.NewGuid().ToString("N")[..8] + ".tar");
        using (FileStream file = File.Create(path))
        using (var writer = new TarWriter(file, TarEntryFormat.Pax))
            fill(writer);
        if (format is "tar" or ByHelper)
            return path;
        if (format.StartsWith('-'))
            return ExternalTarFixtureBuilder.CompressRaw(path, format);
        string packed = path + "." + format;
        using FileStream input = File.OpenRead(path);
        using FileStream output = File.Create(packed);
        using Stream codec = format == "gz" ? new GZipStream(output, CompressionLevel.Fastest) : new ZstandardStream(output, CompressionLevel.Fastest);
        input.CopyTo(codec);
        return packed;
    }

    private sealed class SyncProgress(Action<ProgressReport> report) : IProgress<ProgressReport>
    {
        public void Report(ProgressReport value) => report(value);
    }
}
