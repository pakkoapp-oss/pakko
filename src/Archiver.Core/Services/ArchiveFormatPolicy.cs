using Archiver.Core.Models;

namespace Archiver.Core.Services;

/// <summary>
/// The one classifier every operation uses to decide which engine may open an archive (T-F261):
/// Group Policy first (AllowedFormats/BlockedFormats, then DisableTarExtraction), then what the
/// system's tar.exe can read. Extraction, testing, listing and scanning all route through it, so
/// no operation can drift from what another would allow or refuse.
/// </summary>
public static class ArchiveFormatPolicy
{
    /// <summary>
    /// A selection split by engine. <see cref="ZipPaths"/> also holds unrecognized paths, so the
    /// ZIP engine's own "not a recognized archive" handling reports them.
    /// </summary>
    /// <param name="ZipPaths">Paths the ZIP engine handles.</param>
    /// <param name="TarPaths">Paths tar.exe may open.</param>
    /// <param name="Unsupported">Paths refused by Group Policy or by tar.exe's capabilities.</param>
    public sealed record Classification(
        IReadOnlyList<string> ZipPaths,
        IReadOnlyList<string> TarPaths,
        IReadOnlyList<SkippedFile> Unsupported);

    /// <summary>Splits <paramref name="paths"/> by engine, refusing what policy or tar.exe cannot allow.</summary>
    public static Classification Classify(
        IReadOnlyList<string> paths, TarCapabilities tarCapabilities, GroupPolicyOptions policy) =>
        Classify(paths, DetectFormats(paths), tarCapabilities, policy);

    // T-F350: as Classify, but tar.exe is asked what it can read only when a verdict depends on
    // it - never for a ZIP-only selection or for formats Group Policy already refuses.
    internal static async Task<Classification> ClassifyAsync(
        IReadOnlyList<string> paths,
        Func<Task<TarCapabilities>> tarCapabilities,
        GroupPolicyOptions policy,
        CancellationToken cancellationToken)
    {
        ArchiveFormat[] formats = DetectFormats(paths);
        // The capabilities are read only for a format the policy leaves open, so the empty value is never looked at.
        TarCapabilities capabilities = Array.Exists(formats, format => !TryDecideByPolicy(format, policy, out _))
            ? await tarCapabilities().WaitAsync(cancellationToken).ConfigureAwait(false)
            : new TarCapabilities();
        return Classify(paths, formats, capabilities, policy);
    }

    // Each file is read once: the verdicts and the "needs tar.exe" question use the same formats.
    private static ArchiveFormat[] DetectFormats(IReadOnlyList<string> paths)
    {
        var formats = new ArchiveFormat[paths.Count];
        for (int i = 0; i < formats.Length; i++)
            formats[i] = ArchiveFormatDetector.Detect(paths[i]);
        return formats;
    }

    private static Classification Classify(
        IReadOnlyList<string> paths, ArchiveFormat[] formats, TarCapabilities tarCapabilities, GroupPolicyOptions policy)
    {
        var zipPaths = new List<string>();
        var tarPaths = new List<string>();
        var unsupported = new List<SkippedFile>();

        for (int i = 0; i < formats.Length; i++)
        {
            string path = paths[i];
            ArchiveFormat format = formats[i];
            if (GetRefusalReason(format, tarCapabilities, policy) is { } reason)
                unsupported.Add(CoreMessages.Skip(path, reason));
            else if (IsZipEngineFormat(format))
                zipPaths.Add(path);
            else
                tarPaths.Add(path);
        }

        return new Classification(zipPaths, tarPaths, unsupported);
    }

    /// <summary>
    /// Why an archive of <paramref name="format"/> may not be opened, or null when it may.
    /// Policy is checked before tar.exe's capabilities, so a refused format always names the
    /// policy — also when tar.exe was never probed because the policy disables it.
    /// <see cref="ArchiveFormat.Unknown"/> is never refused here: the ZIP engine reports it.
    /// </summary>
    public static CoreText? GetRefusalReason(ArchiveFormat format, TarCapabilities tarCapabilities, GroupPolicyOptions policy)
    {
        if (TryDecideByPolicy(format, policy, out CoreText? refusal))
            return refusal;

        return IsReadable(format, tarCapabilities) ? null : BuildUnsupportedReason(format, tarCapabilities);
    }

