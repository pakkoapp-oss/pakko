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

    /// <summary>T-F578: awaited between the chunks this writer copies into the archive.</summary>
    internal PauseGate? Pause { get; init; }

    /// <summary>
    /// T-F595: bytes that already exist (a chunk file, a Stored source) go into the archive in blocks of
    /// this size. 80 KB at a time cost about 2.5 ms an operation on a USB disk, about 15 MB/s in all; on
    /// a disk with a seek penalty each block is also one move of the head between source and archive.
    /// </summary>
    internal const int CopyBlockSize = 4 * 1024 * 1024;

    /// <summary>
    /// T-F595: read the next block while the previous one is written. Off where a disk has a seek
    /// penalty, where the read and the write would pull the one head two ways.
    /// </summary>
    internal bool OverlapCopy { get; init; }

    private byte[]? _blockA;
    private byte[]? _blockB;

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
    /// Writes an entry whose compressed bytes already exist as a complete, finished stream (T-F35
    /// follow-up: the temp-file compression path — a file is compressed once, in full, into a
    /// private temp file by a background worker, so by the time this method runs, crc/compressed
    /// size/uncompressed size are all already known, exactly like <see cref="WriteCompressedEntryAsync"/>'s
    /// in-memory case). Streams <paramref name="compressedSource"/>'s bytes into the archive via a
    /// bounded-buffer copy — never materializes the whole entry in memory, so this scales to any
    /// file size without a memory ceiling (see DECISIONS.md's T-F35 entry for why the file-size
    /// threshold that used to gate this could be removed once compression stopped needing an
    /// in-memory buffer for the "not tiny" case).
    /// </summary>
    // T-F147: each parameter here is an independent raw ZIP-format field (crc/size/method/offset)
    // this hand-rolled writer has no reason to know more about than its literal value — unlike
    // this project's usual S107 fix (bundling params that cluster by shared purpose into a
    // record), these don't cluster; a wrapper type here would just move the same field list into
    // a struct without reducing what the method actually needs to know. Deferred, low value —
    // same reasoning as the SYSLIB1054 P/Invoke conversions this triage also left out of scope.
    public async Task WriteCompressedEntryFromStreamAsync( // NOSONAR: S107 — see comment above
        string entryName, Stream compressedSource, long compressedLength, long uncompressedLength,
        uint crc32, EntryMethod method, DateTime lastWriteTime, CancellationToken ct)
    {
        bool needsZip64 = uncompressedLength >= Zip64Threshold || compressedLength >= Zip64Threshold;
        long localHeaderOffset = _output.Position;

        WriteLocalFileHeader(entryName, lastWriteTime, crc32, compressedLength, uncompressedLength, method, needsZip64);
        await CopyBlocksAsync(compressedSource, long.MaxValue, inspect: null, onBytesWritten: null, ct).ConfigureAwait(false);

        RecordEntry(entryName, lastWriteTime, crc32, method, compressedLength, uncompressedLength,
            localHeaderOffset, isDirectory: false);
    }

    /// <summary>
    /// T-F357: a Stored entry copied straight from its source file. The header carries
    /// <paramref name="crc32"/> and <paramref name="size"/> before the data, so the data must be
    /// exactly that: exactly <paramref name="size"/> bytes, the source then at its end, the same
    /// CRC - anything else throws an <see cref="IOException"/> and fails the archive rather than
    /// leaving an entry whose header disagrees with its data.
    /// </summary>
    public async Task WriteStoredEntryFromSourceAsync(
        string entryName, FileStream source, long size, uint crc32, DateTime lastWriteTime, CancellationToken ct,
        Action<long>? onBytesWritten = null)
    {
        var method = new EntryMethod(StoredMethod);
        long localHeaderOffset = _output.Position;
        WriteLocalFileHeader(entryName, lastWriteTime, crc32, size, size, method, needsZip64: size >= Zip64Threshold);

        var acc = new Crc32.Accumulator();
        long copied = await CopyBlocksAsync(source, size, block => acc.Update(block.Span), onBytesWritten, ct).ConfigureAwait(false);
        if (copied != size || source.ReadByte() != -1 || acc.Finish() != crc32)
            throw new IOException($"'{entryName}' changed while it was being archived.");

        RecordEntry(entryName, lastWriteTime, crc32, method, size, size, localHeaderOffset, isDirectory: false);
    }

    // Never reads past limit, so a caller can still see that a source grew. A read still running when
    // a write, the pause or the cancel throws is awaited before this returns: the caller then disposes
    // the source, which that read may not outlive.
    private async Task<long> CopyBlocksAsync(
        Stream source, long limit, Action<ReadOnlyMemory<byte>>? inspect, Action<long>? onBytesWritten, CancellationToken ct)
    {
        byte[] current = _blockA ??= new byte[CopyBlockSize];
        byte[] written = _blockB ??= new byte[CopyBlockSize];
        long copied = 0;
        Task<int>? reading = ReadBlockAsync(source, current, limit, ct);
        try
        {
            while (true)
            {
                int read = await reading.ConfigureAwait(false);
                reading = null;
                if (read == 0)
                    return copied;
                ct.ThrowIfCancellationRequested(); // a block read ahead is not written after a cancel
                copied += read;
                inspect?.Invoke(current.AsMemory(0, read));
                (current, written) = (written, current);
                if (OverlapCopy)
                    reading = ReadBlockAsync(source, current, limit - copied, ct);
                await _output.WriteAsync(written.AsMemory(0, read), ct).ConfigureAwait(false);
                onBytesWritten?.Invoke(read);
                if (Pause is not null)
                    await Pause.WaitAsync(ct).ConfigureAwait(false);
                reading ??= ReadBlockAsync(source, current, limit - copied, ct);
            }
        }
        finally
        {
            if (reading is not null)
            {
                try
                {
                    await reading.ConfigureAwait(false);
                }
                catch (Exception) // NOSONAR: S2221 - the copy already failed with its own exception; this read's adds nothing
                {
                    /* the exception already leaving this method is the one that counts */
                }
            }
        }
    }

    private static Task<int> ReadBlockAsync(Stream source, byte[] block, long left, CancellationToken ct) =>
        left <= 0
            ? Task.FromResult(0)
            : source.ReadAsync(block.AsMemory(0, (int)Math.Min(block.Length, left)), ct).AsTask();

    public Task WriteDirectoryPlaceholderAsync(string entryName, DateTime lastWriteTime, CancellationToken ct)
    {
        long localHeaderOffset = _output.Position;
        WriteLocalFileHeader(entryName, lastWriteTime, crc32: 0, compressedSize: 0, uncompressedSize: 0,
            new EntryMethod(StoredMethod), needsZip64: false);
        RecordEntry(entryName, lastWriteTime, crc32: 0, new EntryMethod(StoredMethod), compressedSize: 0, uncompressedSize: 0,
            localHeaderOffset, isDirectory: true);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Reads from <paramref name="source"/> in <paramref name="buffer"/>-sized chunks, updating a
    /// running CRC-32 as it goes, writing each chunk straight to <paramref name="destination"/> —
    /// used both by this writer (no longer directly — see history) and by
    /// <c>ParallelSingleArchiveWriter</c>'s temp-file compression worker, so a file's CRC is
    /// computed in the same single read pass as compression instead of a second full read.
    /// </summary>
    internal static async Task<(long Total, uint Crc32)> CopyWithCrcAsync( // NOSONAR: S107 — same reasoning as WriteCompressedEntryFromStreamAsync above (independent fields, not a clustering S107 fix would help)
        FileStream source, Stream destination, byte[] buffer,
        IProgress<ProgressReport>? progress, long totalBytes, long startOffset, string entryName,
        CancellationToken ct, Action<long>? onBytesRead = null, PauseGate? pause = null)
    {
        var acc = new Crc32.Accumulator();
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            if (pause is not null)
                await pause.WaitAsync(ct).ConfigureAwait(false);
            acc.Update(buffer.AsSpan(0, read));
            await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            total += read;
            onBytesRead?.Invoke(read);

            if (progress != null && totalBytes > 0)
            {
                long transferred = startOffset + total;
                progress.Report(new ProgressReport
                {
                    Percent = (int)(transferred * 100L / totalBytes),
                    BytesTransferred = transferred,
                    TotalBytes = totalBytes,
                    CurrentFile = entryName,
                });
            }
        }
        return (total, acc.Finish());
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

    private static byte[] BuildZip64LocalExtraField(ulong uncompressedSize, ulong compressedSize)
    {
        byte[] buffer = new byte[4 + 8 + 8];
        WriteUInt16To(buffer, 0, Zip64ExtraFieldTag);
        WriteUInt16To(buffer, 2, 16); // sub-field data size: two 8-byte values
        WriteUInt64To(buffer, 4, uncompressedSize);
        WriteUInt64To(buffer, 12, compressedSize);
        return buffer;
    }

    private void RecordEntry( // NOSONAR: S107 — same reasoning as WriteCompressedEntryFromStreamAsync above (independent fields, not a clustering S107 fix would help)
        string entryName, DateTime lastWriteTime, uint crc32, EntryMethod method, long compressedSize,
        long uncompressedSize, long localHeaderOffset, bool isDirectory)
    {
        _records.Add(new CentralDirectoryRecord(
            entryName, method, DosDateTime.Encode(lastWriteTime), crc32, compressedSize, uncompressedSize,
            localHeaderOffset, isDirectory));
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        // T-F500: the output closes even when the central directory, the flush or the close fails -
        // an open handle (FileShare.None) kept the caller's cleanup from deleting the temp file.
        try
        {
            long centralDirectoryOffset = _output.Position;
            foreach (CentralDirectoryRecord record in _records)
                WriteCentralDirectoryRecord(record);
            long centralDirectorySize = _output.Position - centralDirectoryOffset;

            WriteEndOfCentralDirectory(centralDirectoryOffset, centralDirectorySize, _records.Count);

            await _output.FlushAsync().ConfigureAwait(false);
        }
        finally
        {
            await _output.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void WriteCentralDirectoryRecord(CentralDirectoryRecord record)
    {
        bool needsZip64 = record.CompressedSize >= Zip64Threshold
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
        WriteUInt32(needsZip64 && record.CompressedSize >= Zip64Threshold ? Zip32Marker : (uint)record.CompressedSize);
        WriteUInt32(needsZip64 && record.UncompressedSize >= Zip64Threshold ? Zip32Marker : (uint)record.UncompressedSize);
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

        if (record.UncompressedSize >= Zip64Threshold)
        {
            WriteUInt64To(sizeBuf, 0, (ulong)record.UncompressedSize);
            ms.Write(sizeBuf);
        }
        if (record.CompressedSize >= Zip64Threshold)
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
    internal readonly record struct EntryMethod(ushort RealMethod, bool IsAesEncrypted = false)
    {
        public ushort HeaderMethod => IsAesEncrypted ? WinZipAesMethod : RealMethod;
        public ushort Flags => IsAesEncrypted ? EncryptedFlag : (ushort)0;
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
        long UncompressedSize, long LocalHeaderOffset, bool IsDirectory);
}
