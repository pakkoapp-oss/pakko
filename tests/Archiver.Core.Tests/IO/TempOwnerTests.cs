using System.Diagnostics;
using System.Text.RegularExpressions;
using Archiver.Core.IO;
using Archiver.Core.Services;
using Archiver.Core.Tests.Helpers;
using Archiver.Core.Tests.Services;
using FluentAssertions;

namespace Archiver.Core.Tests.IO;

/// <summary>
/// T-F263/T-F312: one owner for the names of Pakko's temporary files and folders. A name carries the
/// machine, process id and process start time of its owner; the sweep removes only what a process
/// that no longer runs left behind, and next to a destination (which a sync client or a share can put
/// in front of another machine) only by age for anything it cannot prove is its own machine's.
/// </summary>
public sealed class TempOwnerTests : IDisposable
{
    private const string Here = "m0000aaaa";
    private const string OtherMachine = "m1111bbbb";
    private const int DeadPid = 111;
    private const int LivePid = 222;
    private const long LiveTicks = 638_000_000_000_000_000;
    private const string Guid32 = "0123456789abcdef0123456789abcdef";

    private readonly TempDirectory _temp = new();
    private readonly DateTime _now = DateTime.UtcNow;

    public void Dispose() => _temp.Dispose();

    private static TempOwnerProbe Probe(DateTime utcNow) =>
        new("0000aaaa", (pid, ticks) => pid == LivePid && (ticks is null || ticks == LiveTicks), utcNow);

    private string Dir(string name)
    {
        string path = Path.Combine(_temp.Path, name);
        Directory.CreateDirectory(Path.Combine(path, "sub"));
        File.WriteAllText(Path.Combine(path, "sub", "staged.txt"), "staged");
        return path;
    }

    private string FileIn(string name)
    {
        string path = Path.Combine(_temp.Path, name);
        File.WriteAllText(path, "partial archive");
        return path;
    }

    private void Sweep(string prefix, TempScope scope, DateTime? utcNow = null, string suffix = "") =>
        TempOwner.SweepStale(_temp.Path, prefix, suffix, scope, Probe(utcNow ?? _now));

    [Fact]
    public void CurrentTag_NamesMachineProcessAndStartTime()
    {
        using var current = Process.GetCurrentProcess();

        TempOwner.CurrentTag.Should().MatchRegex("^m[0-9a-f]{8}-[0-9]+-[0-9]+$");
        TempOwner.CurrentTag.Should().EndWith($"-{Environment.ProcessId}-{current.StartTime.ToUniversalTime().Ticks}");
    }

    [Fact]
    public void NewName_IsPrefixTagUniquePartAndSuffix()
    {
        string a = TempOwner.NewName(".pakko-a-", ".tmp");
        string b = TempOwner.NewName(".pakko-a-", ".tmp");

        a.Should().MatchRegex("^" + Regex.Escape(".pakko-a-" + TempOwner.CurrentTag) + "-[0-9a-f]{32}" + Regex.Escape(".tmp") + "$");
        a.Should().NotBe(b);
    }

    [Fact]
    public void IsRunningHere_CurrentTag_True() =>
        TempOwner.IsRunningHere(TempOwner.CurrentTag).Should().BeTrue();

    [Fact]
    public void IsRunningHere_CurrentPidWithOtherStartTime_FalseAsAReusedPid()
    {
        using var current = Process.GetCurrentProcess();
        long otherTicks = current.StartTime.ToUniversalTime().Ticks - TimeSpan.TicksPerHour;

        TempOwner.IsRunningHere($"{Here}-{Environment.ProcessId}-{otherTicks}").Should().BeFalse();
    }

    // v1.6.0's preview and nested-archive folders are named "<pid>-<start ticks>": a v1.6.0 window
    // still open next to a newer one must keep its files.
    [Fact]
    public void IsRunningHere_OlderPidAndTicksName_CurrentProcess_True()
    {
        using var current = Process.GetCurrentProcess();

        TempOwner.IsRunningHere($"{Environment.ProcessId}-{current.StartTime.ToUniversalTime().Ticks}").Should().BeTrue();
    }

    [Theory]
    [InlineData(Guid32)]
    [InlineData("12-")]
    [InlineData("-5")]
    [InlineData("1-2-3")]
    [InlineData("..")]
    [InlineData("mzzzzzzzz-1-2")]
    public void IsRunningHere_UnparsableName_False(string name) =>
        TempOwner.IsRunningHere(name).Should().BeFalse();

    [Fact]
    public void Sweep_ThisMachine_DeadOwnerRemoved_LiveOwnerKept()
    {
        string dead = Dir($".pakko-x-{Here}-{DeadPid}-{LiveTicks}-{Guid32}");
        string reused = Dir($".pakko-x-{Here}-{LivePid}-{LiveTicks + 1}-{Guid32}");
        string live = Dir($".pakko-x-{Here}-{LivePid}-{LiveTicks}-{Guid32}");

        Sweep(".pakko-x-", TempScope.Destination);

        Directory.Exists(dead).Should().BeFalse();
        Directory.Exists(reused).Should().BeFalse();
        Directory.Exists(live).Should().BeTrue();
    }

    // A destination in a synced folder or on a share: this machine cannot tell whether another
    // machine's process still runs.
    [Fact]
    public void Sweep_Destination_OtherMachine_RemovedOnlyOnceOld()
    {
        string foreign = Dir($".pakko-x-{OtherMachine}-{DeadPid}-{LiveTicks}-{Guid32}");

        Sweep(".pakko-x-", TempScope.Destination);
        Directory.Exists(foreign).Should().BeTrue();

        Sweep(".pakko-x-", TempScope.Destination, _now.AddDays(2));
        Directory.Exists(foreign).Should().BeFalse();
    }

