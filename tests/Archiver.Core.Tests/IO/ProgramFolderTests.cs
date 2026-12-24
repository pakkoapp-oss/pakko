using Archiver.Core.IO;
using FluentAssertions;

namespace Archiver.Core.Tests.IO;

// T-F654: the folder of Pakko's own files, when the exe was started through a link and when it was not. The published exe
// through real links: CliLinkedExeSubprocessTests.
public sealed class ProgramFolderTests : IDisposable
{
    private static readonly string SrcRoot = Path.Combine(FindRepoRoot(), "src");
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("PakkoProgramFolder");

    public void Dispose() => _temp.Delete(recursive: true);

    [Fact]
    public void ThisProcess_IsNotALink_ItsBaseDirectory() => ProgramFolder.Own.Should().Be(AppContext.BaseDirectory);

    [Theory]
    [InlineData("")]
    [InlineData("\\")]
    public void AnOrdinaryExe_ItsBaseDirectoryAsGiven(string end)
    {
        string exe = Exe("app");
        string folder = Path.GetDirectoryName(exe)! + end;

        ProgramFolder.Of(exe, folder).Should().Be(folder);
    }

    [Fact]
    public void NoProcessPath_TheBaseDirectory() => ProgramFolder.Of(null, @"C:\app\").Should().Be(@"C:\app\");

    [Theory]
    [InlineData(@"C:\no-such-folder-of-pakko\pakko.exe", @"C:\no-such-folder-of-pakko\")]
    [InlineData("pakko.exe", @"C:\app\")]
    [InlineData("", @"C:\app\")]
    [InlineData(@"C:\", @"C:\")]
    public void AProcessPathThatLeadsNowhere_TheBaseDirectory(string processPath, string baseDirectory) =>
        ProgramFolder.Of(processPath, baseDirectory).Should().Be(baseDirectory);

    [SymbolicLinkTheory]
    [InlineData("pakko.exe")]
    [InlineData("pk.exe")]
    [InlineData("\u043F\u0430\u043A\u043A\u043E.exe")]
    public void ALink_TheFolderOfTheExe(string name)
    {
        string exe = Exe("real folder");

        Of(Link("links", name, exe)).Should().Be(FinalFolderOf(exe));
    }

    [SymbolicLinkFact]
    public void ALinkToALink_TheFolderOfTheExeAtTheEnd()
    {
        string exe = Exe("real");

        Of(Link("second", "p.exe", Link("first", "pakko.exe", exe))).Should().Be(FinalFolderOf(exe));
    }

    [SymbolicLinkFact]
    public void ARelativeLink_IsReadFromTheLinksFolder()
    {
        string exe = Exe("real");

        Of(Link("links", "pakko.exe", Path.Combine("..", "real", "pakko.exe"))).Should().Be(FinalFolderOf(exe));
    }

    [SymbolicLinkFact]
    public void ALongPath_IsFollowed()
    {
        string exe = Exe(Path.Combine(new string('a', 120), new string('b', 120), new string('c', 60)));

        Of(Link("links", "pakko.exe", exe)).Should().Be(FinalFolderOf(exe));
    }

    [SymbolicLinkFact]
    public void ALinkToNothing_NeverThrows()
    {
        string link = Link("links", "pakko.exe", Path.Combine(_temp.FullName, "gone", "pakko.exe"));

        ((Func<string>)(() => Of(link))).Should().NotThrow();
    }

    [SymbolicLinkFact]
    public void ALinkToItself_TheBaseDirectory()
    {
        string link = Path.Combine(_temp.FullName, "loop.exe");
        File.CreateSymbolicLink(link, link);

        Of(link).Should().Be(_temp.FullName);
    }

    // dotnet.exe may be a link itself; the program it runs is where its assemblies are.
    [SymbolicLinkFact]
    public void ALinkedHost_OutsideTheBaseDirectory_IsNotFollowed()
    {
        string host = Link("links", "dotnet.exe", Exe("dotnet"));

        ProgramFolder.Of(host, @"C:\app\").Should().Be(@"C:\app\");
    }

    // The rest asks for the folder of a program that runs only inside the package, where the exe is never a link.
    [Fact]
    public void AppContextBaseDirectory_IsAskedOnlyByTheOwner_AndThePackagedPrograms()
    {
        string[] found = [.. Directory.EnumerateFiles(SrcRoot, "*.cs", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(SrcRoot, f).Replace(Path.DirectorySeparatorChar, '/'))
            .Where(f => !f.Contains("/bin/", StringComparison.Ordinal) && !f.Contains("/obj/", StringComparison.Ordinal))
            .Where(f => File.ReadLines(Path.Combine(SrcRoot, f)).Any(line =>
                !line.TrimStart().StartsWith("//", StringComparison.Ordinal) && line.Contains("AppContext.BaseDirectory", StringComparison.Ordinal)))];

        found.Should().BeEquivalentTo(
            "Archiver.Core/IO/ProgramFolder.cs",
            "Archiver.Core/Services/TarCapabilitySnapshot.cs",
            "Archiver.App/TrayProgressRenderer.cs",
            "Archiver.OperationUi.Core/SharedWindowAdmission.cs",
            "Archiver.Shell/HelperProcessLauncher.cs",
            "Archiver.Shell/SharedWindowLauncher.cs");
    }

    private static string Of(string exe) => ProgramFolder.Of(exe, Path.GetDirectoryName(exe)!);

    // As Windows spells it: %TEMP% may be a short name (RUNNER~1).
    private static string? FinalFolderOf(string exe) => Path.GetDirectoryName(PathIdentity.Resolve(exe)!.FinalPath);

    private string Exe(string folder)
    {
        string exe = Path.Combine(Directory.CreateDirectory(Path.Combine(_temp.FullName, folder)).FullName, "pakko.exe");
        File.WriteAllText(exe, "");
        return exe;
    }

    private string Link(string folder, string name, string target)
    {
        string link = Path.Combine(Directory.CreateDirectory(Path.Combine(_temp.FullName, folder)).FullName, name);
        File.CreateSymbolicLink(link, target);
        return link;
    }

    private static string FindRepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "windows-archiver-wrapper.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found above " + AppContext.BaseDirectory);
    }
}

/// <summary>Needs the right to create symbolic links (an elevated process, or Developer Mode).</summary>
public sealed class SymbolicLinkFactAttribute : FactAttribute
{
    public SymbolicLinkFactAttribute() => Skip = Reason();

    internal static string? Reason()
    {
        string link = Path.Combine(Path.GetTempPath(), "pakko-symlink-probe-" + Guid.NewGuid().ToString("N"));
        try
        {
            File.CreateSymbolicLink(link, Environment.ProcessPath!);
            File.Delete(link);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "this process may not create symbolic links: " + ex.Message;
        }
    }
}

/// <inheritdoc cref="SymbolicLinkFactAttribute"/>
public sealed class SymbolicLinkTheoryAttribute : TheoryAttribute
{
    public SymbolicLinkTheoryAttribute() => Skip = SymbolicLinkFactAttribute.Reason();
}
