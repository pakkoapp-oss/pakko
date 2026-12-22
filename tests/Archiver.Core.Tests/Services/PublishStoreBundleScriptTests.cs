using System.Diagnostics;
using System.Text.Json;
using FluentAssertions;

namespace Archiver.Core.Tests.Services;

// T-F646: what scripts/Publish-StoreBundle.ps1 does to the `store` release, against a gh that keeps the release in a file
// and a StoreBundle.ps1 that hands out a ready bundle.
public sealed class PublishStoreBundleScriptTests : IDisposable
{
    private const string New = "sha256:aa";
    private const string Old = "sha256:bb";
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("PakkoPublishStore");

    public void Dispose() => _temp.Delete(recursive: true);

    [Fact]
    public void TheSameBundle_ChangesNothing()
    {
        Given(assets: [("Pakko.store.msixbundle", Old)]);
        Run().ExitCode.Should().Be(0);
        File.Delete(CallsFile);

        Run().ExitCode.Should().Be(0);

        Calls().Should().OnlyContain(c => c.StartsWith("api repos/o/r/releases", StringComparison.Ordinal));
    }

    [Fact]
    public void ANewBundle_TakesTheOldOnesPlace()
    {
        Given(assets: [("Pakko.store.msixbundle", Old)]);

        (int exitCode, string output) = Run();

        exitCode.Should().Be(0, output);
        ShouldBePublished();
        Calls().Should().NotContain(c => c.StartsWith("release create", StringComparison.Ordinal));
    }

    // The site, and every self-updating install, ask the latest release for their files.
    [Fact]
    public void AStoreReleaseThatBecameTheLatest_IsAnError_OnEveryRun()
    {
        Given(assets: [("Pakko.store.msixbundle", Old)]);
        Run("latest").ExitCode.Should().NotBe(0);

        (int exitCode, string output) = Run("latest");

        exitCode.Should().NotBe(0);
        output.Should().Contain("is the latest release now");
    }

    [Fact]
    public void TheFirstBundle_MakesARelease_ThatIsNeverTheLatest()
    {
        Given(assets: null);

        (int exitCode, string output) = Run();

        exitCode.Should().Be(0, output);
        Calls().Should().ContainSingle(c => c.StartsWith("release create store", StringComparison.Ordinal))
            .Which.Should().ContainAll("--draft", "--prerelease", "--latest=false", "--target main");
        ShouldBePublished();
    }

    // Nobody is shown a release without its file; the next run goes on with the draft.
    [Fact]
    public void AFirstRunThatFails_LeavesOnlyADraft_AndTheNextOneEndsIt()
    {
        Given(assets: null);
        Run("upload").ExitCode.Should().NotBe(0);
        Release().GetProperty("draft").GetBoolean().Should().BeTrue();

        (int exitCode, string output) = Run();

        exitCode.Should().Be(0, output);
        Calls().Should().ContainSingle(c => c.StartsWith("release create", StringComparison.Ordinal));
        ShouldBePublished();
    }

    // Once the checked file is on the release, a run that stopped is ended by the next one, without the Store's service.
    [Theory]
    [InlineData("aside")]
    [InlineData("rename")]
    [InlineData("killed")]
    [InlineData("delete")]
    [InlineData("edit")]
    public void ARunThatStoppedAfterTheUpload_IsEndedByTheNextOne(string fault)
    {
        Given(assets: [("Pakko.store.msixbundle", Old)]);
        Run(fault).ExitCode.Should().NotBe(0);
        if (fault is "aside" or "rename")
            Assets().Should().Contain(("Pakko.store.msixbundle", Old), "a refused rename puts the old file back");

        (int exitCode, string output) = Run("refused");

        exitCode.Should().Be(0, output);
        ShouldBePublished();
    }

