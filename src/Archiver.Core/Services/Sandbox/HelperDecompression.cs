using System.Globalization;
using Archiver.Core.Models;
using Archiver.Core.Text;

namespace Archiver.Core.Services.Sandbox;

/// <summary>
/// T-F622: where a tar.xz, tar.bz2, tar.lzma, tar.lz or tar.Z .NET reads is decompressed - in the
/// archive helper's sandbox (its "decompress" mode), never in Pakko's process. Holds the scope the
/// helper runs in for the reader's life; each pass opens a fresh <see cref="HelperDecompression"/>.
/// The first pass is bounded as libarchive's own reading of the archive is: by the job's processor time
/// and the entry limits, never by a ratio to the archive's size, which a legitimate tar of one compressible
/// file passes. Every later pass is bounded by the length the first one read to its end.
/// T-F656: with a <paramref name="copy"/> the first pass keeps what it decompressed, and a later one reads that.
/// </summary>
internal sealed class SandboxDecompressor(TarSandboxScope scope, IReadOnlyList<string> rawArguments, FirstPassCopy? copy) : IDisposable
{
    // The most "--max-total" says: the helper parses up to 19 digits.
    private const long FirstPassBound = long.MaxValue;

    private long? _wholeLength;

    /// <summary>T-F656: how many times the helper decompressed the archive.</summary>
    public int Runs { get; private set; }

    /// <summary>
    /// A scope on <paramref name="archivePath"/> that runs <paramref name="helper"/>, for the codecs
    /// <see cref="HelperFormats.HeadArgumentsFor"/> gives raw arguments for; null for any other format, or
    /// where the probe lacks raw or the codec's filter (Windows 10's archiveint.dll).
    /// <paramref name="copyNear"/>: where the first pass's copy goes, when a second pass will read the archive.
    /// </summary>
    public static async Task<SandboxDecompressor?> TryCreateAsync(
        string archivePath, ArchiveFormat format, HelperSetup helper, string? copyNear, CancellationToken cancellationToken)
    {
        if (!DotNetTarReader.DecompressedInSandbox(format) || HelperFormats.HeadArgumentsFor(format, helper.Capabilities) is not { } raw)
            return null;
        TarSandboxScope scope = await TarSandboxScope.CreateAsync(archivePath, needsOutputDir: false, cancellationToken, helperSource: helper.HelperPath)
            .ConfigureAwait(false);
        return new SandboxDecompressor(scope, raw, copyNear is null ? null : FirstPassCopy.TryCreate(copyNear, scope.DecompressedBound));
    }

    /// <summary>The archive's one stream from its start: the first pass's copy where it is whole, else decompressed.</summary>
    public Stream Open(CancellationToken cancellationToken)
    {
        bool first = Runs == 0;
        if (!first && copy?.Open() is { } kept)
            return kept;
        Runs++;
        return HelperDecompression.Start(scope, rawArguments, _wholeLength ?? FirstPassBound, cancellationToken, OnWhole, copy: first ? copy : null);
    }

    /// <summary>T-F656: before <paramref name="files"/> files of <paramref name="bytes"/> together are written near the copy.</summary>
    public void LeaveRoomFor(long bytes, int files, string writtenNear)
    {
        if (copy is { IsKept: true })
            copy.LeaveRoomFor(bytes, files, ArchiveEntrySecurity.GetAvailableFreeSpace(writtenNear));
    }

    /// <summary>T-F656: no later pass is expected: the copy's room is free again.</summary>
    public void DropCopy() => copy?.Drop();

    private void OnWhole(long length)
    {
        if (_wholeLength is not null)
            return;
        _wholeLength = length;
        copy?.Whole(length);
    }

    public void Dispose()
    {
        copy?.Dispose();
        scope.Dispose();
    }
}

/// <summary>
/// T-F622: the archive's one compressed stream as the helper decompressed it in its sandbox. The bytes are
/// untrusted (SECURITY.md): only .NET's TarReader parses them, with the checks of a plain tar. The stream ends
/// only once the helper exited with "D" and its count of the bytes written agrees with the bytes read; anything
/// else - a damaged or cut stream, a sandbox limit, a protocol breach, more than the bound it was started with -
/// throws <see cref="SandboxStreamFailedException"/>.
/// </summary>
internal static class HelperDecompression
{
    /// <summary>
    /// Starts the helper on <paramref name="scope"/>'s archive, which may write at most
    /// <paramref name="bound"/> bytes. <paramref name="onWhole"/> gets the length of a stream read whole.
    /// <paramref name="helperBound"/>: a higher bound for the helper than for Pakko's own count, only so a
    /// test can see that count stop a helper that writes past it. <paramref name="copy"/> takes every byte read.
    /// </summary>
    internal static HelperDataStream Start(
        TarSandboxScope scope, IReadOnlyList<string> rawArguments, long bound, CancellationToken cancellationToken,
        Action<long>? onWhole = null, long? helperBound = null, FirstPassCopy? copy = null)
    {
        var output = new ArchiveHelperOutput(ArchiveHelperMode.Decompress);
        return HelperDataStream.Start(scope,
            (handles, onStarted, stop) => scope.RunIntoPipeAsync(
                ArchiveHelperMode.Decompress, [.. rawArguments, "--max-total", (helperBound ?? bound).ToString(CultureInfo.InvariantCulture)],
                null, handles, onStarted, output, stop),
            (run, read) => Settle(run, output, read), bound, cancellationToken, onWhole, copy);
    }

    private static SandboxStreamFailedException? Settle(
        Func<(ArchiveHelperExit Exit, string LimitHit)> run, ArchiveHelperOutput output, long read)
    {
        try
        {
            return Verdict(run(), output, read) is { } failure ? new SandboxStreamFailedException(failure, null) : null;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or SandboxSetupException)
        {
            return new SandboxStreamFailedException(ex is ICoreTextSource source ? source.Text : CoreMessages.Wrap(MessageCode.CannotReadArchive, ex), ex);
        }
    }

    /// <summary>
    /// Why a stream whose pipe ended is not whole, or null when it is: the helper exited with "D", and its
    /// one entry's "K" count is <paramref name="read"/>, the bytes that came through the pipe.
    /// </summary>
    internal static CoreText? Verdict((ArchiveHelperExit Exit, string LimitHit) settled, ArchiveHelperOutput output, long read)
    {
        if (settled.Exit != ArchiveHelperExit.Done)
        {
            string detail = settled.LimitHit;
            if (detail.Length == 0)
                detail = output.Failure?.Message is { Length: > 0 } said ? said : "exit " + ((int)settled.Exit).ToString(CultureInfo.InvariantCulture);
            return CoreMessages.Text(MessageCode.CannotReadArchive, detail);
        }
        return output.EntryCount != 1 || output.Read.Count != 1 || output.Read[0].Bytes != read
            ? new ArchiveHelperProtocolException("a decompressed stream that is not the bytes the helper wrote").Text
            : null;
    }
}

/// <summary>
/// T-F622: the sandbox's decompressed stream did not end whole. An IOException, so .NET's first pass
/// leaves the archive to the helper's own reader (its damage then speaks for itself); a later pass, which
/// read the same stream whole before, reports it as the archive's damage.
/// </summary>
internal sealed class SandboxStreamFailedException(CoreText text, Exception? innerException) // NOSONAR: S3871 — internal, caught and turned into an ArchiveError as the other sandbox exceptions are
    : IOException(text.English, innerException), ICoreTextSource
{
    public CoreText Text { get; } = text;
}
