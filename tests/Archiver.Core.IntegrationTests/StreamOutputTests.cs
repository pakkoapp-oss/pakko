using System.Diagnostics;
using System.IO.Compression;
using Archiver.Core.Models;
using Archiver.Core.Services;
using FluentAssertions;

namespace Archiver.Core.IntegrationTests;

/// <summary>
/// T-F606: what Pakko writes in its own process goes into a stream that cannot seek (`a -so`) as it is
/// written: ZIP with descriptors, tar, tar.gz and tar.zst with the bytes of the file. What the helper
/// or tar.exe writes, and a bare .gz or .zst, are the caller's to stage. A run that fails part way
/// leaves the stream without its ending.
/// </summary>
[Collection("TarSandbox")]
public sealed class StreamOutputTests : IDisposable
{
    private static readonly GroupPolicyOptions Policy = new();
    private static readonly TarCapabilities NoZstd = new() { SupportsGzip = true, Version = "bsdtar 3.5.2" };

    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private static string SevenZa => Path.Combine(ArchiveHelperBuild.RepoRoot, "tests", "Archiver.Core.PerformanceTests", "Tools", "7-Zip", "x64", "7za.exe");

    public static TheoryData<ArchiveContainerFormat> TarFormats => [ArchiveContainerFormat.Tar, ArchiveContainerFormat.TarGz, ArchiveContainerFormat.TarZst];

    // --- Happy path ---

    [Theory]
    [MemberData(nameof(TarFormats))]
    public async Task ATarFormat_IsSentWithTheFilesBytes(ArchiveContainerFormat format)
    {
        string source = Tree("tree");
        var sut = new TarSandboxedService(Policy, () => Task.FromResult(NoZstd));
        ArchiveOptions options = Options(source, format);

        (await sut.WritesToStreamAsync(options)).Should().BeTrue();
        ArchiveResult file = await sut.CompressAsync(options);
        var pipe = new PipeLikeStream();
        ArchiveResult sent = await sut.CompressAsync(options with { OutputStream = pipe });

        file.Errors.Should().BeEmpty();
        sent.Errors.Should().BeEmpty(string.Join("; ", sent.Errors.Select(e => e.Message)));
        sent.StreamedArchive.Should().BeTrue();
        sent.CreatedFiles.Should().BeEmpty();
        sent.FullyProcessedSources.Should().Equal(source);
        pipe.ToArray().Should().Equal(File.ReadAllBytes(file.CreatedFiles.Single()));
    }

    [Fact]
    public async Task AZip_IsSent_AndSevenZipTestsIt()
    {
        string source = Tree("zipped");
        var pipe = new PipeLikeStream();

        ArchiveResult sent = await PakkoServices.Create(Policy).CreationRouter.ArchiveAsync(Options(source, ArchiveContainerFormat.Zip) with { OutputStream = pipe });

        sent.Errors.Should().BeEmpty(string.Join("; ", sent.Errors.Select(e => e.Message)));
        sent.StreamedArchive.Should().BeTrue();
        sent.Outcome.Should().Be(OperationOutcome.Completed);
        SevenZipTests(pipe.ToArray(), "zipped.zip").Should().Be(0);
    }

    [Fact]
    public async Task AnEncryptedZip_IsSent_AndSevenZipTestsItWithThePassword()
    {
        string source = Tree("secret");
        var pipe = new PipeLikeStream();
        ArchiveOptions options = Options(source, ArchiveContainerFormat.Zip) with
        {
            OutputStream = pipe,
            ResolvePasswordAsync = _ => Task.FromResult(new PasswordDecision { Password = "pa55-word" }),
        };

        ArchiveResult sent = await PakkoServices.Create(Policy).CreationRouter.ArchiveAsync(options);

        sent.Errors.Should().BeEmpty(string.Join("; ", sent.Errors.Select(e => e.Message)));
        SevenZipTests(pipe.ToArray(), "secret.zip", "-ppa55-word").Should().Be(0);
    }

    // --- Security & boundary: who streams ---

    [Theory]
    [InlineData(ArchiveContainerFormat.Zip, true)]
    [InlineData(ArchiveContainerFormat.Tar, true)]
    [InlineData(ArchiveContainerFormat.TarGz, true)]
    [InlineData(ArchiveContainerFormat.TarZst, true)] // T-F625: .NET's wherever, the helper and tar.exe writing zstd too
    [InlineData(ArchiveContainerFormat.GZip, false)] // a series of members: cut short, it still reads whole
    [InlineData(ArchiveContainerFormat.Zstd, false)]
    [InlineData(ArchiveContainerFormat.SevenZip, false)]
    [InlineData(ArchiveContainerFormat.TarXz, false)]
    public async Task WhoWritesToAStream(ArchiveContainerFormat format, bool streams)
    {
        bool answer = await PakkoServices.Create(Policy).CreationRouter.WritesToStreamAsync(Options(Tree("who"), format));

        answer.Should().Be(streams);
    }