    [Fact]
    public void AnOlderVersionInTheCatalogue_IsRefused()
    {
        Given(assets: [("Pakko.store.msixbundle", Old)], title: "Pakko 1.14.2.0, signed by Microsoft");

        (int exitCode, string output) = Run();

        exitCode.Should().NotBe(0);
        output.Should().Contain("older than");
        Assets().Should().Equal([("Pakko.store.msixbundle", Old)]);
    }

    [Fact]
    public void ALeftoverOfAnInterruptedRun_IsReplaced()
    {
        Given(assets: [("Pakko.store.msixbundle", Old), ("Pakko.store.new.msixbundle", "sha256:cc")]);

        (int exitCode, string output) = Run();

        exitCode.Should().Be(0, output);
        ShouldBePublished();
    }

    [Theory]
    [InlineData("refused", "the file was refused")]
    [InlineData("upload", "gh release upload failed")]
    [InlineData("digest", "not the one that was checked")]
    [InlineData("list", "gh api repos/o/r/releases")]
    public void AFailure_LeavesTheOldBundle(string fault, string reason)
    {
        Given(assets: [("Pakko.store.msixbundle", Old)]);

        (int exitCode, string output) = Run(fault);

        exitCode.Should().NotBe(0);
        output.Should().Contain(reason);
        Assets().Should().Equal([("Pakko.store.msixbundle", Old)], "a file that was not checked is not left there either");
    }

    private void ShouldBePublished()
    {
        Assets().Should().Equal([("Pakko.store.msixbundle", New)]);
        JsonElement release = Release();
        release.GetProperty("name").GetString().Should().Be("Pakko 1.14.1.0, signed by Microsoft");
        release.GetProperty("body").GetString().Should().Contain("1.14.1.0").And.Contain("`aa`");
        release.GetProperty("draft").GetBoolean().Should().BeFalse();
        release.GetProperty("prerelease").GetBoolean().Should().BeTrue("GitHub never makes a prerelease the latest");
    }

    private string CallsFile => Path.Combine(_temp.FullName, "calls.txt");

    private string StateFile => Path.Combine(_temp.FullName, "release.json");

