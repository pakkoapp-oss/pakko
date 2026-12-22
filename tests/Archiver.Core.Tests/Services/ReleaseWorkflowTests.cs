using FluentAssertions;

namespace Archiver.Core.Tests.Services;

// T-F646: a release reaches the PCs that installed through the .appinstaller by itself, so what publishes it is pinned here.
// The other half is on GitHub, not in the repository: the `release` environment's reviewer and the v* tag rules (docs/SIGNING.md).
public sealed class ReleaseWorkflowTests
{
    private static readonly string RepoRoot = FindRepoRoot();

    [Fact]
    public void TheReleaseJob_WaitsForAnApproval()
    {
        WorkflowJobs.Job(RepoRoot, "build.yml", "release").Should().Contain("\n    environment: release\n");
    }

    // Only that job may write to releases: another one would publish past the approval.
    [Fact]
    public void NoOtherJob_CanPublish()
    {
        string[] writers = [.. WorkflowJobs.Parse(RepoRoot, "build.yml")
            .Where(j => j.Body.Contains("contents: write", StringComparison.Ordinal)).Select(j => j.Name)];

        writers.Should().Equal("release");
    }

    // GitHub's latest release is the newest that is not a prerelease, and the installed copies ask the latest one.
    [Fact]
    public void ACandidateTag_IsPublishedAsAPrerelease()
    {
        string job = WorkflowJobs.Job(RepoRoot, "build.yml", "release");

        job.Should().Contain("$prerelease = @(if (\"${{ github.ref_name }}\" -like '*-*') { '--prerelease' })");
        job.Should().Contain("gh release create \"${{ github.ref_name }}\" @assets @prerelease `");
    }

    // Without a timestamp a package cannot be installed once its certificate has ended (2027-03-16).
    [Fact]
    public void TheReleasedPackage_IsSignedWithATimestamp_ThatTheBuildChecks()
    {
        WorkflowJobs.Job(RepoRoot, "build.yml", "build-msix").Should().Contain("-TimestampUrl ");
        string script = File.ReadAllText(Path.Combine(RepoRoot, "scripts", "CI-Build-Msix.ps1"));

        script.Should().Contain("/p:AppxPackageSigningTimestampServerUrl=$TimestampUrl");
        script.Should().Contain("/p:AppxPackageSigningTimestampDigestAlgorithm=SHA256");
        script.Should().Contain("TimeStamperCertificate");
    }

    // T-F650: the key that installed copies trust is reached by a tag's build only, once the owner has approved it.
    [Fact]
    public void OnlyATagsApprovedBuild_ReachesTheReleaseKey()
    {
        string[] users = [.. WorkflowJobs.Parse(RepoRoot, "build.yml")
            .Where(j => j.Body.Contains("secrets.PAKKO_RELEASE_CERT", StringComparison.Ordinal)).Select(j => j.Name)];
        string job = WorkflowJobs.Job(RepoRoot, "build.yml", "build-msix");

        users.Should().Equal("build-msix");
        job.Should().Contain("\n    environment: ${{ startsWith(github.ref, 'refs/tags/') && 'release' || '' }}\n");
        foreach (string name in (string[])["PAKKO_RELEASE_CERT_PFX_BASE64", "PAKKO_RELEASE_CERT_PASSWORD"])
            job.Should().Contain($"startsWith(github.ref, 'refs/tags/') && secrets.{name} || ");
    }

    // A release signed with the wrong one of the two keys would be refused on every PC that trusts the other.
    [Fact]
    public void TheImportedKey_IsTheOneMeantForTheBuild()
    {
        string job = WorkflowJobs.Job(RepoRoot, "build.yml", "build-msix");

        job.Should().Contain("startsWith(github.ref, 'refs/tags/') && env.PAKKO_RELEASE_CERT_THUMBPRINT || env.PAKKO_DEV_CERT_THUMBPRINT");
        job.Should().Contain("if ($imported.Thumbprint -ne $env:EXPECTED_THUMBPRINT) { throw");
        job.Should().Contain("-Thumbprint $env:SIGNING_THUMBPRINT ");
    }

    private static string FindRepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "windows-archiver-wrapper.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found above " + AppContext.BaseDirectory);
    }
}
