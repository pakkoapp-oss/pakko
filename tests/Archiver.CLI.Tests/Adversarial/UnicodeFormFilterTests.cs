using System.IO.Compression;
using FluentAssertions;

namespace Archiver.CLI.Tests.Adversarial;

/// <summary>
/// T-F622: a name typed in one Unicode form ("e" + U+0301, as macOS writes it, or U+00E9, as
/// Windows does) selects or excludes the same name in the other form, in an archive and on disk;
/// a source path typed exactly still opens the folder it names, whatever its form.
/// </summary>
public sealed class UnicodeFormFilterTests : IDisposable
{
    private const string Decomposed = "e\u0301.txt";
    private const string Composed = "\u00e9.txt";
    private readonly AdversarialScratch _scratch = new();

    public void Dispose() => _scratch.Dispose();

    [Theory]
    [InlineData(Composed, Decomposed)]
    [InlineData(Decomposed, Composed)]
    public void Extract_IncludeTypedInTheOtherForm_TakesTheEntry(string typed, string stored)
    {
        string archive = _scratch.Zip("arc.zip", (stored, "WANTED"), ("b.txt", "B"));

        (int exitCode, _, string stdErr) = _scratch.Pakko("x", archive, "-oout", "-i!" + typed);

        exitCode.Should().Be(0, stdErr);
        _scratch.FilesUnder("out").Should().Equal(stored);
    }

    [Fact]
    public void Archive_ExcludeTypedInTheOtherForm_LeavesTheFileOut()
    {
        _scratch.WriteFile(Path.Combine("src", Decomposed), "LEFT OUT");
        _scratch.WriteFile(@"src\b.txt", "B");

        (int exitCode, _, string stdErr) = _scratch.Pakko("a", "o.zip", "src", "-xr!" + Composed);

        exitCode.Should().Be(0, stdErr);
        Names(_scratch.Inside("o.zip")).Should().Equal("src/b.txt");
    }

    [Fact]
    public void Archive_ADecomposedFolderTypedExactly_IsArchived()
    {
        string folder = "d" + Decomposed[..^4];
        _scratch.WriteFile(Path.Combine(folder, "x.txt"), "X");

        (int exitCode, _, string stdErr) = _scratch.Pakko("a", "o.zip", folder);

        exitCode.Should().Be(0, stdErr);
        Names(_scratch.Inside("o.zip")).Should().Equal(folder + "/x.txt");
    }

    private static List<string> Names(string zip)
    {
        using ZipArchive archive = ZipFile.OpenRead(zip);
        return [.. archive.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal)];
    }
}
