using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Archiver.Core.Models;
using Archiver.Core.Services;
using Archiver.Core.Services.Zip;
using Archiver.Core.Tests.Helpers;
using Archiver.Core.Tests.Models;
using FluentAssertions;

namespace Archiver.Core.Tests.Services;

/// <summary>
/// T-F609: a ZIP's Test reads its entries on several cores where the disk has no seek penalty, one
/// at a time where it has one or does not answer. Either way it reports the same errors in the same
/// order. Entries read side by side are counted by the pause gate: each reader parks on it.
/// </summary>
public sealed class ZipArchiveServiceParallelTestTests : IDisposable
{
    // A run a reader is given holds up to 16 MiB of entries: an entry this large goes to a reader alone.
    private const int EntryBytes = 16 * 1024 * 1024;
    private const ushort Utf8Flag = 0x0800;
    private const string Password = "s3cret-pass";

    private readonly TempDirectory _temp = new();
    private readonly ZipArchiveService _sideBySide = new(new GroupPolicyOptions()) { HasNoSeekPenalty = _ => true };
    private readonly ZipArchiveService _oneAtATime = new(new GroupPolicyOptions()) { HasNoSeekPenalty = _ => false };

    public void Dispose() => _temp.Dispose();

    private string FourLargeEntries()
    {
        string folder = Path.Combine(_temp.Path, "src");
        Directory.CreateDirectory(folder);
        byte[] content = new byte[EntryBytes];
        new Random(609).NextBytes(content);
        for (int i = 0; i < 4; i++)
            File.WriteAllBytes(Path.Combine(folder, $"{i}.bin"), content);
        string archive = Path.Combine(_temp.Path, "four.zip");
        ZipFile.CreateFromDirectory(folder, archive, CompressionLevel.Fastest, includeBaseDirectory: false);
        return archive;
    }

    [Fact]
    public async Task TestAsync_DiskWithoutSeekPenalty_ReadsSeveralEntriesSideBySide()
    {
        string archive = FourLargeEntries();
        var gate = new PauseGate();
        gate.Pause();

        Task<ArchiveResult> run = _sideBySide.TestAsync([archive], pause: gate);
        await PauseGateTests.WaitForWaitersAsync(gate, Math.Min(2, Environment.ProcessorCount));
        gate.Resume();
        ArchiveResult result = await run;

        result.Success.Should().BeTrue();
        result.Errors.Should().BeEmpty();
    }

    [Fact]
    public async Task TestAsync_DiskWithSeekPenaltyOrNoAnswer_ReadsOneEntryAtATime()
    {
        string archive = FourLargeEntries();
        var gate = new PauseGate();
        gate.Pause();

        Task<ArchiveResult> run = _oneAtATime.TestAsync([archive], pause: gate);
        await PauseGateTests.WaitForWaitersAsync(gate, 1);
        // A second reader would park within this; none may.
        for (int i = 0; i < 20; i++)
        {
            await Task.Delay(10);
            gate.WaitingCount.Should().Be(1);
        }
        gate.Resume();
        ArchiveResult result = await run;

        result.Success.Should().BeTrue();
    }

    [Fact]
    public async Task TestAsync_CancelledWhileSeveralEntriesAreRead_ThrowsOperationCanceledAndReleasesTheArchive()
    {
        string archive = FourLargeEntries();
        var gate = new PauseGate();
        gate.Pause();
        using var cts = new CancellationTokenSource();

        Task<ArchiveResult> run = _sideBySide.TestAsync([archive], pause: gate, cancellationToken: cts.Token);
        await PauseGateTests.WaitForWaitersAsync(gate, Math.Min(2, Environment.ProcessorCount));
        await cts.CancelAsync();

        Exception? thrown = await Record.ExceptionAsync(() => run);
        thrown.Should().BeAssignableTo<OperationCanceledException>();
        File.Delete(archive); // throws if a reader still held it
    }

