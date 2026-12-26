using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Archiver.Core.IO;
using Archiver.Core.Services;
using FluentAssertions;

namespace Archiver.App.Core.Tests;

// T-F252: closing one Pakko window deleted every other window's preview and nested-archive files.
// T-F659: each scope is a private folder directly in %TEMP%.
public sealed class ProcessTempFoldersTests : IDisposable
{
    private const string Prefix = "PakkoTest_";
    private const int DeadProcessId = int.MaxValue;

    private readonly string _parent = Path.Combine(Path.GetTempPath(), "PakkoTempFoldersTests", Guid.NewGuid().ToString("N"));

    private string OlderRoot => Path.Combine(_parent, "older");

    public ProcessTempFoldersTests() => Directory.CreateDirectory(_parent);

    public void Dispose()
    {
        try { Directory.Delete(_parent, recursive: true); } catch (DirectoryNotFoundException) { /* already gone */ }
    }

    private ProcessTempFolders Folders() => new(_parent, Prefix, OlderRoot);

    private string DeadScope()
    {
        string machine = TempOwner.CurrentTag.Split('-')[0];
        return Directory.CreateDirectory(Path.Combine(_parent, $"{Prefix}{machine}-{DeadProcessId}-1-{Guid.NewGuid():N}")).FullName;
    }

    [Fact]
    public void CreateScope_IsANewFolderNamedAfterThisProcess()
    {
        ProcessTempFolders folders = Folders();

        string first = folders.CreateScope();
        string second = folders.CreateScope();

        Directory.Exists(first).Should().BeTrue();
        Path.GetDirectoryName(first).Should().Be(_parent);
        Path.GetFileName(first).Should().StartWith(Prefix + TempOwner.CurrentTag + "-");
        second.Should().NotBe(first);
    }

    // %TEMP% moved to another drive lets Authenticated Users change what is in it.
    [Fact]
    [SupportedOSPlatform("windows")]
    public void CreateScope_InAFolderOthersMayChange_LetsInTheUserOnly()
    {
        var parent = new DirectoryInfo(_parent);
        DirectorySecurity open = parent.GetAccessControl();
        open.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            FileSystemRights.Modify, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        parent.SetAccessControl(open);

        string scope = Folders().CreateScope();
        string file = Path.Combine(scope, "previewed.txt");
        File.WriteAllText(file, "plaintext");

        string[] allowed = ["S-1-5-18", "S-1-5-32-544", WindowsIdentity.GetCurrent().User!.Value];
        DirectorySecurity security = new DirectoryInfo(scope).GetAccessControl();
        security.AreAccessRulesProtected.Should().BeTrue();
        Sids(security).Should().BeEquivalentTo(allowed);
        Sids(new FileInfo(file).GetAccessControl()).Should().BeEquivalentTo(allowed);
    }

    [SupportedOSPlatform("windows")]
    private static string[] Sids(FileSystemSecurity security) =>
        [.. security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Select(rule => rule.IdentityReference.Value).Distinct()];

    [Fact]
    public void DeleteOwn_LeavesWhatItDidNotMake()
    {
        ProcessTempFolders mine = Folders();
        string myScope = mine.CreateScope();
        string otherScope = Folders().CreateScope();
        File.WriteAllText(Path.Combine(otherScope, "open.txt"), "still previewed");

        mine.DeleteOwn();

        Directory.Exists(myScope).Should().BeFalse();
        File.Exists(Path.Combine(otherScope, "open.txt")).Should().BeTrue();
    }

    [Fact]
    public void DeleteScope_RemovesThatScopeOnly_AndAMissingOneDoesNotThrow()
    {
        ProcessTempFolders folders = Folders();
        string first = folders.CreateScope();
        string second = folders.CreateScope();

        folders.DeleteScope(first);
        folders.DeleteScope(first);

        Directory.Exists(first).Should().BeFalse();
        Directory.Exists(second).Should().BeTrue();
    }

