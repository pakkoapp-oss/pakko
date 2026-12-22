using System.Buffers.Binary;
using Archiver.Core.IO;
using Archiver.Core.Models;
using Microsoft.Win32.SafeHandles;

namespace Archiver.Core.Services.Sandbox;

/// <summary>
/// T-F576: creation through the archive helper over archiveint.dll's writer, the code tar.exe runs.
/// Pakko walks and opens the sources itself and feeds them to the helper's stdin as frames
/// (docs/ARCHITECTURE.md, "Archive helper"); the helper, in its AppContainer, only writes what it is
/// fed, into a file Pakko opened. A name goes in as UTF-16, so the ANSI code page tar.exe's command
/// line needs is out of the path.
/// </summary>
internal static class HelperWriter
{
    private const int CopyBufferBytes = 1 << 20;
    private const int PipeBufferBytes = 1 << 16;
    private const byte FileFrame = (byte)'F';
    private const byte DirectoryFrame = (byte)'D';
    private const byte EndFrame = (byte)'Z';
    private const byte StreamFrame = (byte)'S';

    /// <summary>T-F616: the largest chunk of an S frame, the helper's input buffer (g_inBuf).</summary>
    internal const int MaxStreamChunkBytes = 1 << 16;

    /// <summary>libarchive's name of the tar writer every tar format uses: pax, its extended headers
    /// only where ustar cannot hold an entry.</summary>
    internal const string TarWriterName = "pax_restricted";

    /// <summary>One entry to feed.</summary>
    /// <param name="EntryName">Its name in the archive, parts joined by '/'.</param>
    /// <param name="FilePath">The file it is read from; null for a folder.</param>
    /// <param name="ModifiedUtc">Its time in the archive.</param>
    /// <param name="SourcePath">The selected source it belongs to, which an error about it names.</param>
    internal sealed record FeedItem(string EntryName, string? FilePath, DateTime ModifiedUtc, string SourcePath);

    /// <summary>libarchive's writer format and filter for <paramref name="format"/>; null when the helper does not write it.</summary>
    internal static (string Format, string? Filter)? Choice(ArchiveContainerFormat format) => format switch
    {
        ArchiveContainerFormat.Tar => (TarWriterName, null),
        ArchiveContainerFormat.TarGz => (TarWriterName, "gzip"),
        ArchiveContainerFormat.TarBz2 => (TarWriterName, "bzip2"),
        ArchiveContainerFormat.TarXz => (TarWriterName, "xz"),
        ArchiveContainerFormat.TarZst => (TarWriterName, "zstd"),
        ArchiveContainerFormat.TarLzma => (TarWriterName, "lzma"),
        ArchiveContainerFormat.SevenZip => ("7zip", null),
        ArchiveContainerFormat.GZip => ("raw", "gzip"),
        ArchiveContainerFormat.BZip2 => ("raw", "bzip2"),
        ArchiveContainerFormat.Xz => ("raw", "xz"),
        ArchiveContainerFormat.Zstd => ("raw", "zstd"),
        _ => null,
    };

    /// <summary>
    /// Whether the probe's writer lines ("w-") say the helper writes <paramref name="format"/>: its format
    /// and filter, and for a 7z the codec of <paramref name="method"/> (a zlib-only libarchive, Windows 10's
    /// 3.5.2, writes a Deflate or Copy 7z but no LZMA).
    /// </summary>
    internal static bool Writes(
        IReadOnlyDictionary<string, int?> capabilities, ArchiveContainerFormat format, SevenZipMethod method, System.IO.Compression.CompressionLevel level) =>
        Choice(format) is { } choice
        && WriterOk(capabilities, choice.Format)
        && (choice.Filter is null || WriterOk(capabilities, choice.Filter))
        && (format != ArchiveContainerFormat.SevenZip || SevenZipCodecOk(capabilities, method, level));

    // The codec a 7z method needs, by the filter writer built on the same library. NoCompression is Copy
    // (TarSandboxedService.SevenZipOptions).
    private static bool SevenZipCodecOk(IReadOnlyDictionary<string, int?> capabilities, SevenZipMethod method, System.IO.Compression.CompressionLevel level) =>
        level == System.IO.Compression.CompressionLevel.NoCompression || method switch
        {
            SevenZipMethod.Lzma2 or SevenZipMethod.Lzma => WriterOk(capabilities, "xz"),
            SevenZipMethod.BZip2 => WriterOk(capabilities, "bzip2"),
            SevenZipMethod.Deflate => WriterOk(capabilities, "gzip"),
            SevenZipMethod.Copy => true,
            _ => throw new ArgumentOutOfRangeException(nameof(method), method, null),
        };

