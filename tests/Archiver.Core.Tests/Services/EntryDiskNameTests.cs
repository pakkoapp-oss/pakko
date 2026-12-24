using Archiver.Core.Services;
using FluentAssertions;

namespace Archiver.Core.Tests.Services;

// T-F420: how an entry name lands on disk, for Pakko and for tar.exe, and the bookkeeping both
// engines share when two entries meet on one path.
public sealed class EntryDiskNameTests
{
    // T-F620: libarchive composes every name it reads; a name that has a composed form may stand
    // for another entry's decomposed one.
    [Theory]
    [InlineData("a.txt", false)]
    [InlineData("e\u0301.txt", false)]
    [InlineData("\u00e9.txt", true)]
    [InlineData("d/\u0439/x.txt", true)]
    [InlineData("\u0434\u0456\u043c.txt", false)]
    [InlineData("\u65e5\u672c.txt", false)]
    [InlineData("\ud55c.txt", true)]
    public void MayStandForADecomposedName_WhenAPartHasAComposedForm(string name, bool expected) =>
        EntryDiskName.MayStandForADecomposedName(name).Should().Be(expected);

    // T-F622: the one place a name's Unicode form is made one; half a surrogate pair stays as it is.
    [Theory]
    [InlineData("e\u0301.txt", "\u00e9.txt")]
    [InlineData("\u00e9.txt", "\u00e9.txt")]
    [InlineData("\u0438\u0306/x", "\u0439/x")]
    public void Composed_IsNfc(string name, string expected) =>
        EntryDiskName.Composed(name).Should().Be(expected);

    // Not theory data: xUnit's serialization does not carry half a surrogate pair through.
    [Fact]
    public void Composed_HalfASurrogatePair_StaysAsItIs()
    {
        EntryDiskName.Composed("a\ud800.txt").Should().Be("a\ud800.txt");
        EntryDiskName.Composed("e\u0301\udc00").Should().Be("e\u0301\udc00");
    }

    // T-F620: only a composed name that repeats in one listing is a pair to keep apart.
    [Fact]
    public void ComposedTwins_AreRepeatedComposedNames_Only()
    {
        string[] names = ["\u00e9.txt", "\u00e9.txt", "\u0439.txt", "a.txt", "a.txt", "d/\u00c9.txt", "D/\u00e9.txt", "\u0434\u0456\u043c.txt", "\u0434\u0456\u043c.txt"];

        EntryDiskName.ComposedTwins(names).Should().BeEquivalentTo("\u00e9.txt", "d/\u00c9.txt");
    }

    // T-F496: the suffix goes after the whole name, so the extension's program never opens it.
    [Theory]
    [InlineData("a.txt", "a.txt.damaged")]
    [InlineData("README", "README.damaged")]
    [InlineData(".bashrc", ".bashrc.damaged")]
    [InlineData("a.tar.gz", "a.tar.gz.damaged")]
    [InlineData("run.exe", "run.exe.damaged")]
    public void Damaged_AddsTheSuffixAfterTheWholeName(string name, string expected) =>
        EntryDiskName.Damaged(name).Should().Be(expected);

    [Fact]
    public void Damaged_NameAtTheLimit_StaysWithin255Units()
    {
        string damaged = EntryDiskName.Damaged(new string('n', 251) + ".txt");

        damaged.Should().HaveLength(255).And.EndWith(EntryDiskName.DamagedSuffix).And.StartWith(new string('n', 247));
    }

    [Fact]
    public void Damaged_CutNeverSplitsASurrogatePair()
    {
        string damaged = EntryDiskName.Damaged(new string('n', 246) + "\U0001F600\U0001F600");

        damaged.Should().Be(new string('n', 246) + EntryDiskName.DamagedSuffix);
    }

    // T-F511: one name, never a path: its separators are characters, and "." or ".." is no step.
    [Theory]
    [InlineData("ok", "ok")]
    [InlineData("x.", "x")]
    [InlineData("a ", "a")]
    [InlineData("a. .", "a")]
    [InlineData(".", "_")]
    [InlineData("..", "_")]
    [InlineData("", "_")]
    [InlineData("a/b", "a_b")]
    [InlineData("a\\b", "a_b")]
    [InlineData("a?b", "a_b")]
    [InlineData("a:b", "a_b")]
    [InlineData("a\tb", "a_b")]
    [InlineData("nul", "_nul")]
    [InlineData("CON", "_CON")]
    [InlineData("CON .txt", "_CON .txt")]
    [InlineData("com1.x", "_com1.x")]
    [InlineData("CONSOLE", "CONSOLE")]
    public void SingleName_IsOneNameWindowsKeeps(string name, string expected)
    {
        EntryDiskName.SingleName(name).Should().Be(expected);
    }

