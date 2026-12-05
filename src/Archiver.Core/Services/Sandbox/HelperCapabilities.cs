using Archiver.Core.Models;

namespace Archiver.Core.Services.Sandbox;

/// <summary>
/// T-F576 batch 4b: what this system reads and writes where the gate reads with the archive helper,
/// from its probe of archiveint.dll (the library tar.exe runs too) rather than tar.exe's version line,
/// and its 3.7.0 threshold. A codec counts when it both reads and writes; RAR needs both its readers;
/// 7z its container reader (an archive whose method the DLL lacks is refused when it is read).
/// </summary>
internal static class HelperCapabilities
{
    public static TarCapabilities From(IReadOnlyDictionary<string, int?> probe, string dllVersion)
    {
        ArgumentNullException.ThrowIfNull(probe);
        bool Ok(string name) => probe.TryGetValue(name, out int? rc) && rc == 0;
        bool Codec(string name) => Ok(name) && Ok("w-" + name);
        return new TarCapabilities
        {
            Version = TarVersionParser.Parse(dllVersion).Version,
            SupportsGzip = Codec("gzip"),
            SupportsBz2 = Codec("bzip2"),
            SupportsXz = Codec("xz"),
            SupportsLzma = Codec("lzma"),
            SupportsZstd = Codec("zstd"),
            SupportsLzip = Ok("lzip"),
            SupportsCab = Ok("cab"),
            SupportsRar = Ok("rar") && Ok("rar5"),
            Supports7z = Ok("7zip"),
            SupportsBuiltInReaders = Ok("cpio") && Ok("compress"),
        };
    }
}