    // T-F579: tar, gzip and Zstandard are read by .NET in-process on any Windows; the rest by what
    // the archive helper or tar.exe reads. Creation still asks IsSupportedByTar alone.
    private static bool IsReadable(ArchiveFormat format, TarCapabilities caps) =>
        Sandbox.DotNetTarReader.Reads(format) || IsSupportedByTar(format, caps);

    /// <summary>
    /// T-F579: why an archive .NET declined may not go to the helper or tar.exe these capabilities
    /// describe, or null when it may; the reason is the one <see cref="GetRefusalReason"/> gave for
    /// the format before .NET read it.
    /// </summary>
    internal static CoreText? RefusalWithoutDotNet(ArchiveFormat format, TarCapabilities caps) =>
        IsSupportedByTar(format, caps) ? null : BuildUnsupportedReason(format, caps);

    // True when the verdict needs no tar.exe capabilities: the ZIP engine takes the format, or
    // policy refuses it. False leaves the verdict to what tar.exe can read.
    private static bool TryDecideByPolicy(ArchiveFormat format, GroupPolicyOptions policy, out CoreText? refusal)
    {
        refusal = null;
        if (format == ArchiveFormat.Unknown)
            return true;

        if (!policy.IsFormatAllowed(ArchiveFormatRegistryNames.ToRegistryName(format)))
        {
            refusal = BlockedFormatReason(format);
            return true;
        }

        if (IsZipEngineFormat(format))
            return true;

        // DisableTarExtraction is a separate kill switch from BlockedFormats: tar.exe is never
        // started at all, not just refused per format.
        if (policy.DisableTarExtraction)
        {
            refusal = CoreMessages.Text(MessageCode.TarExtractionDisabled);
            return true;
        }

        return false;
    }

    /// <summary>
    /// True when <paramref name="path"/>'s extension names an archive that policy and tar.exe let
    /// Pakko open — <see cref="GetRefusalReason"/> without reading the file (T-F212).
    /// </summary>
    public static bool CanOpenByExtension(string path, TarCapabilities tarCapabilities, GroupPolicyOptions policy)
    {
        ArchiveFormat format = ArchiveFormatDetector.FormatFromExtension(path);
        return format != ArchiveFormat.Unknown && GetRefusalReason(format, tarCapabilities, policy) is null;
    }

    /// <summary>True when Group Policy refuses <paramref name="format"/> (BlockedFormats/AllowedFormats, or DisableTarExtraction for a tar-family format).</summary>
    public static bool IsBlockedByPolicy(ArchiveFormat format, GroupPolicyOptions policy)
    {
        if (format == ArchiveFormat.Unknown)
            return false;
        if (!policy.IsFormatAllowed(ArchiveFormatRegistryNames.ToRegistryName(format)))
            return true;
        return !IsZipEngineFormat(format) && policy.DisableTarExtraction;
    }

    internal static CoreText BlockedFormatReason(ArchiveFormat format) =>
        CoreMessages.Text(MessageCode.FormatBlocked, ArchiveFormatRegistryNames.ToRegistryName(format));

    private static bool IsZipEngineFormat(ArchiveFormat format) => format is ArchiveFormat.Zip or ArchiveFormat.Unknown;

    /// <summary>
    /// T-F403: why this system cannot make an archive of <paramref name="format"/> with
    /// <paramref name="sevenZipMethod"/> (used only for 7z), or null when it can: the rule the App's
    /// and the CLI's lists offer by. T-F579: tar, tar.gz, tar.zst and a bare .gz or .zst are written by
    /// .NET (T-F625: everywhere, ahead of the helper and tar.exe). Policy is not part of it (<c>ArchiveCreationRouter</c>
    /// refuses by that first), nor whether the 7z writer is there
    /// (<see cref="Interfaces.ITarService.CanCreateSevenZipAsync"/>). ZIP never needs tar.exe.
    /// </summary>
    public static CoreText? GetTarCreationRefusalReason(
        ArchiveContainerFormat format, SevenZipMethod sevenZipMethod, TarCapabilities caps) =>
        DotNetWrites(format) ? null : TarExeCreationRefusal(format, sevenZipMethod, caps);

    // T-F579: the formats DotNetTarWriter writes, ahead of the helper and tar.exe (T-F625).
    internal static bool DotNetWrites(ArchiveContainerFormat format) =>
        format is ArchiveContainerFormat.Tar or ArchiveContainerFormat.TarGz or ArchiveContainerFormat.TarZst or ArchiveContainerFormat.GZip
            or ArchiveContainerFormat.Zstd;

