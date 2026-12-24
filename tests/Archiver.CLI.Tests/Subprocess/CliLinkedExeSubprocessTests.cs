using System.Diagnostics;
using Archiver.CLI.Tests.Adversarial;
using FluentAssertions;

namespace Archiver.CLI.Tests.Subprocess;

/// <summary>
/// T-F654: pakko started through a link. winget links <c>pakko.exe</c> into <c>WinGet\Links</c>, and
/// the archive helper lies beside the real exe, not beside the link: pakko looked beside the link,
/// found none and read and wrote with tar.exe without a word. The published exe only
/// (<c>PAKKO_CLI_EXE</c>): the default run's build has no helper beside it.
/// </summary>
public sealed class CliLinkedExeSubprocessTests : IAsyncLifetime
{
    private const string HelperName = "Archiver.ArchiveHelper.exe";
    private const string ByHelper = "tar-family reader: archive helper;";
    private const string WithoutHelper = "no archive helper beside Pakko";
    private static readonly string Text = string.Concat(Enumerable.Repeat("The quick brown fox jumps over the lazy dog. ", 400));

    private readonly TestTempFolder _temp = new("pakko-cli-link-");

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => _temp.DeleteAsync();

    // --- Which reader each way of starting pakko gets ---

    [PublishedExeTheory]
    [InlineData("pakko.exe")]
    [InlineData("pk.exe")]
    [InlineData("my pakko.exe")]
    [InlineData("\u043F\u0430\u043A\u043A\u043E.exe")]
    public void ALinkToTheExe_FindsTheHelper(string linkName)
    {
        string link = Link(Folder("Links"), linkName, Install("Packages"));

        Formats(link).Should().Contain(ByHelper);
    }

    [PublishedExeTheory]
    [InlineData("Program Files (x86)")]
    [InlineData("\u041F\u0440\u043E\u0433\u0440\u0430\u043C\u0438")]
    [InlineData("a\\b\\c\\d")]
    public void AnyInstallFolder_IsFoundThroughTheLink(string folder)
    {
        string link = Link(Folder("Links"), "pakko.exe", Install(folder));

        Formats(link).Should().Contain(ByHelper);
    }

    [PublishedExeFact]
    public void ARelativeLink_FindsTheHelper()
    {
        Install("Packages");
        string link = Link(Folder("Links"), "pakko.exe", Path.Combine("..", "Packages", "pakko.exe"));

        Formats(link).Should().Contain(ByHelper);
    }

    [PublishedExeFact]
    public void ALinkToALink_FindsTheHelper()
    {
        string first = Link(Folder("First"), "pakko.exe", Install("Packages"));
        string second = Link(Folder("Second"), "p.exe", first);

        Formats(second).Should().Contain(ByHelper);
    }

    [PublishedExeFact]
    public void ALinkedInstallFolder_FindsTheHelper()
    {
        string exe = Install("Packages");
        string folder = Path.Combine(_temp.Path, "Current");
        Directory.CreateSymbolicLink(folder, Path.GetDirectoryName(exe)!);

        Formats(Path.Combine(folder, "pakko.exe")).Should().Contain(ByHelper);
    }

    [PublishedExeFact]
    public void ALinkBehindALinkedFolder_FindsTheHelper()
    {
        string links = Folder("Links");
        Link(links, "pakko.exe", Install("Packages"));
        string folder = Path.Combine(_temp.Path, "OnPath");
        Directory.CreateSymbolicLink(folder, links);

        Formats(Path.Combine(folder, "pakko.exe")).Should().Contain(ByHelper);
    }

    // As a person starts it after winget: the bare name, found on PATH, from another folder.
    [PublishedExeFact]
    public void TheBareName_ThroughPath_FindsTheHelper()
    {
        string links = Folder("Links");
        Link(links, "pakko.exe", Install("Packages"));
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /c pakko i") { WorkingDirectory = Folder("work") };
        start.Environment["PATH"] = links;

        (int exitCode, string stdOut, string stdErr) = CliProcessRunner.Run(start);

        exitCode.Should().Be(0, stdErr);
        stdOut.Should().Contain(ByHelper);
    }

    [PublishedExeFact]
    public void TheExeItself_FindsTheHelper() => Formats(Install("Packages")).Should().Contain(ByHelper);

    // --- What lies beside the link is never run ---

    [PublishedExeFact]
    public void AStrangersFileBesideTheLink_IsNotTheHelper()
    {
        string links = Folder("Links");
        string link = Link(links, "pakko.exe", Install("Packages"));
        File.WriteAllText(Path.Combine(links, HelperName), "not a program");

        Formats(link).Should().Contain(ByHelper);
    }

    [PublishedExeFact]
    public void AHelperBesideTheLinkOnly_IsNotUsed()
    {
        string exe = Install("Packages", helper: false);
        string links = Folder("Links");
        string link = Link(links, "pakko.exe", exe);
        File.Copy(HelperBesideTheExe, Path.Combine(links, HelperName));

        Formats(link).Should().Contain(WithoutHelper);
    }

    // --- The work itself ---

