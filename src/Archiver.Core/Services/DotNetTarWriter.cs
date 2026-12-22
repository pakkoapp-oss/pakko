using System.Formats.Tar;
using Archiver.Core.IO;
using Archiver.Core.Models;
using Archiver.Core.Services.Sandbox;

namespace Archiver.Core.Services;

/// <summary>
/// T-F579: creation of a tar, tar.gz, tar.zst or bare .gz in Pakko's own process, through .NET's
/// <see cref="TarWriter"/> (pax) and <see cref="ChunkedCompressionStream"/>. It takes the entries the
/// archive helper would be fed (<see cref="HelperWriter.FeedItem"/>, Pakko's own walk), so the two
/// writers archive the same entries under the same names. Each file is opened once and read at the
/// length it had then (<see cref="FixedLengthSource"/>); a file that cannot be opened is reported and
/// left out. Files are 0644 and folders 0755, owned by uid and gid 0 with no names, as the helper's
/// pax_restricted writer leaves them on Windows.
/// </summary>
internal static class DotNetTarWriter
{
    private const UnixFileMode FileMode644 =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

    private const UnixFileMode FolderMode755 = FileMode644 | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

    /// <summary>How the sources are opened and read.</summary>
    /// <param name="Pause">The run's gate; null: no pause.</param>
    /// <param name="Share">What others may do to a source while it is read.</param>
    /// <param name="OnBytes">Called with each chunk read and the entry it belongs to.</param>
    /// <param name="OnUnopened">Called for a file that cannot be opened, which is left out.</param>
    internal sealed record SourceReading(PauseGate? Pause, FileShare Share, Action<long, string> OnBytes, Action<HelperWriter.FeedItem, Exception> OnUnopened);

    /// <summary>T-F624: one bzip2 chunk compressed by the archive helper, the bytes written returned; T-F647:
    /// <paramref name="progress"/> is told what the helper took.</summary>
    internal delegate Task<int> Bzip2Chunk(ReadOnlyMemory<byte> input, Memory<byte> output, ChunkProgress progress, CancellationToken cancellationToken);

