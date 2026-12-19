using Archiver.Core.IO;
using Archiver.Core.Models;

namespace Archiver.Core.Services.Zip;

internal enum WorkResultKind { Compressed, DirectoryPlaceholder, Error, Chunk }

/// <summary>
/// Outcome of processing one <see cref="FileWorkItem"/>, produced by a (possibly parallel)
/// compression worker and consumed strictly in enqueue order by the single writer thread — see
/// <see cref="ParallelSingleArchiveWriter"/>. Reparse-point skips are reported directly during
/// enumeration (never dispatched as work at all), so there is no "Skipped" case here.
///
/// A file over the in-memory size comes as <see cref="WorkResultKind.Chunk"/> results, in order (T-F597).
/// </summary>
internal sealed record WorkResult
{
    public required WorkResultKind Kind { get; init; }
    public string EntryName { get; init; } = "";
    public string SourcePath { get; init; } = "";
    public DateTime LastWriteTime { get; init; }
    public CompressedEntryData Compressed { get; init; }
    public uint Crc32 { get; init; }
    public long UncompressedSize { get; init; }
    public ushort Method { get; init; }

    /// <summary>T-F602: on a file's last chunk, the handle its chunks were read through, owned by
    /// this result; the merge disposes it once the entry is written, or the pipeline at its end.</summary>
    public FileStream? Source { get; init; }
    public CoreText? ErrorText { get; init; }
    public Exception? ErrorException { get; init; }

    public static WorkResult ForCompressed(string entryName, CompressedEntryData data, DateTime lastWriteTime) => new()
    {
        Kind = WorkResultKind.Compressed, EntryName = entryName, Compressed = data, LastWriteTime = lastWriteTime,
    };

    public static WorkResult ForDirectoryPlaceholder(string entryName, DateTime lastWriteTime) => new()
    {
        Kind = WorkResultKind.DirectoryPlaceholder, EntryName = entryName, LastWriteTime = lastWriteTime,
    };

    /// <summary>T-F597: which chunk of its file a <see cref="WorkResultKind.Chunk"/> result is, from 0.</summary>
    public long ChunkIndex { get; init; }

    /// <summary>T-F597: true for a file's last chunk, the one that brings <see cref="Source"/>.</summary>
    public bool IsLastChunk => Source is not null;

    /// <summary>T-F597: the deflated chunk, rented from the run's <see cref="ChunkBufferPool"/>,
    /// <see cref="ChunkLength"/> bytes of it; the merge gives it back once written.</summary>
    public NativeBuffer? ChunkBuffer { get; init; }

    public int ChunkLength { get; init; }

    /// <summary>T-F597: how many of the file's bytes the chunk holds; <see cref="Crc32"/> is theirs.</summary>
    public int ChunkSourceLength { get; init; }

    public static WorkResult ForChunk( // NOSONAR: S107 - independent fields of one chunk
        FileWorkItem item, long fileSize, long index, NativeBuffer buffer, int length, int sourceLength, uint crc32, ushort method, FileStream? lastChunkSource) => new()
    {
        Kind = WorkResultKind.Chunk, EntryName = item.EntryName, SourcePath = item.SourcePath, LastWriteTime = item.LastWriteTime,
        UncompressedSize = fileSize, ChunkIndex = index, ChunkBuffer = buffer, ChunkLength = length,
        ChunkSourceLength = sourceLength, Crc32 = crc32, Method = method, Source = lastChunkSource,
    };

    public static WorkResult ForError(string sourcePath, CoreText text, Exception? exception) => new()
    {
        Kind = WorkResultKind.Error, SourcePath = sourcePath, ErrorText = text, ErrorException = exception,
    };
}
