using Archiver.Core.IO;
using Archiver.Core.Models;
using Microsoft.Win32.SafeHandles;

namespace Archiver.Core.Services.Sandbox;

/// <summary>
/// T-F624: bzip2 on every core. libarchive's bzip2 is one thread, so each chunk of
/// <see cref="IO.ChunkedCompressionStream"/> is one run of the archive helper (<c>create --format raw
/// --filter bzip2</c>), in one sandbox for the whole archive, each run in a job of its own held to
/// <see cref="CompressionThreads.Bzip2HelperRunBytes"/>; the stream's window bounds how many run at once,
/// so the jobs' limits add up within the creation's budget (<see cref="CompressionThreads.ForChunks"/>).
/// The helper writes only to a file (its stderr handle must be a disk file), so a chunk's stream goes to
/// a file of the operation's work root, deleted as it is closed, and is read back into the stream's
/// buffer. The streams concatenate into one bzip2 file, which bzip2 since 0.9.0, libarchive (the helper,
/// tar.exe) and 7-Zip read whole (docs/DECISIONS.md, "T-F624").
/// </summary>
internal sealed class HelperBzip2Chunks : IDisposable
{
    // A share of a chunk small enough for its progress to move evenly.
    private const int SliceBytes = 256 << 10;

    private readonly TarSandboxScope _scope;
    private readonly IReadOnlyList<string> _arguments;
    private readonly Func<string> _newChunkFile;
    private readonly long _runMemoryBytes;

    /// <summary>Whether a <paramref name="format"/> (tar.bz2 or .bz2) is .NET's around chunks of the helper
    /// whose writers are <paramref name="capabilities"/>: it writes the format, and raw bzip2 for a chunk.</summary>
    internal static bool Applies(IReadOnlyDictionary<string, int?> capabilities, ArchiveContainerFormat format) =>
        format is ArchiveContainerFormat.TarBz2 or ArchiveContainerFormat.BZip2
        && HelperWriter.Writes(capabilities, format, SevenZipMethod.Lzma2, System.IO.Compression.CompressionLevel.Optimal)
        && HelperWriter.Writes(capabilities, ArchiveContainerFormat.BZip2, SevenZipMethod.Lzma2, System.IO.Compression.CompressionLevel.Optimal);

    /// <param name="helperPath">The archive helper, whose writer the gate trusts with bzip2.</param>
    /// <param name="options">The archive's options: its level is the chunks' level.</param>
    /// <param name="newChunkFile">A new path in the operation's work root, for one chunk's output.</param>
    /// <param name="runMemoryBytes">The job limit of one helper run.</param>
    internal HelperBzip2Chunks(string helperPath, ArchiveOptions options, Func<string> newChunkFile, long runMemoryBytes)
    {
        _arguments = HelperWriter.Arguments(options with { Format = ArchiveContainerFormat.BZip2 });
        _newChunkFile = newChunkFile;
        _runMemoryBytes = runMemoryBytes;
        _scope = TarSandboxScope.CreateForWriter(helperPath);
    }

    /// <summary>
    /// One chunk: <paramref name="input"/> compressed by one helper run into <paramref name="output"/>,
    /// returning the bytes written. A run that fails, or writes more than <paramref name="output"/> holds
    /// (bzip2's own bound, so only a helper that misbehaves), throws <see cref="IOException"/>;
    /// <paramref name="cancellationToken"/> ends the run. T-F647: <paramref name="progress"/> is told each slice the helper
    /// takes, which on its one thread is as it compresses it.
    /// </summary>
    internal async Task<int> CompressAsync(ReadOnlyMemory<byte> input, Memory<byte> output, ChunkProgress progress, CancellationToken cancellationToken)
    {
        await using var file = new FileStream(_newChunkFile(), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        if (await HelperWriter.CreateAsync(_scope, _arguments, file.SafeFileHandle, _runMemoryBytes, (stdin, token) => FeedAsync(stdin, input, progress, token), cancellationToken)
            .ConfigureAwait(false) is { } failure)
        {
            throw new IOException(failure);
        }
        return ReadBack(file.SafeFileHandle, output.Span);
    }

    // One file frame named "data", as raw takes it; raw writes only the data.
    private static async Task FeedAsync(Stream stdin, ReadOnlyMemory<byte> input, ChunkProgress progress, CancellationToken cancellationToken)
    {
        try
        {
            await stdin.WriteAsync(HelperWriter.Header("data", DateTime.UnixEpoch, input.Length), cancellationToken).ConfigureAwait(false);
            for (int at = 0; at < input.Length; at += SliceBytes)
            {
                ReadOnlyMemory<byte> slice = input.Slice(at, Math.Min(SliceBytes, input.Length - at));
                await stdin.WriteAsync(slice, cancellationToken).ConfigureAwait(false);
                progress.Compressed(slice.Length);
            }
            await stdin.WriteAsync(HelperWriter.End, cancellationToken).ConfigureAwait(false);
            await stdin.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // the helper stopped reading: it failed, and says why on stdout, which the exit reports
        }
    }

    /// <summary>The chunk's stream from <paramref name="file"/> into <paramref name="output"/>; a file
    /// longer than <paramref name="output"/> is refused before a byte of it is read.</summary>
    internal static int ReadBack(SafeFileHandle file, Span<byte> output)
    {
        long length = RandomAccess.GetLength(file);
        if (length > output.Length)
            throw new IOException($"the archive helper wrote {length} bytes of bzip2 for a chunk whose bound is {output.Length}");
        int filled = 0;
        while (filled < length)
        {
            int read = RandomAccess.Read(file, output.Slice(filled, (int)length - filled), filled);
            if (read == 0)
                throw new IOException("the archive helper's bzip2 chunk ended before its length");
            filled += read;
        }
        return filled;
    }

    public void Dispose() => _scope.Dispose();
}
