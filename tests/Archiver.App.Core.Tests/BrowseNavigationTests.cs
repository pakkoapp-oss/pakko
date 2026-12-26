using Archiver.Core.Models;
using FluentAssertions;

namespace Archiver.App.Core.Tests;

// T-F112: where the Archive Browser's Up goes (T-F107 climb, T-F98 nested levels).
public sealed class BrowseNavigationTests
{
    // T-F319: an archive opened from a browsed real folder that fails to list leaves the user
    // in that folder; every other way in ends on the pending list, as before.
    [Fact]
    public void ListFailure_OpenedFromARealFolder_GoesBackToThatFolder() =>
        BrowseNavigation.DecideListFailure(wasBrowsing: true, ArchiveBrowseScope.RealFileSystem)
            .Should().Be(BrowseListFailureStep.BackToRealFolder);

    [Theory]
    [InlineData(false, ArchiveBrowseScope.Archive)]
    [InlineData(false, ArchiveBrowseScope.RealFileSystem)]
    [InlineData(false, ArchiveBrowseScope.ThisPc)]
    [InlineData(true, ArchiveBrowseScope.Archive)]
    [InlineData(true, ArchiveBrowseScope.ThisPc)]
    public void ListFailure_AnyOtherWayIn_GoesToThePendingList(bool wasBrowsing, ArchiveBrowseScope priorScope) =>
        BrowseNavigation.DecideListFailure(wasBrowsing, priorScope)
            .Should().Be(BrowseListFailureStep.PendingList);

    [Fact]
    public void Up_InsideArchiveFolder_GoesToParentFolder() =>
        BrowseNavigation.DecideUp(ArchiveBrowseScope.Archive, "docs/2026", nestedDepth: 2, @"C:\a\b.zip")
            .Should().Be(BrowseUpStep.ArchiveParentFolder);

    [Fact]
    public void Up_NestedArchiveRoot_PopsOneLevel() =>
        BrowseNavigation.DecideUp(ArchiveBrowseScope.Archive, "", nestedDepth: 1, @"C:\Temp\scope\inner.zip")
            .Should().Be(BrowseUpStep.PopNestedLevel);

    [Fact]
    public void Up_OuterArchiveRoot_GoesToContainingFolder() =>
        BrowseNavigation.DecideUp(ArchiveBrowseScope.Archive, "", nestedDepth: 0, @"C:\a\b.zip")
            .Should().Be(BrowseUpStep.ContainingFolder);

    [Fact]
    public void Up_OuterArchiveRoot_NoContainingFolder_GoesToThisPc() =>
        BrowseNavigation.DecideUp(ArchiveBrowseScope.Archive, "", nestedDepth: 0, archivePath: null)
            .Should().Be(BrowseUpStep.ThisPc);

    [Fact]
    public void Up_RealFolder_GoesToParent() =>
        BrowseNavigation.DecideUp(ArchiveBrowseScope.RealFileSystem, @"C:\a\b", nestedDepth: 0, archivePath: null)
            .Should().Be(BrowseUpStep.RealParentFolder);