    /// <summary>
    /// T-F403: why this system's tar.exe cannot make the archive, or null when it can; the rule Core
    /// applies before starting tar.exe. Without a built-in codec tar.exe runs a program of that name
    /// from its folder or PATH, outside any sandbox, so this never answers for .NET.
    /// </summary>
    internal static CoreText? TarExeCreationRefusal(
        ArchiveContainerFormat format, SevenZipMethod sevenZipMethod, TarCapabilities caps)
    {
        ArgumentNullException.ThrowIfNull(caps);
        if (format == ArchiveContainerFormat.Zip)
            return null;

        ArchiveFormat read = ReadFormatOf(format);
        if (!IsSupportedByTar(read, caps))
            return BuildUnsupportedReason(read, caps);

        if (format == ArchiveContainerFormat.SevenZip && !IsSevenZipMethodSupported(sevenZipMethod, caps))
            return CoreMessages.Text(MessageCode.FormatNotSupportedByTar, $"7-Zip {SevenZipMethodName(sevenZipMethod)}", caps.Version);

        return null;
    }

    /// <summary>
    /// T-F403: the Group Policy names of the tar.exe formats Pakko reads here (T-F579: .NET's always), for the Explorer
    /// extension's snapshot (<see cref="TarCapabilitySnapshot"/>); policy is applied there apart.
    /// </summary>
    public static IReadOnlyList<string> TarReadableRegistryNames(TarCapabilities caps)
    {
        ArgumentNullException.ThrowIfNull(caps);
        ArchiveFormat[] tarFormats =
            [ArchiveFormat.Tar, ArchiveFormat.GZip, ArchiveFormat.Bz2, ArchiveFormat.Xz, ArchiveFormat.Zstd,
             ArchiveFormat.Lzma, ArchiveFormat.Rar, ArchiveFormat.SevenZip,
             ArchiveFormat.Iso, ArchiveFormat.Cab, ArchiveFormat.Cpio, ArchiveFormat.Ar, ArchiveFormat.Compress, ArchiveFormat.Lzip];
        return [.. tarFormats.Where(format => IsReadable(format, caps)).Select(ArchiveFormatRegistryNames.ToRegistryName)];
    }

    /// <summary>The 7z methods this tar.exe can write, in the order the lists show them.</summary>
    public static IReadOnlyList<SevenZipMethod> CreatableSevenZipMethods(TarCapabilities caps)
    {
        ArgumentNullException.ThrowIfNull(caps);
        return [.. Enum.GetValues<SevenZipMethod>().Where(method => IsSevenZipMethodSupported(method, caps))];
    }

    /// <summary>
    /// T-F576 batch 4b: the method of a 7z made without a chosen one (the App's first row, the Explorer
    /// menu): the first this system writes. Copy needs no codec, so the list is never empty. The CLI
    /// keeps 7-Zip's LZMA2 for <c>-t7z</c> without <c>-m0</c>.
    /// </summary>
    public static SevenZipMethod DefaultSevenZipMethod(TarCapabilities caps) => CreatableSevenZipMethods(caps)[0];

    /// <summary>T-F413: one file compressed on its own, no tar inside (gzip, bzip2, xz; T-F608: zstd).</summary>
    public static bool IsSingleFileFormat(ArchiveContainerFormat format) =>
        format is ArchiveContainerFormat.GZip or ArchiveContainerFormat.BZip2 or ArchiveContainerFormat.Xz or ArchiveContainerFormat.Zstd;

    private static ArchiveFormat ReadFormatOf(ArchiveContainerFormat format) => format switch
    {
        ArchiveContainerFormat.Tar => ArchiveFormat.Tar,
        ArchiveContainerFormat.TarGz => ArchiveFormat.GZip,
        ArchiveContainerFormat.TarBz2 => ArchiveFormat.Bz2,
        ArchiveContainerFormat.TarXz => ArchiveFormat.Xz,
        ArchiveContainerFormat.TarZst => ArchiveFormat.Zstd,
        ArchiveContainerFormat.TarLzma => ArchiveFormat.Lzma,
        ArchiveContainerFormat.SevenZip => ArchiveFormat.SevenZip,
        ArchiveContainerFormat.GZip => ArchiveFormat.GZip,
        ArchiveContainerFormat.BZip2 => ArchiveFormat.Bz2,
        ArchiveContainerFormat.Xz => ArchiveFormat.Xz,
        ArchiveContainerFormat.Zstd => ArchiveFormat.Zstd,
        _ => ArchiveFormat.Zip,
    };

