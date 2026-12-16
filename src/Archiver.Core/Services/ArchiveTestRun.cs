using System.Collections.Concurrent;
using Archiver.Core.Interfaces;
using Archiver.Core.Models;

namespace Archiver.Core.Services;

/// <summary>
/// T-F603: the test <see cref="ArchiveCreationRouter"/> runs on each archive an engine has written,
/// just before its commit (<see cref="ArchiveTempFile.CommitAsync"/>), with the router's own Test.
/// A failure throws, so the engine deletes the temporary file and reports it for the archive; what
/// the test warns of (a tar's data has no checksum) is kept for the run's result. For one archive
/// the bar is shared: the engine's 0-100 goes to two thirds, the test to the rest, and 100 is sent
/// only by <see cref="Complete"/>; the percent never goes back. With an archive per item the
/// archives are tested on several workers at once, so <see cref="Archive"/> passes the engine's
/// reports through and the test shows none.
/// </summary>
internal sealed class ArchiveTestRun
{
    private const double ArchiveShare = 2.0 / 3.0;

    private readonly IExtractionRouter _tester;
    private readonly IProgress<ProgressReport>? _target;
    private readonly bool _shared;
    private readonly PauseGate? _pause;
    private readonly Action<string>? _afterWritten;
    private readonly ConcurrentQueue<ArchiveWarning> _warnings = new();
    private readonly Lock _lock = new();
    private int _shown = -1;
    private bool _shownCanPause;
    private bool _testing;

    internal ArchiveTestRun(IExtractionRouter tester, ArchiveOptions options, IProgress<ProgressReport>? target)
    {
        _tester = tester;
        _target = target;
        _shared = target is not null && options.Mode == ArchiveMode.SingleArchive;
        _pause = options.Pause;
        _afterWritten = options.AfterWrittenBeforeTest;
        Archive = _shared ? new ArchiveRelay(this) : target;
    }

    /// <summary>What the engine reports to; null when nobody listens.</summary>
    internal IProgress<ProgressReport>? Archive { get; }

    /// <summary>What the tests warned of, each naming the archive it is about.</summary>
    internal IReadOnlyCollection<ArchiveWarning> Warnings => _warnings;

    /// <summary>The <see cref="ArchiveTest"/> an engine runs before its commit.</summary>
    internal async Task TestAsync(string tempPath, string destPath, string? password, CancellationToken cancellationToken)
    {
        _afterWritten?.Invoke(tempPath);
        IProgress<ProgressReport>? testProgress = null;
        if (_shared)
        {
            // T-F590: the phase shows when the test starts, not when its first percent changes.
            lock (_lock)
                _testing = true;
            SendTest(0, canPause: false, onlyWhenChanged: false);
            testProgress = new TestRelay(this);
        }
        Func<PasswordPromptInfo, Task<PasswordDecision>>? resolvePassword = password is null
            ? null
            : _ => Task.FromResult(new PasswordDecision { Password = password, ApplyToRemaining = true });
        ArchiveResult tested = await _tester.TestAsync(
            [tempPath], testProgress, resolvePassword, verifyRecoveryData: false, entryFilter: null, _pause, cancellationToken)
            .ConfigureAwait(false);

        // A test that could not open the archive (a format refused, a reader missing) checked nothing.
        CoreText? failure = tested switch
        {
            { Errors: [ArchiveError error, ..] } => error.Text ?? CoreText.Raw(error.Message),
            { SkippedFiles: [SkippedFile skipped, ..] } => skipped.Text ?? CoreText.Raw(skipped.Reason),
            _ => null,
        };
        if (failure is not null)
            throw new CoreTextIOException(CoreMessages.Text(MessageCode.ArchiveFailedItsTest, failure));
        foreach (ArchiveWarning warning in tested.Warnings)
            _warnings.Enqueue(warning with { SourcePath = destPath });
    }

    /// <summary>Sends 100 once the run is over, for one archive; with an archive per item the
    /// engine's own 100 has gone through already.</summary>
    internal void Complete()
    {
        if (_shared)
            Send(100, onlyWhenChanged: true, p => new ProgressReport { Percent = p, Phase = ProgressPhase.TestingArchive });
    }

    // The test's own report says whether it awaits the run's gate (a reader in another process does not).
    private void SendTest(int testPercent, bool canPause, bool onlyWhenChanged) =>
        Send(Scale(ArchiveShare * 100 + (1 - ArchiveShare) * Math.Clamp(testPercent, 0, 100)), onlyWhenChanged,
            p => new ProgressReport { Percent = p, Phase = ProgressPhase.TestingArchive, CanPause = canPause });

    private static int Scale(double percent) => Math.Min(99, (int)percent);

    private void Send(int percent, bool onlyWhenChanged, Func<int, ProgressReport> build, bool fromEngine = false)
    {
        ProgressReport report;
        lock (_lock)
        {
            // An engine reports its 100 after the commit, which comes after the test: the bar stays on the test.
            if (fromEngine && _testing)
                return;
            int shown = Math.Max(_shown, percent);
            report = build(shown);
            // Pause comes and goes with the work, so a change of it is news at the same percent.
            if (onlyWhenChanged && shown == _shown && report.CanPause == _shownCanPause)
                return;
            _shown = shown;
            _shownCanPause = report.CanPause;
        }
        _target!.Report(report);
    }

    private sealed class ArchiveRelay(ArchiveTestRun owner) : IProgress<ProgressReport>
    {
        public void Report(ProgressReport value) =>
            owner.Send(Scale(Math.Clamp(value.Percent, 0, 100) * ArchiveShare), onlyWhenChanged: false, p => new ProgressReport
            {
                Percent = p,
                BytesTransferred = value.BytesTransferred,
                TotalBytes = value.TotalBytes,
                CurrentFile = value.CurrentFile,
                Phase = value.Phase,
                CanPause = value.CanPause,
            }, fromEngine: true);
    }

    private sealed class TestRelay(ArchiveTestRun owner) : IProgress<ProgressReport>
    {
        public void Report(ProgressReport value) => owner.SendTest(value.Percent, value.CanPause, onlyWhenChanged: true);
    }
}
