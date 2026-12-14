using Archiver.Core.Models;
using Archiver.Core.Services;

namespace Archiver.CLI;

/// <summary>
/// T-F296 item 1: rules across switches, checked after each switch was parsed on its own and before
/// anything runs. A contradiction is a command-line error (exit 7), never a guess.
/// </summary>
public static class CliCommandValidator
{
    /// <summary>The command, or an <see cref="CliCommandType.Invalid"/> one naming the first broken rule.</summary>
    public static ParsedCliCommand Validate(ParsedCliCommand command)
    {
        if (command.Type == CliCommandType.Archive)
            command = WithTheNamesType(command);
        string? error = command.Type == CliCommandType.Archive ? ArchiveRules(command) : null;
        return error is null ? command : new ParsedCliCommand { Type = CliCommandType.Invalid, ErrorMessage = error };
    }

    // T-F604: with no -t, 7za takes the type from the name ("a o.tar" writes a tar, "a o.gz file" a
    // gzip). Under -saa the type's extension is added to the name, so the name names no type there.
    // A name of a format Pakko only reads would be a ZIP under that name: refused, as 7za refuses the
    // formats it reads but cannot write (.lzma, .cab: "Not implemented"; T-F608: Pakko writes .zst, which 7za does not).
    private static ParsedCliCommand WithTheNamesType(ParsedCliCommand command)
    {
        if (command.ArchiveTypeSwitch is not null || command.ArchiveNameMode == CliArchiveNameMode.Always || command.ArchivePathArg is null)
            return command;
        string name = Path.GetFileName(command.ArchivePathArg);
        if ((FormatOfName(name) ?? StreamFormatOfName(name)) is { } format)
            return command with { ArchiveFormat = format };
        ArchiveFormat read = ArchiveFormatDetector.FormatFromExtension(name);
        return read is ArchiveFormat.Unknown or ArchiveFormat.Zip
            ? command
            : new ParsedCliCommand
            {
                Type = CliCommandType.Invalid,
                ErrorMessage = $"the archive name '{name}' ends in {Path.GetExtension(name)}, a format Pakko reads but does not write; name it for a type Pakko writes, or give -t to write that type under this name",
            };
    }

    private static string? ArchiveRules(ParsedCliCommand command)
    {
        bool password = command.Password is not null || command.PromptForPassword;
        // T-F342: Windows' tar.exe writes 7z without encryption, and Pakko has no 7z code of its own.
        if (password && command.ArchiveFormat == ArchiveContainerFormat.SevenZip)
            return $"not supported by Pakko: -p with {command.ArchiveTypeSwitch ?? "a name ending in .7z"} — Pakko cannot encrypt a 7z archive; only ZIP archives can be password-protected";
        if (password && ArchiveFormatPolicy.IsSingleFileFormat(command.ArchiveFormat))
            return $"not supported by Pakko: -p with {command.ArchiveTypeSwitch ?? "a name ending in " + ArchiveNaming.GetExtension(command.ArchiveFormat)} — gzip, bzip2, xz and zstd have no encryption; only ZIP archives can be password-protected";
        if (password && command.ArchiveFormat != ArchiveContainerFormat.Zip)
            return "not supported by Pakko: -p on a tar-family archive — only ZIP archives can be password-protected";

        if (command.SevenZipMethod is not null && command.ArchiveFormat != ArchiveContainerFormat.SevenZip)
            return "-m0=<method> names the method of a 7z archive: add -t7z, or leave -m0 out";

        // T-F275: the PAR2 files go next to the archive; a stream has no "next to".
        if (command.RecoveryPercent > 0 && command.WriteToStdout)
            return "not supported by Pakko: -rr with -so — recovery data is written next to an archive file, and -so writes no file";

        return TypeAgainstName(command);
    }

    // T-F294: "-ttar" + a name ending .gz wrote an uncompressed tar named .gz. Only a name that ends
    // in an archive type Pakko writes counts; any other extension is written as typed (T-F221 item 6).
    private static string? TypeAgainstName(ParsedCliCommand command)
    {
        // T-F411: under -saa the type's extension follows the name, so "x.zip -t7z" is "x.zip.7z".
        if (command.ArchiveNameMode == CliArchiveNameMode.Always)
            return null;
        string name = Path.GetFileName(command.ArchivePathArg!);
        ArchiveContainerFormat? named = FormatOfName(name)
            ?? (ArchiveFormatPolicy.IsSingleFileFormat(command.ArchiveFormat) ? StreamFormatOfName(name) : null);
        if (named is not { } nameFormat || nameFormat == command.ArchiveFormat || IsStreamOfTar(command.ArchiveFormat, nameFormat))
            return null;

        string fullExtension = ArchiveNaming.GetExtension(nameFormat);
        string extension = name.EndsWith(fullExtension, StringComparison.OrdinalIgnoreCase) ? fullExtension : Path.GetExtension(name);
        return $"the archive name '{name}' ends in {extension}, but {command.ArchiveTypeSwitch} asks for {ArchiveNaming.GetExtension(command.ArchiveFormat)}; make the name and the type agree";
    }

    // The dot-free spellings of the -t aliases, as tar users name such files.
    private static readonly (string Extension, ArchiveContainerFormat Format)[] ShortExtensions =
    [
        (".tgz", ArchiveContainerFormat.TarGz),
        (".tbz2", ArchiveContainerFormat.TarBz2),
        (".tbz", ArchiveContainerFormat.TarBz2),
        (".txz", ArchiveContainerFormat.TarXz),
        (".tzst", ArchiveContainerFormat.TarZst),
    ];

    // T-F413: "-tgzip x.tar.gz x.tar" is how 7-Zip users make a tar.gz in two steps.
    private static bool IsStreamOfTar(ArchiveContainerFormat format, ArchiveContainerFormat nameFormat) => (format, nameFormat) switch
    {
        (ArchiveContainerFormat.GZip, ArchiveContainerFormat.TarGz) => true,
        (ArchiveContainerFormat.BZip2, ArchiveContainerFormat.TarBz2) => true,
        (ArchiveContainerFormat.Xz, ArchiveContainerFormat.TarXz) => true,
        (ArchiveContainerFormat.Zstd, ArchiveContainerFormat.TarZst) => true,
        _ => false,
    };

    // T-F221 item 6 (the user's decision): a name ending in .gz, .bz2 or .xz is written as typed
    // under any other -t, so a bare stream's extension names a format only for its own -t.
    private static ArchiveContainerFormat? FormatOfName(string name)
    {
        foreach ((string extension, ArchiveContainerFormat format) in ShortExtensions)
        {
            if (name.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                return format;
        }

        ArchiveContainerFormat? best = null;
        int bestLength = 0;
        foreach (ArchiveContainerFormat format in Enum.GetValues<ArchiveContainerFormat>().Where(f => !ArchiveFormatPolicy.IsSingleFileFormat(f)))
        {
            string extension = ArchiveNaming.GetExtension(format);
            if (extension.Length > bestLength && name.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            {
                best = format;
                bestLength = extension.Length;
            }
        }
        return best;
    }

    private static ArchiveContainerFormat? StreamFormatOfName(string name) =>
        Enum.GetValues<ArchiveContainerFormat>().Where(ArchiveFormatPolicy.IsSingleFileFormat)
            .Cast<ArchiveContainerFormat?>()
            .FirstOrDefault(f => name.EndsWith(ArchiveNaming.GetExtension(f!.Value), StringComparison.OrdinalIgnoreCase));
}
