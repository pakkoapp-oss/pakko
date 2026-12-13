using Archiver.Core.Models;

namespace Archiver.Core.IO;

/// <summary>What a block copy does around each block: see it, count it, wait at the gate.</summary>
/// <param name="Pause">Awaited after each block; null: no pause.</param>
/// <param name="Inspect">Sees each block before it is written (a CRC); null: nothing.</param>
/// <param name="OnCopied">Told each block's size once it is written (progress); null: nothing.</param>
internal readonly record struct CopyHooks(PauseGate? Pause, Action<ReadOnlyMemory<byte>>? Inspect = null, Action<int>? OnCopied = null);

/// <summary>
/// T-F578: a stream copy that stops at its next chunk while <see cref="PauseGate"/> is paused; without
/// a gate it is <see cref="Stream.CopyToAsync(Stream, int, CancellationToken)"/> itself.
/// T-F600: the one loop that copies bytes block by block (<see cref="CopyBlocksAsync"/>): ZIP's
/// Stored entries and finished chunks, a tar's sources, the encrypted chunk file, ZipArchive's
/// entries and extraction. The archive helper's feed keeps its own, as its pipe may refuse a write.
/// </summary>
internal static class PausableCopy
{
    public static async Task CopyAsync(Stream source, Stream destination, int bufferSize, PauseGate? pause, CancellationToken cancellationToken)
    {
        if (pause is null)
        {
            await source.CopyToAsync(destination, bufferSize, cancellationToken).ConfigureAwait(false);
            return;
        }
        await CopyBlocksAsync(source, destination, new byte[bufferSize], long.MaxValue, new CopyHooks(pause), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads a block, lets <see cref="CopyHooks.Inspect"/> see it, writes it, reports it, then waits
    /// at the gate; until the source ends or <paramref name="limit"/> bytes are copied. Never reads
    /// past <paramref name="limit"/>, so a caller can still see that a source grew. Returns the bytes copied.
    /// </summary>
    public static async Task<long> CopyBlocksAsync(
        Stream source, Stream destination, Memory<byte> block, long limit, CopyHooks hooks, CancellationToken cancellationToken)
    {
        long copied = 0;
        while (limit - copied > 0)
        {
            int read = await source.ReadAsync(block[..(int)Math.Min(block.Length, limit - copied)], cancellationToken).ConfigureAwait(false);
            if (read == 0)
                break;
            copied += read;
            ReadOnlyMemory<byte> bytes = block[..read];
            hooks.Inspect?.Invoke(bytes);
            await destination.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            hooks.OnCopied?.Invoke(read);
            if (hooks.Pause is not null)
                await hooks.Pause.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        return copied;
    }
}
