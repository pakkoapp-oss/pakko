using System.Diagnostics;
using System.IO.Compression;
using System.Xml.Linq;
using FluentAssertions;

namespace Archiver.Core.Tests.Services;

// T-F646: scripts/New-AppInstaller.ps1 writes the file through which the self-signed package updates itself. Installed
// copies keep asking its address for years, so the address and the package it names are pinned here.
public sealed class AppInstallerFileTests : IDisposable
{
    private static readonly XNamespace Schema = "http://schemas.microsoft.com/appx/appinstaller/2018";
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("PakkoAppInstaller");

    public void Dispose() => _temp.Delete(recursive: true);

    [Theory]
    [InlineData("x64")]
    [InlineData("arm64")]
    public void TheFile_NamesItsLastingAddress_AndThisVersionsBundle(string architecture)
    {
        (int exitCode, string output) = Run(Bundle(), "v1.14.2", architecture);

        exitCode.Should().Be(0, output);
        XElement root = XDocument.Load(Target).Root!;
        root.Name.Should().Be(Schema + "AppInstaller");
        root.Attribute("Uri")!.Value.Should().Be($"https://github.com/pakkoapp-oss/pakko/releases/latest/download/Pakko-{architecture}.appinstaller");
        root.Attribute("Version")!.Value.Should().Be("1.14.2.0");
        XElement bundle = root.Element(Schema + "MainBundle")!;
        bundle.Attribute("Name")!.Value.Should().Be("PavloRybchenko.Pakko");
        bundle.Attribute("Publisher")!.Value.Should().Be("CN=Pakko Dev");
        bundle.Attribute("Version")!.Value.Should().Be("1.14.2.0");
        bundle.Attribute("Uri")!.Value.Should().Be($"https://github.com/pakkoapp-oss/pakko/releases/download/v1.14.2/Pakko-{architecture}.msixbundle");
    }

    // Nothing looks for an update while Pakko is not in use. ShowPrompt is what is asked of Windows, which may still update a
    // desktop app without a word (SECURITY.md).
    [Fact]
    public void Updates_AreLookedForOnlyWhenPakkoStarts()
    {
        Run(Bundle(), "v1.14.2", "x64").ExitCode.Should().Be(0);

        XElement settings = XDocument.Load(Target).Root!.Element(Schema + "UpdateSettings")!;
        XElement onLaunch = settings.Elements().Should().ContainSingle().Which;
        onLaunch.Name.Should().Be(Schema + "OnLaunch");
        onLaunch.Attribute("HoursBetweenUpdateChecks")!.Value.Should().Be("24");
        onLaunch.Attribute("ShowPrompt")!.Value.Should().Be("true");
        onLaunch.Attribute("UpdateBlocksActivation")!.Value.Should().Be("false");
    }

    [Fact]
    public void APublisherWithMarkup_IsWrittenAsText()
    {
        Run(Bundle("CN=A &amp; &quot;B&quot;"), "v1.14.2", "x64").ExitCode.Should().Be(0);

        XDocument.Load(Target).Root!.Element(Schema + "MainBundle")!.Attribute("Publisher")!.Value.Should().Be("CN=A & \"B\"");
    }

    // A file that names another version than its bundle has would fail on every PC that asks.
    [Theory]
    [InlineData("v1.14.3")]
    [InlineData("1.14.2")]
    public void ATagThatIsNotTheBundles_IsRefused(string tag)
    {
        Run(Bundle(), tag, "x64").ExitCode.Should().NotBe(0);

        File.Exists(Target).Should().BeFalse();
    }

    private string Target => Path.Combine(_temp.FullName, "Pakko.appinstaller");

    private string Bundle(string publisher = "CN=Pakko Dev")
    {
        string path = Path.Combine(_temp.FullName, "test.msixbundle");
        using ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create);
        using var writer = new StreamWriter(zip.CreateEntry("AppxMetadata/AppxBundleManifest.xml").Open());
        writer.Write($"<Bundle xmlns=\"http://schemas.microsoft.com/appx/2013/bundle\"><Identity Name=\"PavloRybchenko.Pakko\" Publisher=\"{publisher}\" Version=\"1.14.2.0\"/></Bundle>");
        return path;
    }

    private (int ExitCode, string Output) Run(string bundle, string tag, string architecture)
    {
        string pwsh = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(dir => Path.Combine(dir, "pwsh.exe"))
            .First(File.Exists);
        var start = new ProcessStartInfo(pwsh) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (string argument in (string[])["-NoProfile", "-NonInteractive", "-File", Path.Combine(FindRepoRoot(), "scripts", "New-AppInstaller.ps1"),
            "-BundlePath", bundle, "-Tag", tag, "-Architecture", architecture, "-OutputPath", Target])
            start.ArgumentList.Add(argument);

        using Process process = Process.Start(start)!;
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        string stdout = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, stdout + stderr.GetAwaiter().GetResult());
    }

    private static string FindRepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "windows-archiver-wrapper.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found above " + AppContext.BaseDirectory);
    }
}