    // LZMA and LZMA2 need liblzma, which reading 7z already requires (T-F402).
    private static bool IsSevenZipMethodSupported(SevenZipMethod method, TarCapabilities caps) => method switch
    {
        // T-F576: Supports7z is the container; LZMA needs liblzma, the library .tar.xz writes with.
        SevenZipMethod.Lzma2 or SevenZipMethod.Lzma => caps.Supports7z && caps.SupportsXz,
        SevenZipMethod.BZip2 => caps.SupportsBz2,
        SevenZipMethod.Deflate => caps.SupportsGzip,
        _ => true,
    };

    /// <summary>The method's own name, the same in every language ("LZMA2", "BZip2", ...).</summary>
    public static string SevenZipMethodName(SevenZipMethod method) => method switch
    {
        SevenZipMethod.Lzma2 => "LZMA2",
        SevenZipMethod.Lzma => "LZMA",
        SevenZipMethod.BZip2 => "BZip2",
        SevenZipMethod.Deflate => "Deflate",
        _ => "Copy",
    };

    private static bool IsSupportedByTar(ArchiveFormat format, TarCapabilities caps) => format switch
    {
        ArchiveFormat.Tar => true,
        ArchiveFormat.GZip => caps.SupportsGzip,
        ArchiveFormat.Bz2 => caps.SupportsBz2,
        ArchiveFormat.Xz => caps.SupportsXz,
        ArchiveFormat.Zstd => caps.SupportsZstd,
        ArchiveFormat.Lzma => caps.SupportsLzma,
        ArchiveFormat.Rar => caps.SupportsRar,
        ArchiveFormat.SevenZip => caps.Supports7z,
        ArchiveFormat.Iso or ArchiveFormat.Cpio or ArchiveFormat.Ar or ArchiveFormat.Compress => caps.SupportsBuiltInReaders,
        ArchiveFormat.Cab => caps.SupportsCab,
        ArchiveFormat.Lzip => caps.SupportsLzip,
        // T-F442: libarchive has no UDF reader; through tar.exe a UDF image is a readme or 8.3 names.
        ArchiveFormat.Udf => false,
        _ => false,
    };

    // T-F403: "needs a newer tar.exe" only where the version is what is missing; a new enough
    // tar.exe built without the codec gets the codec's name. T-F450: no version at all is no old
    // version - tar.exe is missing, failed its signature check, or did not answer in time.
    private static CoreText BuildUnsupportedReason(ArchiveFormat format, TarCapabilities caps) => format switch
    {
        _ when caps.Version.Length == 0 => CoreMessages.Text(MessageCode.TarGaveNoVersion),
        ArchiveFormat.Rar => NewerOrMissing("RAR", caps),
        ArchiveFormat.SevenZip => NewerOrMissing("7-Zip", caps),
        ArchiveFormat.Zstd => NewerOrMissing("Zstandard", caps),
        ArchiveFormat.Xz => CoreMessages.Text(MessageCode.FormatNotSupportedByTar, "XZ", caps.Version),
        ArchiveFormat.Lzma => CoreMessages.Text(MessageCode.FormatNotSupportedByTar, "LZMA", caps.Version),
        ArchiveFormat.Bz2 => CoreMessages.Text(MessageCode.FormatNotSupportedByTar, "bzip2", caps.Version),
        ArchiveFormat.GZip => CoreMessages.Text(MessageCode.FormatNotSupportedByTar, "gzip", caps.Version),
        ArchiveFormat.Udf => CoreMessages.Text(MessageCode.FormatNotSupportedByTar, "UDF", caps.Version),
        ArchiveFormat.Cab => CoreMessages.Text(MessageCode.FormatNotSupportedByTar, "CAB", caps.Version),
        ArchiveFormat.Lzip => CoreMessages.Text(MessageCode.FormatNotSupportedByTar, "lzip", caps.Version),
        _ => CoreMessages.Text(MessageCode.ArchiveFormatNotSupportedByTar, caps.Version),
    };

    private static CoreText NewerOrMissing(string name, TarCapabilities caps) =>
        TarVersionParser.MeetsModernVersion(caps.Version)
            ? CoreMessages.Text(MessageCode.FormatNotSupportedByTar, name, caps.Version)
            : CoreMessages.Text(MessageCode.FormatNeedsNewerTar, name, caps.Version);
}