    internal static bool WriterOk(IReadOnlyDictionary<string, int?> capabilities, string name) =>
        capabilities.TryGetValue("w-" + name, out int? rc) && rc == 0;

    /// <summary>The helper's create switches for <paramref name="options"/>: the format, and the filter and
    /// its options as tar.exe gets them (<see cref="TarSandboxedService.CompressionFilter"/>), but with as
    /// many threads as fit in the helper's Job Object (<see cref="CompressionThreads.Limit.InSandbox"/>).</summary>
    internal static List<string> Arguments(ArchiveOptions options)
    {
        (string format, _) = Choice(options.Format) ?? throw new ArgumentOutOfRangeException(nameof(options), options.Format, null);
        var arguments = new List<string> { "--format", format };
        if (options.Format == ArchiveContainerFormat.SevenZip)
        {
            arguments.AddRange(["--options", TarSandboxedService.SevenZipOptions(options.SevenZipMethod, options.CompressionLevel)]);
        }
        else if (TarSandboxedService.CompressionFilter(options.Format, options.CompressionLevel,
            CompressionThreads.Limit.InSandbox(options.MaxThreads, MemoryBudget.Writer(options))) is { } filter)
        {
            arguments.AddRange(["--filter", filter.Module, "--options", filter.Options]);
        }
        return arguments;
    }

