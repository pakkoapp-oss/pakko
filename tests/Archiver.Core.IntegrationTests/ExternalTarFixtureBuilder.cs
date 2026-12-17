using System.Diagnostics;

namespace Archiver.Core.IntegrationTests;

/// <summary>
/// Creates compressed tar archives (tar.gz/tar.bz2/tar.xz/tar.zst/tar.lzma) by shelling out to
/// the real system tar.exe, rather than committing a static binary corpus (T-F50). tar.exe can
/// create these formats itself (empirically confirmed - see DECISIONS.md's T-F50 entry), unlike
/// rar, which tar.exe can only read (the 7z fixture is committed for another reason, see
/// Fixtures/README.md). Writes source entries to a temp directory
/// first since tar.exe compresses from real files, not from an in-memory stream.
/// </summary>
internal static class ExternalTarFixtureBuilder
{
    private const string TarExecutablePath = @"C:\Windows\System32\tar.exe";

    public static void CreateCompressedTar(
        string destArchivePath,
        string compressionFlag,
        IEnumerable<(string Name, string Content)> entries)
        => Create(destArchivePath, compressionFlag, entries, archiveDotRoot: false);

    /// <summary>The very common real-world shape `tar -czf out.tar.gz -C dir .` — every entry is
    /// prefixed "./" and the archive starts with a bare "./" directory entry.</summary>
    public static void CreateCompressedTarOfDotRoot(
        string destArchivePath,
        string compressionFlag,
        IEnumerable<(string Name, string Content)> entries)
        => Create(destArchivePath, compressionFlag, entries, archiveDotRoot: true);

    /// <summary>
    /// T-F622: <paramref name="file"/> compressed on its own by tar.exe's raw writer, next to it under its
    /// name and the codec's extension: <paramref name="flag"/> is -J, -j, --lzma, --lzip or -Z.
    /// </summary>
    public static string CompressRaw(string file, string flag)
    {
        string output = file + flag switch
        {
            "-J" => ".xz",
            "-j" => ".bz2",
            "--lzma" => ".lzma",
            "--lzip" => ".lz",
            "-Z" => ".Z",
            _ => throw new ArgumentOutOfRangeException(nameof(flag), flag, "-J, -j, --lzma, --lzip or -Z"),
        };
        Run(Path.GetDirectoryName(file)!, ["-cf", output, "--format", "raw", flag, Path.GetFileName(file)]);
        return output;
    }

    private static void Run(string workingDirectory, IEnumerable<string> args)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = TarExecutablePath,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
        };
        foreach (string arg in args)
            startInfo.ArgumentList.Add(arg);
        using Process process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start tar.exe");
        string stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"tar.exe exited {process.ExitCode}: {stderr}");
    }

    private static void Create(
        string destArchivePath,
        string compressionFlag,
        IEnumerable<(string Name, string Content)> entries,
        bool archiveDotRoot)
    {
        using var sourceDir = new TempDirectory();
        var names = new List<string>();
        foreach ((string? name, string? content) in entries)
        {
            string fullPath = Path.Combine(sourceDir.Path, name);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            File.WriteAllText(fullPath, content, System.Text.Encoding.UTF8);
            names.Add(name);
        }

        var args = new List<string>();
        args.AddRange(compressionFlag.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        args.Add(destArchivePath);
        if (archiveDotRoot)
            args.Add(".");
        else
            args.AddRange(names);

        var startInfo = new ProcessStartInfo
        {
            FileName = TarExecutablePath,
            WorkingDirectory = sourceDir.Path,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
        };
        foreach (string arg in args)
            startInfo.ArgumentList.Add(arg);

        using Process process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start tar.exe");
        string stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"tar.exe exited {process.ExitCode}: {stderr}");
    }
}