    [Fact]
    public async Task RecoveryData_OrOneArchivePerSource_IsNotSent()
    {
        Archiver.Core.Interfaces.IArchiveCreationRouter router = PakkoServices.Create(Policy).CreationRouter;
        ArchiveOptions options = Options(Tree("rr"), ArchiveContainerFormat.Zip);

        (await router.WritesToStreamAsync(options with { RecoveryPercent = 5 })).Should().BeFalse();
        (await router.WritesToStreamAsync(options with { Mode = ArchiveMode.SeparateArchives })).Should().BeFalse();
    }

    // --- Misuse: what cannot be streamed, given a stream anyway, is an error and sends nothing ---

    [Theory]
    [InlineData(ArchiveContainerFormat.Zip, 5, ArchiveMode.SingleArchive)]
    [InlineData(ArchiveContainerFormat.Zip, 0, ArchiveMode.SeparateArchives)]
    [InlineData(ArchiveContainerFormat.GZip, 0, ArchiveMode.SingleArchive)]
    public async Task GivenAStreamItCannotUse_IsAnError_NothingIsSent(ArchiveContainerFormat format, int recovery, ArchiveMode mode)
    {
        string source = Tree("misuse");
        string single = Path.Combine(source, "a.txt");
        var pipe = new PipeLikeStream();
        ArchiveOptions options = Options(format == ArchiveContainerFormat.GZip ? single : source, format) with
        {
            OutputStream = pipe, RecoveryPercent = recovery, Mode = mode,
        };

        ArchiveResult result = await PakkoServices.Create(Policy).CreationRouter.ArchiveAsync(options);

        result.Errors.Should().NotBeEmpty();
        result.StreamedArchive.Should().BeFalse();
        pipe.ToArray().Should().BeEmpty();
        Directory.Exists(options.DestinationFolder).Should().BeFalse("nothing goes to a folder either");
    }

    // --- Error path: nothing sent is taken back ---

    [Fact]
    public async Task ATarFileThatShrinksWhileItIsRead_FailsTheRun_WithNoEndBlocks()
    {
        string folder = Path.Combine(_temp.Path, "changing");
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, "log.bin");
        File.WriteAllBytes(file, Pattern(3 << 20));
        bool changed = false;
        var progress = new SyncProgress(report =>
        {
            if (changed || report.BytesTransferred == 0)
                return;
            changed = true;
            using var writer = new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            writer.SetLength(1 << 20);
        });
        var pipe = new PipeLikeStream();

        ArchiveResult result = await new TarSandboxedService(Policy).CompressAsync(
            Options(folder, ArchiveContainerFormat.Tar) with { OutputStream = pipe, ReadFilesOpenForWriting = true }, progress);

