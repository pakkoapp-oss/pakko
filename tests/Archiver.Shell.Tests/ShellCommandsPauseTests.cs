using Archiver.Core.Interfaces;
using Archiver.Core.Models;
using Archiver.Shell;
using FluentAssertions;

namespace Archiver.Shell.Tests;

// T-F578: the window's Pause button pauses the gate the run took, in Extract and Test as in Archive.
public sealed class ShellCommandsPauseTests
{
    private static readonly string Archive = Path.Combine(Path.GetTempPath(), "pakko-pause-gate.zip");

    [Fact]
    public async Task Extract_TakesTheWindowsPauseGate()
    {
        var router = new RecordingRouter();
        var ui = new FakeOperationUi();

        await Create(router, ui).ExtractHereAsync([Archive]);

        router.Pauses.Should().ContainSingle().Which.Should().NotBeNull().And.BeSameAs(ui.Sessions[0].Pause);
    }

    [Fact]
    public async Task Test_TakesTheWindowsPauseGate()
    {
        var router = new RecordingRouter();
        var ui = new FakeOperationUi();

        await Create(router, ui).TestAsync([Archive]);

        router.Pauses.Should().ContainSingle().Which.Should().NotBeNull().And.BeSameAs(ui.Sessions[0].Pause);
    }

    private static ShellCommands Create(RecordingRouter router, FakeOperationUi ui) => new(
        ui,
        new ShellServices
        {
            CreateExtractionRouterAsync = () => Task.FromResult<IExtractionRouter>(router),
            CreateArchiveCreationRouter = () => throw new NotSupportedException(),
            CreateScanServiceAsync = () => throw new NotSupportedException(),
            CreateRecoveryService = () => throw new NotSupportedException(),
            LaunchApp = (_, _) => AppLaunchResult.Launched,
        });

    private sealed class RecordingRouter : IExtractionRouter
    {
        public List<PauseGate?> Pauses { get; } = [];

        public Task<ArchiveResult> ExtractAsync(
            ExtractOptions options, IProgress<ProgressReport>? progress = null, CancellationToken cancellationToken = default)
        {
            Pauses.Add(options.Pause);
            return Task.FromResult(new ArchiveResult());
        }

        public Task<ArchiveResult> TestAsync(
            IReadOnlyList<string> archivePaths,
            IProgress<ProgressReport>? progress = null,
            Func<PasswordPromptInfo, Task<PasswordDecision>>? resolvePasswordAsync = null,
            bool verifyRecoveryData = false,
            Func<string, bool, bool>? entryFilter = null,
            PauseGate? pause = null,
            CancellationToken cancellationToken = default)
        {
            Pauses.Add(pause);
            return Task.FromResult(new ArchiveResult());
        }
    }
}
