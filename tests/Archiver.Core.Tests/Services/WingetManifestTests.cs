using System.Diagnostics;
using FluentAssertions;

namespace Archiver.Core.Tests.Services;

// T-F654: scripts/New-WingetManifest.ps1 writes what is submitted to microsoft/winget-pkgs for each release.
public sealed class WingetManifestTests : IDisposable
{
    private const string Id = "PavloRybchenko.PakkoCLI";
    private static readonly string X64Hash = new('a', 64);
    private static readonly string Arm64Hash = new('b', 64);
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("PakkoWinget");

    public void Dispose() => _temp.Delete(recursive: true);

    // The zip holds the archive helper beside pakko.exe. A symbolic link in WinGet\Links hid it from every pakko up to
    // 1.14.2, and winget makes the link only where it may: with the folder on PATH every PC gets the same install.
    [Fact]
    public void TheInstallFolder_GoesOnPath_NoLinkToTheExe()
    {
        Run("1.14.2").ExitCode.Should().Be(0);

        string[] installer = Lines("installer.");
        installer.Should().ContainInOrder("InstallerType: zip", "NestedInstallerType: portable", "NestedInstallerFiles:",
            "- RelativeFilePath: pakko.exe", "ArchiveBinariesDependOnPath: true", "Commands:", "- pakko");
        installer.Count(line => line.Contains("RelativeFilePath", StringComparison.Ordinal)).Should().Be(1, "the helper is no command");
    }

    [Theory]
    [InlineData("x64")]
    [InlineData("arm64")]
    public void EachArchitecture_HasItsOwnZipAndHash(string architecture)
    {
        Run("1.14.2").ExitCode.Should().Be(0);

        Lines("installer.").Should().ContainInConsecutiveOrder(
            $"- Architecture: {architecture}",
            $"  InstallerUrl: https://github.com/pakkoapp-oss/pakko/releases/download/v1.14.2/pakko-win-{architecture}.zip",
            $"  InstallerSha256: {(architecture == "x64" ? X64Hash : Arm64Hash).ToUpperInvariant()}");
    }

    [Fact]
    public void EveryFile_NamesTheSamePackageAndVersion()
    {
        Run("1.14.2").ExitCode.Should().Be(0);

        foreach (string part in (string[])["", "installer.", "locale.en-US."])
            Lines(part).Should().Contain([$"PackageIdentifier: {Id}", "PackageVersion: 1.14.2"]);
        Lines("installer.").Should().Contain("ReleaseDate: 2026-12-23");
    }

    [Theory]
    [InlineData("v1.14.2")]
    [InlineData("1.14.2-rc.1")]
    [InlineData("1.14")]
    public void AVersionThatIsNotARelease_IsRefused(string version)
    {
        Run(version).ExitCode.Should().NotBe(0);

        Directory.Exists(Output).Should().BeFalse();
    }

    [Fact]
    public void AZipWithoutAHash_IsRefused()
    {
        (int exitCode, string output) = Run("1.14.2", $"{X64Hash}  pakko-win-x64.zip\n");

        exitCode.Should().NotBe(0);
        output.Should().Contain("pakko-win-arm64.zip");
        Directory.Exists(Output).Should().BeFalse();
    }

    private string Output => Path.Combine(_temp.FullName, "manifest");

    private string[] Lines(string part) => File.ReadAllLines(Path.Combine(Output, $"{Id}.{part}yaml"));

    private (int ExitCode, string Output) Run(string version, string? sums = null)
    {
        string sumsPath = Path.Combine(_temp.FullName, "SHA256SUMS");
        File.WriteAllText(sumsPath, sums ?? $"{X64Hash}  pakko-win-x64.zip\n{Arm64Hash}  pakko-win-arm64.zip\n");
        string pwsh = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(dir => Path.Combine(dir, "pwsh.exe"))
            .First(File.Exists);
        var start = new ProcessStartInfo(pwsh) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (string argument in (string[])["-NoProfile", "-NonInteractive", "-File", Path.Combine(FindRepoRoot(), "scripts", "New-WingetManifest.ps1"),
            "-Version", version, "-Sha256SumsPath", sumsPath, "-ReleaseDate", "2026-12-23", "-OutputRoot", Output])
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
