using Archiver.Core.IO;
using Archiver.Core.Models;

namespace Archiver.Core.Services.Sandbox;

/// <summary>
/// T-F616: a 7z in LZMA2 on several threads. libarchive's 7z writer compresses on one thread, so the
/// archive helper writes the files' bytes as one multithreaded raw xz instead (an S frame), and Pakko
/// writes the 7z around that xz's LZMA2 blocks (<see cref="XzLzma2Reader"/>,
/// <see cref="SevenZipHeaderWriter"/>; docs/DECISIONS.md, "T-F616"). Where it does not apply,
/// libarchive's 7z writer runs as before.
/// </summary>
internal static class SevenZipStreamWriter
{
    /// <summary>Whether this writer makes <paramref name="options"/>' 7z: LZMA2 above Copy, at least two
    /// xz threads within the helper's budget, and a helper that writes raw xz.</summary>
    internal static bool Applies(ArchiveOptions options, IReadOnlyDictionary<string, int?> capabilities) =>
        options.Format == ArchiveContainerFormat.SevenZip
        && options.SevenZipMethod == SevenZipMethod.Lzma2
        && options.CompressionLevel != System.IO.Compression.CompressionLevel.NoCompression
        && HelperWriter.WriterOk(capabilities, "raw")
        && HelperWriter.WriterOk(capabilities, "xz")
        && Threads(options) >= 2;

    /// <summary>The xz threads for <paramref name="options"/>, as the helper's Job Object allows them.</summary>
    internal static int Threads(ArchiveOptions options) =>
        CompressionThreads.For("xz", CompressionLevels.Level(LevelCodec.Lzma, options.CompressionLevel),
            CompressionThreads.Limit.InSandbox(options.MaxThreads, MemoryBudget.Writer(options)));

    /// <summary>The helper's create switches: raw xz at the 7z's level, on <see cref="Threads"/> threads.</summary>
    internal static List<string> Arguments(ArchiveOptions options) =>
    [
        "--format", "raw", "--filter", "xz", "--options",
        $"xz:compression-level={CompressionLevels.Level(LevelCodec.Lzma, options.CompressionLevel)}," + CompressionThreads.Option("xz", Threads(options)),
    ];

    // T-F629: the header's xz level, xz's own default and libarchive's for its 7z header: of levels 0 to 9
    // the smallest on a header of 300,000 entries (544 KB of 32.7 MB; 632 KB at 1), 6.7 s on one thread.
    // Two threads: only liblzma's multithreaded encoder writes both sizes in each block header, which
    // XzLzma2Reader requires; a header under one block (3 x 8 MiB) still compresses on one. The run has
    // the data run's job: where two threads at 6 do not fit it, the header is xz 1 (632 KB), whose two
    // threads fit wherever the data's did.
    private const int HeaderThreads = 2;

    /// <summary>The header's xz level within <paramref name="limit"/>: 6 where two threads fit, else 1.</summary>
    internal static int HeaderLevel(CompressionThreads.Limit limit) =>
        CompressionThreads.For("xz", 6, limit with { MaxThreads = HeaderThreads }) >= HeaderThreads ? 6 : 1;

    private static string[] HeaderArguments(ArchiveOptions options) =>
    [
        "--format", "raw", "--filter", "xz", "--options",
        $"xz:compression-level={HeaderLevel(CompressionThreads.Limit.InSandbox(HeaderThreads, MemoryBudget.Writer(options)))}," + CompressionThreads.Option("xz", HeaderThreads),
    ];

