using System.Runtime.Versioning;
using Archiver.Core.Interfaces;
using Archiver.Core.Models;
using Archiver.Core.Services;
using FluentAssertions;

namespace Archiver.Core.IntegrationTests;

/// <summary>
/// T-F641: a file that comes to the destination while an archive is being extracted (a second extraction, another
/// program, the user) was not there when the conflict was decided. Nobody agreed to lose it: it stays, and the
/// archive's own takes a free name, as a new archive does.
/// </summary>
[SupportedOSPlatform("windows")]
[Collection("TarSandbox")]
public sealed class FileAppearedDuringExtractionTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly PakkoServices _services = PakkoServices.Create(new GroupPolicyOptions());

    private string Destination => Path.Combine(_temp.Path, "out");

    public void Dispose() => _temp.Dispose();

    [Theory]
    [InlineData(ArchiveContainerFormat.Zip, ConflictResolution.Skip, false)]
    [InlineData(ArchiveContainerFormat.Zip, ConflictResolution.Rename, true)]
    [InlineData(ArchiveContainerFormat.Zip, ConflictResolution.Overwrite, false)]
    [InlineData(ArchiveContainerFormat.TarGz, ConflictResolution.Skip, true)]
    [InlineData(ArchiveContainerFormat.TarGz, ConflictResolution.Rename, false)]
    [InlineData(ArchiveContainerFormat.TarGz, ConflictResolution.Overwrite, false)]
    public async Task TheFileNobodyWasAskedAbout_StaysAndTheNewOneTakesAFreeName(ArchiveContainerFormat format, ConflictResolution answer, bool forAll)
    {
        ArchiveResult result = await ExtractAsync(format, ConflictBehavior.Ask, new ConflictDecision { Resolution = answer, ApplyToAll = forAll });

        result.Errors.Should().BeEmpty();
        Read("0.txt").Should().Be("appeared");
        Read("0 (1).txt").Should().Be("archived 0.txt");
    }

    [Theory]
    [InlineData(ArchiveContainerFormat.Zip)]
    [InlineData(ArchiveContainerFormat.TarGz)]
    public async Task OverwriteForAll_ReplacesItToo(ArchiveContainerFormat format)
    {
        await ExtractAsync(format, ConflictBehavior.Ask, new ConflictDecision { Resolution = ConflictResolution.Overwrite, ApplyToAll = true });

        Read("0.txt").Should().Be("archived 0.txt");
        Directory.GetFiles(Destination).Should().HaveCount(2);
    }

    // The archive is of 0.txt and a.txt, and a.txt is there: 0.txt appears while the question about a.txt is open.
    private async Task<ArchiveResult> ExtractAsync(ArchiveContainerFormat format, ConflictBehavior onConflict, ConflictDecision answer)
    {
        string[] sources = [Path.Combine(_temp.Path, "0.txt"), Path.Combine(_temp.Path, "a.txt")];
        foreach (string source in sources)
            File.WriteAllText(source, "archived " + Path.GetFileName(source));
        ArchiveResult made = await _services.CreationRouter.ArchiveAsync(new ArchiveOptions
        {
            SourcePaths = sources, DestinationFolder = _temp.Path, ArchiveName = "two", Format = format,
        });
        Directory.CreateDirectory(Destination);
        File.WriteAllText(Path.Combine(Destination, "a.txt"), "old");

        IExtractionRouter router = await _services.CreateExtractionRouterAsync();
        return await router.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = made.CreatedFiles,
            DestinationFolder = Destination,
            Mode = ExtractMode.SingleFolder,
            OnConflict = onConflict,
            ResolveConflictAsync = info =>
            {
                info.ExistingPath.Should().EndWith("a.txt");
                File.WriteAllText(Path.Combine(Destination, "0.txt"), "appeared");
                return Task.FromResult(answer);
            },
        });
    }

    private string Read(string name) => File.ReadAllText(Path.Combine(Destination, name));
}
