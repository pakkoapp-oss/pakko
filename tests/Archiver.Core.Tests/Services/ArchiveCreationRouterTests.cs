using Archiver.Core.Interfaces;
using Archiver.Core.Models;
using Archiver.Core.Services;
using FluentAssertions;

namespace Archiver.Core.Tests.Services;

// Hand-rolled fakes — no mocking library is used anywhere in this repo, mirroring
// ExtractionRouterTests.cs's/ArchiveListingRouterTests.cs's exact pattern for the sibling
// routers.
file sealed class FakeArchiveService : IArchiveService
{
    public ArchiveOptions? LastArchiveOptions;
    public int ArchiveCallCount;
    public ArchiveResult ArchiveResult = new();
    public SynchronizationContext? ContextSeen;

    public Task<ArchiveResult> ArchiveAsync(ArchiveOptions options, IProgress<ProgressReport>? progress = null, CancellationToken cancellationToken = default)
    {
        ContextSeen = SynchronizationContext.Current;
        ArchiveCallCount++;
        LastArchiveOptions = options;
        return Task.FromResult(ArchiveResult);
    }

    public Task<ArchiveResult> ExtractAsync(ExtractOptions options, IProgress<ProgressReport>? progress = null, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();

    public Task<ArchiveResult> TestAsync(IReadOnlyList<string> archivePaths, IProgress<ProgressReport>? progress = null, Func<PasswordPromptInfo, Task<PasswordDecision>>? resolvePasswordAsync = null, Func<string, bool, bool>? entryFilter = null, PauseGate? pause = null, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();

    public async Task<ArchiveListSummary> ListEntriesAsync(string archivePath, Action<ArchiveEntryInfo> onEntry, CancellationToken cancellationToken = default) =>
        ArchiveListSummary.Replay(await ListEntriesAsync(archivePath, cancellationToken), onEntry);

    public Task<ArchiveListResult> ListEntriesAsync(string archivePath, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();
}

file sealed class FakeTarService : ITarService
{
    public Task<ArchiveResult> TestAsync(IReadOnlyList<string> archivePaths, IProgress<ProgressReport>? progress = null, Func<string, bool, bool>? entryFilter = null, PauseGate? pause = null, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();

    public ArchiveOptions? LastCompressOptions;
    public int CompressCallCount;
    public ArchiveResult CompressResult = new();

    public Task<bool> CanCreateSevenZipAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);


    public Task<TarCapabilities> DetectCapabilitiesAsync() => Task.FromResult(new TarCapabilities());

    public Task<ArchiveResult> ExtractAsync(ExtractOptions options, IProgress<ProgressReport>? progress = null, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();

    public async Task<ArchiveListSummary> ListEntriesAsync(string archivePath, Action<ArchiveEntryInfo> onEntry, CancellationToken cancellationToken = default) =>
        ArchiveListSummary.Replay(await ListEntriesAsync(archivePath, cancellationToken), onEntry);

    public Task<ArchiveListResult> ListEntriesAsync(string archivePath, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();

    public SynchronizationContext? ContextSeen;

    public Task<ArchiveResult> CompressAsync(ArchiveOptions options, IProgress<ProgressReport>? progress = null, CancellationToken cancellationToken = default)
    {
        ContextSeen = SynchronizationContext.Current;
        CompressCallCount++;
        LastCompressOptions = options;
        return Task.FromResult(CompressResult);
    }
}

public sealed class ArchiveCreationRouterTests
{
    // An engine runs synchronously up to its first real await - for ZIP, the walk that totals every
    // source. Started on the App's UI thread, 88,647 files on a USB disk froze the window for 10-15 s
    // and Windows marked it "not responding" (on-device, 2026-12-04).
    [Theory]
    [InlineData(ArchiveContainerFormat.Zip)]
    [InlineData(ArchiveContainerFormat.TarGz)]
    public async Task ArchiveAsync_CalledOnAUiContext_RunsTheEngineOffIt(ArchiveContainerFormat format)
    {
        var zipService = new FakeArchiveService();
        var tarService = new FakeTarService();
        var router = new ArchiveCreationRouter(zipService, tarService, new GroupPolicyOptions { DisableRecoveryData = true });
        var uiContext = new SynchronizationContext();
        SynchronizationContext? previous = SynchronizationContext.Current;
        Task<ArchiveResult> run;
        SynchronizationContext.SetSynchronizationContext(uiContext);
        try
        {
            run = router.ArchiveAsync(new ArchiveOptions { SourcePaths = ["a.txt"], Format = format });
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
        await run;

        (format == ArchiveContainerFormat.Zip ? zipService.ContextSeen : tarService.ContextSeen).Should().NotBeSameAs(uiContext);
    }

    [Fact]
    public async Task ArchiveAsync_ZipFormat_RoutesToArchiveService()
    {
        var zipService = new FakeArchiveService();
        var tarService = new FakeTarService();
        var router = new ArchiveCreationRouter(zipService, tarService, new GroupPolicyOptions());
        var options = new ArchiveOptions { SourcePaths = ["a.txt"], Format = ArchiveContainerFormat.Zip };

        ArchiveResult result = await router.ArchiveAsync(options);

        result.Should().Be(zipService.ArchiveResult);
        zipService.ArchiveCallCount.Should().Be(1);
        tarService.CompressCallCount.Should().Be(0);
        zipService.LastArchiveOptions.Should().Be(options);
    }

    [Theory]
    [InlineData(ArchiveContainerFormat.Tar)]
    [InlineData(ArchiveContainerFormat.TarGz)]
    [InlineData(ArchiveContainerFormat.TarBz2)]
    [InlineData(ArchiveContainerFormat.TarXz)]
    [InlineData(ArchiveContainerFormat.TarZst)]
    [InlineData(ArchiveContainerFormat.TarLzma)]
    public async Task ArchiveAsync_TarFamilyFormat_RoutesToTarService(ArchiveContainerFormat format)
    {
        var zipService = new FakeArchiveService();
        var tarService = new FakeTarService();
        var router = new ArchiveCreationRouter(zipService, tarService, new GroupPolicyOptions());
        var options = new ArchiveOptions { SourcePaths = ["a.txt"], Format = format };

        ArchiveResult result = await router.ArchiveAsync(options);

        result.Should().Be(tarService.CompressResult);
        tarService.CompressCallCount.Should().Be(1);
        zipService.ArchiveCallCount.Should().Be(0);
        tarService.LastCompressOptions.Should().Be(options);
    }

    [Fact]
    public async Task ArchiveAsync_FormatBlockedByPolicy_ReturnsErrorWithoutCallingEitherService()
    {
        var zipService = new FakeArchiveService();
        var tarService = new FakeTarService();
        var policy = new GroupPolicyOptions { BlockedFormats = ["zip"] };
        var router = new ArchiveCreationRouter(zipService, tarService, policy);
        var options = new ArchiveOptions { SourcePaths = ["a.txt"], Format = ArchiveContainerFormat.Zip };

        ArchiveResult result = await router.ArchiveAsync(options);

        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle(e => e.Message.Contains("Group Policy"));
        zipService.ArchiveCallCount.Should().Be(0);
        tarService.CompressCallCount.Should().Be(0);
    }

    [Fact]
    public async Task ArchiveAsync_FormatNotInAllowedList_ReturnsErrorWithoutCallingEitherService()
    {
        var zipService = new FakeArchiveService();
        var tarService = new FakeTarService();
        var policy = new GroupPolicyOptions { AllowedFormats = ["tar"] };
        var router = new ArchiveCreationRouter(zipService, tarService, policy);
        var options = new ArchiveOptions { SourcePaths = ["a.txt"], Format = ArchiveContainerFormat.Zip };

        ArchiveResult result = await router.ArchiveAsync(options);

        result.Success.Should().BeFalse();
        zipService.ArchiveCallCount.Should().Be(0);
    }

    [Fact]
    public async Task ArchiveAsync_DisableTarExtractionPolicy_BlocksTarCreationButNotZip()
    {
        var zipService = new FakeArchiveService();
        var tarService = new FakeTarService();
        var policy = new GroupPolicyOptions { DisableTarExtraction = true };
        var router = new ArchiveCreationRouter(zipService, tarService, policy);

        ArchiveResult tarResult = await router.ArchiveAsync(new ArchiveOptions { SourcePaths = ["a.txt"], Format = ArchiveContainerFormat.TarGz });
        tarResult.Success.Should().BeFalse();
        tarResult.Errors.Should().ContainSingle(e => e.Message.Contains("Group Policy"));
        tarService.CompressCallCount.Should().Be(0);

        ArchiveResult zipResult = await router.ArchiveAsync(new ArchiveOptions { SourcePaths = ["a.txt"], Format = ArchiveContainerFormat.Zip });
        zipResult.Success.Should().BeTrue();
        zipService.ArchiveCallCount.Should().Be(1);
    }

    // T-F326: a policy refusal is about the archive that was to be created; it named the
    // destination folder, which read as the item that failed.
    [Fact]
    public async Task ArchiveAsync_TarCreationDisabled_NamesTheArchiveNotTheDestinationFolder()
    {
        var router = new ArchiveCreationRouter(new FakeArchiveService(), new FakeTarService(), new GroupPolicyOptions { DisableTarExtraction = true });

        ArchiveResult result = await router.ArchiveAsync(new ArchiveOptions
        {
            SourcePaths = [@"C:\data\a.txt"], DestinationFolder = @"C:\g9", ExactFileName = "out.tar", Format = ArchiveContainerFormat.Tar,
        });

        result.Errors.Should().ContainSingle().Which.SourcePath.Should().Be(@"C:\g9\out.tar");
    }

    [Fact]
    public async Task ArchiveAsync_FormatBlockedByPolicy_NamesTheArchiveNotTheDestinationFolder()
    {
        var router = new ArchiveCreationRouter(new FakeArchiveService(), new FakeTarService(), new GroupPolicyOptions { BlockedFormats = ["zip"] });

        ArchiveResult result = await router.ArchiveAsync(new ArchiveOptions
        {
            SourcePaths = [@"C:\data\docs"], DestinationFolder = @"C:\g9", Format = ArchiveContainerFormat.Zip,
        });

        result.Errors.Should().ContainSingle().Which.SourcePath.Should().Be(@"C:\g9\docs.zip");
    }

    [Fact]
    public async Task ArchiveAsync_SeparateArchivesRefused_NamesTheFirstSource()
    {
        var router = new ArchiveCreationRouter(new FakeArchiveService(), new FakeTarService(), new GroupPolicyOptions { DisableTarExtraction = true });

        ArchiveResult result = await router.ArchiveAsync(new ArchiveOptions
        {
            SourcePaths = [@"C:\data\one", @"C:\data\two"], DestinationFolder = @"C:\g9",
            Mode = ArchiveMode.SeparateArchives, Format = ArchiveContainerFormat.Tar,
        });

        result.Errors.Should().ContainSingle().Which.SourcePath.Should().Be(@"C:\data\one");
    }

    [Fact]
    public async Task ArchiveAsync_TarGzMapsToGzipRegistryNameForPolicyCheck()
    {
        // TarGz is created via ArchiveContainerFormat.TarGz but must be checked against the same
        // "gzip" registry name ArchiveFormat.GZip detection uses on extraction (T-F51).
        var zipService = new FakeArchiveService();
        var tarService = new FakeTarService();
        var policy = new GroupPolicyOptions { BlockedFormats = ["gzip"] };
        var router = new ArchiveCreationRouter(zipService, tarService, policy);
        var options = new ArchiveOptions { SourcePaths = ["a.txt"], Format = ArchiveContainerFormat.TarGz };

        ArchiveResult result = await router.ArchiveAsync(options);

        result.Success.Should().BeFalse();
        tarService.CompressCallCount.Should().Be(0);
    }
}
