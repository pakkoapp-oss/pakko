using Archiver.Core.Models;
using Archiver.Core.Services.Sandbox;
using FluentAssertions;

namespace Archiver.Core.Tests.Services.Sandbox;

// T-F647: progress of an xz on several threads follows the work done, not the bytes the helper's stdin accepted.
public sealed class HelperWorkEstimateTests
{
    private const long MiB = 1024 * 1024;
    private const double Prior = 1.25;

    private long _done;

    private HelperWorkEstimate ThreeThreads(double secondsPerMiB = Prior, PauseGate? pause = null) =>
        new(3, 24 * MiB, secondsPerMiB / MiB, pause, (more, _) =>
        {
            more.Should().BePositive();
            _done += more;
        });

    [Fact]
    public void AFeedTakenAtOnce_IsNotDoneUntilTheProcessorHasWorked()
    {
        HelperWorkEstimate estimate = ThreeThreads();

        estimate.Accept(24 * MiB, "a.txt");

        _done.Should().Be(0);
    }

    // Measured: 24 MB accepted in 1.6 s, no block done before the end at 32 s, which was all spent at 99 %.
    [Fact]
    public void ASmallFolder_MovesEvenlyToItsEnd()
    {
        HelperWorkEstimate estimate = ThreeThreads();
        estimate.Accept(24 * MiB, "a.txt");

        for (int second = 1; second <= 30; second++)
        {
            long before = _done;
            estimate.Used(TimeSpan.FromSeconds(second));
            _done.Should().BeGreaterThan(before);
            if (second <= 24)
                ((double)_done / (24 * MiB)).Should().BeApproximately(second / 30.0, 0.05);
        }

        _done.Should().BeLessThan(24 * MiB);
        estimate.Finish();
        _done.Should().Be(24 * MiB);
    }

    // The first guess is of another machine's processor and of text: wrong, it neither stands still nor passes the end.
    [Theory]
    [InlineData(Prior / 3)]
    [InlineData(Prior * 3)]
    public void AWrongFirstGuess_StillMoves_AndNeverPassesWhatWasAccepted(double secondsPerMiB)
    {
        HelperWorkEstimate estimate = ThreeThreads(secondsPerMiB);
        estimate.Accept(24 * MiB, "a.txt");

        for (int second = 1; second <= 30; second++)
        {
            long before = _done;
            estimate.Used(TimeSpan.FromSeconds(second));
            _done.Should().BeGreaterThan(before).And.BeLessThan(24 * MiB);
        }
    }

    // Three blocks end together and three more are taken: what is accepted less three blocks is done for certain.
    [Fact]
    public void BlocksTheHelperLetGo_AreDone_WhateverTheProcessorTimeSays()
    {
        HelperWorkEstimate estimate = ThreeThreads();

        estimate.Accept(72 * MiB, "a.txt");
        estimate.Accept(72 * MiB, "a.txt");

        _done.Should().Be(72 * MiB);
    }

    [Fact]
    public void TheRunsOwnBlocks_ReplaceTheFirstGuess()
    {
        HelperWorkEstimate estimate = ThreeThreads(secondsPerMiB: Prior * 2);
        estimate.Accept(72 * MiB, "a.txt");
        estimate.Used(TimeSpan.FromSeconds(72 * Prior));

        estimate.Accept(72 * MiB, "a.txt");
        estimate.Used(TimeSpan.FromSeconds(108 * Prior));

        ((double)_done / MiB).Should().BeApproximately(108, 1);
    }

    // A slow disk holds the feed as well, but then the processor does not work.
    [Fact]
    public void AFeedHeldByTheDisk_TeachesNothing()
    {
        HelperWorkEstimate estimate = ThreeThreads();
        estimate.Accept(72 * MiB, "a.txt");
        estimate.Used(TimeSpan.FromSeconds(0.5));
        estimate.Accept(24 * MiB, "a.txt");

        estimate.Used(TimeSpan.FromSeconds(40 * Prior));

        ((double)_done / MiB).Should().BeApproximately(40, 1);
    }

    [Fact]
    public void ProcessorTimeBeforeAnyByte_ReportsNothing()
    {
        ThreeThreads().Used(TimeSpan.FromSeconds(5));

        _done.Should().Be(0);
    }

    // The helper finishes the blocks it took, but a paused window that goes on moving looks as if Pause did not work.
    [Fact]
    public void WhilePaused_NothingIsReported_AndResumeShowsWhatWasDone()
    {
        var pause = new PauseGate();
        HelperWorkEstimate estimate = ThreeThreads(pause: pause);
        estimate.Accept(24 * MiB, "a.txt");
        estimate.Used(TimeSpan.FromSeconds(3));
        long before = _done;
        before.Should().BePositive();

        pause.Pause();
        estimate.Used(TimeSpan.FromSeconds(15));
        _done.Should().Be(before);

        pause.Resume();
        estimate.Used(TimeSpan.FromSeconds(15));
        ((double)_done / MiB).Should().BeApproximately(12, 0.5);
    }

    [Fact]
    public void OneThread_NeedsNoEstimate() => HelperWorkEstimate.ForXz(9, 1, null, (_, _) => { }).Should().BeNull();
}
