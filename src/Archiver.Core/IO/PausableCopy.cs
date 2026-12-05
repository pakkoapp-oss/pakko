using Archiver.Core.Models;

namespace Archiver.Core.IO;

/// <summary>
/// T-F578: a stream copy that stops at its next chunk while <see cref="PauseGate"/> is paused; without
/// a gate it is <see cref="Stream.CopyToAsync(Stream, int, CancellationToken)"/> itself.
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
        byte[] buffer = new byte[bufferSize];
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            await pause.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