    /// <summary>A frame's header: its kind, the name as UTF-16 code units, the time, and a file's size.</summary>
    internal static byte[] Header(string name, DateTime modifiedUtc, long? fileSize)
    {
        if (name.Length is 0 or > ArchiveHelperOutput.MaxNameUnits || name.Contains('\0'))
            throw new ArgumentException("An entry name the helper does not take.", nameof(name));
        long ticks = modifiedUtc.ToUniversalTime().Ticks;
        long seconds = ticks / TimeSpan.TicksPerSecond - DateTimeOffset.UnixEpoch.Ticks / TimeSpan.TicksPerSecond;
        uint nanoseconds = (uint)(ticks % TimeSpan.TicksPerSecond * 100);
        byte[] header = new byte[1 + 4 + name.Length * 2 + 8 + 4 + (fileSize is null ? 0 : 8)];
        header[0] = fileSize is null ? DirectoryFrame : FileFrame;
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(1), (uint)name.Length);
        int at = 5;
        foreach (char unit in name)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(at), unit);
            at += 2;
        }
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(at), seconds);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(at + 8), nanoseconds);
        if (fileSize is { } size)
            BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(at + 12), size);
        return header;
    }

    /// <summary>T-F616: an S frame's head: raw's one entry, its chunks to follow (an F frame's head without the size).</summary>
    internal static byte[] StreamHeader(string name, DateTime modifiedUtc)
    {
        byte[] header = Header(name, modifiedUtc, null);
        header[0] = StreamFrame;
        return header;
    }

    /// <summary>The frame that ends the entries.</summary>
    internal static ReadOnlyMemory<byte> End { get; } = new[] { EndFrame };

    /// <summary>
    /// One creation: the helper, in a sandbox of its own, writes <paramref name="target"/>'s archive (made new
    /// here and handed over as a handle, so the sandbox has no right on its folder) from what
    /// <paramref name="feed"/> sends. A 7z spools in its spool folder (T-F342: never the
    /// system drive's temporary folder; <see cref="TarSandboxScope.SpoolIn"/>). The helper's job holds it to
    /// <paramref name="memoryLimitBytes"/> (T-F618, <see cref="MemoryBudget.Writer(long)"/>). Null when the
    /// helper wrote the whole archive, else why not. <paramref name="work"/> follows the run (T-F647).
    /// </summary>
    internal static async Task<string?> CreateAsync(
        string helperPath, IReadOnlyList<string> arguments, (string ArchivePath, string? SpoolFolder) target, long memoryLimitBytes,
        Func<Stream, CancellationToken, Task> feed, CancellationToken cancellationToken, HelperWorkEstimate? work = null)
    {
        (string archivePath, string? spoolFolder) = target;
        using var scope = TarSandboxScope.CreateForWriter(helperPath);
        if (spoolFolder is not null)
            scope.SpoolIn(spoolFolder);
        var output = new ArchiveHelperOutput(ArchiveHelperMode.Create);
        ArchiveHelperExit exit;
        string limitHit;
        await using (var archive = new FileStream(archivePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            (exit, limitHit) = await scope.RunWriterAsync(arguments, archive.SafeFileHandle, feed, output, memoryLimitBytes, cancellationToken,
                work is null ? null : work.Used).ConfigureAwait(false);
        }
        string? failure = Failure(exit, limitHit, output);
        if (failure is null)
            work?.Finish();
        return failure;
    }

    /// <summary>
    /// T-F624: one creation in <paramref name="scope"/>, a sandbox already made, into
    /// <paramref name="output"/>, a file already open: the runs of one archive's bzip2 chunks share the
    /// scope, each in a job of its own held to <paramref name="memoryLimitBytes"/>. Null when the helper
    /// wrote its whole output, else why not.
    /// </summary>
    internal static async Task<string?> CreateAsync(
        TarSandboxScope scope, IReadOnlyList<string> arguments, SafeFileHandle output, long memoryLimitBytes,
        Func<Stream, CancellationToken, Task> feed, CancellationToken cancellationToken)
    {
        var lines = new ArchiveHelperOutput(ArchiveHelperMode.Create);
        (ArchiveHelperExit exit, string limitHit) = await scope.RunWriterAsync(arguments, output, feed, lines, memoryLimitBytes, cancellationToken)
            .ConfigureAwait(false);
        return Failure(exit, limitHit, lines);
    }

    // Null when a creation run wrote its whole output, else why not: the sandbox limit that stopped it,
    // the helper's own message, or its exit.
    private static string? Failure(ArchiveHelperExit exit, string limitHit, ArchiveHelperOutput output)
    {
        if (exit == ArchiveHelperExit.Done)
            return null;
        if (limitHit.Length > 0)
            return limitHit.TrimEnd();
        return output.Failure?.Message is { Length: > 0 } message ? message : $"the archive helper ended with {exit} ({output.Failure?.Code})";
    }

    /// <summary>
    /// Feeds <paramref name="items"/> to the helper. A file is opened before its header goes (T-F21): one
    /// that cannot be opened is passed to <paramref name="onUnopened"/> and left out. Exactly the size
    /// declared in its header is sent; a file that ends sooner or goes on longer fails the archive, as the
    /// ZIP writer does (T-F357). The copy stops at its next chunk while <paramref name="pause"/> is paused.
    /// When the helper stops reading (it failed, and says why on stdout), the feed ends quietly.
    /// </summary>
    /// <remarks>
    /// T-F616: with <paramref name="streamInto"/>, every file's bytes go as chunks of one S frame instead,
    /// and each entry (name, size, time, the CRC32 of what was sent, folder or file) goes to that spool,
    /// for the 7z Pakko writes around the helper's output.
    /// </remarks>
    internal sealed class Feed(IEnumerable<FeedItem> items, PauseGate? pause, FileShare sourceShare, Action<long, string> onBytes,
        Action<FeedItem, Exception> onUnopened, IO.SevenZipEntrySpool? streamInto = null)
    {
        private readonly byte[] _chunkLength = new byte[4];

        /// <summary>The helper closed its stdin before the feed ended.</summary>
        public bool HelperStoppedReading { get; private set; }

        /// <summary>T-F616: the bytes of every file sent, in stream mode the S frame's length.</summary>
        public long BytesSent { get; private set; }

        public async Task WriteAsync(Stream pipe, CancellationToken cancellationToken)
        {
            // Not disposed: the pipe is the launcher's, which closes it; a dispose would flush into a pipe
            // the helper may have closed. The end is flushed below, where a refusal is expected.
            var output = new BufferedStream(pipe, PipeBufferBytes); // NOSONAR: S2930 - see above
            byte[] buffer = new byte[CopyBufferBytes];
            if (streamInto is not null && !await SendAsync(output, StreamHeader("data", DateTime.UnixEpoch), cancellationToken).ConfigureAwait(false))
                return;
            foreach (FeedItem item in items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (item.FilePath is null)
                {
                    if (!await SendFolderAsync(output, item, cancellationToken).ConfigureAwait(false))
                        return;
                    continue;
                }
                if (Open(item, item.FilePath) is not { } source)
                    continue;
                await using (source.ConfigureAwait(false))
                {
                    if (!await SendFileAsync(output, item, source, buffer, cancellationToken).ConfigureAwait(false))
                        return;
                }
            }
            if (streamInto is not null && !await SendChunkAsync(output, ReadOnlyMemory<byte>.Empty, cancellationToken).ConfigureAwait(false))
                return;
            if (await SendAsync(output, End, cancellationToken).ConfigureAwait(false))
                await FlushAsync(output, cancellationToken).ConfigureAwait(false);
        }

        // A folder: its header, or in stream mode its entry in the 7z's list.
        private async Task<bool> SendFolderAsync(Stream output, FeedItem item, CancellationToken cancellationToken)
        {
            if (streamInto is null)
                return await SendAsync(output, Header(item.EntryName, item.ModifiedUtc, null), cancellationToken).ConfigureAwait(false);
            streamInto.Add(item.EntryName, 0, item.ModifiedUtc, 0, isDirectory: true);
            return true;
        }

        // A file opened before its header; one that does not open is reported and left out (T-F21).
        private FileStream? Open(FeedItem item, string path)
        {
            try
            {
                return new FileStream(path, FileMode.Open, FileAccess.Read, sourceShare, 1, FileOptions.SequentialScan);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                onUnopened(item, ex);
                return null;
            }
        }

        // A file's bytes: as they are, or in stream mode as chunks of the S frame.
        private async Task<bool> SendDataAsync(Stream output, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
        {
            if (streamInto is null)
                return await SendAsync(output, data, cancellationToken).ConfigureAwait(false);
            for (int at = 0; at < data.Length; at += MaxStreamChunkBytes)
            {
                if (!await SendChunkAsync(output, data.Slice(at, Math.Min(MaxStreamChunkBytes, data.Length - at)), cancellationToken).ConfigureAwait(false))
                    return false;
            }
            return true;
        }

        private async Task<bool> SendFileAsync(Stream output, FeedItem item, FileStream source, byte[] buffer, CancellationToken cancellationToken)
        {
            long size = source.Length;
            if (streamInto is null && !await SendAsync(output, Header(item.EntryName, item.ModifiedUtc, size), cancellationToken).ConfigureAwait(false))
                return false;
            var crc = new IO.Crc32.Accumulator();
            long left = size;
            while (left > 0)
            {
                int read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                    throw Changed(item);
                if (streamInto is not null)
                    crc.Update(buffer.AsSpan(0, read));
                if (!await SendDataAsync(output, buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false))
                    return false;
                BytesSent += read;
                left -= read;
                onBytes(read, item.EntryName);
                if (pause is not null)
                    await pause.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            if (source.ReadByte() != -1)
                throw Changed(item);
            streamInto?.Add(item.EntryName, size, item.ModifiedUtc, crc.Finish(), isDirectory: false);
            return true;
        }

        // T-F616: one chunk of the S frame, its u32 length first; an empty one ends the frame.
        private async Task<bool> SendChunkAsync(Stream output, ReadOnlyMemory<byte> chunk, CancellationToken cancellationToken)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(_chunkLength, (uint)chunk.Length);
            return await SendAsync(output, _chunkLength, cancellationToken).ConfigureAwait(false)
                && (chunk.IsEmpty || await SendAsync(output, chunk, cancellationToken).ConfigureAwait(false));
        }

        private static IOException Changed(FeedItem item) => new($"'{item.FilePath}' changed while it was being archived.");

        // A write the pipe refuses means the helper has stopped reading: it failed, and its "F" line says why.
        private async Task<bool> SendAsync(Stream output, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
        {
            try
            {
                await output.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (IOException)
            {
                HelperStoppedReading = true;
                return false;
            }
        }

        private async Task FlushAsync(Stream output, CancellationToken cancellationToken)
        {
            try
            {
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (IOException)
            {
                HelperStoppedReading = true;
            }
        }
    }
}