    private void Given((string Name, string Digest)[]? assets, string title = "Pakko 1.13.1.0, signed by Microsoft")
    {
        object[] releases = assets is null
            ? [new { tag_name = "v1", assets = Array.Empty<object>() }]
            : [new { tag_name = "v1", assets = Array.Empty<object>() }, new { tag_name = "store", name = title, body = "old", draft = false, prerelease = true, assets = assets.Select((a, i) => new { id = i + 1, name = a.Name, digest = a.Digest }).ToArray() }];
        File.WriteAllText(StateFile, JsonSerializer.Serialize(new[] { releases }));
        File.Copy(Path.Combine(FindRepoRoot(), "scripts", "Publish-StoreBundle.ps1"), Path.Combine(_temp.FullName, "Publish-StoreBundle.ps1"));
        File.WriteAllText(Path.Combine(_temp.FullName, "StoreBundle.ps1"), """
            function Get-StoreCatalogue { }
            function Select-StorePackage { [pscustomobject]@{ FullName = 'p'; Version = [version]'1.14.1.0'; Sha256 = 'AA' } }
            function Get-StoreFileAddress { }
            function Save-StoreBundle($Package, $Addresses, $OutputPath) {
                if ($env:FAULT -eq 'refused') { throw 'the file was refused' }
                Set-Content -LiteralPath $OutputPath -Value 'bundle'
            }
            """);
        File.WriteAllText(Path.Combine(_temp.FullName, "gh.ps1"), """
            Add-Content -LiteralPath "$PSScriptRoot/calls.txt" -Value ($args -join ' ')
            $pages = Get-Content -Raw "$PSScriptRoot/release.json" | ConvertFrom-Json -NoEnumerate
            $releases = [System.Collections.ArrayList]@($pages[0])
            $store = $releases | Where-Object tag_name -eq 'store'
            $line = $args -join ' '
            if ($line -like 'api repos/o/r/releases[?]*') {
                if ($env:FAULT -eq 'list') { exit 1 }
                Get-Content -Raw "$PSScriptRoot/release.json"
                exit 0
            }
            if ($line -like 'api repos/o/r/releases/latest *') { $env:FAULT -eq 'latest' ? 'store' : 'v1'; exit 0 }
            function Get-Value([string] $Name) { $at = [array]::IndexOf($args0, $Name); if ($at -ge 0) { $args0[$at + 1] } }
            $args0 = $args
            if ($line -like 'release create*') {
                [void]$releases.Add([pscustomobject]@{ tag_name = 'store'; name = (Get-Value '--title'); body = 'new'; draft = $line -like '*--draft *'; prerelease = $line -like '*--prerelease*'; assets = @() })
            }
            elseif ($line -like 'release edit*') {
                if ($env:FAULT -eq 'edit') { exit 1 }
                $store.name = Get-Value '--title'; $store.body = Get-Content -Raw (Get-Value '--notes-file')
                if ($line -like '*--draft=false*') { $store.draft = $false }
                if ($line -like '*--prerelease*') { $store.prerelease = $true }
            }
            elseif ($line -like 'release upload*') {
                if ($env:FAULT -eq 'upload') { exit 1 }
                $name = Split-Path $args[3] -Leaf
                if (($store.assets | Where-Object name -eq $name) -and $line -notlike '*--clobber*') { exit 1 }
                $digest = $env:FAULT -eq 'digest' ? 'sha256:dd' : 'sha256:aa'
                $store.assets = @(@($store.assets | Where-Object name -ne $name) + [pscustomobject]@{ id = 99; name = $name; digest = $digest })
            }
            elseif ($line -match 'DELETE .*/(\d+)$') {
                if ($env:FAULT -eq 'delete') { exit 1 }
                $store.assets = @($store.assets | Where-Object id -ne ([int]$Matches[1]))
            }
            elseif ($line -match 'PATCH .*/(\d+) -f name=(.+)$') {
                $id = [int]$Matches[1]; $name = $Matches[2]
                # GitHub refuses a name another file has.
                if ($store.assets | Where-Object name -eq $name) { exit 1 }
                if ($env:FAULT -eq 'aside') { exit 1 }
                if ($env:FAULT -in 'rename', 'killed' -and $id -eq 99) { exit 1 }
                # The run was killed between the two renames: nothing puts the old name back.
                if ($env:FAULT -eq 'killed' -and $name -eq 'Pakko.store.msixbundle') { exit 1 }
                ($store.assets | Where-Object id -eq $id).name = $name
            }
            ConvertTo-Json -InputObject @(, @($releases)) -Depth 9 | Set-Content "$PSScriptRoot/release.json"
            exit 0
            """);
    }

    private string[] Calls() => File.ReadAllLines(CallsFile);

    private (string Name, string Digest)[] Assets()
    {
        return [.. Release().GetProperty("assets").EnumerateArray().Select(a => (a.GetProperty("name").GetString()!, a.GetProperty("digest").GetString()!))];
    }

    private JsonElement Release()
    {
        using var state = JsonDocument.Parse(File.ReadAllText(StateFile));
        return state.RootElement[0].EnumerateArray().Single(r => r.GetProperty("tag_name").GetString() == "store").Clone();
    }

    private (int ExitCode, string Output) Run(string fault = "")
    {
        string path = Environment.GetEnvironmentVariable("PATH") ?? "";
        string pwsh = path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(dir => Path.Combine(dir, "pwsh.exe"))
            .First(File.Exists);
        var start = new ProcessStartInfo(pwsh)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.Environment["PATH"] = _temp.FullName + Path.PathSeparator + path;
        start.Environment["FAULT"] = fault;
        start.Environment["NO_COLOR"] = "1";
        foreach (string argument in (string[])["-NoProfile", "-NonInteractive", "-File", Path.Combine(_temp.FullName, "Publish-StoreBundle.ps1"), "-Repository", "o/r"])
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
