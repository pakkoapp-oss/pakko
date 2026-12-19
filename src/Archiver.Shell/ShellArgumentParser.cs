using Archiver.Core.Models;

namespace Archiver.Shell;

/// <summary>Command type dispatched from parsed CLI arguments.</summary>
public enum CommandType
{
    ExtractHere,
    ExtractHereFlat,
    ExtractFolder,
    Archive,
    Test,
    RecoveryVerify,
    RecoveryRepair,
    Scan,
    OpenUiExtract,
    OpenUiArchive,
    OpenUiBrowse,
    Hash,
    Invalid,
}

/// <summary>Result of parsing CLI arguments passed to Archiver.Shell.</summary>
public sealed record ParsedCommand
{
    public CommandType Type { get; init; }
    public IReadOnlyList<string> Files { get; init; } = [];
    public string? ErrorMessage { get; init; }

    // T-F105: only Archive uses this — set from an optional "--format zip|tar|tar.gz|7z" pair right after
    // "--archive". Defaults to Zip, matching Archiver.ShellExtension.dll's BuildArchiveArgs,
    // which stays flag-less for the pre-existing zip one-click command.
    public ArchiveContainerFormat Format { get; init; } = ArchiveContainerFormat.Zip;

    // T-F128: only Hash uses this — set from the required "--algorithm crc32|sha256" pair right
    // after "--hash" (unlike Format above, there's no default: BuildHashArgs always emits it).
    public HashAlgorithmKind Algorithm { get; init; } = HashAlgorithmKind.Sha256;

    // T-F235: the file list follows on stdin (StdinPathList) instead of the command line; Files
    // stays empty until Program.cs has read it.
    public bool FilesFromStdin { get; init; }
}

/// <summary>
/// Parses CLI arguments for Archiver.Shell. Extracted into a separate class so
/// T-F57 can unit-test all argument combinations without launching a process.
/// </summary>
public static class ShellArgumentParser
{
    /// <summary>
    /// Parses <paramref name="args"/> into a <see cref="ParsedCommand"/>.
    /// Never throws — invalid or missing arguments produce <see cref="CommandType.Invalid"/>.
    /// </summary>
    public static ParsedCommand Parse(string[] args)
    {
        if (args.Length == 0)
            return Invalid("No arguments provided.");

        return args[0] switch
        {
            "--open-ui"        => ParseOpenUi(args),
            "--extract-here"   => ParseFileList(CommandType.ExtractHere, args),
            "--extract-flat"   => ParseFileList(CommandType.ExtractHereFlat, args),
            "--extract-folder" => ParseFileList(CommandType.ExtractFolder, args),
            "--archive"        => ParseArchive(args),
            "--test"           => ParseFileList(CommandType.Test, args),
            "--recovery-verify" => ParseFileList(CommandType.RecoveryVerify, args),
            "--recovery-repair" => ParseFileList(CommandType.RecoveryRepair, args),
            "--scan"           => ParseFileList(CommandType.Scan, args),
            "--hash"           => ParseHash(args),
            var other          => Invalid($"Unknown command: {other}"),
        };
    }

    // T-F128: "--hash" always requires "--algorithm crc32|sha256" right after it (unlike
    // "--archive"'s optional "--format", every Hash invocation names its algorithm explicitly —
    // BuildHashArgs never leaves it flag-less), then ≥1 file/folder path.
    private static ParsedCommand ParseHash(string[] args)
    {
        string[] rest = args[1..];
        if (rest.Length < 2 || rest[0] != "--algorithm")
            return Invalid("--hash requires --algorithm crc32|sha256.");

        HashAlgorithmKind algorithm = rest[1] switch
        {
            "crc32"  => HashAlgorithmKind.Crc32,
            "sha256" => HashAlgorithmKind.Sha256,
            _        => (HashAlgorithmKind)(-1),
        };
        if ((int)algorithm == -1)
            return Invalid($"Unknown --algorithm value: {rest[1]}");

        return WithFiles(new ParsedCommand { Type = CommandType.Hash, Algorithm = algorithm }, rest[2..], "--hash");
    }

    // T-F105: "--archive" alone means ZIP (unchanged pre-existing behavior); an optional
    // "--format zip|tar|tar.gz|7z" pair, consumed right after "--archive" and before the file paths,
    // selects another format. Only these values are accepted here — the one-click shell command
    // never prompts the user, so it takes each format as its defaults make it (zip, tar, tar.gz
    // since T-F631, and since T-F342 a 7z with the default method); the Compress dialog's full selector
    // goes through MainViewModel's IArchiveCreationRouter call directly, not this CLI path.
    private static ParsedCommand ParseArchive(string[] args)
    {
        string[] rest = args[1..];
        ArchiveContainerFormat format = ArchiveContainerFormat.Zip;

        if (rest.Length > 0 && rest[0] == "--format")
        {
            if (rest.Length < 2)
                return Invalid("--format requires a value.");

            format = rest[1] switch
            {
                "zip" => ArchiveContainerFormat.Zip,
                "tar" => ArchiveContainerFormat.Tar,
                "tar.gz" => ArchiveContainerFormat.TarGz,
                "7z"  => ArchiveContainerFormat.SevenZip,
                _     => (ArchiveContainerFormat)(-1),
            };
            if ((int)format == -1)
                return Invalid($"Unknown --format value: {rest[1]}");

            rest = rest[2..];
        }

        return WithFiles(new ParsedCommand { Type = CommandType.Archive, Format = format }, rest, "--archive");
    }

    private static ParsedCommand ParseOpenUi(string[] args)
    {
        if (args.Length < 3)
            return Invalid("--open-ui requires a sub-command and at least one file.");

        CommandType? type = args[1] switch
        {
            "--extract" => CommandType.OpenUiExtract,
            "--archive" => CommandType.OpenUiArchive,
            "--browse"  => CommandType.OpenUiBrowse,
            _           => null,
        };
        return type is { } known
            ? WithFiles(new ParsedCommand { Type = known }, args[2..], "--open-ui")
            : Invalid($"Unknown --open-ui sub-command: {args[1]}");
    }

    private static ParsedCommand ParseFileList(CommandType type, string[] args) =>
        WithFiles(new ParsedCommand { Type = type }, args[1..], args[0]);

    // T-F235: "--paths-stdin" alone in place of the file list means the list follows on stdin
    // (Archiver.ShellExtension.dll always sends it that way); plain path arguments keep working.
    private static ParsedCommand WithFiles(ParsedCommand command, string[] files, string commandName)
    {
        if (files is [StdinPathList.Flag])
            return command with { FilesFromStdin = true };
        if (Array.IndexOf(files, StdinPathList.Flag) >= 0)
            return Invalid($"{StdinPathList.Flag} cannot be combined with file arguments.");
        if (files.Length == 0)
            return Invalid($"{commandName} requires at least one file.");

        return command with { Files = files };
    }

    private static ParsedCommand Invalid(string message) =>
        new ParsedCommand { Type = CommandType.Invalid, ErrorMessage = message };
}