    // A file still open in the app that previews it blocks the removal; closing the window tries again.
    [Fact]
    public void DeleteScope_FileHeld_DeleteOwnRemovesItLater()
    {
        ProcessTempFolders folders = Folders();
        string scope = folders.CreateScope();
        using (new FileStream(Path.Combine(scope, "held.txt"), FileMode.CreateNew, FileAccess.Write, FileShare.None))
            folders.DeleteScope(scope);
        Directory.Exists(scope).Should().BeTrue();

        folders.DeleteOwn();

        Directory.Exists(scope).Should().BeFalse();
    }

    [Fact]
    public void SweepStale_RemovesDeadProcessesScopes_KeepsLiveOnesAndOtherNames()
    {
        string live = Folders().CreateScope();
        string dead = DeadScope();
        string other = Directory.CreateDirectory(Path.Combine(_parent, "photos")).FullName;

        Folders().SweepStale();

        Directory.Exists(live).Should().BeTrue();
        Directory.Exists(dead).Should().BeFalse();
        Directory.Exists(other).Should().BeTrue();
    }

    // T-F511 PR 2: a recursive Directory.Delete stops at a read-only file, so a previewed file the
    // user or the opening app marked read-only stayed in %TEMP% for good. TempOwner clears it.
    [Fact]
    public void DeleteOwnAndSweepStale_ReadOnlyFile_AreRemoved()
    {
        ProcessTempFolders mine = Folders();
        string myScope = mine.CreateScope();
        string deadScope = DeadScope();
        foreach (string scope in (string[])[myScope, deadScope])
        {
            string file = Path.Combine(scope, "previewed.txt");
            File.WriteAllText(file, "plaintext");
            File.SetAttributes(file, FileAttributes.ReadOnly);
        }

        mine.SweepStale();
        mine.DeleteOwn();

        Directory.Exists(deadScope).Should().BeFalse();
        Directory.Exists(myScope).Should().BeFalse();
    }

    // v1.14.3 and older: one root, one "<pid>-<start ticks>" folder per process. One of them may still
    // run beside this version, for days, and its previews must stay.
    [Fact]
    public void SweepStale_OlderRoot_KeepsARunningProcessesFolder_RemovesTheRest()
    {
        string live = Directory.CreateDirectory(Path.Combine(OlderRoot, TempOwner.ProcessTag)).FullName;
        Directory.SetCreationTimeUtc(live, DateTime.UtcNow.AddDays(-30));
        string dead = Directory.CreateDirectory(Path.Combine(OlderRoot, $"{DeadProcessId}-1", "scope")).Parent!.FullName;
        string guid = Directory.CreateDirectory(Path.Combine(OlderRoot, Guid.NewGuid().ToString("N"))).FullName;
        File.WriteAllText(Path.Combine(OlderRoot, "stray.txt"), "x");

        Folders().SweepStale();

        Directory.GetFileSystemEntries(OlderRoot).Should().Equal(live);
        Directory.Exists(dead).Should().BeFalse();
        Directory.Exists(guid).Should().BeFalse();
    }

    // T-F659: the older root planted, or moved, as a junction. The start-up sweep listed through it and
    // removed every file and folder it found there: none of them names a live process.
    [Fact]
    public void SweepStale_OlderRootIsALink_LeavesWhatIsBehindIt()
    {
        string behind = Path.Combine(_parent, "behind");
        Directory.CreateDirectory(Path.Combine(behind, "photos"));
        File.WriteAllText(Path.Combine(behind, "letter.txt"), "the user's");
        DirectoryJunction.Create(OlderRoot, behind);
        try
        {
            Folders().SweepStale();

            Directory.Exists(Path.Combine(behind, "photos")).Should().BeTrue();
            File.Exists(Path.Combine(behind, "letter.txt")).Should().BeTrue();
        }
        finally
        {
            Directory.Delete(OlderRoot);
        }
    }

    [Fact]
    public void SweepStaleAndDeleteOwn_NothingThere_DoNotThrow()
    {
        ProcessTempFolders folders = new(Path.Combine(_parent, "missing"), Prefix, OlderRoot);

        Action act = () =>
        {
            folders.SweepStale();
            folders.DeleteOwn();
            folders.DeleteOwn();
        };

        act.Should().NotThrow();
    }
}
