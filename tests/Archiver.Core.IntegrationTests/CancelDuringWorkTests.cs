using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.Versioning;
using Archiver.Core.Interfaces;
using Archiver.Core.Models;
using Archiver.Core.Services;
using FluentAssertions;

namespace Archiver.Core.IntegrationTests;

/// <summary>
/// T-F634: Cancel ends an operation in the middle of one large file, not after it. A test that cancels before
/// the start, or a file of a few megabytes, sees nothing: a 397 GB file's CRC-32 read on for 40 minutes
/// after Cancel, with such tests green. Each operation runs once whole for its time, then is cancelled a
/// tenth of the way in: one that reads on to the end needs nine tenths more. A pass shorter than about
/// three tenths of the run is not seen here (an AES entry's HMAC is, by little); LongReadProgressTests cancels in it.
/// </summary>
[SupportedOSPlatform("windows")]
[Collection("TarSandbox")]
public sealed class CancelDuringWorkTests : IDisposable
{
    private const int ContentBytes = 512 * 1024 * 1024;
    private const string Password = "pass";
    private readonly TempDirectory _temp = new();
    private readonly PakkoServices _services = PakkoServices.Create(new GroupPolicyOptions());

    public void Dispose() => _temp.Dispose();

    private static Task<PasswordDecision> GivePassword(PasswordPromptInfo prompt) => Task.FromResult(new PasswordDecision { Password = Password });

    private static readonly string[] Archives = ["zip", "aes", "tar", "tar.gz", "tar.zst", "gz", "zst"];

