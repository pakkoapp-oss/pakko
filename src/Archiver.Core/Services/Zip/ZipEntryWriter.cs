using System.IO.Compression;
using System.Text;
using Archiver.Core.IO;
using Archiver.Core.Models;

namespace Archiver.Core.Services.Zip;

/// <summary>
/// Hand-rolled ZIP container writer (local file headers, central directory, EOCD/Zip64) used
/// by the T-F35 parallel <c>SingleArchive</c> pipeline. Exists only because
/// <see cref="System.IO.Compression.ZipArchive"/> gives no public API to compress a file's
/// bytes independently of the live archive and splice the result in afterward — see
/// <c>DECISIONS.md</c>'s T-F35 entry. Owns the whole output file for the archive it writes
/// (small entries compressed fully in memory by parallel workers, larger entries compressed by
/// parallel workers into a private temp file and streamed in from there, directory placeholders)
/// — a <see cref="ZipArchive"/> and this writer can never share one output stream, since each
/// keeps its own independent bookkeeping. Both write paths know crc/compressed/uncompressed size
/// fully upfront (the in-memory buffer or the finished temp file), so there is no unknown-size
/// placeholder-then-patch mechanism here — see DECISIONS.md's T-F35 follow-up entry for why that
/// mechanism (needed for T-F35's original "large files stream sequentially" design) was removed
/// once compression stopped needing to happen directly on the writer thread for any file size.
///
/// Compression itself still goes through <c>System.IO.Compression.DeflateStream</c> — only the
/// ZIP container bytes (headers/CRC/central directory) are written by hand.
/// </summary>
internal sealed class ZipEntryWriter : IAsyncDisposable
{
    private const uint LocalFileHeaderSignature = 0x04034b50;
    private const uint CentralDirectorySignature = 0x02014b50;
    private const uint EndOfCentralDirectorySignature = 0x06054b50;
    private const uint Zip64EndOfCentralDirectorySignature = 0x06064b50;
    private const uint Zip64EndOfCentralDirectoryLocatorSignature = 0x07064b50;
    private const uint DataDescriptorSignature = 0x08074b50;
    private const ushort DescriptorFlag = 0x0008;
    private const ushort Zip64ExtraFieldTag = 0x0001;

    private const uint Zip32Marker = 0xFFFFFFFF;
    private const ushort Zip16Marker = 0xFFFF;

    // Values >= this threshold in a 32-bit ZIP field are represented as Zip32Marker instead,
    // with the real 64-bit value carried in a Zip64 extra field.
    private const long Zip64Threshold = 0xFFFFFFFF;

    private const ushort DefaultVersionNeeded = 20;
    private const ushort Zip64VersionNeeded = 45;

    // T-F193: WinZip AE-2 (WinZip's AES specification) — method 99 in the header, the real method
    // in a 0x9901 extra, CRC-32 hidden (always 0; the HMAC authenticates instead).
    private const ushort WinZipAesMethod = 99;
    private const ushort WinZipAesExtraFieldTag = 0x9901;
    private const ushort WinZipAesVendorVersion = 2; // AE-2
    private const ushort AesVersionNeeded = 51;
    private const ushort EncryptedFlag = 0x0001;

    // internal — reused by ParallelSingleArchiveWriter's temp-file compression worker, which
    // needs to pick the same ZIP method code before writing the header for a not-yet-in-memory,
    // not-yet-fully-known entry (T-F35 follow-up: compress-to-temp-file path, no size limit).
    internal const ushort StoredMethod = 0;

    // Why an entry name cannot be written, or null. T-F243 item 6: the name-length field is 16-bit; a
    // longer name used to be written with a truncated length, corrupting the archive. T-F584: half a
    // surrogate pair became U+FFFD, a name that was not the file's.
    internal static CoreText? NameProblem(string entryName, string sourcePath)
    {
        if (InputPaths.HoldsHalfCharacter(entryName))
            return CoreMessages.Text(MessageCode.SourceNameNotUnicode, sourcePath);
        return Encoding.UTF8.GetByteCount(entryName) <= ushort.MaxValue ? null : NameTooLong(entryName);
    }