        changed.Should().BeTrue();
        result.StreamedArchive.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.Message.Should().Contain("changed while it was being archived");
        EndsInTarEnd(pipe.ToArray()).Should().BeFalse("a cut tar must not end as a whole one");
    }

    [Theory]
    [InlineData(ArchiveContainerFormat.Tar)]
    [InlineData(ArchiveContainerFormat.Zip)]
    public async Task StopOnUnreadableSource_ALockedFile_SendsNoEnding(ArchiveContainerFormat format)
    {
        string folder = Path.Combine(_temp.Path, "locked");
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "a.txt"), Pattern(2_000));
        File.WriteAllBytes(Path.Combine(folder, "b.txt"), Pattern(2_000, 8));
        var pipe = new PipeLikeStream();
        ArchiveResult result;
        using (new FileStream(Path.Combine(folder, "b.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            result = await PakkoServices.Create(Policy).CreationRouter.ArchiveAsync(
                Options(folder, format) with { OutputStream = pipe, StopOnUnreadableSource = true });
        }

        result.StreamedArchive.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.SourcePath.Should().EndWith("b.txt");
        result.FullyProcessedSources.Should().BeEmpty();
        byte[] bytes = pipe.ToArray();
        if (format == ArchiveContainerFormat.Tar)
            EndsInTarEnd(bytes).Should().BeFalse();
        else
            bytes.AsSpan().IndexOf((ReadOnlySpan<byte>)[0x50, 0x4B, 0x05, 0x06]).Should().Be(-1, "no central directory");
    }

    // The opus review, 2026-12-16: TarWriter writes its end blocks as it is disposed, failure or not; when
    // they cross the 1 MiB buffer, the full buffer went to the pipe with them. The first file's size steps
    // by a block, so one step leaves the buffer a block short of full, whatever the headers take.
    [Fact]
    public async Task StopOnUnreadableSource_NearAFullBuffer_SendsNoEndBlock()
    {
        for (int blocks = 1; blocks <= 12; blocks++)
        {
            string folder = Path.Combine(_temp.Path, "full" + blocks);
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(Path.Combine(folder, "a.txt"), Pattern((1 << 20) - (512 * blocks)));
            File.WriteAllBytes(Path.Combine(folder, "b.txt"), Pattern(2_000, 8));
            var pipe = new PipeLikeStream();
            ArchiveResult result;
            using (new FileStream(Path.Combine(folder, "b.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                result = await PakkoServices.Create(Policy).CreationRouter.ArchiveAsync(
                    Options(folder, ArchiveContainerFormat.Tar) with { OutputStream = pipe, StopOnUnreadableSource = true });
            }

            result.StreamedArchive.Should().BeFalse();
            byte[] bytes = pipe.ToArray();
            bool endsInZeroBlock = bytes.Length >= 512 && !bytes.AsSpan(bytes.Length - 512).ContainsAnyExcept((byte)0);
            endsInZeroBlock.Should().BeFalse($"no end block reaches the pipe ({blocks} blocks short, {bytes.Length} bytes sent)");
        }
    }

    [Fact]
    public async Task AClosedPipe_IsTheRunsError()
    {
        string source = Tree("closed");
        File.WriteAllBytes(Path.Combine(source, "big.bin"), Pattern(8 << 20));
        var pipe = new PipeLikeStream { FailAfter = 64 * 1024 };

        ArchiveResult result = await PakkoServices.Create(Policy).CreationRouter.ArchiveAsync(Options(source, ArchiveContainerFormat.TarGz) with { OutputStream = pipe });

        result.StreamedArchive.Should().BeFalse();
        result.Errors.Should().ContainSingle();
    }

    private ArchiveOptions Options(string source, ArchiveContainerFormat format) => new()
    {
        SourcePaths = [source], DestinationFolder = Path.Combine(_temp.Path, "out-" + Path.GetRandomFileName()), Format = format, ArchiveName = "a",
    };

    private string Tree(string name)
    {
        string root = Path.Combine(_temp.Path, name);
        Directory.CreateDirectory(Path.Combine(root, "sub"));
        File.WriteAllBytes(Path.Combine(root, "a.txt"), Pattern(5_000));
        File.WriteAllBytes(Path.Combine(root, "sub", "large.bin"), Pattern((2 << 20) + 17, 3));
        File.WriteAllBytes(Path.Combine(root, "zero.bin"), []);
        return root;
    }

    private static byte[] Pattern(int length, int seed = 7)
    {
        var random = new Random(seed);
        byte[] data = new byte[length];
        for (int i = 0; i < length; i++)
            data[i] = (byte)(random.Next(40) + 'A');
        return data;
    }

    private static bool EndsInTarEnd(byte[] bytes) =>
        bytes.Length >= 1024 && !bytes.AsSpan(bytes.Length - 1024).ContainsAnyExcept((byte)0);

    private int SevenZipTests(byte[] archive, string name, params string[] extra)
    {
        string path = Path.Combine(_temp.Path, name);
        File.WriteAllBytes(path, archive);
        var start = new ProcessStartInfo(SevenZa) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (string argument in new[] { "t", path }.Concat(extra))
            start.ArgumentList.Add(argument);
        using Process process = Process.Start(start)!; // ! - Process.Start with a ProcessStartInfo returns null only for a reused shell window
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> error = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        return process.ExitCode == 0 ? 0 : throw new InvalidOperationException(output.Result + error.Result);
    }

    private sealed class SyncProgress(Action<ProgressReport> onReport) : IProgress<ProgressReport>
    {
        public void Report(ProgressReport value) => onReport(value);
    }

    // A pipe as the writers see one: it cannot seek or tell its position, and it can be closed.
    private sealed class PipeLikeStream : Stream
    {
        private readonly MemoryStream _bytes = new();

        public long FailAfter { get; init; } = long.MaxValue;

        public byte[] ToArray() => _bytes.ToArray();

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { /* nothing buffered */ }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (_bytes.Length + buffer.Length > FailAfter)
                throw new IOException("The pipe is being closed.");
            _bytes.Write(buffer);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Write(buffer.AsSpan(offset, count));
            return Task.CompletedTask;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _bytes.Dispose();
            base.Dispose(disposing);
        }
    }
}
