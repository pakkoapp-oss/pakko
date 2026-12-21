using System.IO.Compression;
using System.Runtime.Versioning;
using Archiver.Core.Models;
using Archiver.Core.Services;
using FluentAssertions;

namespace Archiver.Core.IntegrationTests;

/// <summary>
/// T-F645: a creation cancelled at any moment, the look at its sources included (which now stops on the
/// cancel, before the run's work files are written), leaves nothing beside the destination.
/// </summary>
[SupportedOSPlatform("windows")]
[Collection("TarSandbox")]
public sealed class CancelledCreationLeavesNothingTests : IDisposable
{
    private static readonly int[] DelaysMs = [0, 1, 2, 5, 10, 20, 40, 80];
    private readonly TempDirectory _temp = new();
    private readonly PakkoServices _services = PakkoServices.Create(new GroupPolicyOptions());

    public void Dispose() => _temp.Dispose();

    [Theory]
    [InlineData(ArchiveContainerFormat.Zip)]
    [InlineData(ArchiveContainerFormat.TarGz)]
    [InlineData(ArchiveContainerFormat.TarZst)]
    public async Task CancelledAtAnyMoment_LeavesNothingBesideTheDestination(ArchiveContainerFormat format)
    {
        string source = Path.Combine(_temp.Path, "source");
        for (int folder = 0; folder < 40; folder++)
        {
            Directory.CreateDirectory(Path.Combine(source, $"d{folder}"));
            for (int file = 0; file < 50; file++)
                File.WriteAllText(Path.Combine(source, $"d{folder}", $"f{file}.txt"), $"{folder}/{file}");
        }
        string destination = Path.Combine(_temp.Path, "out");
        Directory.CreateDirectory(destination);
        int cancelled = 0;

        foreach (int delay in DelaysMs)
        {
            using var cancel = new CancellationTokenSource();
            Task<ArchiveResult> run = Task.Run(() => _services.CreationRouter.ArchiveAsync(new ArchiveOptions
            {
                SourcePaths = [source], DestinationFolder = destination, ArchiveName = "a", Format = format,
                CompressionLevel = CompressionLevel.Fastest,
            }, cancellationToken: cancel.Token));
            await Task.Delay(delay);
            await cancel.CancelAsync();
            try
            {
                ArchiveResult finished = await run;
                finished.Errors.Should().BeEmpty($"after {delay} ms");
                foreach (string created in finished.CreatedFiles)
                    File.Delete(created);
            }
            catch (OperationCanceledException)
            {
                cancelled++;
            }

            Directory.GetFileSystemEntries(destination).Should().BeEmpty($"a run cancelled after {delay} ms leaves nothing");
        }

        cancelled.Should().BeGreaterThan(0, "some of the runs were cancelled before their end");
    }
}