    [PublishedExeTheory]
    [InlineData("zip")]
    [InlineData("tar")]
    [InlineData("tar.gz")]
    [InlineData("tar.bz2")]
    [InlineData("tar.xz")]
    [InlineData("tar.zst")]
    [InlineData("tar.lzma")]
    [InlineData("7z")]
    public void EveryFormat_ThroughTheLink_ComesBackWhole(string format) =>
        RoundTrip(Link(Folder("Links"), "pakko.exe", Install("Packages")), format);

    // T-F470's name fidelity needs the helper: outside every ANSI code page tar.exe loses the name.
    [PublishedExeFact]
    public void ANameOutsideTheAnsiPage_ThroughTheLink_ComesBackWhole() =>
        RoundTrip(Link(Folder("Links"), "pakko.exe", Install("Packages")), "tar.xz", "\u6F22\u5B57-\u0437\u0432\u0456\u0442.txt");

    [PublishedExeFact]
    public void TheVersion_ThroughTheLink_IsTheExes()
    {
        string exe = Install("Packages");
        string link = Link(Folder("Links"), "pakko.exe", exe);

        CliProcessRunner.RunExe(link, null, "-v").StdOut.Should().Be(CliProcessRunner.RunExe(exe, null, "-v").StdOut);
    }

    // --- Without a helper to find: tar.exe, as documented, and whole archives all the same ---

    [PublishedExeTheory]
    [InlineData("zip")]
    [InlineData("tar.xz")]
    [InlineData("7z")]
    public void AnExeWithoutItsHelper_WorksWithTarExe(string format)
    {
        string exe = Install("Alone", helper: false);

        Formats(exe).Should().Contain(WithoutHelper);
        RoundTrip(exe, format);
    }

    // A hard link is the file itself under a second name: nothing says where the first one is.
    [PublishedExeFact]
    public void AHardLink_IsAnExeWithoutItsHelper()
    {
        string link = Path.Combine(Folder("Links"), "pakko.exe");
        File.CreateHardLink(link, Install("Packages"));

        Formats(link).Should().Contain(WithoutHelper);
        RoundTrip(link, "tar.xz");
    }

    private static string HelperBesideTheExe => Path.Combine(Path.GetDirectoryName(CliProcessRunner.ExePath)!, HelperName);

    private string Folder(string name) => Directory.CreateDirectory(Path.Combine(_temp.Path, name)).FullName;

    private string Install(string name, bool helper = true)
    {
        string folder = Folder(name);
        string exe = Path.Combine(folder, "pakko.exe");
        File.Copy(CliProcessRunner.ExePath, exe);
        if (helper)
            File.Copy(HelperBesideTheExe, Path.Combine(folder, HelperName));
        return exe;
    }

    private static string Link(string folder, string name, string target)
    {
        string link = Path.Combine(folder, name);
        File.CreateSymbolicLink(link, target);
        return link;
    }

    private static string Formats(string exe)
    {
        (int exitCode, string stdOut, string stdErr) = CliProcessRunner.RunExe(exe, null, "i");
        exitCode.Should().Be(0, stdErr);
        return stdOut;
    }

    private void RoundTrip(string exe, string format, string name = "a.txt")
    {
        string source = Path.Combine(Folder("src"), name);
        File.WriteAllText(source, Text);
        string archive = Path.Combine(_temp.Path, "out." + format);
        string target = Path.Combine(_temp.Path, "back");

        (int created, _, string createError) = CliProcessRunner.RunExe(exe, null, "a", "-t" + format, archive, source);
        created.Should().Be(0, createError);
        // Neither tar nor lzma has a checksum: "only the structure was checked" is a warning.
        (int tested, _, string testError) = CliProcessRunner.RunExe(exe, null, "t", archive);
        tested.Should().Be(format is "tar" or "tar.lzma" ? 1 : 0, testError);
        (int extracted, _, string extractError) = CliProcessRunner.RunExe(exe, null, "x", archive, "-o" + target);
        extracted.Should().Be(0, extractError);

        string back = Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories).Should().ContainSingle().Which;
        Path.GetFileName(back).Should().Be(name);
        File.ReadAllText(back).Should().Be(Text);
    }
}

/// <summary>Needs the published pakko.exe with its archive helper beside it, and the right to create symbolic links.</summary>
public sealed class PublishedExeFactAttribute : FactAttribute
{
    public PublishedExeFactAttribute() => Skip = Reason();

    internal static string? Reason()
    {
        string? exe = Environment.GetEnvironmentVariable("PAKKO_CLI_EXE");
        if (string.IsNullOrEmpty(exe))
            return "PAKKO_CLI_EXE is not set: the default run's build has no archive helper beside it";
        if (!File.Exists(Path.Combine(Path.GetDirectoryName(exe)!, "Archiver.ArchiveHelper.exe")))
            return "no Archiver.ArchiveHelper.exe beside PAKKO_CLI_EXE (the installed package's alias has none)";
        return new RequiresSymlinkFactAttribute().Skip;
    }
}

/// <inheritdoc cref="PublishedExeFactAttribute"/>
public sealed class PublishedExeTheoryAttribute : TheoryAttribute
{
    public PublishedExeTheoryAttribute() => Skip = PublishedExeFactAttribute.Reason();
}
