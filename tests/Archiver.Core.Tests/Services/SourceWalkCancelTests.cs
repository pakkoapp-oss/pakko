using System.Runtime.Versioning;
using Archiver.Core.Services;
using Archiver.Core.Tests.Helpers;
using FluentAssertions;

namespace Archiver.Core.Tests.Services;

// T-F645: the look at the sources before a creation reads a byte stops on Cancel, on tar's and ZIP's
// paths, and no best-effort catch around it takes the cancel for an unreadable folder.
[SupportedOSPlatform("windows")]
public sealed class SourceWalkCancelTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public SourceWalkCancelTests()
    {
        Directory.CreateDirectory(Path.Combine(_temp.Path, "sub"));
        File.WriteAllText(Path.Combine(_temp.Path, "sub", "a.txt"), "a");
    }

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void TarsCount_OfACancelledRun_Throws()
    {
        Action count = () => TarSandboxedService.CountRecursiveEntriesAndBytes(_temp.Path, cancellationToken: new CancellationToken(canceled: true));

        count.Should().Throw<OperationCanceledException>();
    }

    [Fact]
    public void ZipsTotals_OfACancelledRun_Throw()
    {
        Action totals = () => ZipArchiveService.ComputeSingleArchiveTotals([_temp.Path], new CancellationToken(canceled: true));

        totals.Should().Throw<OperationCanceledException>();
    }
}
