using Archiver.Core.Models;
using FluentAssertions;

namespace Archiver.CLI.Tests;

// T-F221 item 9
public sealed class CliProgressTests
{
    [Fact]
    public void Report_RewritesThePercentInPlace_OnlyWhenItChanges()
    {
        var writer = new StringWriter();
        var progress = new CliProgress(writer);

        progress.Report(new ProgressReport { Percent = 5 });
        progress.Report(new ProgressReport { Percent = 5 });
        progress.Report(new ProgressReport { Percent = 42 });

        writer.ToString().Should().Be("\r  5%\r 42%");
    }

    [Fact]
    public void Clear_ErasesTheLine_AndIsANoOpWhenNothingWasShown()
    {
        var writer = new StringWriter();
        var progress = new CliProgress(writer);

        progress.Clear();
        writer.ToString().Should().BeEmpty();

        progress.Report(new ProgressReport { Percent = 100 });
        progress.Clear();
        writer.ToString().Should().Be("\r100%\r    \r");
    }

    [Fact]
    public void Report_ClampsOutOfRangeValues()
    {
        var writer = new StringWriter();

        new CliProgress(writer).Report(new ProgressReport { Percent = 250 });

        writer.ToString().Should().Be("\r100%");
    }

    // Ctrl+C (or Q at a prompt) stops the run, which can take seconds on a large one: the line says
    // so at once, and what the run still reports no longer overwrites it.
    [Fact]
    public void Cancelled_ReplacesThePercentWithStopping_AndIgnoresLaterReports()
    {
        var writer = new StringWriter();
        using var cancellation = new CancellationTokenSource();
        var progress = new CliProgress(writer);
        progress.ShowStoppingOn(cancellation.Token);
        progress.Report(new ProgressReport { Percent = 40 });

        cancellation.Cancel();
        progress.Report(new ProgressReport { Percent = 41 });

        writer.ToString().Should().Be("\r 40%\rStopping...");
    }

    [Fact]
    public void Clear_AfterStopping_ErasesTheWholeLine()
    {
        var writer = new StringWriter();
        using var cancellation = new CancellationTokenSource();
        var progress = new CliProgress(writer);
        progress.ShowStoppingOn(cancellation.Token);

        cancellation.Cancel();
        progress.Clear();

        writer.ToString().Should().Be("\rStopping...\r           \r");
    }

    [Fact]
    public void Dispose_StopsListening()
    {
        var writer = new StringWriter();
        using var cancellation = new CancellationTokenSource();
        var progress = new CliProgress(writer);
        progress.ShowStoppingOn(cancellation.Token);

        progress.Dispose();
        cancellation.Cancel();

        writer.ToString().Should().BeEmpty();
    }
}