    [Fact]
    public void Up_DriveRoot_GoesToThisPc() =>
        BrowseNavigation.DecideUp(ArchiveBrowseScope.RealFileSystem, @"C:\", nestedDepth: 0, archivePath: null)
            .Should().Be(BrowseUpStep.ThisPc);

    [Fact]
    public void Up_ThisPc_DoesNothing() =>
        BrowseNavigation.DecideUp(ArchiveBrowseScope.ThisPc, "", nestedDepth: 0, archivePath: null)
            .Should().Be(BrowseUpStep.None);

    // T-F275 step 3c: an archive that does not list stays open when PAR2 files lie next to it.
    [Theory]
    [InlineData(MessageCode.ZipCorrupted)]
    [InlineData(MessageCode.NotAnArchiveList)]
    [InlineData(MessageCode.FormatNeedsNewerTar)]
    [InlineData(MessageCode.None)]
    [InlineData(null)]
    public void KeepsOpenUnlisted_AFailedListingWithRecoveryFiles_StaysOpen(MessageCode? listingError) =>
        BrowseNavigation.KeepsOpenUnlisted(hasRecoveryFiles: true, listingError).Should().BeTrue();

    // A format the administrator blocked is not damage: PAR2 files do not open it.
    [Theory]
    [InlineData(MessageCode.FormatBlocked)]
    [InlineData(MessageCode.TarExtractionDisabled)]
    public void KeepsOpenUnlisted_RefusedByPolicy_NeverStaysOpen(MessageCode listingError) =>
        BrowseNavigation.KeepsOpenUnlisted(hasRecoveryFiles: true, listingError).Should().BeFalse();

    [Theory]
    [InlineData(MessageCode.ZipCorrupted)]
    [InlineData(MessageCode.FormatBlocked)]
    [InlineData(null)]
    public void KeepsOpenUnlisted_WithoutRecoveryFiles_NeverStaysOpen(MessageCode? listingError) =>
        BrowseNavigation.KeepsOpenUnlisted(hasRecoveryFiles: false, listingError).Should().BeFalse();

    // T-F660: a nested archive is open as a temporary copy; a file put beside that copy went with it on Up
    // or when the window closed.
    [Theory]
    [InlineData(@"C:\Temp\PakkoNested_x\inner.zip", "inner.zip", new[] { @"D:\files\outer.zip" }, @"D:\files\inner")]
    [InlineData(@"C:\Temp\PakkoNested_y\deep.tar.gz", "deep.tar.gz", new[] { @"C:\Temp\PakkoNested_x\inner.zip", @"D:\files\outer.zip" }, @"D:\files\deep")]
    [InlineData(@"C:\Temp\PakkoNested_x\inner.zip", "inner.zip", new[] { @"D:\outer.zip" }, @"D:\inner")]
    [InlineData(@"D:\files\outer.zip", null, new string[0], @"D:\files\outer")]
    [InlineData(@"D:\", null, new string[0], null)]
    public void FolderBesideArchive_IsBesideTheArchiveTheUserHas(string open, string? nestedName, string[] outer, string? expected) =>
        BrowseNavigation.FolderBesideArchive(open, nestedName, outer).Should().Be(expected);

    // The nested name is the outer archive's to choose: whatever it is, the folder is one directly beside that archive.
    [Theory]
    [InlineData("..zip")]
    [InlineData("...zip")]
    [InlineData("....zip")]
    [InlineData("...tar.gz")]
    [InlineData("..tar.gz")]
    [InlineData(".tar.gz")]
    [InlineData(".zip")]
    [InlineData(" .zip")]
    [InlineData(". .zip")]
    [InlineData("CON.zip")]
    [InlineData("a:b.zip")]
    [InlineData("C:.zip")]
    [InlineData("C:")]
    [InlineData("x\\..\\..\\y.zip")]
    [InlineData("x/../../...zip")]
    [InlineData("..")]
    [InlineData("a*?.zip")]
    public void FolderBesideArchive_AnyNestedName_IsOneFolderDirectlyBeside(string nestedName)
    {
        string folder = BrowseNavigation.FolderBesideArchive(@"C:\Temp\PakkoNested_x\copy.zip", nestedName, [@"D:\files\outer.zip"])!;

        folder.Should().StartWith(@"D:\files\");
        string name = folder[@"D:\files\".Length..];
        name.Should().NotBeEmpty().And.NotContainAny("\\", "/", ":", "*", "?");
        Path.GetFullPath(folder).Should().Be(folder, "Windows keeps the name as it is");
    }

    // T-F660: the folder is already the archive's own, and the default mode put a second one of that name in it.
    [Fact]
    public void ExtractToAGivenFolder_AddsNoFolderOfItsOwn()
    {
        string root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "windows-archiver-wrapper.sln")))
            root = Path.GetDirectoryName(root)!;
        string source = File.ReadAllText(Path.Combine(root, "src", "Archiver.App", "ViewModels", "MainViewModel.cs"));

        source.Should().Contain("Mode = destinationOverride is null ? ExtractMode.SeparateFolders : ExtractMode.SingleFolder,");
    }
}
