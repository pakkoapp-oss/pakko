using System.IO.Compression;
using Archiver.Core.Models;
using Archiver.Core.Services;
using Archiver.Core.Tests.Helpers;
using Archiver.Core.Tests.Models;
using FluentAssertions;

namespace Archiver.Core.Tests.Services;

/// <summary>
/// T-F633, T-F634: a read of a whole large file or entry shows its progress, stops on Pause and ends on
/// Cancel while it runs, not after it.
/// </summary>
public sealed class LongReadProgressTests : IDisposable
{
    private const int Bytes = 8 * 1024 * 1024;
    private const string Password = "pass";
    private readonly TempDirectory _temp = new();
    private readonly ZipArchiveService _zip = new(new GroupPolicyOptions());

    public void Dispose() => _temp.Dispose();

    private sealed class SynchronousProgress(Action<ProgressReport> onReport) : IProgress<ProgressReport>
    {
        public void Report(ProgressReport value) => onReport(value);
    }

    private static byte[] RandomBytes()
    {
        byte[] data = new byte[Bytes];
        new Random(634).NextBytes(data);
        return data;
    }

    // --- A WinZip AES entry: its first pass (the HMAC) reads all of it before any content comes out ---

    // The last byte of the one entry's authentication code is changed, so its first pass is all that is
    // read of it: what is reported and what stops the run comes from that pass.
    private async Task<string> WriteAesArchiveAsync(bool damaged)
    {
        string source = Path.Combine(_temp.Path, "a.bin");
        File.WriteAllBytes(source, RandomBytes());
        ArchiveResult created = await _zip.ArchiveAsync(new ArchiveOptions
        {
            SourcePaths = [source], DestinationFolder = _temp.Path, ArchiveName = "aes",
            CompressionLevel = CompressionLevel.NoCompression, ResolvePasswordAsync = GivePassword,
        });
        string path = created.CreatedFiles.Should().ContainSingle().Subject;
        if (!damaged)
            return path;
        byte[] bytes = File.ReadAllBytes(path);
        int directory = bytes.AsSpan().LastIndexOf("PK\u0001\u0002"u8);
        int descriptor = bytes.AsSpan(0, directory).LastIndexOf("PK\u0007\u0008"u8);
        bytes[(descriptor > 0 ? descriptor : directory) - 1] ^= 0xFF;
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static Task<PasswordDecision> GivePassword(PasswordPromptInfo prompt) => Task.FromResult(new PasswordDecision { Password = Password });

    private Task<ArchiveResult> RunAesAsync(bool extract, string archive, IProgress<ProgressReport>? progress, PauseGate? pause, CancellationToken token)
    {
        return extract
            ? _zip.ExtractAsync(new ExtractOptions
            {
                ArchivePaths = [archive], DestinationFolder = Path.Combine(_temp.Path, "out"), ResolvePasswordAsync = GivePassword, Pause = pause,
            }, progress, token)
            : _zip.TestAsync([archive], progress, GivePassword, entryFilter: null, pause, token);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AesEntry_FirstPass_ReportsItsBytes(bool extract)
    {
        string archive = await WriteAesArchiveAsync(damaged: true);
        var reports = new List<ProgressReport>();

        ArchiveResult result = await RunAesAsync(extract, archive, new SynchronousProgress(reports.Add), pause: null, CancellationToken.None);

        result.Errors.Should().ContainSingle().Which.Text!.Code.Should().Be(MessageCode.EntryAuthenticationFailed);
        reports.Should().Contain(r => r.BytesTransferred > 0 && r.BytesTransferred < Bytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AesEntry_CancelledWhilePausedInItsFirstPass_Throws(bool extract)
    {
        string archive = await WriteAesArchiveAsync(damaged: true);
        var gate = new PauseGate();
        gate.Pause();
        using var cancel = new CancellationTokenSource();

        Task<ArchiveResult> run = RunAesAsync(extract, archive, progress: null, gate, cancel.Token);
        await PauseGateTests.WaitForWaitersAsync(gate, 1);
        await cancel.CancelAsync();

        await run.Invoking(r => r).Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AesEntry_Whole_ClimbsToItsLengthAndNeverBack(bool extract)
    {
        string archive = await WriteAesArchiveAsync(damaged: false);
        var reports = new List<ProgressReport>();

        ArchiveResult result = await RunAesAsync(extract, archive, new SynchronousProgress(reports.Add), pause: null, CancellationToken.None);

        result.Errors.Should().BeEmpty();
        reports.Select(r => r.BytesTransferred).Should().BeInAscendingOrder();
        reports.Max(r => r.BytesTransferred).Should().Be(Bytes);
        reports.Where(r => r.TotalBytes > 0).Should().OnlyContain(r => r.TotalBytes == Bytes);
    }

    // --- A ZIP's entries without data ---

    private string WriteEmptyEntries(string ending)
    {
        string path = Path.Combine(_temp.Path, "empty.zip");
        using ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create);
        for (int i = 0; i < 200; i++)
            zip.CreateEntry($"d{i}{ending}");
        return path;
    }

    [Theory]
    [InlineData("/")]
    [InlineData(".txt")]
    public async Task ZipOfEmptyEntries_Paused_WaitsThenFinishes(string ending)
    {
        string archive = WriteEmptyEntries(ending);
        var gate = new PauseGate();
        gate.Pause();

        Task<ArchiveResult> run = _zip.TestAsync([archive], progress: null, resolvePasswordAsync: null, entryFilter: null, gate, CancellationToken.None);
        await PauseGateTests.WaitForWaitersAsync(gate, 1);
        gate.Resume();

        (await run).Errors.Should().BeEmpty();
    }

    [Fact]
    public async Task ZipTest_WithAnEntryLeftOut_EndsAtAllItsBytes()
    {
        string archive = Path.Combine(_temp.Path, "two.zip");
        using (ZipArchive zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        {
            foreach (string name in (string[])["a.bin", "b.bin"])
            {
                using Stream entry = zip.CreateEntry(name).Open();
                entry.Write(RandomBytes());
            }
        }
        var reports = new List<ProgressReport>();

        await _zip.TestAsync([archive], new SynchronousProgress(reports.Add), resolvePasswordAsync: null, (name, _) => name == "a.bin", pause: null, CancellationToken.None);

        reports[^1].Percent.Should().Be(100);
        reports[^1].BytesTransferred.Should().Be(reports[^1].TotalBytes);
    }

    // --- A .gz or .zst of one file ---

    [Fact]
    public async Task GzipOfEmptyMembers_Paused_WaitsThenFinishes()
    {
        string archive = Path.Combine(_temp.Path, "members.gz");
        byte[] member = [0x1F, 0x8B, 8, 0, 0, 0, 0, 0, 0, 0, 3, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        File.WriteAllBytes(archive, [.. Enumerable.Repeat(member, 50).SelectMany(m => m)]);
        var gate = new PauseGate();
        gate.Pause();

        Task<ArchiveResult> run = RunStreamAsync(extract: false, archive, progress: null, gate, CancellationToken.None);
        await PauseGateTests.WaitForWaitersAsync(gate, 1);
        gate.Resume();

        (await run).Errors.Should().BeEmpty();
    }

    [Theory]
    [InlineData(0x08)]
    [InlineData(0x10)]
    public void GzipNameWithoutAnEnd_CancelledWhileSkipped_Throws(byte flag)
    {
        string archive = Path.Combine(_temp.Path, "name.gz");
        byte[] bytes = new byte[Bytes];
        bytes.AsSpan().Fill((byte)'a');
        ((byte[])[0x1F, 0x8B, 8, flag, 0, 0, 0, 0, 0, 0]).CopyTo(bytes, 0);
        File.WriteAllBytes(archive, bytes);
        using var cancel = new CancellationTokenSource();

        Action read = () => BareGzip.Inflate(archive, null, cancel.Token, onRead: (_, _) => cancel.Cancel());

        read.Should().Throw<OperationCanceledException>();
    }

    private string WriteStream(bool zstd)
    {
        string path = Path.Combine(_temp.Path, zstd ? "a.bin.zst" : "a.bin.gz");
        using FileStream file = File.Create(path);
        using Stream packed = zstd ? new ZstandardStream(file, CompressionLevel.Fastest) : new GZipStream(file, CompressionLevel.Fastest);
        packed.Write(RandomBytes());
        return path;
    }

    private Task<ArchiveResult> RunStreamAsync(bool extract, string archive, IProgress<ProgressReport>? progress, PauseGate? pause, CancellationToken token)
    {
        var capabilities = new TarCapabilities { SupportsGzip = true, SupportsZstd = true, Version = "bsdtar 3.8.9" };
        var router = new ExtractionRouter(_zip, new BareGzipRecordingTar(), capabilities, new GroupPolicyOptions());
        return extract
            ? router.ExtractAsync(new ExtractOptions { ArchivePaths = [archive], DestinationFolder = Path.Combine(_temp.Path, "out"), Pause = pause }, progress, token)
            : router.TestAsync([archive], progress, pause: pause, cancellationToken: token);
    }

    public static TheoryData<bool, bool> Streams => new() { { false, false }, { false, true }, { true, false }, { true, true } };

    [Theory]
    [MemberData(nameof(Streams))]
    public async Task OneFileStream_ReportsItsProgressWhileRead(bool zstd, bool extract)
    {
        string archive = WriteStream(zstd);
        long length = new FileInfo(archive).Length;
        var reports = new List<ProgressReport>();

        ArchiveResult result = await RunStreamAsync(extract, archive, new SynchronousProgress(reports.Add), new PauseGate(), CancellationToken.None);

        result.Errors.Should().BeEmpty();
        reports.Should().Contain(r => r.BytesTransferred > 0 && r.Percent < 100 && r.CanPause);
        reports.Select(r => r.BytesTransferred).Should().BeInAscendingOrder();
        reports.Select(r => r.Percent).Should().BeInAscendingOrder();
        reports[^1].Percent.Should().Be(100);
        reports[^1].BytesTransferred.Should().Be(length);
        reports.Should().OnlyContain(r => r.TotalBytes == length);
    }

    [Theory]
    [MemberData(nameof(Streams))]
    public async Task OneFileStream_Paused_WaitsThenFinishes(bool zstd, bool extract)
    {
        string archive = WriteStream(zstd);
        var gate = new PauseGate();
        gate.Pause();

        Task<ArchiveResult> run = RunStreamAsync(extract, archive, progress: null, gate, CancellationToken.None);
        await PauseGateTests.WaitForWaitersAsync(gate, 1);
        run.IsCompleted.Should().BeFalse();
        gate.Resume();

        (await run).Errors.Should().BeEmpty();
    }
}