    [Theory]
    [InlineData("a.txt", "a.txt")]
    [InlineData("a.txt.", "a.txt")]
    [InlineData("a.txt .", "a.txt")]
    [InlineData("d./x.txt", "d/x.txt")]
    [InlineData("d /x.txt ", "d/x.txt")]
    [InlineData("./d/x.txt", "d/x.txt")]
    [InlineData("a//b/./c.txt", "a/b/c.txt")]
    [InlineData("What?.txt", "What_.txt")]
    [InlineData("d|e/x<y>.txt", "d_e/x_y_.txt")]
    [InlineData("a\"b*c.txt", "a_b_c.txt")]
    [InlineData("a/.../b.txt", "a/_/b.txt")]
    [InlineData("a/ /b.txt", "a/_/b.txt")]
    [InlineData("d./", "d")]
    public void AsPakkoWrites_ReplacesRefusedCharactersAndDropsTrailingDotsAndSpaces(string name, string expected)
    {
        EntryDiskName.AsPakkoWrites(name).Should().Be(expected);
    }

    // libarchive creates a folder through GetFullPathNameW and opens a file through \\?\ (measured).
    [Theory]
    [InlineData("a.txt.", "a.txt.")]
    [InlineData("d./x.txt", "d/x.txt")]
    [InlineData("d./x.txt ", "d/x.txt ")]
    [InlineData("./a.txt", "a.txt")]
    [InlineData("a?b.txt", "a_b.txt")]
    [InlineData("d?./x|.txt.", "d_/x_.txt.")]
    [InlineData("d./", "d")]
    public void AsTarExeWrites_ReplacesCharactersAndTrimsFoldersOnly(string name, string expected)
    {
        EntryDiskName.AsTarExeWrites(name).Should().Be(expected);
    }

    [Theory]
    [InlineData("a.txt", "A.TXT", true)]
    [InlineData("./a.txt", "a.txt", true)]
    [InlineData("a.txt", "a.txt.", false)]
    [InlineData("d/x.txt", "d./x.txt", false)]
    public void SameName_OnlyCaseAndALeadingDotSlash(string first, string second, bool same)
    {
        EntryDiskName.SameName(first, second).Should().Be(same);
    }

    [Theory]
    [InlineData("a.", true)]
    [InlineData("d /x", true)]
    [InlineData("a?b", true)]
    [InlineData("./a", false)]
    [InlineData("a//b", false)]
    [InlineData("a.b", false)]
    public void Renames_OnlyWhatWindowsWritesAsAnotherName(string name, bool renames)
    {
        EntryDiskName.Renames(name).Should().Be(renames);
    }