    /// <summary>
    /// Writes <paramref name="items"/> in <paramref name="options"/>' format and level into <paramref name="archivePath"/>, which
    /// is made new here. <paramref name="window"/> chunks compress at once. T-F624: a tar.bz2 or .bz2's
    /// chunks are compressed by <paramref name="bzip2"/> (the archive helper's runs); null for the rest.
    /// </summary>
    internal static async Task WriteAsync(
        string archivePath, ArchiveOptions options, int window, IEnumerable<HelperWriter.FeedItem> items, SourceReading reading,
        Bzip2Chunk? bzip2, CancellationToken cancellationToken)
    {
        await using var archive = new FileStream(archivePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16);
        await WriteToAsync(archive, options, window, items, reading, bzip2, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// T-F606: as <see cref="WriteAsync"/>, the same bytes, into <paramref name="pipe"/>, which is
    /// written once in order and left open; a run that fails leaves it without the ending.
    /// </summary>
    internal static async Task WriteToStreamAsync(
        Stream pipe, ArchiveOptions options, int window, IEnumerable<HelperWriter.FeedItem> items, SourceReading reading,
        CancellationToken cancellationToken)
    {
        await using var archive = new Zip.SequentialOutput(pipe);
        await WriteToAsync(archive, options, window, items, reading, bzip2: null, cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteToAsync(
        Stream archive, ArchiveOptions options, int window, IEnumerable<HelperWriter.FeedItem> items, SourceReading reading,
        Bzip2Chunk? bzip2, CancellationToken cancellationToken)
    {
        if (TarSandboxedService.ChunkChoice(options.Format, options.CompressionLevel) is not { } choice)
        {
            await WriteTarAsync(archive, writeSynchronously: true, items, reading, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var progress = new ChunkProgress(reading.Pause, reading.OnBytes);
            SourceReading counted = reading with { OnBytes = progress.Read };
            await using ChunkedCompressionStream chunked = choice.Codec == ChunkCodec.Bzip2
                ? CreateBzip2(archive, window, bzip2 ?? throw new ArgumentNullException(nameof(bzip2)), progress)
                : ChunkedCompressionStream.Create(archive, choice.Codec, choice.Level, window, progress);
            if (ArchiveFormatPolicy.IsSingleFileFormat(options.Format))
                await WriteFileAsync(chunked, items, counted, cancellationToken).ConfigureAwait(false);
            else
                await WriteTarAsync(chunked, writeSynchronously: false, items, counted, cancellationToken).ConfigureAwait(false);
            await chunked.CompleteAsync(cancellationToken).ConfigureAwait(false);
        }
        // Disk full surfaces here, before the commit, as an IOException the caller reports.
        await archive.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static ChunkedCompressionStream CreateBzip2(Stream archive, int window, Bzip2Chunk compress, ChunkProgress progress) =>
        ChunkedCompressionStream.CreateBzip2(archive, window, (input, output, stop) => compress(input, output, progress, stop), progress);

    private static async Task WriteTarAsync(
        Stream output, bool writeSynchronously, IEnumerable<HelperWriter.FeedItem> items, SourceReading reading, CancellationToken cancellationToken)
    {
        var renaming = new PaxHeaderNameStream(output, writeSynchronously);
        var writer = new TarWriter(renaming, TarEntryFormat.Pax, leaveOpen: true);
        await using (writer.ConfigureAwait(false))
        {
            try
            {
                await WriteEntriesAsync(writer, renaming, items, reading, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // TarWriter writes its end blocks as it is disposed, failure or not; a pipe must not get them.
                (output as Zip.SequentialOutput)?.Abandon();
                throw;
            }
        }
    }

    private static async Task WriteEntriesAsync(
        TarWriter writer, PaxHeaderNameStream renaming, IEnumerable<HelperWriter.FeedItem> items, SourceReading reading, CancellationToken cancellationToken)
    {
        foreach (HelperWriter.FeedItem item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (item.FilePath is null)
            {
                string folder = item.EntryName.EndsWith('/') ? item.EntryName : item.EntryName + "/";
                await renaming.WriteEntryAsync(writer, Entry(TarEntryType.Directory, folder, item), cancellationToken).ConfigureAwait(false);
                continue;
            }
            if (Open(item, reading) is not { } source)
                continue;
            await using (source.ConfigureAwait(false))
            {
                PaxTarEntry entry = Entry(TarEntryType.RegularFile, item.EntryName, item);
                entry.DataStream = source;
                await renaming.WriteEntryAsync(writer, entry, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    // A bare .gz holds one file's bytes and nothing else: no name, no time (T-F413).
    private static async Task WriteFileAsync(Stream output, IEnumerable<HelperWriter.FeedItem> items, SourceReading reading, CancellationToken cancellationToken)
    {
        foreach (HelperWriter.FeedItem item in items)
        {
            if (item.FilePath is null || Open(item, reading) is not { } source)
                continue;
            await using (source.ConfigureAwait(false))
                await source.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
        }
    }

    private static PaxTarEntry Entry(TarEntryType type, string name, HelperWriter.FeedItem item) => new(type, name)
    {
        ModificationTime = new DateTimeOffset(DateTime.SpecifyKind(item.ModifiedUtc, DateTimeKind.Utc)),
        Mode = type == TarEntryType.Directory ? FolderMode755 : FileMode644,
        Uid = 0,
        Gid = 0,
        UserName = string.Empty,
        GroupName = string.Empty,
    };

    // Opened before its header is written (T-F21), as the helper's feed opens it.
    private static FixedLengthSource? Open(HelperWriter.FeedItem item, SourceReading reading)
    {
        FileStream file;
        try
        {
            file = new FileStream(item.FilePath!, FileMode.Open, FileAccess.Read, reading.Share, 1, FileOptions.SequentialScan);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            reading.OnUnopened(item, ex);
            return null;
        }
        return new FixedLengthSource(file, item.FilePath!, reading.Pause, bytes => reading.OnBytes(bytes, item.EntryName));
    }
}