    public static TheoryData<string, string> Operations
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (string kind in Archives)
            {
                if (kind is not ("gz" or "zst"))
                    data.Add("create", kind);
                data.Add("test", kind);
                data.Add("extract", kind);
            }
            data.Add("hash", "crc32");
            data.Add("hash", "sha256");
            data.Add("list", "gz");
            return data;
        }
    }

    [Theory]
    [Trait("Category", "Slow")]
    [MemberData(nameof(Operations))]
    public async Task CancelledInsideOneLargeFile_EndsWithoutReadingTheRest(string operation, string kind)
    {
        string source = Path.Combine(_temp.Path, "source.bin");
        WriteContent(source);
        string subject = operation is "create" or "hash" ? source : await PackAsync(source, kind, "packed", null, CancellationToken.None);

        var clock = Stopwatch.StartNew();
        await RunAsync(operation, kind, subject, "whole", null, CancellationToken.None);
        TimeSpan whole = clock.Elapsed;

        // Cancelled once the file is being read: what comes before, a look at the sources, can be stalled
        // by the OS (over a second on the CI runner, 2026-12-21) and is not what this checks (T-F644).
        using var cancel = new CancellationTokenSource();
        var reading = new FirstBytes();
        var run = Task.Run(() => RunAsync(operation, kind, subject, "cancelled", reading, cancel.Token));
        if (operation != "list")
            (await Task.WhenAny(reading.Seen, run)).Should().BeSameAs(reading.Seen, "the run reports the bytes it reads");
        await Task.Delay(whole / 10);
        clock.Restart();
        await cancel.CancelAsync();
        await run.Invoking(r => r).Should().ThrowAsync<OperationCanceledException>();

        clock.Elapsed.Should().BeLessThan(TimeSpan.FromMilliseconds(Math.Max(whole.TotalMilliseconds / 5, 100)), $"the whole run takes {whole.TotalSeconds:N2} s");
    }

    // Random, so every codec's time follows the bytes read.
    // Set by the first report of bytes read; reported on the run's own thread, so never a Progress<T>.
    private sealed class FirstBytes : IProgress<ProgressReport>
    {
        private readonly TaskCompletionSource _seen = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Seen => _seen.Task;

        public void Report(ProgressReport value)
        {
            if (value.BytesTransferred > 0)
                _seen.TrySetResult();
        }
    }

    private static void WriteContent(string path)
    {
        byte[] block = new byte[4 * 1024 * 1024];
        new Random(634).NextBytes(block);
        using FileStream file = File.Create(path);
        for (int written = 0; written < ContentBytes; written += block.Length)
        {
            block[written / block.Length % block.Length]++;
            file.Write(block);
        }
    }

    private async Task<string> PackAsync(string source, string kind, string name, IProgress<ProgressReport>? progress, CancellationToken token)
    {
        if (kind is "gz" or "zst")
        {
            string path = Path.Combine(_temp.Path, name + ".bin." + kind);
            await using FileStream input = File.OpenRead(source);
            await using FileStream output = File.Create(path);
            await using Stream packed = kind == "gz"
                ? new GZipStream(output, CompressionLevel.Fastest)
                : new ZstandardStream(output, CompressionLevel.Fastest);
            await input.CopyToAsync(packed, token);
            return path;
        }
        ArchiveResult created = await _services.CreationRouter.ArchiveAsync(new ArchiveOptions
        {
            SourcePaths = [source], DestinationFolder = _temp.Path, ArchiveName = name, CompressionLevel = CompressionLevel.Fastest,
            Format = kind switch
            {
                "tar" => ArchiveContainerFormat.Tar,
                "tar.gz" => ArchiveContainerFormat.TarGz,
                "tar.zst" => ArchiveContainerFormat.TarZst,
                _ => ArchiveContainerFormat.Zip,
            },
            ResolvePasswordAsync = kind == "aes" ? GivePassword : null,
        }, progress, token);
        created.Errors.Should().BeEmpty();
        return created.CreatedFiles.Should().ContainSingle().Subject;
    }

    private async Task RunAsync(string operation, string kind, string subject, string name, IProgress<ProgressReport>? progress, CancellationToken token)
    {
        if (operation == "create")
        {
            await PackAsync(subject, kind, name, progress, token);
            return;
        }
        if (operation == "hash")
        {
            HashAlgorithmKind algorithm = kind == "crc32" ? HashAlgorithmKind.Crc32 : HashAlgorithmKind.Sha256;
            (await FileHashService.ComputeAsync([subject], algorithm, progress, token)).Entries[0].Error.Should().BeNull();
            return;
        }
        if (operation == "list")
        {
            IArchiveListingRouter listing = await _services.CreateListingRouterAsync();
            (await listing.ListEntriesAsync(subject, token)).Success.Should().BeTrue();
            return;
        }
        IExtractionRouter router = await _services.CreateExtractionRouterAsync();
        ArchiveResult result = operation == "test"
            ? await router.TestAsync([subject], progress, resolvePasswordAsync: GivePassword, cancellationToken: token)
            : await router.ExtractAsync(new ExtractOptions
            {
                ArchivePaths = [subject], DestinationFolder = Path.Combine(_temp.Path, name), ResolvePasswordAsync = GivePassword,
            }, progress, token);
        result.Errors.Should().BeEmpty();
    }

    // --- Completeness: a new operation with a token gets a run above, or its reason here ------------

    private static readonly HashSet<string> Covered =
    [
        "IArchiveService.ArchiveAsync", "IArchiveService.ExtractAsync", "IArchiveService.TestAsync",
        "ITarService.CompressAsync", "ITarService.ExtractAsync", "ITarService.TestAsync",
        "IArchiveCreationRouter.ArchiveAsync", "IExtractionRouter.ExtractAsync", "IExtractionRouter.TestAsync",
        "IArchiveListingRouter.ListEntriesAsync", "FileHashService.ComputeAsync",
    ];

    private static readonly Dictionary<string, string> NotCovered = new()
    {
        ["FileHashService.ComputeStreamDigestAsync"] = "the same loop as ComputeAsync's SHA-256",
        ["IArchiveService.ListEntriesAsync"] = "reads the directory only; the token is asked for each entry",
        ["ITarService.ListEntriesAsync"] = "the pass over the headers that TestAsync makes too",
        ["IRecoveryService.FindArchive"] = "PAR2: the token is asked for each packet, at most a slice",
        ["IRecoveryService.RepairAsync"] = "PAR2: the token is asked for each block of 16 MiB or less",
        ["IAntivirusScanService.ScanAsync"] = "an entry is scanned whole in memory, so its size is capped",
        ["ITarService.CanCreateSevenZipAsync"] = "a probe of the writer; reads no file of the user's",
        ["ITarService.AskSevenZipWriterAsync"] = "a probe of the writer; reads no file of the user's",
        ["ITarService.WritesToStreamAsync"] = "a decision from the format; opens nothing",
        ["IArchiveCreationRouter.WritesToStreamAsync"] = "a decision from the format; opens nothing",
    };

    [Fact]
    public void EveryOperationWithAToken_IsCancelledHereOrSaysWhyNot()
    {
        Type[] types =
        [
            typeof(IArchiveService), typeof(ITarService), typeof(IExtractionRouter), typeof(IArchiveCreationRouter),
            typeof(IArchiveListingRouter), typeof(IRecoveryService), typeof(IAntivirusScanService), typeof(FileHashService),
        ];
        HashSet<string> operations = [.. types.SelectMany(type => type
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(method => method.GetParameters().Any(p => p.ParameterType == typeof(CancellationToken)))
            .Select(method => type.Name + "." + method.Name))];

        operations.Should().BeEquivalentTo(Covered.Concat(NotCovered.Keys));
    }
}
