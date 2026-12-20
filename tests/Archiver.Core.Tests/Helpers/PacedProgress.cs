using Archiver.Core.Models;

namespace Archiver.Core.Tests.Helpers;

/// <summary>
/// T-F636: a report is made once in 100 ms, and a test's operation may take less in all. Until the test has seen what it
/// waits for, this holds the reporting thread past that time, so the next bytes are reported too.
/// </summary>
internal sealed class PacedProgress(Action<ProgressReport> onReport, Func<bool> seen) : IProgress<ProgressReport>
{
    public void Report(ProgressReport value)
    {
        onReport(value);
        if (!seen())
            Thread.Sleep(110); // not Task.Delay: Report is synchronous, and it is this thread that must wait
    }
}