    /// <summary>
    /// Writes <paramref name="target"/>'s archive (made new here) from <paramref name="feed"/>'s sources: the
    /// helper's xz and the entries go to its spool folder, then the 7z is assembled, its header
    /// compressed by a second helper run (T-F629). <paramref name="work"/> follows the run over the data (T-F647).
    /// Null when the archive is whole, else why not.
    /// </summary>
    internal static async Task<string?> CreateAsync(
        string helperPath, ArchiveOptions options, (string ArchivePath, string SpoolFolder) target,
        Func<SevenZipEntrySpool, HelperWriter.Feed> feed, CancellationToken cancellationToken, Action<string>? headerRunStarting = null,
        HelperWorkEstimate? work = null)
    {
        (string archivePath, string spoolFolder) = target;
        string xzPath = Path.Combine(spoolFolder, "lzma2.xz");
        string headerPath = Path.Combine(spoolFolder, "header.bin");
        string headerXzPath = Path.Combine(spoolFolder, "header.xz");
        try
        {
            using var entries = new SevenZipEntrySpool(Path.Combine(spoolFolder, "entries.bin"));
            HelperWriter.Feed fed = feed(entries);
            if (await HelperWriter.CreateAsync(helperPath, Arguments(options), (xzPath, null), MemoryBudget.Writer(options), fed.WriteAsync, cancellationToken, work)
                    .ConfigureAwait(false) is { } failure)
                return failure;

            await using var archive = new FileStream(archivePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16);
            await archive.WriteAsync(new byte[SevenZipHeaderWriter.SignatureHeaderBytes], cancellationToken).ConfigureAwait(false);
            XzLzma2Reader.Lzma2Data data = new(0, 0, 0);
            if (entries.Files > 0)
            {
                try
                {
                    data = await XzLzma2Reader.CopyAsync(xzPath, archive, fed.BytesSent, cancellationToken).ConfigureAwait(false);
                }
                catch (InvalidDataException ex)
                {
                    return ex.Message;
                }
            }

            long plainBytes;
            uint plainCrc;
            await using (var plain = new FileStream(headerPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
                (plainBytes, plainCrc) = SevenZipHeaderWriter.WriteHeader(plain, entries, data.PackedBytes, data.UnpackedBytes, data.DictionaryProperty);
            headerRunStarting?.Invoke(headerPath);
            if (await HelperWriter.CreateAsync(helperPath, HeaderArguments(options), (headerXzPath, null), MemoryBudget.Writer(options),
                    (stdin, token) => FeedHeaderAsync(stdin, headerPath, plainBytes, token), cancellationToken).ConfigureAwait(false) is { } headerFailure)
            {
                return headerFailure;
            }
            XzLzma2Reader.Lzma2Data header;
            try
            {
                header = await XzLzma2Reader.CopyAsync(headerXzPath, archive, plainBytes, cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidDataException ex)
            {
                return ex.Message;
            }
            (long encodedBytes, uint encodedCrc) = SevenZipHeaderWriter.WriteEncodedHeader(
                archive, data.PackedBytes, header.PackedBytes, plainBytes, plainCrc, header.DictionaryProperty);
            archive.Position = 0;
            await archive.WriteAsync(SevenZipHeaderWriter.SignatureHeader(data.PackedBytes + header.PackedBytes, encodedBytes, encodedCrc), cancellationToken).ConfigureAwait(false);
            await archive.FlushAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }
        finally
        {
            foreach (string spooled in (string[])[xzPath, headerPath, headerXzPath])
            {
                try
                {
                    File.Delete(spooled);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    /* best-effort: the work root, and the spool in it, is removed with the run */
                }
            }
        }
    }

    // The plain header as one file frame named "data", as raw takes it; raw writes only the data. Only a
    // write to the helper is let fail quietly (it stopped reading, and says why); reading the spool is not.
    private static async Task FeedHeaderAsync(Stream stdin, string headerPath, long length, CancellationToken cancellationToken)
    {
        await using var plain = new FileStream(headerPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
        byte[] buffer = new byte[1 << 16];
        if (!await SendAsync(stdin, HelperWriter.Header("data", DateTime.UnixEpoch, length), cancellationToken).ConfigureAwait(false))
            return;
        int read;
        while ((read = await plain.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (!await SendAsync(stdin, buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false))
                return;
        }
        if (await SendAsync(stdin, HelperWriter.End, cancellationToken).ConfigureAwait(false))
        {
            try
            {
                await stdin.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (IOException)
            {
                // the helper stopped reading: it failed, and says why on stdout, which the exit reports
            }
        }
    }

    private static async Task<bool> SendAsync(Stream stdin, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
    {
        try
        {
            await stdin.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (IOException)
        {
            return false; // the helper stopped reading: it failed, and says why on stdout, which the exit reports
        }
    }
}
