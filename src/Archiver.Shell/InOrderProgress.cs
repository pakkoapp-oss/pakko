using Archiver.Core.Models;

namespace Archiver.Shell;

/// <summary>
/// Takes each report before <see cref="Report"/> returns. <see cref="Progress{T}"/> would hand it to the thread pool,
/// as this process has no synchronization context, and the reports would come out of order.
/// </summary>
internal sealed class InOrderProgress(Action<ProgressReport> onReport) : IProgress<ProgressReport>
{
    public void Report(ProgressReport value) => onReport(value);
}
