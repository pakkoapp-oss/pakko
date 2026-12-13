using Archiver.Core.Models;

namespace Archiver.Core.Services.Zip;

internal enum WorkResultKind { Compressed, TempFileCompressed, SourceStored, DirectoryPlaceholder, Error, Chunk }

/// <summary>
/// Outcome of processing one <see cref="FileWorkItem"/>, produced by a (possibly parallel)
/// compression worker and consumed strictly in enqueue order by the single writer thread — see
/// <see cref="ParallelSingleArchiveWriter"/>. Reparse-point skips are reported directly during
/// enumeration (never dispatched as work at all), so there is no "Skipped" case here.
///
/// <see cref="WorkResultKind.TempFileCompressed"/> replaced the original "large files stream sequentially,
/// single-threaded" design (T-F35 follow-up) — a file above the in-memory threshold is now ALSO
/// compressed in parallel, into a private temp file instead of a `byte[]`, removing the file-size
/// ceiling that design needed (see DECISIONS.md). Both compressed cases know crc/compressed/
/// uncompressed size fully upfront by the time the writer sees them.
///
/// <see cref="WorkResultKind.SourceStored"/> (T-F357): an unencrypted entry stored as it is, which
/// the writer copies from <see cref="Source"/> - the worker's own read handle, kept open (sharing
/// read only) so the bytes its CRC and size describe cannot change before the copy.
/// </summary>
internal sealed record WorkResult
{
    public required WorkResultKind Kind { get; init; }
    public string EntryName { get; init; } = "";
    public string SourcePath { get; init; } = "";
    public DateTime LastWriteTime { get; init; }
    public CompressedEntryData Compressed { get; init; }
    public string TempFilePath { get; init; } = "";
    public uint Crc32 { get; init; }
    public long CompressedSize { get; init; }
    public long UncompressedSize { get; init; }
    public ushort Method { get; init; }

    /// <summary>T-F193: the temp file holds a WinZip AES payload around <see cref="Method"/>'s output.</summary>
    public bool IsAesEncrypted { get; init; }

    /// <summary>T-F357: owned by this result; the writer disposes it after copying, or the pipeline at its end.</summary>
    public FileStream? Source { get; init; }

    /// <summary>T-F577: how many of <see cref="Source"/>'s bytes count as the writer copies it, spread
    /// over the copy's reads, so the bar follows the copy, not a read a window ahead. T-F592: the
    /// worker's CRC read counts the rest, so the file's name and the speed do not stand through it.</summary>
    public long CopyProgressBytes { get; init; }
    public CoreText? ErrorText { get; init; }
    public Exception? ErrorException { get; init; }

    public static WorkResult ForCompressed(string entryName, CompressedEntryData data, DateTime lastWriteTime) => new()
    {
        Kind = WorkResultKind.Compressed, EntryName = entryName, Compressed = data, LastWriteTime = lastWriteTime,
    };

    public static WorkResult ForTempFileCompressed( // NOSONAR: S107 — independent raw ZIP fields, same reasoning as ZipEntryWriter.WriteCompressedEntryFromStreamAsync
        string entryName, string tempFilePath, uint crc32, long compressedSize, long uncompressedSize,
        ushort method, DateTime lastWriteTime, bool isAesEncrypted = false) => new()
    {
        Kind = WorkResultKind.TempFileCompressed, EntryName = entryName, TempFilePath = tempFilePath,
        Crc32 = crc32, CompressedSize = compressedSize, UncompressedSize = uncompressedSize,
        Method = method, LastWriteTime = lastWriteTime, IsAesEncrypted = isAesEncrypted,
    };

    public static WorkResult ForSourceStored(string entryName, FileStream source, uint crc32, long size, DateTime lastWriteTime) => new()
    {
        Kind = WorkResultKind.SourceStored, EntryName = entryName, Source = source, Crc32 = crc32,
        CompressedSize = size, UncompressedSize = size, Method = ZipEntryWriter.StoredMethod, LastWriteTime = lastWriteTime,
    };

    public static WorkResult ForDirectoryPlaceholder(string entryName, DateTime lastWriteTime) => new()
    {
        Kind = WorkResultKind.DirectoryPlaceholder, EntryName = entryName, LastWriteTime = lastWriteTime,
    };

    /// <summary>T-F597: which chunk of its file a <see cref="WorkResultKind.Chunk"/> result is, from 0.</summary>
    public long ChunkIndex { get; init; }

    /// <summary>T-F597: true for a file's last chunk.</summary>
    public bool IsLastChunk { get; init; }

    /// <summary>T-F597: the deflated chunk, rented from the run's <see cref="ChunkBufferPool"/>,
    /// <see cref="ChunkLength"/> bytes of it; the merge gives it back once written.</summary>
    public byte[]? ChunkBuffer { get; init; }

    public int ChunkLength { get; init; }

    /// <summary>T-F597: how many of the file's bytes the chunk holds; <see cref="Crc32"/> is theirs.</summary>
    public int ChunkSourceLength { get; init; }

    public static WorkResult ForChunk( // NOSONAR: S107 - independent fields of one chunk
        FileWorkItem item, long fileSize, long index, bool last, byte[] buffer, int length, int sourceLength, uint crc32) => new()
    {
        Kind = WorkResultKind.Chunk, EntryName = item.EntryName, SourcePath = item.SourcePath, LastWriteTime = item.LastWriteTime,
        UncompressedSize = fileSize, ChunkIndex = index, IsLastChunk = last, ChunkBuffer = buffer, ChunkLength = length,
        ChunkSourceLength = sourceLength, Crc32 = crc32, Method = ZipEntryWriter.DeflateMethod,
    };

    public static WorkResult ForError(string sourcePath, CoreText text, Exception? exception) => new()
    {
        Kind = WorkResultKind.Error, SourcePath = sourcePath, ErrorText = text, ErrorException = exception,
    };
}
