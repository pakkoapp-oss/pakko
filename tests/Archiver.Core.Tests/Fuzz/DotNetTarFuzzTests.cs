using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using Archiver.Core.Models;
using Archiver.Core.Services;
using Archiver.Core.Services.Sandbox;
using Archiver.Core.Tests.Helpers;
using FluentAssertions;

namespace Archiver.Core.Tests.Fuzz;

/// <summary>
/// T-F240, T-F579: mutational fuzzing of what reads a tar in Pakko's own process - .NET's
/// TarReader, GZipStream and ZstandardStream behind <see cref="DotNetTarReader"/>, and the
/// Zstandard frame walk of a bare .zst (<see cref="ZstdFrames"/>). Every step a service takes
/// either reads the archive or throws what the services catch (an IOException or
/// TarArchiveRejectedException); nothing is written outside the reader's own work folder.
/// </summary>
[Trait("Category", "Fuzz")]
public sealed class DotNetTarFuzzTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    // "tar-checksummed": a plain tar whose header checksums are made right again after each mutation, so
    // the mutations reach the header fields; without it nearly every one stops at the checksum (the opus
    // review, 2026-12-06). Random bytes seldom make a size field past 1 MiB: 3,000 runs did not find that
    // case, which DotNetTarReaderTests' "past 1 MiB" rows cover.
    public static TheoryData<string> Seeds => ["tar", "tar.gz", "tar.zst", "tar-checksummed"];

    private static byte[] Seed(string kind)
    {
        using var tar = new MemoryStream();
        using (var writer = new TarWriter(tar, TarEntryFormat.Pax, leaveOpen: true))
        {
            writer.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "dir/"));
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "dir/a.txt") { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(new string('a', 3000))) });
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "b.bin") { DataStream = new MemoryStream([1, 2, 3, 4, 5]) });
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "empty") { DataStream = new MemoryStream() });
        }
        byte[] bytes = tar.ToArray();
        if (kind is "tar" or "tar-checksummed")
            return bytes;
        using var compressed = new MemoryStream();
        using (Stream codec = kind == "tar.gz"
            ? new GZipStream(compressed, CompressionLevel.Fastest, leaveOpen: true)
            : new ZstandardStream(compressed, new ZstandardCompressionOptions { AppendChecksum = true }, leaveOpen: true))
        {
            codec.Write(bytes);
        }
        return compressed.ToArray();
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public async Task EveryStep_MutatedArchive_ThrowsOnlyWhatServicesCatch_WritesOnlyItsWorkFolder(string kind)
    {
        Func<Task> fuzz = () => FuzzRunner.RunAsync("dotnet-tar", kind, Seed(kind), async input =>
        {
            string sandbox = Path.Combine(_temp.Path, Path.GetRandomFileName());
            Directory.CreateDirectory(sandbox);
            string archive = Path.Combine(sandbox, "input." + (kind == "tar-checksummed" ? "tar" : kind));
            if (kind == "tar-checksummed")
                FixChecksums(input);
            await File.WriteAllBytesAsync(archive, input);
            try
            {
                await ReadEveryWayAsync(archive, sandbox);
                string[] left = [.. Directory.EnumerateFileSystemEntries(sandbox).Where(p => p != archive)];
                if (left.Length > 0)
                    throw new FuzzViolation($"The reader left {string.Join(", ", left)} behind");
            }
            finally
            {
                Directory.Delete(sandbox, recursive: true);
            }
        });
        await fuzz.Should().NotThrowAsync();
    }

    // Every 512-byte block that carries the ustar magic gets its checksum recomputed.
    private static void FixChecksums(byte[] tar)
    {
        for (int at = 0; at + 512 <= tar.Length; at += 512)
        {
            if (!tar.AsSpan(at + 257, 5).SequenceEqual("ustar"u8))
                continue;
            tar.AsSpan(at + 148, 8).Fill((byte)' ');
            int sum = 0;
            foreach (byte b in tar.AsSpan(at, 512))
                sum += b;
            Encoding.ASCII.GetBytes(Convert.ToString(sum, 8).PadLeft(6, '0') + "\0 ").CopyTo(tar, at + 148);
        }
    }

    // T-F610: a Test opens with its TestPass, which reads the file data in the open; List, Scan and
    // Extract open without it, as the services do, so damaged data still reaches them.
    private static async Task ReadEveryWayAsync(string archive, string workNear)
    {
        try
        {
            DotNetTarReader.Opening opening = await DotNetTarReader.TryOpenAsync(
                archive, ArchiveFormatDetector.Detect(archive), workNear, DotNetTarReader.FirstPassKeeps.Catalog, CancellationToken.None);
            if (opening.Reader is not { } reader)
                return;
            using (reader)
            {
                await reader.ListAsync(_ => { }, CancellationToken.None);
                await reader.ScanAsync(sendsNamesBack: false, CancellationToken.None);
                await reader.SelectForExtractAsync(null, null, CancellationToken.None);
                IndexedQuarantine selected = reader.SelectedFiles();
                int written = 0;
                await reader.WriteSelectedAsync((n, entry, copy) =>
                {
                    if (n != written++ || entry.Size != selected.File(n).Listed!.Value.Size)
                        throw new FuzzViolation($"file {n} came out of order or with another size");
                    var data = new MemoryStream();
                    copy(n % 2 == 0 ? data : null);
                    if (n % 2 == 0 && data.Length != entry.Size)
                        throw new FuzzViolation($"{data.Length} bytes of {entry.Size} were given for {entry.Name}");
                }, null, null, CancellationToken.None);
                if (written != selected.ExpectedMoves)
                    throw new FuzzViolation($"{written} files were given of {selected.ExpectedMoves}");
                await reader.ExtractForScanAsync(null, CancellationToken.None);
            }
        }
        catch (Exception ex) when (ex is IOException or TarSandboxedService.TarArchiveRejectedException)
        {
            // expected for a damaged or refused archive; the services turn it into an ArchiveError
        }

        // T-F614: a List's kept rows are the rows a second pass of the same reader gives.
        try
        {
            DotNetTarReader.Opening opening = await DotNetTarReader.TryOpenAsync(
                archive, ArchiveFormatDetector.Detect(archive), workNear, DotNetTarReader.FirstPassKeeps.ListRows, CancellationToken.None);
            if (opening.Reader is { } reader)
            {
                using (reader)
                {
                    List<ArchiveEntryInfo> kept = [];
                    List<ArchiveEntryInfo> walked = [];
                    await reader.ListAsync(kept.Add, CancellationToken.None);
                    await reader.ListAsync(walked.Add, CancellationToken.None);
                    if (!kept.SequenceEqual(walked))
                        throw new FuzzViolation($"kept rows ({kept.Count}) differ from a second pass ({walked.Count})");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or TarSandboxedService.TarArchiveRejectedException)
        {
            // expected for a damaged or refused archive; the services turn it into an ArchiveError
        }

        try
        {
            DotNetTarReader.Opening opening = await DotNetTarReader.TryOpenAsync(
                archive, ArchiveFormatDetector.Detect(archive), workNear, DotNetTarReader.FirstPassKeeps.Nothing, CancellationToken.None,
                new DotNetTarReader.OpenExtras(Test: new DotNetTarReader.TestPass(null, null, null)));
            if (opening.Reader is not { } reader)
                return;
            using (reader)
                await reader.TestAsync(null, null, null, CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or TarSandboxedService.TarArchiveRejectedException)
        {
            // expected for a damaged or refused archive; the services turn it into an ArchiveError
        }
    }

    [Fact]
    public async Task BareZstd_MutatedStream_IsReadOrDamaged_OrThrowsAnIOException()
    {
        byte[] seed = [.. Services.BareZstdTests.Frame(Encoding.UTF8.GetBytes(new string('z', 5000))), .. Services.BareZstdTests.Frame([9, 8, 7], checksum: false)];
        Func<Task> fuzz = () => FuzzRunner.RunAsync("bare-zstd", "bare.zst", seed, input =>
        {
            string path = Path.Combine(_temp.Path, Path.GetRandomFileName() + ".zst");
            File.WriteAllBytes(path, input);
            try
            {
                BareGzip.IsBareStream(path);
                BareGzip.Inflate(path, null, CancellationToken.None);
            }
            catch (IOException)
            {
                // a window past the bound, as the engine reports it
            }
            finally
            {
                File.Delete(path);
            }
            return Task.CompletedTask;
        });
        await fuzz.Should().NotThrowAsync();
    }
}
