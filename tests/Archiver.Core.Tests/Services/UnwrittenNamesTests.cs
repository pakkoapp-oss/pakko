using System.IO.Compression;
using System.Text;
using Archiver.Core.Models;
using Archiver.Core.Services;
using Archiver.Core.Tests.Helpers;
using FluentAssertions;

namespace Archiver.Core.Tests.Services;

// T-F655: a path an archive claimed and never wrote is free for the next archive of the same run. A.zip
// with a damaged a.txt and a sound B.zip into one folder with Skip gave the user no a.txt at all: B's was
// skipped as "written earlier in this run", which nobody had written.
public sealed class UnwrittenNamesTests : IDisposable
{
    private static readonly string LongContent = string.Concat(Enumerable.Repeat("integrity-check ", 64));
    private static readonly TarCapabilities Gzip = new() { SupportsGzip = true, Version = "bsdtar 3.8.9" };

    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private string Dest => Path.Combine(_temp.Path, "out");

    private string Zip(string name, params (string Entry, string Content)[] entries)
    {
        string zip = Path.Combine(_temp.Path, name);
        using ZipArchive archive = ZipFile.Open(zip, ZipArchiveMode.Create);
        foreach ((string entry, string content) in entries)
        {
            using var writer = new StreamWriter(archive.CreateEntry(entry, CompressionLevel.NoCompression).Open());
            writer.Write(content);
        }
        return zip;
    }

    // The one entry holding LongContent has a flipped byte, so its CRC-32 fails.
    private string Damaged(string name, params (string Entry, string Content)[] entries)
    {
        string zip = Zip(name, entries);
        byte[] bytes = File.ReadAllBytes(zip);
        bytes[bytes.AsSpan().IndexOf(Encoding.ASCII.GetBytes(LongContent[..32])) + 5] ^= 0x01;
        File.WriteAllBytes(zip, bytes);
        return zip;
    }

    private string Gz(string name, string content, bool damaged = false)
    {
        string gz = Path.Combine(_temp.Path, name);
        Directory.CreateDirectory(Path.GetDirectoryName(gz)!);
        byte[] bytes = BareGzipTests.Member(Encoding.UTF8.GetBytes(content));
        if (damaged)
            bytes[^6] ^= 0xFF;
        File.WriteAllBytes(gz, bytes);
        return gz;
    }