    // v1.6.0 named extraction staging ".pakko-x-<pid>-<guid>": no machine, so only age next to a
    // destination.
    [Fact]
    public void Sweep_Destination_OlderPidOnlyName_RemovedOnlyOnceOld()
    {
        string older = Dir($".pakko-x-{DeadPid}-{Guid32}");

        Sweep(".pakko-x-", TempScope.Destination);
        Directory.Exists(older).Should().BeTrue();

        Sweep(".pakko-x-", TempScope.Destination, _now.AddDays(2));
        Directory.Exists(older).Should().BeFalse();
    }

    [Fact]
    public void Sweep_UnownedName_RemovedOnlyOnceOld()
    {
        string unowned = Dir($".pakko-tmp-{Guid32}");

        Sweep(".pakko-tmp-", TempScope.Destination);
        Directory.Exists(unowned).Should().BeTrue();

        Sweep(".pakko-tmp-", TempScope.Destination, _now.AddDays(2));
        Directory.Exists(unowned).Should().BeFalse();
    }

    // %TEMP% is this machine's alone: an older pid-only name is decided by its process.
    [Fact]
    public void Sweep_LocalTemp_OlderPidOnlyName_DecidedByProcess()
    {
        string dead = Dir($"PakkoTarStage_{DeadPid}_{Guid32}");
        string live = Dir($"PakkoTarStage_{LivePid}_{Guid32}");

        Sweep("PakkoTarStage_", TempScope.LocalTemp(TimeSpan.FromDays(1)));

        Directory.Exists(dead).Should().BeFalse();
        Directory.Exists(live).Should().BeTrue();
    }

    [Fact]
    public void Sweep_File_DeadOwnerRemoved_FixedOlderNameUntouched()
    {
        string dead = FileIn($".pakko-a-{Here}-{DeadPid}-{LiveTicks}-{Guid32}.tmp");
        string olderFixedName = FileIn("big3.zip.tmp");

        Sweep(".pakko-a-", TempScope.Destination, suffix: ".tmp");

        File.Exists(dead).Should().BeFalse();
        File.Exists(olderFixedName).Should().BeTrue();
    }

    // T-F528: one listing for several names; each entry is judged by the name it matched, suffix too.
    [Fact]
    public void Sweep_SeveralNames_EachJudgedByItsOwn()
    {
        string deadRoot = Dir($".pakko-w-{Here}-{DeadPid}-{LiveTicks}-{Guid32}");
        string liveRoot = Dir($".pakko-w-{Here}-{LivePid}-{LiveTicks}-{Guid32}");
        string deadTemp = FileIn($".pakko-a-{Here}-{DeadPid}-{LiveTicks}-{Guid32}.tmp");
        string deadStaging = Dir($".pakko-x-{Here}-{DeadPid}-{LiveTicks}-{Guid32}");
        string unlisted = Dir($".pakko-q-{Here}-{DeadPid}-{LiveTicks}-{Guid32}");

        TempOwner.SweepStale(_temp.Path, [(".pakko-w-", ""), (".pakko-x-", ""), (".pakko-a-", ".tmp")], TempScope.Destination, Probe(_now));

        Directory.Exists(deadRoot).Should().BeFalse();
        Directory.Exists(liveRoot).Should().BeTrue();
        File.Exists(deadTemp).Should().BeFalse();
        Directory.Exists(deadStaging).Should().BeFalse();
        Directory.Exists(unlisted).Should().BeTrue("no name of the sweep matches it");
    }

    [Fact]
    public void Sweep_FolderWithJunctionDeepInside_RemovesLinkNotItsTarget()
    {
        string userFolder = Path.Combine(_temp.Path, "user");
        Directory.CreateDirectory(userFolder);
        File.WriteAllText(Path.Combine(userFolder, "keep.txt"), "user data");
        string dead = Dir($".pakko-x-{Here}-{DeadPid}-{LiveTicks}-{Guid32}");
        DirectoryJunction.Create(Path.Combine(dead, "sub", "link"), userFolder);

        Sweep(".pakko-x-", TempScope.Destination);

        Directory.Exists(dead).Should().BeFalse();
        File.ReadAllText(Path.Combine(userFolder, "keep.txt")).Should().Be("user data");
    }

    [Fact]
    public void Sweep_FolderWithReadOnlyFile_Removed()
    {
        string dead = Dir($".pakko-x-{Here}-{DeadPid}-{LiveTicks}-{Guid32}");
        File.SetAttributes(Path.Combine(dead, "sub", "staged.txt"), FileAttributes.ReadOnly);

        Sweep(".pakko-x-", TempScope.Destination);

        Directory.Exists(dead).Should().BeFalse();
    }

