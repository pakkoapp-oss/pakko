using System.Diagnostics;
using Archiver.Core.IO;
using Archiver.Core.Models;
using Archiver.Core.Services;
using Archiver.Core.Services.Sandbox;
using FluentAssertions;

namespace Archiver.Core.IntegrationTests;

/// <summary>
/// T-F624: a tar.bz2 or .bz2 is .NET's, its bzip2 in chunks, each one run of the real helper in its
/// AppContainer: the streams concatenate into one file every reader reads whole, and the bytes do not
/// depend on how many run at once.
/// </summary>
[Collection("TarSandbox")]
public sealed class Bzip2ChunkCreationTests : IDisposable
{
    private static readonly GroupPolicyOptions Policy = new();
    private static readonly Lazy<ArchiveintGate> Gate = new(() => HelperBackend.Gate);

    // Three chunks and a bit: the last stream is short.
    private const int SourceBytes = 2 * (16 << 20) + (5 << 20) + 321;

    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private static string SevenZa => Path.Combine(ArchiveHelperBuild.RepoRoot, "tests", "Archiver.Core.PerformanceTests", "Tools", "7-Zip", "x64", "7za.exe");

    private static TarSandboxedService Service() => new(Policy, Gate.Value);

    // Text that bzip2 shrinks, different in every line, so no two chunks are alike.
    private string Source()
    {
        string path = Path.Combine(_temp.Path, "src", "data.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        byte[] bytes = new byte[SourceBytes];
        var random = new Random(624);
        for (int i = 0; i < bytes.Length; i++)
            bytes[i] = (byte)(i % 61 == 60 ? '\n' : 'a' + random.Next(12));
        File.WriteAllBytes(path, bytes);
        File.SetLastWriteTimeUtc(path, new DateTime(2026, 12, 18, 0, 0, 0, DateTimeKind.Utc));
        return path;
    }

    private static async Task<string> CreateAsync(TarSandboxedService sut, ArchiveContainerFormat format, string source, string destination, int maxThreads = 0)
    {
        ArchiveResult created = await sut.CompressAsync(new ArchiveOptions
        {
            SourcePaths = [source], DestinationFolder = destination, Format = format, ArchiveName = "a", MaxThreads = maxThreads,
        });
        created.Success.Should().BeTrue(string.Join("; ", created.Errors.Select(e => e.Message)));
        return created.CreatedFiles.Should().ContainSingle().Subject;
    }

    // A bzip2 stream starts "BZh" and its level, then a block's magic, pi's digits in BCD.
    private static int Streams(byte[] archive)
    {
        byte[] start = [(byte)'B', (byte)'Z', (byte)'h', (byte)'9', 0x31, 0x41, 0x59, 0x26, 0x53, 0x59];
        int count = 0;
        for (int at = archive.AsSpan().IndexOf(start); at >= 0;)
        {
            count++;
            int next = archive.AsSpan(at + 1).IndexOf(start);
            at = next < 0 ? -1 : at + 1 + next;
        }
        return count;
    }

    private static int Run(string exe, params string[] arguments)
    {
        var start = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (string a in arguments)
            start.ArgumentList.Add(a);
        using Process process = Process.Start(start)!;
        process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode;
    }

    // --- Happy path ---

    [HelperWriterTheory("bzip2")]
    [InlineData(ArchiveContainerFormat.TarBz2)]
    [InlineData(ArchiveContainerFormat.BZip2)]
    public async Task ABzip2_IsWrittenInChunks_AndReadsBackWhole(ArchiveContainerFormat format)
    {
        string source = Source();
        string destination = Path.Combine(_temp.Path, "out");
        TarSandboxedService sut = Service();

        string archive = await CreateAsync(sut, format, source, destination);

        Streams(File.ReadAllBytes(archive)).Should().Be(3, "two chunks of 16 MiB and the rest, each its own stream");
        Run(SevenZa, "t", archive).Should().Be(0, "7-Zip reads every stream");
        Directory.GetDirectories(destination, "*", SearchOption.AllDirectories).Should().BeEmpty("the work root and its chunk files are gone");

        string extracted = Path.Combine(_temp.Path, "x");
        ArchiveResult back = await sut.ExtractAsync(new ExtractOptions { ArchivePaths = [archive], DestinationFolder = extracted, Mode = ExtractMode.SingleFolder });
        back.Success.Should().BeTrue(string.Join("; ", back.Errors.Select(e => e.Message)));
        string file = Directory.GetFiles(extracted, "*", SearchOption.AllDirectories).Should().ContainSingle().Subject;
        File.ReadAllBytes(file).Should().Equal(File.ReadAllBytes(source));
    }

    // The chunks are cut at fixed offsets and each is compressed alone: one helper at a time or four
    // make the same archive.
    [HelperWriterFact("bzip2")]
    public async Task TheBytes_DoNotDependOnHowManyHelpersRun()
    {
        string source = Source();
        TarSandboxedService sut = Service();

        string one = await CreateAsync(sut, ArchiveContainerFormat.TarBz2, source, Path.Combine(_temp.Path, "one"), maxThreads: 1);
        string four = await CreateAsync(sut, ArchiveContainerFormat.TarBz2, source, Path.Combine(_temp.Path, "four"), maxThreads: 4);

        File.ReadAllBytes(four).Should().Equal(File.ReadAllBytes(one));
    }

    // --- Error path ---

    // A helper run its job stops fails the chunk with the limit named, and the run's chunk file goes.
    [HelperWriterFact("bzip2")]
    public async Task AHelperRunOverItsMemory_FailsTheChunk_NamingTheLimit()
    {
        HelperSetup writer = (await Gate.Value.WriterAsync(CancellationToken.None))!;
        string work = Path.Combine(_temp.Path, "work");
        Directory.CreateDirectory(work);
        byte[] input = new byte[1 << 20];
        new Random(624).NextBytes(input);
        byte[] output = new byte[ChunkedCompressionStream.OutputBound(ChunkCodec.Bzip2, input.Length)];
        using var chunks = new HelperBzip2Chunks(writer.HelperPath, new ArchiveOptions { Format = ArchiveContainerFormat.TarBz2 },
            () => Path.Combine(work, Guid.NewGuid().ToString("N")), runMemoryBytes: 2L << 20);

        Func<Task> compress = () => chunks.CompressAsync(input, output, CancellationToken.None);

        (await compress.Should().ThrowAsync<IOException>()).Which.Message.Should().Contain("memory");
        Directory.GetFiles(work).Should().BeEmpty();
    }

    // --- Concurrency / Recovery ---

    // Cancelled while helpers compress: every run stops, and neither the archive nor a chunk file stays.
    [HelperWriterFact("bzip2")]
    public async Task Cancelled_StopsTheHelpers_AndLeavesNothing()
    {
        string source = Source();
        string destination = Path.Combine(_temp.Path, "out");
        using var cancellation = new CancellationTokenSource();
        var progress = new CancelOnFirstReport(cancellation);

        Func<Task> create = () => Service().CompressAsync(new ArchiveOptions
        {
            SourcePaths = [source], DestinationFolder = destination, Format = ArchiveContainerFormat.TarBz2, ArchiveName = "a",
        }, progress, cancellation.Token);

        await create.Should().ThrowAsync<OperationCanceledException>();
        (Directory.Exists(destination) ? Directory.GetFileSystemEntries(destination, "*", SearchOption.AllDirectories) : []).Should().BeEmpty();
    }

    // Synchronous, not System.Progress<T>: its callback posts to the pool (T-F162).
    private sealed class CancelOnFirstReport(CancellationTokenSource cancellation) : IProgress<ProgressReport>
    {
        public void Report(ProgressReport value)
        {
            if (value.BytesTransferred > 16 << 20)
                cancellation.Cancel();
        }
    }
}