    private Task<ArchiveResult> ExtractAsync(IReadOnlyList<string> archives, ConflictBehavior onConflict,
        Func<ConflictInfo, Task<ConflictDecision>>? ask = null, bool keepDamaged = false)
    {
        var policy = new GroupPolicyOptions();
        var router = new ExtractionRouter(new ZipArchiveService(policy), new BareGzipRecordingTar(), Gzip, policy);
        return router.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = archives,
            DestinationFolder = Dest,
            Mode = ExtractMode.SingleFolder,
            OnConflict = onConflict,
            ResolveConflictAsync = ask,
            KeepDamagedFiles = keepDamaged,
        });
    }

    private string[] Landed() => [.. Directory.GetFiles(Dest, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(Dest, f)).Order(StringComparer.Ordinal)];

    [Theory]
    [InlineData(ConflictBehavior.Skip, false)]
    [InlineData(ConflictBehavior.Rename, false)]
    [InlineData(ConflictBehavior.Overwrite, false)]
    [InlineData(ConflictBehavior.RenameExisting, false)]
    [InlineData(ConflictBehavior.Skip, true)]
    [InlineData(ConflictBehavior.Rename, true)]
    public async Task ADamagedEntry_LeavesItsNameToTheNextArchive(ConflictBehavior onConflict, bool keepDamaged)
    {
        string broken = Damaged("a.zip", ("a.txt", LongContent), ("ok.txt", "ok"));
        string sound = Zip("b.zip", ("a.txt", "sound"));

        ArchiveResult result = await ExtractAsync([broken, sound], onConflict, keepDamaged: keepDamaged);

        File.ReadAllText(Path.Combine(Dest, "a.txt")).Should().Be("sound");
        Landed().Should().Equal(keepDamaged ? ["a.txt", "a.txt" + EntryDiskName.DamagedSuffix, "ok.txt"] : ["a.txt", "ok.txt"]);
        result.KeptExistingFiles.Should().BeEmpty();
        result.Sources.Select(s => s.Outcome).Should().Equal(SourceOutcome.Partial, SourceOutcome.Completed);
    }

    [Fact]
    public async Task ADamagedEntry_NobodyIsAskedAboutAFileThatIsNotThere()
    {
        string broken = Damaged("a.zip", ("a.txt", LongContent), ("ok.txt", "ok"));
        string sound = Zip("b.zip", ("a.txt", "sound"));
        int asked = 0;

        await ExtractAsync([broken, sound], ConflictBehavior.Ask, _ =>
        {
            asked++;
            return Task.FromResult(new ConflictDecision { Resolution = ConflictResolution.Skip });
        });

        asked.Should().Be(0);
        File.ReadAllText(Path.Combine(Dest, "a.txt")).Should().Be("sound");
    }

    // The first archive's file is still the one on disk, so that archive is still wholly there.
    [Fact]
    public async Task ADamagedReplacement_LeavesTheEarlierArchiveWhole()
    {
        string sound = Zip("a.zip", ("a.txt", "sound"));
        string broken = Damaged("b.zip", ("a.txt", LongContent), ("ok.txt", "ok"));

        ArchiveResult result = await ExtractAsync([sound, broken], ConflictBehavior.Overwrite);

        File.ReadAllText(Path.Combine(Dest, "a.txt")).Should().Be("sound");
        result.Sources.Select(s => s.Outcome).Should().Equal(SourceOutcome.Completed, SourceOutcome.Partial);
    }

    // One of two replacements landed: the first archive is not wholly on disk, whichever of them it was.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OneReplacementOfTwoDamaged_TheEarlierArchiveIsNotWhole(bool damagedFirst)
    {
        string sound = Zip("a.zip", ("1.txt", "one"), ("2.txt", "two"));
        string broken = Damaged("b.zip", ("1.txt", damagedFirst ? LongContent : "new"), ("2.txt", damagedFirst ? "new" : LongContent));

        ArchiveResult result = await ExtractAsync([sound, broken], ConflictBehavior.Overwrite);

        result.Sources.Select(s => s.Outcome).Should().Equal(SourceOutcome.Partial, SourceOutcome.Partial);
    }

    // Within one archive nothing changes: a later copy of a damaged entry's name still meets the rule.
    [Theory]
    [InlineData(ConflictBehavior.Skip, new string[0])]
    [InlineData(ConflictBehavior.Overwrite, new[] { "a.txt" })]
    [InlineData(ConflictBehavior.Rename, new[] { "a (1).txt" })]
    public async Task ALaterCopyInTheSameArchive_MeetsTheRuleAsBefore(ConflictBehavior onConflict, string[] landed)
    {
        string broken = Damaged("a.zip", ("a.txt", LongContent), ("a.txt", "second"));

        await ExtractAsync([broken], onConflict);

        (Directory.Exists(Dest) ? Landed() : []).Should().Equal(landed);
    }

    // The same three archives: a later copy that landed keeps the name for its archive.
    [Fact]
    public async Task ALaterCopyThatLanded_KeepsTheName()
    {
        string broken = Damaged("a.zip", ("a.txt", LongContent), ("a.txt", "second"));
        string other = Zip("b.zip", ("a.txt", "other"));

        ArchiveResult result = await ExtractAsync([broken, other], ConflictBehavior.Overwrite);

        File.ReadAllText(Path.Combine(Dest, "a.txt")).Should().Be("other");
        result.Sources.Select(s => s.Outcome).Should().Equal(SourceOutcome.Partial, SourceOutcome.Completed);
    }

    [Theory]
    [InlineData(ConflictBehavior.Skip)]
    [InlineData(ConflictBehavior.Rename)]
    public async Task ADamagedBareGzip_LeavesItsNameToTheNextArchive(ConflictBehavior onConflict)
    {
        string broken = Gz(Path.Combine("1", "a.txt.gz"), "broken", damaged: true);
        string sound = Gz(Path.Combine("2", "a.txt.gz"), "sound");

        await ExtractAsync([broken, sound], onConflict);

        Landed().Should().Equal("a.txt");
        File.ReadAllText(Path.Combine(Dest, "a.txt")).Should().Be("sound");
    }

    // The kept file of an entry whose folder is spelled by its 8.3 name goes beside where the entry would.
    [Fact]
    public async Task AKeptDamagedFile_InAFolderByItsShortName_IsKept()
    {
        string folder = Path.Combine(Dest, "LongFolderName");
        Directory.CreateDirectory(folder);
        if (!Directory.Exists(Path.Combine(Dest, "LONGFO~1")))
            return; // the volume makes no 8.3 names
        File.WriteAllText(Path.Combine(folder, "a.txt" + EntryDiskName.DamagedSuffix), "older");
        string broken = Damaged("a.zip", ("LONGFO~1/a.txt", LongContent), ("ok.txt", "ok"));

        ArchiveResult result = await ExtractAsync([broken], ConflictBehavior.Overwrite, keepDamaged: true);

        result.Errors.Should().ContainSingle().Which.Text!.Code.Should().Be(MessageCode.EntryKeptDamaged);
        Directory.GetFiles(folder).Should().HaveCount(2);
        File.ReadAllText(Path.Combine(folder, "a.txt" + EntryDiskName.DamagedSuffix)).Should().Be("older");
    }

    // --- The commit ---

    // A scanner holds the staged file, so the move fails and nothing of it is at the destination.
    [Fact]
    public async Task AFileTheCommitCouldNotMove_LeavesItsNameToTheNextArchive()
    {
        string moved = Path.Combine(Dest, "moved.txt"), held = Path.Combine(Dest, "held.txt"), blocked = Path.Combine(Dest, "folder.txt");
        Directory.CreateDirectory(blocked);
        using var staging = ExtractionStaging.Create(_temp.Path);
        var names = new ExtractionNameRegistry { CurrentArchive = "first" };
        foreach (string path in (string[])[moved, held, blocked])
        {
            await names.PlaceAsync(new PlaceRequest(path, false, false, () => (null, null)), new ConflictResolver(ConflictBehavior.Skip, null), staging);
            File.WriteAllText(staging.StagedPathOf(path, Dest), "x");
        }

        IReadOnlyList<string> locked;
        using (new FileStream(staging.StagedPathOf(held, Dest), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            staging.CommitStarts(names, "first", Dest).Should().BeEmpty();
            locked = staging.CommitInto(Dest);
        }
        names.EndArchive();

        locked.Should().Equal("held.txt");
        names.IsTaken(moved).Should().BeTrue();
        names.IsTaken(held).Should().BeFalse();
        names.IsTaken(blocked).Should().BeFalse();
    }

    // --- The registry on its own ---

    private static async Task<string?> PlaceAsync(ExtractionNameRegistry names, string path, ConflictBehavior mode, bool namedDifferently = false) =>
        (await names.PlaceAsync(new PlaceRequest(path, namedDifferently, namedDifferently, () => (null, null)), new ConflictResolver(mode, null), staging: null)).Path;

    [Fact]
    public async Task AnArchiveThatNeverReachedItsCommit_LeavesNothingClaimed()
    {
        string path = Path.Combine(Dest, "a.txt"), apart = Path.Combine(Dest, "b.txt"), folder = Path.Combine(Dest, "d", "e");
        var names = new ExtractionNameRegistry { CurrentArchive = "first" };
        await PlaceAsync(names, path, ConflictBehavior.Skip);
        await PlaceAsync(names, apart, ConflictBehavior.Skip, namedDifferently: true);
        names.ClaimFolder(folder, Dest);

        names.EndArchive();
        names.CurrentArchive = "second";

        names.IsTaken(path).Should().BeFalse();
        names.IsTaken(folder).Should().BeFalse();
        names.IsTaken(Path.GetDirectoryName(folder)!).Should().BeFalse();
        names.MustKeepApart(apart, namedDifferently: false).Should().BeFalse();
        (await PlaceAsync(names, apart, ConflictBehavior.Skip)).Should().Be(apart);
        names.MustKeepApart(apart, namedDifferently: false).Should().BeFalse("nothing written there was named otherwise");
    }

    [Fact]
    public async Task AnArchiveThatNeverReachedItsCommit_GivesTheEarlierOwnerItsPathsBack()
    {
        string path = Path.Combine(Dest, "a.txt"), folder = Path.Combine(Dest, "d");
        var names = new ExtractionNameRegistry { CurrentArchive = "first" };
        await PlaceAsync(names, path, ConflictBehavior.Overwrite);
        names.ClaimFolder(folder, Dest);
        names.CommitStarts();
        names.EndArchive();

        names.CurrentArchive = "second";
        await PlaceAsync(names, path, ConflictBehavior.Overwrite);
        names.ClaimFolder(folder, Dest);
        names.EndArchive();

        names.NotWhollyOnDisk("first").Should().BeFalse();
        names.IsTaken(path).Should().BeTrue();
        names.IsTaken(folder).Should().BeTrue();

        names.CurrentArchive = "third";
        await PlaceAsync(names, path, ConflictBehavior.Overwrite);
        names.CommitStarts();
        names.EndArchive();
        names.NotWhollyOnDisk("first").Should().BeTrue("the third archive's file replaced the first one's");
        names.NotWhollyOnDisk("second").Should().BeFalse();
    }

    [Fact]
    public async Task OnceTheCommitStarted_WhatWasWrittenStaysClaimed()
    {
        string written = Path.Combine(Dest, "a.txt"), failed = Path.Combine(Dest, "b.txt");
        var names = new ExtractionNameRegistry { CurrentArchive = "first" };
        await PlaceAsync(names, written, ConflictBehavior.Skip);
        await PlaceAsync(names, failed, ConflictBehavior.Skip);
        names.NotWritten(failed);
        names.IsTaken(failed).Should().BeTrue("within its archive the name stays taken");
        names.CommitStarts();

        names.EndArchive();

        names.IsTaken(written).Should().BeTrue();
        names.IsTaken(failed).Should().BeFalse();
    }
}
