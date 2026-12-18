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
            CompressionThreads.Limit.InSandbox(options.MaxThreads, Environment.ProcessorCount, MemoryBudget.Writer(options)));

    /// <summary>The helper's create switches: raw xz at the 7z's level, on <see cref="Threads"/> threads.</summary>
    internal static List<string> Arguments(ArchiveOptions options) =>
    [
        "--format", "raw", "--filter", "xz", "--options",
        $"xz:compression-level={CompressionLevels.Level(LevelCodec.Lzma, options.CompressionLevel)}," + CompressionThreads.Option("xz", Threads(options)),
    ];

    /// <summary>
    /// Writes <paramref name="archivePath"/> (made new here) from <paramref name="feed"/>'s sources: the
    /// helper's xz and the entries go to <paramref name="spoolFolder"/>, then the 7z is assembled. Null
    /// when the archive is whole, else why not.
    /// </summary>
    internal static async Task<string?> CreateAsync(
        string helperPath, ArchiveOptions options, string archivePath, string spoolFolder,
        Func<SevenZipEntrySpool, HelperWriter.Feed> feed, CancellationToken cancellationToken)
    {
        string xzPath = Path.Combine(spoolFolder, "lzma2.xz");
        try
        {
            using var entries = new SevenZipEntrySpool(Path.Combine(spoolFolder, "entries.bin"));
            HelperWriter.Feed fed = feed(entries);
            if (await HelperWriter.CreateAsync(helperPath, Arguments(options), xzPath, null, MemoryBudget.Writer(options), fed.WriteAsync, cancellationToken)
                    .ConfigureAwait(false) is { } failure)
                return failure;

            await using var archive = new FileStream(archivePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16);
            archive.Write(new byte[SevenZipHeaderWriter.SignatureHeaderBytes]);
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
            (long headerBytes, uint headerCrc) = SevenZipHeaderWriter.WriteHeader(archive, entries, data.PackedBytes, data.UnpackedBytes, data.DictionaryProperty);
            archive.Position = 0;
            archive.Write(SevenZipHeaderWriter.SignatureHeader(data.PackedBytes, headerBytes, headerCrc));
            await archive.FlushAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }
        finally
        {
            try
            {
                File.Delete(xzPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                /* best-effort: the work root, and the spool in it, is removed with the run */
            }
        }
    }
}