    // What Pakko writes is final on Windows: GetFullPath, which a path goes through on its way to
    // the file system, changes nothing more. (Windows alone would keep "d " - a middle part loses
    // only its dots - which Explorer cannot open; Pakko drops the space too, T-F420.)
    [Theory]
    [InlineData("a.txt.")]
    [InlineData("d. /x.txt .")]
    [InlineData("d ./x.txt")]
    [InlineData("a//b/./c.txt")]
    [InlineData("a/.../b?.txt")]
    public void AsPakkoWrites_IsLeftAsItIsByGetFullPath(string name)
    {
        string root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "oracle")) + Path.DirectorySeparatorChar;
        string written = EntryDiskName.AsPakkoWrites(name).Replace('/', Path.DirectorySeparatorChar);

        Path.GetFullPath(Path.Combine(root, written)).Should().Be(root + written);
    }

    [Fact]
    public void Registry_SameNameTwice_TheArchiveIsNotWhollyOnDisk_NotKeptApart()
    {
        var names = new ExtractionNameRegistry { CurrentArchive = @"C:\a.zip" };

        names.Claim(@"C:\o\a.txt", namedDifferently: false);
        bool keepApart = names.MustKeepApart(@"C:\o\a.txt", namedDifferently: false);
        names.Claim(@"C:\o\a.txt", namedDifferently: false);

        keepApart.Should().BeFalse("T-F30: the conflict rule decides");
        names.NotWhollyOnDisk(@"C:\a.zip").Should().BeTrue();
    }

    // x *.zip into one folder: the later archive's file replaced the earlier archive's.
    [Fact]
    public void Registry_AcrossArchives_TheEarlierArchiveLostItsFile()
    {
        var names = new ExtractionNameRegistry { CurrentArchive = @"C:\a1.zip" };
        names.Claim(@"C:\o\a.txt", namedDifferently: false);
        names.CommitStarts();
        names.CurrentArchive = @"C:\a2.tar";

        bool renamedAsInThisArchive = names.WrittenByCurrentArchive(@"C:\o\a.txt");
        names.Claim(@"C:\o\a.txt", namedDifferently: false);
        names.CommitStarts();
        names.EndArchive();

        renamedAsInThisArchive.Should().BeFalse("-aot renames the earlier archive's file, which is on disk");
        names.NotWhollyOnDisk(@"C:\a1.zip").Should().BeTrue();
        names.NotWhollyOnDisk(@"C:\a2.tar").Should().BeFalse();
    }

    [Fact]
    public void Registry_ATwinOnEitherSide_IsKeptApart()
    {
        var names = new ExtractionNameRegistry();
        names.Claim(@"C:\o\a.txt", namedDifferently: true);

        names.MustKeepApart(@"C:\o\a.txt", namedDifferently: false).Should().BeTrue("the earlier one came under another name");
        names.MustKeepApart(@"C:\o\b.txt", namedDifferently: true).Should().BeFalse("nothing is there yet");
    }

    [Fact]
    public void Registry_TwinKnownBeforehand_IsKeptApartOnceClaimed()
    {
        var names = new ExtractionNameRegistry();
        names.KeepApart(@"C:\o\d\x.txt");

        names.MustKeepApart(@"C:\o\d\x.txt", namedDifferently: false).Should().BeFalse("not written yet");
        names.Claim(@"C:\o\d\x.txt", namedDifferently: false);
        names.MustKeepApart(@"C:\o\d\x.txt", namedDifferently: false).Should().BeTrue();
    }
    // T-F420 independent review: a name Windows trims is not the name of the file it lands on -
    // 7-Zip writes "a.txt." as "a.txt_" - so it never replaces a file already there. A refused
    // character turned into '_' is the name 7-Zip writes too.
    [Theory]
    [InlineData("a.txt.", true)]
    [InlineData("a.txt ", true)]
    [InlineData("d./x.txt", true)]
    [InlineData("a/.../b.txt", true)]
    [InlineData("a?b.txt", false)]
    [InlineData("./d//x.txt", false)]
    [InlineData("a.txt", false)]
    [InlineData("../a.txt", false)]
    public void Trims_OnlyTrailingDotsAndSpaces(string name, bool expected)
    {
        EntryDiskName.Trims(name).Should().Be(expected);
    }

    // T-F420 independent review: tar.exe writes "LONGFI~1.TXT" through the short name of an earlier
    // "longfilename.txt" in the quarantine (NTFS resolves an 8.3 alias under \\?\ too), and the
    // first file's data is gone before Pakko sees it.
    [Theory]
    [InlineData(new[] { "longfilename.txt", "LONGFI~1.TXT" }, "LONGFI~1.TXT")]
    [InlineData(new[] { "d/LONGFI~2.TXT", "d/longfilename.txt" }, "d/LONGFI~2.TXT")]
    [InlineData(new[] { "longfoldername/a.txt", "LONGFO~1/b.txt" }, "LONGFO~1/b.txt")]
    [InlineData(new[] { "longfilename.txt", "LO1A2B~1.TXT" }, "LO1A2B~1.TXT")]
    [InlineData(new[] { "longfilename.txt", "d/LONGFI~1.TXT" }, null)]
    [InlineData(new[] { "LONGFI~1.TXT" }, null)]
    [InlineData(new[] { "notes.txt", "LONGFI~1.TXT" }, null)]
    [InlineData(new[] { "a~b.txt", "ab-long-name.txt" }, null)]
    public void ShortNameAliasOfAnother_FindsAnAliasBesideALongName(string[] names, string? expected)
    {
        EntryDiskName.ShortNameAliasOfAnother(names).Should().Be(expected);
    }

    // T-F420 independent review: -aot across archives renames the earlier archive's file, which
    // stays on disk - that archive lost nothing.
    [Fact]
    public void Registry_EarlierFileRenamedAway_EarlierArchiveWhollyOnDisk()
    {
        var names = new ExtractionNameRegistry { CurrentArchive = @"C:\a1.zip" };
        names.Claim(@"C:\o\a.txt", namedDifferently: false);
        names.CurrentArchive = @"C:\a2.zip";

        names.Claim(@"C:\o\a.txt", namedDifferently: false, earlierRenamedAway: true);

        names.NotWhollyOnDisk(@"C:\a1.zip").Should().BeFalse();
    }
}