    // T-F511: the CLI and the App remove their temp files and folders through TryRemove; a name
    // Windows trims would reach its twin, so it is refused and both stay.
    [Fact]
    public void TryRemove_NameWindowsTrims_LeavesTheTwin()
    {
        string twin = FileIn("a.txt");
        string literal = Path.Combine(_temp.Path, "a.txt.");
        File.WriteAllText(@"\\?\" + literal, "literal");

        TempOwner.TryRemove(literal).Should().BeFalse();

        File.Exists(twin).Should().BeTrue();
        File.Exists(@"\\?\" + literal).Should().BeTrue();
        File.Delete(@"\\?\" + literal);
    }

    // T-F533: a destination typed as \\?\C:\w\out. is opened as written, so its work root is Pakko's
    // own folder there, not a twin's; it was refused and stayed until the next run swept it.
    [Fact]
    public void TryRemove_LiteralPathWindowsWouldTrim_RemovedAndTheTwinKept()
    {
        string twin = Dir("out");
        string literalDestination = @"\\?\" + Path.Combine(_temp.Path, "out.");
        string root = Path.Combine(literalDestination, ".pakko-root");
        Directory.CreateDirectory(Path.Combine(root, "sub"));
        File.WriteAllText(Path.Combine(root, "sub", "staged.txt"), "x");

        TempOwner.TryRemove(root).Should().BeTrue();

        Directory.Exists(root).Should().BeFalse();
        Directory.Exists(literalDestination).Should().BeTrue();
        Directory.Exists(twin).Should().BeTrue();
        Directory.Delete(literalDestination);
    }

    // T-F547: names Windows trims inside Pakko's own folder, read-only: the flag was cleared through a
    // normalized path and "d " was never entered, so the recursive delete stopped and the folder stayed.
    [Fact]
    public void TryRemove_ReadOnlyNamesWindowsTrimsInside_Removed()
    {
        string folder = Dir("staging");
        string literal = @"\\?\" + folder;
        Directory.CreateDirectory(Path.Combine(literal, "d "));
        foreach (string name in new[] { "a.txt.", "b.txt ", Path.Combine("d ", "x.txt") })
        {
            string file = Path.Combine(literal, name);
            File.WriteAllText(file, "x");
            File.SetAttributes(file, FileAttributes.ReadOnly);
        }

        TempOwner.TryRemove(folder).Should().BeTrue();

        Directory.Exists(literal).Should().BeFalse();
    }

    // T-F549: a literal root Windows would trim ("out." mid-path) was walked as nothing, so its
    // read-only file was never cleared and the recursive delete stopped.
    [Fact]
    public void TryRemove_LiteralRootWindowsWouldTrim_ReadOnlyFileInside_Removed()
    {
        string literalDestination = @"\\?\" + Path.Combine(_temp.Path, "out.");
        string root = Path.Combine(literalDestination, ".pakko-root");
        Directory.CreateDirectory(Path.Combine(root, "sub"));
        string file = Path.Combine(root, "sub", "staged.txt");
        File.WriteAllText(file, "x");
        File.SetAttributes(file, FileAttributes.ReadOnly);

        TempOwner.TryRemove(root).Should().BeTrue();

        Directory.Exists(root).Should().BeFalse();
        Directory.Delete(literalDestination);
    }

    // T-F552: .NET and Windows take "\??\" as the "\\?\" prefix; Literal made "\\?\\??\C:\...", found
    // nothing there and reported the folder removed while it stayed.
    [Fact]
    public void TryRemove_NtPrefixedPath_RemovesTheFolder()
    {
        // "nt." - a name Windows trims: only a literal spelling reaches it, so the plain branch's refusal shows.
        string folder = Path.Combine(_temp.Path, "nt.");
        Directory.CreateDirectory(@"\\?\" + Path.Combine(folder, "sub"));
        File.WriteAllText(@"\\?\" + Path.Combine(folder, "sub", "a.txt"), "x");

        TempOwner.TryRemove(@"\??\" + folder).Should().BeTrue();

        Directory.Exists(@"\\?\" + folder).Should().BeFalse();
    }

    // T-F549: a NUL reached new FileInfo and threw ArgumentException out of a Core method.
    [Fact]
    public void TryRemove_LiteralPathWithNul_RefusedWithoutThrowing()
    {
        string path = @"\\?\" + Path.Combine(_temp.Path, "a\0b");

        TempOwner.TryRemove(path).Should().BeFalse();
    }

    // T-F533: the literal exception is only for \\?\; written plainly the same name still reaches the twin.
    [Fact]
    public void TryRemove_PlainPathWindowsWouldTrim_StillRefused()
    {
        string twin = Dir("out");

        TempOwner.TryRemove(Path.Combine(_temp.Path, "out.")).Should().BeFalse();

        Directory.Exists(twin).Should().BeTrue();
    }

    // T-F511: SweepStaleInTemp is public and, with no prefix, removes any old entry it cannot read
    // an owner from; outside %TEMP% such an entry may be the user's.
    [Fact]
    public void SweepStaleInTemp_FolderOutsideTemp_LeavesItsOldEntries()
    {
        string outside = Path.Combine(AppContext.BaseDirectory, "sweep-outside-" + Guid32);
        Directory.CreateDirectory(Path.Combine(outside, "photos"));
        try
        {
            Directory.SetCreationTimeUtc(Path.Combine(outside, "photos"), _now.AddDays(-30));

            TempOwner.SweepStaleInTemp(outside, "", TimeSpan.FromDays(1));

            Directory.Exists(Path.Combine(outside, "photos")).Should().BeTrue();
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    // T-F511 review: the -si/-so staging root (%TEMP%\Archiver.CLI.Stdin) planted as a junction to a
    // user's folder. The sweep listed through it and removed every old entry it found there.
    [Fact]
    public void SweepStaleInTemp_RootIsALinkOutOfTemp_LeavesWhatIsBehindIt()
    {
        string outside = Path.Combine(AppContext.BaseDirectory, "sweep-behind-link-" + Guid32);
        Directory.CreateDirectory(Path.Combine(outside, "photos"));
        string link = Path.Combine(_temp.Path, "Archiver.CLI.Stdin");
        try
        {
            Directory.SetCreationTimeUtc(Path.Combine(outside, "photos"), _now.AddDays(-30));
            DirectoryJunction.Create(link, outside);

            TempOwner.SweepStaleInTemp(link, "", TimeSpan.FromDays(1));

            Directory.Exists(Path.Combine(outside, "photos")).Should().BeTrue("what a link reaches is not Pakko's");
        }
        finally
        {
            if (Directory.Exists(link))
                Directory.Delete(link);
            Directory.Delete(outside, recursive: true);
        }
    }

    // T-F659: %TEMP%\PakkoTarSandbox as a junction the user made. The sandbox's sweep takes any old entry, so
    // it removed the folders behind the junction; the folder itself stays usable.
    [Fact]
    public void SweepStale_NoPrefix_FolderIsALink_LeavesWhatIsBehindIt()
    {
        string behind = Dir("behind");
        string photos = Directory.CreateDirectory(Path.Combine(behind, "photos")).FullName;
        Directory.SetCreationTimeUtc(photos, _now.AddDays(-30));
        string link = Path.Combine(_temp.Path, "PakkoTarSandbox");
        DirectoryJunction.Create(link, behind);
        try
        {
            TempOwner.SweepStale(link, "", "", TempScope.LocalTemp(TimeSpan.FromDays(1)) with { TakeBack = true });

            Directory.Exists(photos).Should().BeTrue();
        }
        finally
        {
            Directory.Delete(link);
        }
    }

    // T-F659: %TEMP% itself is swept by a prefix only; without one every old entry in it would go.
    [Fact]
    public void MaySweepInTemp_TempItself_OnlyByAPrefix()
    {
        string temp = Path.GetTempPath();

        TempOwner.MaySweepInTemp(temp, "").Should().BeFalse();
        TempOwner.MaySweepInTemp(temp, "PakkoStdin_").Should().BeTrue();
        TempOwner.MaySweepInTemp(Path.TrimEndingDirectorySeparator(temp).ToUpperInvariant(), "PakkoStdin_").Should().BeTrue();
        TempOwner.MaySweepInTemp(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(temp))!, "PakkoStdin_").Should().BeFalse();
        TempOwner.MaySweepInTemp(_temp.Path, "").Should().BeTrue();
    }

    [Fact]
    public void NewPrivateFolder_ParentMissing_IsMadeToo()
    {
        string parent = Path.Combine(_temp.Path, "gone", "temp");

        string folder = TempOwner.NewPrivateFolder(parent, "PakkoStdin_");

        Directory.Exists(folder).Should().BeTrue();
        Path.GetDirectoryName(folder).Should().Be(parent);
    }

    [Theory]
    [InlineData(@"T:\PakkoPreview", @"T:\", true)]
    [InlineData(@"T:\Temp\PakkoPreview", @"T:\Temp\", true)]
    [InlineData(@"T:\", @"T:\", false)]
    [InlineData(@"T:\Temp\", @"T:\Temp", false)]
    [InlineData(@"T:\Temporary", @"T:\Temp", false)]
    [InlineData(@"U:\PakkoPreview", @"T:\", false)]
    public void IsBelow_ADriveRootToo(string directory, string root, bool expected) =>
        TempOwner.IsBelow(directory, root).Should().Be(expected);

    // T-F659: in a %TEMP% others can write to, an entry of another account's may be a trap for the sweep.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Sweep_LocalTemp_OnlyWhatThisAccountOwns(bool ours)
    {
        string dead = Dir("PakkoPreview_m00000000-1-1-" + Guid32);
        var probe = new TempOwnerProbe("00000000", (_, _) => false, _now) { IsOurs = _ => ours };

        TempOwner.SweepStale(_temp.Path, "PakkoPreview_", "", TempScope.LocalTemp(TimeSpan.FromDays(1)), probe);

        Directory.Exists(dead).Should().Be(!ours);
    }

    [Fact]
    public void IsOurs_ByTheOwner_FalseWhereItCannotBeRead()
    {
        IsOurs(_temp.Path, asItself: true).Should().BeTrue();
        IsOurs(Environment.GetFolderPath(Environment.SpecialFolder.Windows), asItself: true).Should().BeFalse("TrustedInstaller owns it");
        IsOurs(_temp.Path, asItself: false).Should().BeFalse("without READ_CONTROL the owner cannot be read");

        static bool IsOurs(string path, bool asItself)
        {
            using var folder = HeldFolder.OpenToSweep(@"\\?\" + path, asItself);
            return folder!.Allows(TempOwner.IsOurs);
        }
    }

    [Fact]
    public void NewPrivateFolder_LongerThanMaxPath_IsMade()
    {
        string parent = Path.Combine(_temp.Path, new string('a', 120), new string('b', 120));

        string folder = TempOwner.NewPrivateFolder(parent, "PakkoPreview_");

        Directory.Exists(folder).Should().BeTrue();
    }

    [Fact]
    public void CreatePrivate_ParentMissing_IsMadeToo()
    {
        string folder = Path.Combine(_temp.Path, "missing", "PakkoTarStage_x");

        TempOwner.CreatePrivate(folder);

        Directory.Exists(folder).Should().BeTrue();
    }

    [Fact]
    public void NewPrivateFolder_ParentIsAFile_ThrowsIOException()
    {
        Action act = () => TempOwner.NewPrivateFolder(FileIn("temp"), "PakkoStdin_");

        act.Should().Throw<IOException>();
    }

    [Fact]
    public void SweepStaleInTemp_OldUnownedEntryInTemp_Removed()
    {
        string old = Dir("photos");
        Directory.SetCreationTimeUtc(old, _now.AddDays(-30));

        TempOwner.SweepStaleInTemp(_temp.Path, "", TimeSpan.FromDays(1));

        Directory.Exists(old).Should().BeFalse();
    }

    [Fact]
    public void TryRemove_FolderWithReadOnlyFileAndMissingPath_Removed()
    {
        string folder = Dir("staging");
        File.SetAttributes(Path.Combine(folder, "sub", "staged.txt"), FileAttributes.ReadOnly);

        TempOwner.TryRemove(folder).Should().BeTrue();
        TempOwner.TryRemove(folder).Should().BeTrue("a path already gone is removed");

        Directory.Exists(folder).Should().BeFalse();
    }

    [Fact]
    public void Sweep_OtherNamesAndMissingFolder_Untouched()
    {
        string other = Dir("photos");
        string otherPrefix = Dir($".pakko-tmp-{Here}-{DeadPid}-{LiveTicks}-{Guid32}");

        Sweep(".pakko-x-", TempScope.Destination);
        Action missing = () => TempOwner.SweepStale(Path.Combine(_temp.Path, "missing"), ".pakko-x-", "", TempScope.Destination, Probe(_now));

        Directory.Exists(other).Should().BeTrue();
        Directory.Exists(otherPrefix).Should().BeTrue();
        missing.Should().NotThrow();
    }

    [Fact]
    public void Sweep_HeldFile_StaysAndDoesNotThrow()
    {
        string dead = FileIn($".pakko-a-{Here}-{DeadPid}-{LiveTicks}-{Guid32}.tmp");

        using (new FileStream(dead, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Action act = () => Sweep(".pakko-a-", TempScope.Destination, suffix: ".tmp");
            act.Should().NotThrow();
        }

        File.Exists(dead).Should().BeTrue();
    }

    // T-F316: what a walk of a folder holding the run's destination must leave out.
    [Fact]
    public void IsOwnBelow_ThisProcessNamesBelowTheRoot_AreOwn()
    {
        const string root = @"C:\data\src";

        TempOwner.IsOwnBelow(root, Path.Combine(root, TempOwner.NewName(".pakko-a-", ".tmp"))).Should().BeTrue();
        TempOwner.IsOwnBelow(root, Path.Combine(root, "sub", TempOwner.NewName(".pakko-tmp-"), "chunk.bin")).Should().BeTrue();
        TempOwner.IsOwnBelow(root, Path.Combine(root, "a.txt")).Should().BeFalse();
        TempOwner.IsOwnBelow(root, Path.Combine(root, $".pakko-a-{Here}-{DeadPid}-1-{Guid32}.tmp"))
            .Should().BeFalse("another process's file is not this run's to hide");
    }

    // T-F531: ZIP's walk gives a name Windows trims, and what is below it, by its literal path.
    [Fact]
    public void IsOwnBelow_LiteralEntryBelowAPlainRoot_IsJudgedBelowTheRoot()
    {
        const string root = @"C:\data\src";
        string literal = @"\\?\" + root;

        TempOwner.IsOwnBelow(root, Path.Combine(literal, "d.", TempOwner.NewName(".pakko-a-", ".tmp"))).Should().BeTrue();
        TempOwner.IsOwnBelow(root, Path.Combine(literal, "d.", "a.txt ")).Should().BeFalse();
        string ownRoot = Path.Combine(@"C:\Temp", TempOwner.NewName(".pakko-x-"));
        TempOwner.IsOwnBelow(ownRoot, Path.Combine(@"\\?\" + ownRoot, "d.", "a.txt")).Should().BeFalse("the root's own name is not below it");
    }

    [Fact]
    public void IsOwnBelow_RootItselfCarriesTheTag_ItsContentIsNotOwn()
    {
        string root = Path.Combine(@"C:\Temp", TempOwner.NewName(".pakko-x-"));

        TempOwner.IsOwnBelow(root, root).Should().BeFalse();
        TempOwner.IsOwnBelow(root, Path.Combine(root, "a.txt")).Should().BeFalse();
    }

    // T-F527: a folder (and what is in it) whose DACL lets the user nothing - what a compromised
    // sandboxed run can leave - is taken back by its owner and removed; a junction in it goes as a
    // link, and the folder it leads to keeps its files and its DACL.
    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void TryRemove_AFolderThatLetsItsOwnerNothing_IsTakenBackAndRemoved()
    {
        string outside = Path.Combine(_temp.Path, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "keep.txt"), "keep");
        string outsideDacl = RawDacl.Sddl(outside);
        string root = Path.Combine(_temp.Path, TempOwner.NewName(".pakko-sandbox-"));
        string locked = Path.Combine(root, "out", "x");
        Directory.CreateDirectory(Path.Combine(locked, "sub"));
        File.WriteAllText(Path.Combine(locked, "sub", "f.txt"), "f");
        ZipArchiveServiceArchiveTests.TryCreateJunction(Path.Combine(locked, "link"), outside).Should().BeTrue();
        foreach (string path in new[] { Path.Combine(locked, "sub", "f.txt"), Path.Combine(locked, "sub"), locked })
            RawDacl.Write(path, "D:P(A;OICI;FA;;;SY)");
        Action list = () => Directory.GetFiles(locked);
        list.Should().Throw<UnauthorizedAccessException>();

        TempOwner.TryRemove(root).Should().BeFalse("only a quarantine root, private to the user from its birth, is taken back");
        Directory.Exists(locked).Should().BeTrue();

        TempOwner.TryRemoveQuarantine(root).Should().BeTrue();

        Directory.Exists(root).Should().BeFalse();
        File.ReadAllText(Path.Combine(outside, "keep.txt")).Should().Be("keep");
        RawDacl.Sddl(outside).Should().Be(outsideDacl);
    }

    // A sweep of a folder another principal can write to (a destination's work roots) takes nothing back:
    // a planted folder there could steer the walk. The quarantine's sweep does.
    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void SweepStale_TakesBackOnlyForTheQuarantine()
    {
        string stale = Path.Combine(_temp.Path, ".pakko-w-" + "m00000000-1-1-" + Guid.NewGuid().ToString("N"));
        string locked = Path.Combine(stale, "x");
        Directory.CreateDirectory(locked);
        File.WriteAllText(Path.Combine(locked, "f.txt"), "f");
        RawDacl.Write(locked, "D:P(A;OICI;FA;;;SY)");
        var probe = new TempOwnerProbe("00000000", (_, _) => false, DateTime.UtcNow);

        TempOwner.SweepStale(_temp.Path, ".pakko-w-", "", TempScope.Destination, probe);

        Directory.Exists(locked).Should().BeTrue();

        TempOwner.SweepStale(_temp.Path, ".pakko-w-", "", TempScope.Destination with { TakeBack = true }, probe);

        Directory.Exists(stale).Should().BeFalse();
    }

    // T-F659: an account that may write in the folder swaps a subfolder for a junction once it was listed.
    // By path the read-only flag came off the user's file behind the junction.
    [Fact]
    public void Sweep_SubfolderSwappedForAJunctionWhileRemoved_LeavesWhatIsBehindIt()
    {
        string victim = VictimWithReadOnly("staged.txt");
        string dead = Dir($".pakko-x-{Here}-{DeadPid}-{LiveTicks}-{Guid32}");
        string sub = Path.Combine(dead, "sub");
        File.SetAttributes(Path.Combine(sub, "staged.txt"), FileAttributes.ReadOnly);
        bool swapped = false;

        SweepWhile(".pakko-x-", name =>
        {
            if (name != "staged.txt" || swapped)
                return;
            Directory.Move(sub, Path.Combine(_temp.Path, "moved"));
            DirectoryJunction.Create(sub, victim);
            swapped = true;
        });

        swapped.Should().BeTrue();
        ShouldBeUntouched(victim, "staged.txt");
    }

    // T-F659: the same without a new name: a folder emptied and made a junction in place while it is held.
    [Fact]
    public void Sweep_SubfolderMadeAJunctionInPlaceWhileRemoved_LeavesWhatIsBehindIt()
    {
        string victim = VictimWithReadOnly("staged.txt");
        string dead = Dir($".pakko-x-{Here}-{DeadPid}-{LiveTicks}-{Guid32}");
        string sub = Path.Combine(dead, "sub");
        File.SetAttributes(Path.Combine(sub, "staged.txt"), FileAttributes.ReadOnly);
        bool swapped = false;

        SweepWhile(".pakko-x-", name =>
        {
            if (name != "staged.txt" || swapped)
                return;
            File.SetAttributes(Path.Combine(sub, "staged.txt"), FileAttributes.Normal);
            File.Delete(Path.Combine(sub, "staged.txt"));
            JunctionInPlace.Make(sub, victim);
            swapped = true;
        });

        swapped.Should().BeTrue();
        ShouldBeUntouched(victim, "staged.txt");
        Path.Exists(sub).Should().BeFalse("the junction goes as a link");
        Sweep(".pakko-x-", TempScope.Destination);
        Directory.Exists(dead).Should().BeFalse("a name behind the junction was refused, so the first sweep left the folder");
    }

    // T-F659: the swept folder itself swapped after its entries were listed (%TEMP%\PakkoPreview of v1.14.3).
    [Fact]
    public void Sweep_SweptFolderSwappedForAJunction_LeavesWhatIsBehindIt()
    {
        string stale = $"PakkoPreview_{DeadPid}_{Guid32}";
        string root = Path.Combine(_temp.Path, "root");
        Directory.CreateDirectory(Path.Combine(root, stale));
        string victim = Path.Combine(_temp.Path, "victim");
        Directory.CreateDirectory(Path.Combine(victim, stale));
        File.WriteAllText(Path.Combine(victim, stale, "keep.txt"), "user data");
        bool swapped = false;
        TempOwnerProbe probe = Probe(_now) with
        {
            Removing = _ =>
            {
                if (swapped)
                    return;
                Directory.Move(root, Path.Combine(_temp.Path, "moved"));
                DirectoryJunction.Create(root, victim);
                swapped = true;
            },
        };

        TempOwner.SweepStale(root, "PakkoPreview_", "", TempScope.LocalTemp(TimeSpan.FromDays(1)), probe);

        swapped.Should().BeTrue();
        File.ReadAllText(Path.Combine(victim, stale, "keep.txt")).Should().Be("user data");
        Directory.Exists(Path.Combine(_temp.Path, "moved", stale)).Should().BeFalse("the folder held is the one swept");
    }

    // T-F659: a file with a second name elsewhere: clearing its read-only flag cleared the other name's too.
    [Fact]
    public void TryRemove_ReadOnlyFileWithAnotherName_TheOtherKeepsItsFlag()
    {
        string user = FileIn("user.txt");
        string folder = Dir("staging");
        File.CreateHardLink(Path.Combine(folder, "sub", "linked.txt"), user);
        File.SetAttributes(user, FileAttributes.ReadOnly);

        TempOwner.TryRemove(folder).Should().BeTrue();

        Directory.Exists(folder).Should().BeFalse();
        ShouldBeUntouched(_temp.Path, "user.txt", "partial archive");
    }

    // A folder another program has open without sharing its deletion (a console's current folder) stays,
    // but what is in it and beside it goes.
    [Fact]
    public void TryRemove_OneFolderHeld_TheRestIsRemoved()
    {
        string folder = Dir("staging");
        Directory.CreateDirectory(Path.Combine(folder, "a", "deep"));
        File.WriteAllText(Path.Combine(folder, "z.txt"), "z");
        using (JunctionInPlace.Hold(Path.Combine(folder, "sub")))
        {
            TempOwner.TryRemove(folder).Should().BeFalse();

            Directory.GetFileSystemEntries(folder, "*", SearchOption.AllDirectories).Should().Equal(Path.Combine(folder, "sub"));
        }
        TempOwner.TryRemove(folder).Should().BeTrue();
        Directory.Exists(folder).Should().BeFalse();
    }

    // A share knows only the older delete request, which refuses a read-only file; its flag alone, with no
    // other, was not cleared by a handle at first (0 means "leave them as they are").
    [Theory]
    [InlineData(FileAttributes.ReadOnly)]
    [InlineData(FileAttributes.ReadOnly | FileAttributes.Archive)]
    public void TryRemove_OnAShare_ReadOnlyFileToo(FileAttributes attributes)
    {
        string folder = Dir("staging");
        string share = $@"\\localhost\{folder[0]}$" + folder[2..];
        if (!Directory.Exists(share))
            return; // the drive's own share is open to administrators only
        File.SetAttributes(Path.Combine(folder, "sub", "staged.txt"), attributes);

        TempOwner.TryRemove(share).Should().BeTrue();

        Directory.Exists(folder).Should().BeFalse();
    }

    // T-F659: on a share the server takes the whole path of each open and follows a junction on the way, so there
    // each entry is known by its file number. swapAt: what is about to be removed when the swap is made.
    [Theory]
    [InlineData("staged.txt", FileAttributes.Normal)]
    [InlineData("staged.txt", FileAttributes.ReadOnly)]
    [InlineData("sub", FileAttributes.Normal)]
    [InlineData("", FileAttributes.ReadOnly)]
    public void Sweep_OnAShare_FolderMadeAJunctionWhileRemoved_LeavesWhatIsBehindIt(string swapAt, FileAttributes attributes)
    {
        string share = $@"\\localhost\{_temp.Path[0]}$" + _temp.Path[2..];
        if (!Directory.Exists(share))
            return; // the drive's own share is open to administrators only
        string victim = VictimWithReadOnly("staged.txt");
        File.SetAttributes(Path.Combine(victim, "staged.txt"), attributes);
        Directory.CreateDirectory(Path.Combine(victim, "sub"));
        File.WriteAllText(Path.Combine(victim, "sub", "staged.txt"), "the user's");
        string dead = Dir($".pakko-x-{Here}-{DeadPid}-{LiveTicks}-{Guid32}");
        string sub = Path.Combine(dead, "sub");
        string staged = Path.Combine(sub, "staged.txt");
        File.SetAttributes(staged, attributes);
        string swappedAt = swapAt.Length == 0 ? Path.GetFileName(dead) : swapAt;
        string swapped = swapAt == "staged.txt" ? sub : dead;
        bool done = false;

        TempOwner.SweepStale(share, ".pakko-x-", "", TempScope.Destination, Probe(_now) with
        {
            Removing = name =>
            {
                if (name != swappedAt || done)
                    return;
                File.SetAttributes(staged, FileAttributes.Normal);
                File.Delete(staged);
                if (swapped == dead)
                    Directory.Delete(sub);
                JunctionInPlace.Make(swapped, victim);
                done = true;
            },
        });

        done.Should().BeTrue();
        File.GetAttributes(Path.Combine(victim, "staged.txt")).Should().Be(attributes);
        File.SetAttributes(Path.Combine(victim, "staged.txt"), FileAttributes.Normal); // so the test folder can be removed
        File.Exists(Path.Combine(victim, "sub", "staged.txt")).Should().BeTrue();
        Sweep(".pakko-x-", TempScope.Destination);
        Directory.Exists(dead).Should().BeFalse();
    }

    // The same at the two moments between a folder's opens: opened but not listed yet, and emptied but not deleted yet.
    [Theory]
    [InlineData("/sub")]
    [InlineData("sub/")]
    public void Sweep_OnAShare_FolderSwappedBetweenItsOpens_LeavesWhatIsBehindIt(string swapAt)
    {
        string share = $@"\\localhost\{_temp.Path[0]}$" + _temp.Path[2..];
        if (!Directory.Exists(share))
            return; // the drive's own share is open to administrators only
        bool listsLater = swapAt[0] == '/';
        string victim = Path.Combine(_temp.Path, "victim");
        Directory.CreateDirectory(Path.Combine(victim, "sub"));
        if (listsLater)
            File.WriteAllText(Path.Combine(victim, "sub", "staged.txt"), "the user's");
        string dead = Dir($".pakko-x-{Here}-{DeadPid}-{LiveTicks}-{Guid32}");
        string sub = Path.Combine(dead, "sub");
        bool done = false;

        TempOwner.SweepStale(share, ".pakko-x-", "", TempScope.Destination, Probe(_now) with
        {
            Removing = name =>
            {
                if (name != swapAt || done)
                    return;
                if (listsLater)
                    File.Delete(Path.Combine(sub, "staged.txt"));
                Directory.Move(sub, Path.Combine(_temp.Path, "moved"));
                JunctionInPlace.Make(dead, victim);
                done = true;
            },
        });

        done.Should().BeTrue();
        Directory.Exists(Path.Combine(victim, "sub")).Should().BeTrue();
        File.Exists(Path.Combine(victim, "sub", "staged.txt")).Should().Be(listsLater);
    }

    // A redirector need not know the listing with file numbers (a remote desktop's \\tsclient): there Pakko's own
    // folders still go, as before.
    [Fact]
    public void Remove_ShareThatRefusesTheNumberedListing_StillRemoves()
    {
        string folder = Dir("staging");
        string share = $@"\\?\UNC\localhost\{_temp.Path[0]}$" + _temp.Path[2..];
        if (!Directory.Exists(share))
            return; // the drive's own share is open to administrators only
        using HeldFolder held = HeldFolder.OpenToRemove(share)!;
        held.NumberedListingRefused = true;

        held.Remove("staging", new HeldRemoval(TakeBack: false)).Should().BeTrue();

        Directory.Exists(folder).Should().BeFalse();
    }

    [Fact]
    public void Sweep_OnAShare_RemovesWhatIsStale()
    {
        string share = $@"\\localhost\{_temp.Path[0]}$" + _temp.Path[2..];
        if (!Directory.Exists(share))
            return; // the drive's own share is open to administrators only
        string dead = Dir($".pakko-x-{Here}-{DeadPid}-{LiveTicks}-{Guid32}");
        File.SetAttributes(Path.Combine(dead, "sub", "staged.txt"), FileAttributes.ReadOnly);

        TempOwner.SweepStale(share, ".pakko-x-", "", TempScope.Destination, Probe(_now));

        Directory.Exists(dead).Should().BeFalse();
    }

    // The folder is listed a buffer at a time, about 680 of these names: a held file at the end of one ended the
    // whole folder's removal, and all that is listed after it stayed.
    [Fact]
    public void TryRemove_FilesHeldAcrossTheEndOfAListingBuffer_TheRestIsRemoved()
    {
        string folder = Path.Combine(_temp.Path, "many");
        Directory.CreateDirectory(folder);
        string[] files = [.. Enumerable.Range(0, 1500).Select(i => Path.Combine(folder, $"file{i:0000}.txt"))];
        foreach (string file in files)
            File.WriteAllText(file, "x");
        string[] held = files[600..760];
        FileStream[] handles = [.. held.Select(file => new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))];
        try
        {
            TempOwner.TryRemove(folder).Should().BeFalse();

            Directory.GetFiles(folder).Should().BeEquivalentTo(held);
        }
        finally
        {
            foreach (FileStream handle in handles)
                handle.Dispose();
        }
    }

    // T-F527: a sandboxed run's folder that can be listed but lets nothing in it be deleted, with a junction
    // that lets the user nothing: the junction is given back as itself, never what it leads to.
    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void TryRemoveQuarantine_ALockedJunctionInAListableFolder_IsRemovedAsALink()
    {
        string outside = Dir("outside");
        string outsideDacl = RawDacl.Sddl(outside);
        string root = Path.Combine(_temp.Path, TempOwner.NewName(".pakko-sandbox-"));
        string folder = Path.Combine(root, "x");
        Directory.CreateDirectory(folder);
        string link = Path.Combine(folder, "link");
        DirectoryJunction.Create(link, outside);
        RawDacl.Write(link, "D:P(A;;FA;;;SY)");
        RawDacl.Write(folder, "D:P(A;;0x1200a9;;;WD)");

        TempOwner.TryRemoveQuarantine(root).Should().BeTrue();

        Directory.Exists(root).Should().BeFalse();
        File.Exists(Path.Combine(outside, "sub", "staged.txt")).Should().BeTrue();
        RawDacl.Sddl(outside).Should().Be(outsideDacl);
    }

    // In %TEMP% the owner is asked whatever the scope: a work root goes there too.
    [Fact]
    public void Sweep_OfTempWithADestinationsScope_LeavesWhatAnotherAccountOwns()
    {
        string prefix = $".pakko-t{Guid32[..8]}-";
        string planted = Path.Combine(Path.GetTempPath(), $"{prefix}m00000000-1-1-{Guid32}");
        Directory.CreateDirectory(planted);
        Directory.SetCreationTimeUtc(planted, _now.AddDays(-30));
        try
        {
            var probe = new TempOwnerProbe("00000000", (_, _) => false, _now);
            TempOwner.SweepStale(Path.GetTempPath(), prefix, "", TempScope.Destination, probe with { IsOurs = _ => false });
            Directory.Exists(planted).Should().BeTrue();

            TempOwner.SweepStale(Path.GetTempPath(), prefix, "", TempScope.Destination, probe);
            Directory.Exists(planted).Should().BeFalse();
        }
        finally
        {
            if (Directory.Exists(planted))
                Directory.Delete(planted);
        }
    }

    // A quarantine's sweep may write a DACL, so next to a destination too it takes only what this account owns.
    [Fact]
    public void Sweep_WithTakeBack_LeavesWhatAnotherAccountOwns()
    {
        string planted = Dir(".pakko-sandbox-m00000000-1-1-" + Guid32);
        var probe = new TempOwnerProbe("00000000", (_, _) => false, _now) { IsOurs = _ => false };

        TempOwner.SweepStale(_temp.Path, ".pakko-sandbox-", "", TempScope.Destination with { TakeBack = true }, probe);

        Directory.Exists(planted).Should().BeTrue();
    }

    [Fact]
    public void TryRemove_NameLongerThanWindowsCanHold_RefusedWithoutThrowing() =>
        TempOwner.TryRemove(@"\\?\" + Path.Combine(_temp.Path, new string('n', 20_000))).Should().BeFalse();

    // An empty last name would be the folder above itself, and empty it: at a drive's root, the drive.
    [Fact]
    public void TryRemove_LiteralPathWithSeparatorsToSpare_RemovesNothing()
    {
        string folder = Dir("staging");

        TempOwner.TryRemove(@"\\?\" + folder + @"\\\").Should().BeFalse();

        File.Exists(Path.Combine(folder, "sub", "staged.txt")).Should().BeTrue();
    }

    // One name is found by a pattern Windows matches, which must take what StartsWith took: any case, and no more.
    [Fact]
    public void Sweep_ByOnePrefix_TakesAnyCaseAndNothingElse()
    {
        string upper = Dir("PAKKOPREVIEW_m00000000-1-1-" + Guid32);
        string other = Dir("Pakko_Preview_m00000000-1-1-" + Guid32);
        Directory.SetCreationTimeUtc(other, _now.AddDays(-30));

        TempOwner.SweepStale(_temp.Path, "PakkoPreview_", "", TempScope.LocalTemp(TimeSpan.FromDays(1)), new TempOwnerProbe("00000000", (_, _) => false, _now));

        Directory.Exists(upper).Should().BeFalse();
        Directory.Exists(other).Should().BeTrue();
    }

    [Fact]
    public void TryRemove_ParentMissing_IsGone() =>
        TempOwner.TryRemove(Path.Combine(_temp.Path, "missing", "x")).Should().BeTrue();

    private void SweepWhile(string prefix, Action<string> removing) =>
        TempOwner.SweepStale(_temp.Path, prefix, "", TempScope.Destination, Probe(_now) with { Removing = removing });

    private string VictimWithReadOnly(string name)
    {
        string victim = Path.Combine(_temp.Path, "victim");
        Directory.CreateDirectory(victim);
        File.WriteAllText(Path.Combine(victim, name), "user data");
        File.SetAttributes(Path.Combine(victim, name), FileAttributes.ReadOnly);
        return victim;
    }

    private static void ShouldBeUntouched(string folder, string name, string content = "user data")
    {
        string file = Path.Combine(folder, name);
        FileAttributes attributes = File.GetAttributes(file);
        File.SetAttributes(file, FileAttributes.Normal); // so the test folder can be removed
        attributes.Should().HaveFlag(FileAttributes.ReadOnly);
        File.ReadAllText(file).Should().Be(content);
    }
}
