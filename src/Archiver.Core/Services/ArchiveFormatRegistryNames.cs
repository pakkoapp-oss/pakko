using Archiver.Core.Models;

namespace Archiver.Core.Services;

/// <summary>
/// Maps ArchiveFormat/ArchiveContainerFormat to the registry-string vocabulary used by
/// GroupPolicyOptions.AllowedFormats/BlockedFormats (T-F51). The two enums don't line up 1:1 —
/// e.g. creating ArchiveContainerFormat.TarGz is later detected on extraction as
/// ArchiveFormat.GZip — so both map onto the same 9-name vocabulary rather than each having its
/// own registry string set.
/// </summary>
public static class ArchiveFormatRegistryNames
{
    /// <summary>Maps a detected-on-extraction format to its GPO registry-string name.</summary>
    public static string ToRegistryName(ArchiveFormat format) => format switch
    {
        ArchiveFormat.Zip => "zip",
        ArchiveFormat.Tar => "tar",
        ArchiveFormat.GZip => "gzip",
        ArchiveFormat.Bz2 => "bz2",
        ArchiveFormat.Xz => "xz",
        ArchiveFormat.Zstd => "zstd",
        ArchiveFormat.Lzma => "lzma",
        ArchiveFormat.Rar => "rar",
        ArchiveFormat.SevenZip => "sevenzip",
        // T-F442: a UDF image is an .iso to an administrator; tar.exe refuses it apart.
        ArchiveFormat.Iso or ArchiveFormat.Udf => "iso",
        ArchiveFormat.Cab => "cab",
        ArchiveFormat.Cpio => "cpio",
        ArchiveFormat.Ar => "ar",
        ArchiveFormat.Compress => "compress",
        ArchiveFormat.Lzip => "lzip",
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, null),
    };

    /// <summary>Maps a creation-time container format to its GPO registry-string name.</summary>
    public static string ToRegistryName(ArchiveContainerFormat format) => format switch
    {
        ArchiveContainerFormat.Zip => "zip",
        ArchiveContainerFormat.Tar => "tar",
        ArchiveContainerFormat.TarGz => "gzip",
        ArchiveContainerFormat.TarBz2 => "bz2",
        ArchiveContainerFormat.TarXz => "xz",
        ArchiveContainerFormat.TarZst => "zstd",
        ArchiveContainerFormat.TarLzma => "lzma",
        ArchiveContainerFormat.SevenZip => "sevenzip",
        // T-F413: a bare stream is the format reading detects by its first bytes.
        ArchiveContainerFormat.GZip => "gzip",
        ArchiveContainerFormat.BZip2 => "bz2",
        ArchiveContainerFormat.Xz => "xz",
        ArchiveContainerFormat.Zstd => "zstd",
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, null),
    };
}
