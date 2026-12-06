using Archiver.Core.Models;
using Archiver.Core.Services;
using Archiver.Core.Services.Sandbox;
using Archiver.Core.Tests.Helpers;
using FluentAssertions;

namespace Archiver.Core.Tests.Services;

/// <summary>
/// T-F579: a .NET-written archive cancelled while a file is read ends as a cancellation in every format,
/// never as another exception from the streams' dispose: the chunk tasks a cancelled
/// <c>ChunkedCompressionStream</c> drains included. A cancellation between an entry's start and its header
/// (the 2026-12-06 quiet suite) is <c>PaxHeaderNameStreamTests.ACancelledEntry_...</c>'s.
/// </summary>
public sealed class DotNetTarWriterCancellationTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    // --- Error path ---

    [Theory]
    [InlineData(ArchiveContainerFormat.Tar)]
    [InlineData(ArchiveContainerFormat.TarGz)]
    [InlineData(ArchiveContainerFormat.TarZst)]
    [InlineData(ArchiveContainerFormat.GZip)]
    public async Task CancelledWhileAFileIsRead_IsACancellation(ArchiveContainerFormat format)
    {
        string first = Path.Combine(_temp.Path, "first.bin");
        byte[] bytes = new byte[3 << 20];
        new Random(579).NextBytes(bytes);
        await File.WriteAllBytesAsync(first, bytes);
        string second = Path.Combine(_temp.Path, "second.txt");
        await File.WriteAllTextAsync(second, "second");
        HelperWriter.FeedItem[] items =
        [
            new("first.bin", first, DateTime.UtcNow, first),
            new("second.txt", second, DateTime.UtcNow, second),
        ];
        using var cancellation = new CancellationTokenSource();
        var reading = new DotNetTarWriter.SourceReading(null, FileShare.Read, (_, _) => cancellation.Cancel(), (_, _) => { });
        var options = new ArchiveOptions
        {
            SourcePaths = [first, second],
            DestinationFolder = _temp.Path,
            ArchiveName = "out",
            Format = format,
        };

        Func<Task> write = () => DotNetTarWriter.WriteAsync(Path.Combine(_temp.Path, "out.bin"), options, 4, items, reading, cancellation.Token);

        await write.Should().ThrowAsync<OperationCanceledException>();
    }
}