    // More entries than one catalog batch (4096), with every kind of per-entry error spread across
    // both batches, and one archive-wide error (a local name that disagrees) that comes first.
    private string ManyEntriesWithErrors()
    {
        var entries = new List<LegacyZipBuilder.Entry>();
        for (int i = 0; i < 5000; i++)
        {
            byte[] content = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat($"content of {i:D4};", 3)));
            LegacyZipBuilder.Entry entry = i switch
            {
                60 => new([0x80, .. "a.txt"u8], content, Utf8Flag),
                61 => new([0x81, .. "a.txt"u8], content, Utf8Flag),
                4500 => new([0x80, .. "b.txt"u8], content, Utf8Flag),
                4501 => new([0x81, .. "b.txt"u8], content, Utf8Flag),
                _ => new(Encoding.ASCII.GetBytes($"f{i:D4}.txt"), content),
            };
            if (i == 300)
                entry = entry with { LocalRawName = "g0300.txt"u8.ToArray() };
            entries.Add(entry);
        }
        string path = LegacyZipBuilder.Write(Path.Combine(_temp.Path, "many.zip"), [.. entries]);

        byte[] bytes = File.ReadAllBytes(path);
        foreach (int damaged in new[] { 5, 150, 4100 })
            bytes[IndexOf(bytes, Encoding.ASCII.GetBytes($"content of {damaged:D4};")) + 2] ^= 0xFF;
        foreach (int disagreeing in new[] { 100, 4200 })
            bytes[LocalHeader(bytes, $"f{disagreeing:D4}.txt") + 6] |= 0x01; // the local header says encrypted
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static int IndexOf(byte[] haystack, byte[] needle)
    {
        int at = haystack.AsSpan().IndexOf(needle);
        return at >= 0 ? at : throw new InvalidOperationException("Not in the archive.");
    }

    // The first copy of a name is in its local header (they precede the central directory), right
    // after the header's 30 fixed bytes.
    private static int LocalHeader(byte[] bytes, string name)
    {
        int at = IndexOf(bytes, Encoding.ASCII.GetBytes(name)) - 30;
        BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at)).Should().Be(0x04034b50u);
        return at;
    }

    [Fact]
    public async Task TestAsync_ManyEntriesWithErrors_ReportsWhatOneAtATimeReportsInTheSameOrder()
    {
        string archive = ManyEntriesWithErrors();

        ArchiveResult oneAtATime = await _oneAtATime.TestAsync([archive]);
        ArchiveResult sideBySide = await _sideBySide.TestAsync([archive]);

        oneAtATime.Errors.Should().HaveCount(8, "one archive-wide, three damaged, two collisions, two disagreeing headers");
        sideBySide.Errors.Select(e => e.Message).Should().Equal(oneAtATime.Errors.Select(e => e.Message));
        sideBySide.Errors.Select(e => e.SourcePath).Should().AllBe(archive);
    }

    [Fact]
    public async Task TestAsync_EncryptedEntryDamaged_ReportsWhatOneAtATimeReports()
    {
        string folder = Path.Combine(_temp.Path, "secret");
        Directory.CreateDirectory(folder);
        for (int i = 0; i < 6; i++)
        {
            byte[] content = new byte[200_000];
            new Random(i).NextBytes(content);
            File.WriteAllBytes(Path.Combine(folder, $"{i}.bin"), content);
        }
        string outDir = Path.Combine(_temp.Path, "out");
        Directory.CreateDirectory(outDir);
        ArchiveResult created = await _oneAtATime.ArchiveAsync(new ArchiveOptions
        {
            SourcePaths = [folder],
            DestinationFolder = outDir,
            ArchiveName = "secret",
            ResolvePasswordAsync = _ => Task.FromResult(new PasswordDecision { Password = Password }),
        });
        created.Success.Should().BeTrue();
        string archive = Path.Combine(outDir, "secret.zip");
        long damagedAt;
        using (var catalog = ZipCatalog.Open(archive, ZipNameCodePages.Current()))
        {
            (string _, Archiver.Core.Services.Zip.Decryption.LocatedZipEntry located) = catalog.Located().Where(e => e.FullName.EndsWith(".bin", StringComparison.Ordinal)).ElementAt(2);
            damagedAt = located.CompressedDataOffset + (located.CompressedSize / 2);
        }
        byte[] bytes = File.ReadAllBytes(archive);
        bytes[damagedAt] ^= 0xFF;
        File.WriteAllBytes(archive, bytes);
        Func<PasswordPromptInfo, Task<PasswordDecision>> password = _ => Task.FromResult(new PasswordDecision { Password = Password });

        ArchiveResult oneAtATime = await _oneAtATime.TestAsync([archive], resolvePasswordAsync: password);
        ArchiveResult sideBySide = await _sideBySide.TestAsync([archive], resolvePasswordAsync: password);

        oneAtATime.Errors.Should().ContainSingle();
        sideBySide.Errors.Select(e => e.Message).Should().Equal(oneAtATime.Errors.Select(e => e.Message));
    }
}