    internal static CoreText NameTooLong(string entryName) =>
        CoreMessages.Text(MessageCode.EntryNameTooLong, Encoding.UTF8.GetByteCount(entryName).ToString("N0"), ushort.MaxValue.ToString("N0"));
    internal const ushort DeflateMethod = 8;

    internal static ushort SelectMethod(CompressionLevel compressionLevel) =>
        compressionLevel == CompressionLevel.NoCompression ? StoredMethod : DeflateMethod;

    private const uint DirectoryExternalAttributes = 0x10; // FILE_ATTRIBUTE_DIRECTORY
    private const uint FileExternalAttributes = 0x20; // FILE_ATTRIBUTE_ARCHIVE

    private readonly Stream _output;
    private readonly List<CentralDirectoryRecord> _records = [];
    private bool _disposed;

    public ZipEntryWriter(string path)
        : this(new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None, bufferSize: 4096, useAsync: false))
    {
    }

    // T-F500: tests hand in a stream whose flush fails.
    internal ZipEntryWriter(Stream output) => _output = output;

    private ZipEntryWriter(SequentialOutput output)
    {
        _output = output;
        IsSequential = true;
    }

    /// <summary>
    /// T-F606: an archive written once from start to end into <paramref name="output"/>, which is
    /// never sought, cut or read back (a pipe): an entry started before its sizes are known gets a
    /// descriptor after its data, and nothing written is taken back. The central directory is
    /// written only by <see cref="FinishArchiveAsync"/>, so a run that fails leaves no archive that
    /// reads as whole. The caller keeps <paramref name="output"/> open.
    /// </summary>
    internal static ZipEntryWriter ToStream(Stream output, PauseGate? pause = null) => new(new SequentialOutput(output)) { Pause = pause };

    /// <summary>T-F606: written once from start to end, see <see cref="ToStream"/>.</summary>
    internal bool IsSequential { get; }

    /// <summary>T-F578: awaited between the chunks this writer copies into the archive.</summary>
    internal PauseGate? Pause { get; init; }

    /// <summary>
    /// T-F595: bytes that already exist (a Stored source) go into the archive in blocks of
    /// this size rather than 80 KB: fewer operations for the same bytes, and on a disk with a seek
    /// penalty each block is one move of the head between source and archive.
    /// </summary>
    internal const int CopyBlockSize = 4 * 1024 * 1024;

    private byte[]? _block;
    private StreamedEntry? _streamed;

    // T-F597: an entry whose deflated chunks are written as they come; its header is completed at the end.
    // T-F599: an encrypted one is one AE-2 stream from its first chunk to its last.
    private sealed record StreamedEntry(
        string Name, DateTime LastWriteTime, long UncompressedSize, long Offset, long DataOffset, bool Zip64, EntryMethod Method,
        WinZipAesEncryptStream? Aes);

    public int EntryCount => _records.Count;

    /// <summary>Writes an entry whose compressed bytes are already fully known (small-file parallel path).</summary>
    public async Task WriteCompressedEntryAsync(
        string entryName, CompressedEntryData data, DateTime lastWriteTime, CancellationToken ct)
    {
        // A byte[] can never reach the 4 GiB Zip64Threshold (int32 length limit), so only the
        // uncompressed length can trigger this — kept as a defensive check, not dead code removed,
        // in case this method is ever called with data compressed from something larger someday.
        bool needsZip64 = data.UncompressedLength >= Zip64Threshold;
        long localHeaderOffset = _output.Position;

        var method = new EntryMethod(data.Method, data.IsAesEncrypted);
        WriteLocalFileHeader(entryName, lastWriteTime, data.Crc32, data.CompressedBytes.Length,
            data.UncompressedLength, method, needsZip64);
        await _output.WriteAsync(data.CompressedBytes, ct).ConfigureAwait(false);

        RecordEntry(entryName, lastWriteTime, data.Crc32, method, data.CompressedBytes.Length,
            data.UncompressedLength, localHeaderOffset, isDirectory: false);
    }

    /// <summary>
    /// T-F357: a Stored entry copied straight from its source file (T-F299's fallback for a file its
    /// chunks did not shrink, T-F602), from where the source stands. The header carries
    /// <paramref name="crc32"/> and <paramref name="size"/> before the data, so the data must be
    /// exactly that: exactly <paramref name="size"/> bytes, the source then at its end, the same
    /// CRC - anything else throws an <see cref="IOException"/> and fails the archive rather than
    /// leaving an entry whose header disagrees with its data.
    /// </summary>
    public async Task WriteStoredEntryFromSourceAsync(
        string entryName, Stream source, long size, uint crc32, DateTime lastWriteTime, CancellationToken ct)
    {
        var method = new EntryMethod(StoredMethod);
        long localHeaderOffset = _output.Position;
        WriteLocalFileHeader(entryName, lastWriteTime, crc32, size, size, method, needsZip64: size >= Zip64Threshold);

        var acc = new Crc32.Accumulator();
        long copied = await PausableCopy.CopyBlocksAsync(
            source, _output, _block ??= new byte[CopyBlockSize], size, new CopyHooks(Pause, block => acc.Update(block.Span)), ct).ConfigureAwait(false);
        if (copied != size || source.ReadByte() != -1 || acc.Finish() != crc32)
            throw new IOException($"'{entryName}' changed while it was being archived.");

        RecordEntry(entryName, lastWriteTime, crc32, method, size, size, localHeaderOffset, isDirectory: false);
    }

    /// <summary>
    /// T-F597: starts an entry whose bytes come in chunks (<see cref="AppendStreamedAsync"/>), deflated
    /// or, T-F598, stored as they are: its local header is written now and completed by
    /// <see cref="FinishStreamedEntry"/>, which needs a seekable output - this writer's own file.
    /// Zip64 is decided here, before the data (<see cref="StreamedNeedsZip64"/>); the central
    /// directory, as for every entry, follows the real sizes. T-F599: with a
    /// <paramref name="password"/> the entry is WinZip AE-2, its salt written now and its
    /// authentication code by <see cref="FinishStreamedEntry"/>.
    /// </summary>
    internal void BeginStreamedEntry(string entryName, DateTime lastWriteTime, long uncompressedSize, ushort method, string? password = null)
    {
        if (_streamed is not null)
            throw new InvalidOperationException($"'{_streamed.Name}' is still being written.");
        // T-F606: Stored data with a descriptor has no end a reader that streams can find (7-Zip refuses it too).
        if (IsSequential && method != DeflateMethod)
            throw new InvalidOperationException($"'{entryName}' cannot be stored in an archive sent to a stream before its size is written.");
        bool encrypted = password is not null;
        bool zip64 = StreamedNeedsZip64(method, uncompressedSize, encrypted);
        var entryMethod = new EntryMethod(method, encrypted, HasDescriptor: IsSequential);
        long offset = _output.Position;
        // With a descriptor the header's CRC and sizes are zero, as 7-Zip writes them; the descriptor carries them.
        WriteLocalFileHeader(entryName, lastWriteTime, 0, 0, IsSequential ? 0 : uncompressedSize, entryMethod, zip64);
        long dataOffset = _output.Position;
        WinZipAesEncryptStream? aes = password is null ? null : new WinZipAesEncryptStream(_output, password, uncompressedSize);
        _streamed = new StreamedEntry(entryName, lastWriteTime, uncompressedSize, offset, dataOffset, zip64, entryMethod, aes);
    }

    /// <summary>
    /// A stored entry's compressed size is its size, so its size alone decides, as for
    /// <see cref="WriteStoredEntryFromSourceAsync"/>; a deflated one's is not known yet, so the
    /// largest deflate stream the size can give decides. An encrypted entry's data is longer by
    /// <see cref="WinZipAesEncryptStream.Overhead"/>.
    /// </summary>
    internal static bool StreamedNeedsZip64(ushort method, long uncompressedSize, bool isAesEncrypted)
    {
        long overhead = isAesEncrypted ? WinZipAesEncryptStream.Overhead : 0;
        return method switch
        {
            StoredMethod => uncompressedSize + overhead >= Zip64Threshold,
            DeflateMethod => uncompressedSize >= Zip64Threshold
                || DeflateEncoder.GetMaxCompressedLength(uncompressedSize) + overhead >= Zip64Threshold,
            _ => throw new ArgumentOutOfRangeException(nameof(method), method, null),
        };
    }

    /// <summary>T-F597: the next chunk of the entry <see cref="BeginStreamedEntry"/> started.</summary>
    internal async Task AppendStreamedAsync(ReadOnlyMemory<byte> chunk, CancellationToken ct)
    {
        StreamedEntry entry = _streamed ?? throw new InvalidOperationException("No entry is being written.");
        if (entry.Aes is { } aes)
            aes.Write(chunk.Span);
        else
            await _output.WriteAsync(chunk, ct).ConfigureAwait(false);
        if (Pause is not null)
            await Pause.WaitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// T-F299 with a password (T-F599): a Stored entry encrypted as it is copied from its source,
    /// its header written after the data. The data must be exactly <paramref name="size"/> bytes
    /// with the source then at its end and the same CRC, as <see cref="WriteStoredEntryFromSourceAsync"/>
    /// checks; here the entry can still be cut back, so a source that changed, or that cannot be read
    /// (T-F602), is not written and its error is returned (null when the entry is written). A failure
    /// writing the archive throws.
    /// </summary>
    internal async Task<Exception?> WriteEncryptedStoredEntryFromSourceAsync(
        string entryName, Stream source, long size, uint crc32, DateTime lastWriteTime, string password, CancellationToken ct)
    {
        BeginStreamedEntry(entryName, lastWriteTime, size, StoredMethod, password);
        var acc = new Crc32.Accumulator();
        // Set from a block's read until it is written: a failure outside that span is the source's.
        bool writing = false;
        try
        {
            long copied = await PausableCopy.CopyBlocksAsync(
                source, _streamed!.Aes!, _block ??= new byte[CopyBlockSize], size,
                new CopyHooks(Pause, block => { writing = true; acc.Update(block.Span); }, _ => writing = false), ct)
                .ConfigureAwait(false);
            if (copied != size || source.ReadByte() != -1 || acc.Finish() != crc32)
            {
                AbandonStreamedEntry();
                return new IOException($"'{entryName}' changed while it was being archived.");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && !writing)
        {
            AbandonStreamedEntry();
            return ex;
        }
        FinishStreamedEntry(crc32);
        return null;
    }

    /// <summary>T-F597: writes the started entry's CRC and compressed size into its header and records it;
    /// the compressed size is what was written since the header, an encrypted entry's code included.
    /// T-F606: sent to a stream, they go into a descriptor after the data instead.</summary>
    internal void FinishStreamedEntry(uint crc32)
    {
        StreamedEntry entry = _streamed ?? throw new InvalidOperationException("No entry is being written.");
        _streamed = null;
        entry.Aes?.Dispose();
        long end = _output.Position;
        long compressedSize = end - entry.DataOffset;
        if (IsSequential)
        {
            WriteDataDescriptor(entry.Name, entry.Method.HeaderCrc32(crc32), compressedSize, entry.UncompressedSize, entry.Zip64);
        }
        else
        {
            _output.Position = entry.Offset;
            WriteLocalFileHeader(entry.Name, entry.LastWriteTime, crc32, compressedSize, entry.UncompressedSize, entry.Method, entry.Zip64);
            _output.Position = end;
        }
        RecordEntry(entry.Name, entry.LastWriteTime, crc32, entry.Method, compressedSize, entry.UncompressedSize, entry.Offset, isDirectory: false,
            sizesInZip64: entry.Zip64);
    }

    /// <summary>T-F597: removes the started entry from the archive, header and all: its source
    /// changed or could not be read, or its chunks did not shrink it. An encrypted entry's keys
    /// are dropped and no authentication code is written (T-F599).</summary>
    internal void AbandonStreamedEntry()
    {
        StreamedEntry entry = _streamed ?? throw new InvalidOperationException("No entry is being written.");
        // T-F606: left open, so disposing drops an encrypted entry's keys as for any failed run.
        if (IsSequential)
            throw new IOException($"'{entry.Name}' cannot be taken back out of an archive already sent; the archive is incomplete.");
        _streamed = null;
        entry.Aes?.Discard();
        Truncate(entry.Offset);
    }

    /// <summary>T-F597: cuts the archive back to <paramref name="offset"/>, an entry's start that no
    /// recorded entry lies beyond.</summary>
    private void Truncate(long offset)
    {
        _output.SetLength(offset);
        _output.Position = offset;
    }

    public Task WriteDirectoryPlaceholderAsync(string entryName, DateTime lastWriteTime, CancellationToken ct)
    {
        long localHeaderOffset = _output.Position;
        WriteLocalFileHeader(entryName, lastWriteTime, crc32: 0, compressedSize: 0, uncompressedSize: 0,
            new EntryMethod(StoredMethod), needsZip64: false);
        RecordEntry(entryName, lastWriteTime, crc32: 0, new EntryMethod(StoredMethod), compressedSize: 0, uncompressedSize: 0,
            localHeaderOffset, isDirectory: true);
        return Task.CompletedTask;
    }

    private void WriteLocalFileHeader(
        string entryName, DateTime lastWriteTime, uint crc32, long compressedSize, long uncompressedSize,
        EntryMethod method, bool needsZip64)
    {
        if (NameProblem(entryName, entryName) is { } problem)
            throw new InvalidDataException(problem.English);
        byte[] nameBytes = Encoding.UTF8.GetBytes(entryName);
        ushort flags = (ushort)((IsAsciiOnly(entryName) ? 0 : 0x0800) | method.Flags); // bit 11 = UTF-8 name/comment
        ushort versionNeeded = method.VersionNeeded(needsZip64);
        uint dosDateTime = DosDateTime.Encode(lastWriteTime);

        byte[] extra = needsZip64
            ? BuildZip64LocalExtraField((ulong)uncompressedSize, (ulong)compressedSize)
            : [];
        extra = [.. extra, .. method.ExtraField()];

        WriteUInt32(LocalFileHeaderSignature);
        WriteUInt16(versionNeeded);
        WriteUInt16(flags);
        WriteUInt16(method.HeaderMethod);
        WriteUInt16((ushort)(dosDateTime & 0xFFFF));
        WriteUInt16((ushort)(dosDateTime >> 16));

        WriteUInt32(method.HeaderCrc32(crc32));
        WriteUInt32(needsZip64 ? Zip32Marker : (uint)compressedSize);
        WriteUInt32(needsZip64 ? Zip32Marker : (uint)uncompressedSize);

        WriteUInt16((ushort)nameBytes.Length);
        WriteUInt16((ushort)extra.Length);
        _output.Write(nameBytes);

        if (extra.Length > 0)
            _output.Write(extra);
    }

    // T-F606: 4-byte sizes unless the local header chose Zip64; it chose by the largest size the
    // data could reach, so a size past 32 bits there means the data is not what it was decided for.
    private void WriteDataDescriptor(string entryName, uint crc32, long compressedSize, long uncompressedSize, bool zip64)
    {
        WriteUInt32(DataDescriptorSignature);
        WriteUInt32(crc32);
        if (zip64)
        {
            WriteUInt64((ulong)compressedSize);
            WriteUInt64((ulong)uncompressedSize);
            return;
        }
        if (compressedSize >= Zip64Threshold || uncompressedSize >= Zip64Threshold)
            throw new IOException($"'{entryName}' outgrew the 4 GiB its header was written for.");
        WriteUInt32((uint)compressedSize);
        WriteUInt32((uint)uncompressedSize);
    }

    private static byte[] BuildZip64LocalExtraField(ulong uncompressedSize, ulong compressedSize)
    {
        byte[] buffer = new byte[4 + 8 + 8];
        WriteUInt16To(buffer, 0, Zip64ExtraFieldTag);
        WriteUInt16To(buffer, 2, 16); // sub-field data size: two 8-byte values
        WriteUInt64To(buffer, 4, uncompressedSize);
        WriteUInt64To(buffer, 12, compressedSize);
        return buffer;
    }

    private void RecordEntry( // NOSONAR: S107 — independent raw ZIP fields (crc/size/method/offset), not a clustering S107 fix would help
        string entryName, DateTime lastWriteTime, uint crc32, EntryMethod method, long compressedSize,
        long uncompressedSize, long localHeaderOffset, bool isDirectory, bool sizesInZip64 = false)
    {
        _records.Add(new CentralDirectoryRecord(
            entryName, method, DosDateTime.Encode(lastWriteTime), crc32, compressedSize, uncompressedSize,
            localHeaderOffset, isDirectory, sizesInZip64));
    }

    /// <summary>
    /// T-F606: the central directory of an archive sent to a stream, once every entry is written,
    /// and the flush that sends it; a failure here is the run's. With no entry nothing is sent.
    /// </summary>
    internal async Task FinishArchiveAsync(CancellationToken ct)
    {
        if (!IsSequential)
            throw new InvalidOperationException("A file's central directory is written when the writer is disposed.");
        if (_streamed is not null)
            throw new InvalidOperationException($"'{_streamed.Name}' is still being written.");
        if (_records.Count > 0)
            WriteCentralDirectory();
        await _output.FlushAsync(ct).ConfigureAwait(false);
    }

    private void WriteCentralDirectory()
    {
        long centralDirectoryOffset = _output.Position;
        foreach (CentralDirectoryRecord record in _records)
            WriteCentralDirectoryRecord(record);
        long centralDirectorySize = _output.Position - centralDirectoryOffset;

        WriteEndOfCentralDirectory(centralDirectoryOffset, centralDirectorySize, _records.Count);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _streamed?.Aes?.Discard();
        // T-F606: what was not finished stays unfinished; the stream is the caller's to close.
        if (IsSequential)
        {
            await _output.DisposeAsync().ConfigureAwait(false);
            return;
        }

        // T-F500: the output closes even when the central directory, the flush or the close fails -
        // an open handle (FileShare.None) kept the caller's cleanup from deleting the temp file.
        try
        {
            WriteCentralDirectory();
            await _output.FlushAsync().ConfigureAwait(false);
        }
        finally
        {
            await _output.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void WriteCentralDirectoryRecord(CentralDirectoryRecord record)
    {
        bool needsZip64 = record.SizesInZip64
            || record.CompressedSize >= Zip64Threshold
            || record.UncompressedSize >= Zip64Threshold
            || record.LocalHeaderOffset >= Zip64Threshold;

        byte[] nameBytes = Encoding.UTF8.GetBytes(record.EntryName);
        ushort flags = (ushort)((IsAsciiOnly(record.EntryName) ? 0 : 0x0800) | record.Method.Flags);
        ushort versionNeeded = record.Method.VersionNeeded(needsZip64);
        byte[] extra = needsZip64 ? BuildZip64CentralExtraField(record) : [];
        extra = [.. extra, .. record.Method.ExtraField()];
        uint externalAttributes = record.IsDirectory ? DirectoryExternalAttributes : FileExternalAttributes;

        WriteUInt32(CentralDirectorySignature);
        WriteUInt16(versionNeeded); // version made by — host byte 0 (MS-DOS-compatible), same low byte as version-needed
        WriteUInt16(versionNeeded);
        WriteUInt16(flags);
        WriteUInt16(record.Method.HeaderMethod);
        WriteUInt16((ushort)(record.DosDateTime & 0xFFFF));
        WriteUInt16((ushort)(record.DosDateTime >> 16));
        WriteUInt32(record.Method.HeaderCrc32(record.Crc32));
        WriteUInt32(record.CompressedSizeInZip64 ? Zip32Marker : (uint)record.CompressedSize);
        WriteUInt32(record.UncompressedSizeInZip64 ? Zip32Marker : (uint)record.UncompressedSize);
        WriteUInt16((ushort)nameBytes.Length);
        WriteUInt16((ushort)extra.Length);
        WriteUInt16(0); // file comment length
        WriteUInt16(0); // disk number start
        WriteUInt16(0); // internal file attributes
        WriteUInt32(externalAttributes);
        WriteUInt32(needsZip64 && record.LocalHeaderOffset >= Zip64Threshold ? Zip32Marker : (uint)record.LocalHeaderOffset);
        _output.Write(nameBytes);
        if (extra.Length > 0)
            _output.Write(extra);
    }

    private static byte[] BuildZip64CentralExtraField(CentralDirectoryRecord record)
    {
        // Spec order: original size, compressed size, relative header offset, disk start
        // number — include only the sub-fields whose fixed-width field used the marker value.
        using var ms = new MemoryStream();
        byte[] sizeBuf = new byte[8];

        if (record.UncompressedSizeInZip64)
        {
            WriteUInt64To(sizeBuf, 0, (ulong)record.UncompressedSize);
            ms.Write(sizeBuf);
        }
        if (record.CompressedSizeInZip64)
        {
            WriteUInt64To(sizeBuf, 0, (ulong)record.CompressedSize);
            ms.Write(sizeBuf);
        }
        if (record.LocalHeaderOffset >= Zip64Threshold)
        {
            WriteUInt64To(sizeBuf, 0, (ulong)record.LocalHeaderOffset);
            ms.Write(sizeBuf);
        }

        byte[] payload = ms.ToArray();
        byte[] result = new byte[4 + payload.Length];
        WriteUInt16To(result, 0, Zip64ExtraFieldTag);
        WriteUInt16To(result, 2, (ushort)payload.Length);
        payload.CopyTo(result, 4);
        return result;
    }

    private void WriteEndOfCentralDirectory(long centralDirectoryOffset, long centralDirectorySize, int entryCount)
    {
        bool needsZip64 = entryCount >= Zip16Marker
            || centralDirectorySize >= Zip64Threshold
            || centralDirectoryOffset >= Zip64Threshold;

        if (needsZip64)
        {
            long zip64EocdOffset = _output.Position;
            WriteUInt32(Zip64EndOfCentralDirectorySignature);
            WriteUInt64(44); // size of remaining zip64 EOCD record (fixed portion, no extensible data sector)
            WriteUInt16(Zip64VersionNeeded); // version made by
            WriteUInt16(Zip64VersionNeeded); // version needed to extract
            WriteUInt32(0); // number of this disk
            WriteUInt32(0); // disk where central directory starts
            WriteUInt64((ulong)entryCount); // entries on this disk
            WriteUInt64((ulong)entryCount); // total entries
            WriteUInt64((ulong)centralDirectorySize);
            WriteUInt64((ulong)centralDirectoryOffset);

            WriteUInt32(Zip64EndOfCentralDirectoryLocatorSignature);
            WriteUInt32(0); // disk with zip64 EOCD
            WriteUInt64((ulong)zip64EocdOffset);
            WriteUInt32(1); // total number of disks
        }

        WriteUInt32(EndOfCentralDirectorySignature);
        WriteUInt16(0); // number of this disk
        WriteUInt16(0); // disk where central directory starts
        WriteUInt16(entryCount >= Zip16Marker ? Zip16Marker : (ushort)entryCount);
        WriteUInt16(entryCount >= Zip16Marker ? Zip16Marker : (ushort)entryCount);
        WriteUInt32(centralDirectorySize >= Zip64Threshold ? Zip32Marker : (uint)centralDirectorySize);
        WriteUInt32(centralDirectoryOffset >= Zip64Threshold ? Zip32Marker : (uint)centralDirectoryOffset);
        WriteUInt16(0); // comment length
    }

    private static bool IsAsciiOnly(string value) => value.All(c => c <= 0x7F);

    private void WriteUInt16(ushort value)
    {
        Span<byte> buf = stackalloc byte[2];
        WriteUInt16To(buf, 0, value);
        _output.Write(buf);
    }

    private void WriteUInt32(uint value)
    {
        Span<byte> buf = stackalloc byte[4];
        WriteUInt32To(buf, 0, value);
        _output.Write(buf);
    }

    private void WriteUInt64(ulong value)
    {
        Span<byte> buf = stackalloc byte[8];
        WriteUInt64To(buf, 0, value);
        _output.Write(buf);
    }

    private static void WriteUInt16To(Span<byte> buffer, int offset, ushort value) =>
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(buffer[offset..], value);

    private static void WriteUInt32To(Span<byte> buffer, int offset, uint value) =>
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(buffer[offset..], value);

    private static void WriteUInt64To(Span<byte> buffer, int offset, ulong value) =>
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(buffer[offset..], value);

    /// <summary>
    /// An entry's real compression method plus whether it is wrapped in WinZip AES (T-F193) — the
    /// one place that turns that pair into the header's method/flags/version/CRC/extra, so the
    /// local and central headers can never disagree.
    /// </summary>
    internal readonly record struct EntryMethod(ushort RealMethod, bool IsAesEncrypted = false, bool HasDescriptor = false)
    {
        public ushort HeaderMethod => IsAesEncrypted ? WinZipAesMethod : RealMethod;
        public ushort Flags => (ushort)((IsAesEncrypted ? EncryptedFlag : 0) | (HasDescriptor ? DescriptorFlag : 0));
        public uint HeaderCrc32(uint crc32) => IsAesEncrypted ? 0 : crc32;

        public ushort VersionNeeded(bool needsZip64)
        {
            if (IsAesEncrypted)
                return AesVersionNeeded;
            return needsZip64 ? Zip64VersionNeeded : DefaultVersionNeeded;
        }

        // version(2) + vendor "AE"(2) + strength(1) + real compression method(2)
        public byte[] ExtraField()
        {
            if (!IsAesEncrypted)
                return [];
            const ushort dataSize = 7;
            byte[] field = new byte[4 + dataSize];
            WriteUInt16To(field, 0, WinZipAesExtraFieldTag);
            WriteUInt16To(field, 2, dataSize);
            WriteUInt16To(field, 4, WinZipAesVendorVersion);
            field[6] = (byte)'A';
            field[7] = (byte)'E';
            field[8] = WinZipAesEncryptStream.StrengthCode;
            WriteUInt16To(field, 9, RealMethod);
            return field;
        }
    }

    private sealed record CentralDirectoryRecord(
        string EntryName, EntryMethod Method, uint DosDateTime, uint Crc32, long CompressedSize,
        long UncompressedSize, long LocalHeaderOffset, bool IsDirectory, bool SizesInZip64)
    {
        // T-F597: a streamed entry's local header chose Zip64 before its compressed size was known;
        // its central record carries both sizes in Zip64 as well, one rule per entry.
        public bool UncompressedSizeInZip64 => SizesInZip64 || UncompressedSize >= Zip64Threshold;
        public bool CompressedSizeInZip64 => SizesInZip64 || CompressedSize >= Zip64Threshold;
    }
}
