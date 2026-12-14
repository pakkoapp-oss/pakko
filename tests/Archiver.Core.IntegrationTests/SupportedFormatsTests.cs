using System.IO.Compression;
using Archiver.Core.Models;
using Archiver.Core.Services;
using Archiver.Core.Services.Sandbox;
using FluentAssertions;

namespace Archiver.Core.IntegrationTests;

/// <summary>
/// T-F588: every format Pakko lists, read and written, row by row from the two lists themselves: each
/// <see cref="ArchiveContainerFormat"/> is created and read back, each <see cref="ArchiveFormat"/>
/// read, through every backend's route. A row follows what the product claims on this system
/// (<see cref="ArchiveFormatPolicy"/> over the route's own capabilities, as <c>pakko i</c> prints
/// them): a format it claims must come back byte for byte, extract, test and list; one it does not
/// must be refused with nothing written. A value added to either list has its rows at once.
/// Run on both tar builds (the double tar test): bsdtar 3.8.9 here, 3.5.2 on PakkoW10.
/// </summary>
[Collection("TarSandbox")]
public sealed class SupportedFormatsTests : IDisposable
{
    private const string TarExe = @"C:\Windows\System32\tar.exe";
    private static readonly GroupPolicyOptions Policy = new();
    private static readonly TarCapabilities NoZstd = new() { SupportsGzip = true, Version = "bsdtar 3.5.2" };
    private static readonly byte[] Bin = ReadOnlyTarFormatsTests.RandomBytes(40_000, 442);

    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    // "zip": Pakko's ZIP engine; "dotnet": .NET in Pakko's process (T-F579: tar, tar.gz, a bare .gz,
    // and tar.zst where neither tar.exe nor the helper writes zstd); "tarexe": tar.exe alone;
    // "helper": the archive helper, where its writer is trusted (own theories).
    public static TheoryData<ArchiveContainerFormat, string> Writes()
    {
        var rows = new TheoryData<ArchiveContainerFormat, string>();
        foreach (ArchiveContainerFormat format in Enum.GetValues<ArchiveContainerFormat>())
        {
            if (format == ArchiveContainerFormat.Zip)
            {
                rows.Add(format, "zip");
                continue;
            }
            if (format is ArchiveContainerFormat.Tar or ArchiveContainerFormat.TarGz or ArchiveContainerFormat.TarZst or ArchiveContainerFormat.GZip or ArchiveContainerFormat.Zstd)
                rows.Add(format, "dotnet");
            rows.Add(format, "tarexe");
        }
        return rows;
    }

    public static TheoryData<ArchiveContainerFormat> HelperWrites() =>
        [.. Enum.GetValues<ArchiveContainerFormat>().Where(f => f != ArchiveContainerFormat.Zip)];

    public static TheoryData<ArchiveFormat, string> Reads()
    {
        var rows = new TheoryData<ArchiveFormat, string>();
        foreach (ArchiveFormat format in Enum.GetValues<ArchiveFormat>().Where(f => f != ArchiveFormat.Unknown))
        {
            if (format == ArchiveFormat.Zip)
            {
                rows.Add(format, "zip");
                continue;
            }
            if (format is ArchiveFormat.Tar or ArchiveFormat.GZip or ArchiveFormat.Zstd)
                rows.Add(format, "dotnet");
            rows.Add(format, "tarexe");
        }
        return rows;
    }

    public static TheoryData<ArchiveFormat> HelperReads() =>
        [.. Enum.GetValues<ArchiveFormat>().Where(f => f is not (ArchiveFormat.Unknown or ArchiveFormat.Zip))];

    [TarIntegrationTheory, MemberData(nameof(Writes))]
    public Task Write_ThenReadBack(ArchiveContainerFormat format, string engine) => WriteRowAsync(format, engine);

    [HelperWriterTheory, MemberData(nameof(HelperWrites))]
    public Task Write_ThenReadBack_Helper(ArchiveContainerFormat format) => WriteRowAsync(format, "helper");

    [TarIntegrationTheory, MemberData(nameof(Reads))]
    public Task Read(ArchiveFormat format, string engine) => ReadRowAsync(format, engine);

    [HelperWriterTheory, MemberData(nameof(HelperReads))]
    public Task Read_Helper(ArchiveFormat format) => ReadRowAsync(format, "helper");

    // Where the helper's writer is trusted (libarchive 3.8 on x64) Pakko claims every format whose codec
    // this libarchive has (tar.exe's --version names its libraries: windows-2022's has zlib only), so a
    // row there can never pass by claiming less.
    [HelperWriterFact]
    public async Task OnTheHelper_EveryFormatItsCodecsAllowIsClaimed()
    {
        TarSandboxedService service = Service("helper");
        TarCapabilities caps = await service.DetectCapabilitiesAsync();
        bool sevenZip = await service.CanCreateSevenZipAsync();
        string version = TarVersion();
        bool lzma = version.Contains("liblzma/", StringComparison.Ordinal);
        bool bzip2 = version.Contains("bz2lib/", StringComparison.Ordinal);

        Enum.GetValues<ArchiveContainerFormat>()
            .Where(f => (lzma || f is not (ArchiveContainerFormat.TarXz or ArchiveContainerFormat.TarLzma or ArchiveContainerFormat.Xz))
                && (bzip2 || f is not (ArchiveContainerFormat.TarBz2 or ArchiveContainerFormat.BZip2)))
            .Where(f => !Creates(f, caps, sevenZip, inProcess: true)).Should().BeEmpty();
        Enum.GetValues<ArchiveFormat>().Where(f => f is not (ArchiveFormat.Unknown or ArchiveFormat.Udf))
            .Where(f => (lzma || f is not (ArchiveFormat.Xz or ArchiveFormat.Lzma or ArchiveFormat.Lzip)) && (bzip2 || f != ArchiveFormat.Bz2))
            .Where(f => ArchiveFormatPolicy.GetRefusalReason(f, caps, Policy) is not null).Should().BeEmpty();
    }

    private static string TarVersion()
    {
        var start = new System.Diagnostics.ProcessStartInfo(TarExe, "--version") { UseShellExecute = false, RedirectStandardOutput = true };
        using System.Diagnostics.Process process = System.Diagnostics.Process.Start(start)!;
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        process.ExitCode.Should().Be(0, output);
        return output;
    }

    // --- writing ---

    private async Task WriteRowAsync(ArchiveContainerFormat format, string engine)
    {
        TarSandboxedService tar = engine == "dotnet" ? new TarSandboxedService(Policy, () => Task.FromResult(NoZstd)) : Service(engine);
        var services = PakkoServices.Create(Policy, new ZipArchiveService(Policy), Service(engine));
        bool single = ArchiveFormatPolicy.IsSingleFileFormat(format);
        string source = Source(engine + "-" + format);
        var options = new ArchiveOptions
        {
            SourcePaths = [single ? Path.Combine(source, "b.bin") : source],
            DestinationFolder = Path.Combine(_temp.Path, "out-" + engine + "-" + format),
            Format = format,
            SevenZipMethod = SevenZipMethodFor(await tar.DetectCapabilitiesAsync()),
        };
        bool claimed = format == ArchiveContainerFormat.Zip
            || Creates(format, await tar.DetectCapabilitiesAsync(), await tar.CanCreateSevenZipAsync(), inProcess: engine == "dotnet");

        ArchiveResult created = format == ArchiveContainerFormat.Zip
            ? await services.CreationRouter.ArchiveAsync(options)
            : await tar.CompressAsync(options);

        if (!claimed)
        {
            created.Errors.Should().NotBeEmpty("{0} is not claimed through {1}", format, engine);
            created.CreatedFiles.Should().BeEmpty();
            return;
        }
        created.Success.Should().BeTrue(Errors(created));
        string archive = created.CreatedFiles.Should().ContainSingle().Subject;

        if (!ReadsBack(format, engine))
        {
            // T-F576 stage C: a single .bz2 or .xz is read only by the helper's raw; tar.exe has no reader for it.
            ArchiveResult refused = await (await services.CreateExtractionRouterAsync()).TestAsync([archive]);
            refused.Success.Should().BeFalse();
            return;
        }
        Dictionary<string, byte[]> expected = single
            ? new() { ["b"] = Bin }
            : new() { ["src/a.txt"] = "alpha"u8.ToArray(), ["src/b.bin"] = Bin, ["src/sub/c.txt"] = "gamma"u8.ToArray() };
        await ReadsAsExpectedAsync(services, archive, expected);
    }

    private static bool Creates(ArchiveContainerFormat format, TarCapabilities caps, bool sevenZipWriter, bool inProcess) =>
        format == ArchiveContainerFormat.Zip
        || ((inProcess
                ? ArchiveFormatPolicy.GetTarCreationRefusalReason(format, SevenZipMethodFor(caps), caps)
                : ArchiveFormatPolicy.TarExeCreationRefusal(format, SevenZipMethodFor(caps), caps)) is null
            && (format != ArchiveContainerFormat.SevenZip || sevenZipWriter));

    // LZMA2, or what this libarchive's codecs make (zlib only: Deflate, as Windows 10's).
    private static SevenZipMethod SevenZipMethodFor(TarCapabilities caps)
    {
        IReadOnlyList<SevenZipMethod> methods = ArchiveFormatPolicy.CreatableSevenZipMethods(caps);
        return methods.Contains(SevenZipMethod.Lzma2) || methods.Count == 0 ? SevenZipMethod.Lzma2 : methods[0];
    }

    private static bool ReadsBack(ArchiveContainerFormat format, string engine) =>
        engine == "helper" || format is not (ArchiveContainerFormat.BZip2 or ArchiveContainerFormat.Xz);

    // --- reading ---

    private async Task ReadRowAsync(ArchiveFormat format, string engine)
    {
        TarSandboxedService tar = Service(engine);
        var services = PakkoServices.Create(Policy, new ZipArchiveService(Policy), tar);
        (string? archive, Dictionary<string, byte[]> expected) = await SampleAsync(format);
        TarCapabilities caps = await tar.DetectCapabilitiesAsync();
        bool claimed = format == ArchiveFormat.Zip
            || (ArchiveFormatPolicy.GetRefusalReason(format, caps, Policy) is null
                && (engine == "dotnet" || ArchiveFormatPolicy.RefusalWithoutDotNet(format, caps) is null));

        if (archive is null)
        {
            claimed.Should().BeFalse("this system writes no {0} sample, so it cannot claim to read one", format);
            return;
        }
        if (!claimed)
        {
            string destination = Path.Combine(_temp.Path, "x-" + engine + "-" + format);
            ArchiveResult refused = await (await services.CreateExtractionRouterAsync()).ExtractAsync(new ExtractOptions
            {
                ArchivePaths = [archive], DestinationFolder = destination, Mode = ExtractMode.SingleFolder,
            });
            (refused.Errors.Count + refused.SkippedFiles.Count).Should().BePositive("{0} is not claimed through {1}", format, engine);
            Directory.Exists(destination).Should().BeFalse();
            return;
        }
        if (format == ArchiveFormat.SevenZip && !caps.SupportsXz)
        {
            // The 7z container reads, but the fixture is LZMA and this libarchive has no liblzma (zlib only:
            // Windows 10, windows-2022): refused per archive with the codec named, nothing written.
            string destination = Path.Combine(_temp.Path, "x-" + engine + "-lzma7z");
            ArchiveResult refused = await (await services.CreateExtractionRouterAsync()).ExtractAsync(new ExtractOptions
            {
                ArchivePaths = [archive], DestinationFolder = destination, Mode = ExtractMode.SingleFolder,
            });
            Errors(refused).Should().Contain("LZMA");
            Directory.Exists(destination).Should().BeFalse();
            return;
        }
        await ReadsAsExpectedAsync(services, archive, expected);
    }

    // A sample of the format and what it holds; null where this system cannot write one.
    private async Task<(string? Archive, Dictionary<string, byte[]> Expected)> SampleAsync(ArchiveFormat format)
    {
        string source = Source("sample-" + format);
        string archive = Path.Combine(_temp.Path, "sample" + Extension(format));
        Dictionary<string, byte[]> plain = new() { ["a.txt"] = "alpha"u8.ToArray(), ["b.bin"] = Bin };
        string[] tarFlags = format switch
        {
            ArchiveFormat.Tar => ["-cf"],
            ArchiveFormat.GZip => ["-czf"],
            ArchiveFormat.Bz2 => ["-cjf"],
            ArchiveFormat.Xz => ["-cJf"],
            ArchiveFormat.Zstd => ["--zstd", "-cf"],
            ArchiveFormat.Lzma => ["--lzma", "-cf"],
            _ => [],
        };
        if (tarFlags.Length > 0)
        {
            (int exit, _) = ReadOnlyTarFormatsTests.Run(TarExe, source, [.. tarFlags, archive, "a.txt", "b.bin"]);
            if (exit == 0)
                return (archive, plain);
            if (format != ArchiveFormat.Zstd)
                return (null, plain);
            ArchiveResult byDotNet = await new TarSandboxedService(Policy, () => Task.FromResult(NoZstd)).CompressAsync(new ArchiveOptions
            {
                SourcePaths = [Path.Combine(source, "a.txt"), Path.Combine(source, "b.bin")],
                DestinationFolder = Path.Combine(_temp.Path, "zst"), Format = ArchiveContainerFormat.TarZst,
            });
            byDotNet.Success.Should().BeTrue(Errors(byDotNet));
            return (byDotNet.CreatedFiles.Single(), plain);
        }
        switch (format)
        {
            case ArchiveFormat.Zip:
                File.Delete(Path.Combine(source, "sub", "c.txt"));
                Directory.Delete(Path.Combine(source, "sub"));
                ZipFile.CreateFromDirectory(source, archive);
                return (archive, plain);
            case ArchiveFormat.SevenZip:
                return (Fixture("valid.7z"), new() { ["seven.txt"] = "hello from a real 7z fixture\n"u8.ToArray() });
            case ArchiveFormat.Rar:
                return (Fixture("valid.rar"), new() { ["rar.txt"] = "hello from a real rar fixture\n"u8.ToArray() });
        }
        string name = format switch
        {
            ArchiveFormat.Iso or ArchiveFormat.Udf => "iso",
            ArchiveFormat.Cab => "cab",
            ArchiveFormat.Cpio => "newc",
            ArchiveFormat.Ar => "ar",
            ArchiveFormat.Compress => "compress",
            ArchiveFormat.Lzip => "lzip",
            _ => throw new ArgumentOutOfRangeException(nameof(format), format, "a format without a sample: add one"),
        };
        (int written, _) = ReadOnlyTarFormatsTests.WriteSample(name, source, archive);
        if (written != 0)
            return (null, plain);
        if (format == ArchiveFormat.Udf)
            ReadOnlyTarFormatsTests.MakeUdf(archive);
        return (archive, plain);
    }

    private static string Extension(ArchiveFormat format) => format switch
    {
        ArchiveFormat.Zip => ".zip",
        ArchiveFormat.Tar => ".tar",
        ArchiveFormat.GZip => ".tar.gz",
        ArchiveFormat.Bz2 => ".tar.bz2",
        ArchiveFormat.Xz => ".tar.xz",
        ArchiveFormat.Zstd => ".tar.zst",
        ArchiveFormat.Lzma => ".tar.lzma",
        ArchiveFormat.Iso or ArchiveFormat.Udf => ".iso",
        ArchiveFormat.Cab => ".cab",
        ArchiveFormat.Cpio => ".cpio",
        ArchiveFormat.Ar => ".deb",
        ArchiveFormat.Compress => ".tar.Z",
        ArchiveFormat.Lzip => ".tar.lz",
        _ => ".bin",
    };

    // --- both ---

    // Extract gives exactly the expected files, test passes, and the listing names them.
    private async Task ReadsAsExpectedAsync(PakkoServices services, string archive, Dictionary<string, byte[]> expected)
    {
        Archiver.Core.Interfaces.IExtractionRouter router = await services.CreateExtractionRouterAsync();
        string destination = Path.Combine(_temp.Path, "x-" + Guid.NewGuid().ToString("N")[..8]);

        ArchiveResult extracted = await router.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archive], DestinationFolder = destination, Mode = ExtractMode.SingleFolder,
        });
        ArchiveResult tested = await router.TestAsync([archive]);
        var listed = new List<string>();
        ArchiveListSummary listing = await (await services.CreateListingRouterAsync()).ListEntriesAsync(
            archive, e => { if (!e.IsDirectory) listed.Add(e.Path.Replace('\\', '/')); });

        extracted.Success.Should().BeTrue(Errors(extracted));
        var files = Directory.EnumerateFiles(destination, "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(destination, f).Replace('\\', '/'), File.ReadAllBytes);
        files.Keys.Should().BeEquivalentTo(expected.Keys);
        foreach ((string name, byte[] bytes) in expected)
            files[name].Should().Equal(bytes, name);
        tested.Success.Should().BeTrue(Errors(tested));
        listing.Success.Should().BeTrue();
        listed.Should().BeEquivalentTo(expected.Keys);
    }

    private static TarSandboxedService Service(string engine) => engine switch
    {
        "dotnet" => new TarSandboxedService(Policy),
        "helper" => new TarSandboxedService(Policy, HelperBackend.Gate) { InProcessReading = false, InProcessWriting = false },
        _ => new TarSandboxedService(Policy) { InProcessReading = false, InProcessWriting = false },
    };

    private string Source(string tag)
    {
        string source = Path.Combine(_temp.Path, tag, "src");
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        File.WriteAllText(Path.Combine(source, "a.txt"), "alpha");
        File.WriteAllBytes(Path.Combine(source, "b.bin"), Bin);
        File.WriteAllText(Path.Combine(source, "sub", "c.txt"), "gamma");
        return source;
    }

    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "Fixtures", name);

    private static string Errors(ArchiveResult result) =>
        string.Join(" | ", result.Errors.Select(e => e.Message).Concat(result.SkippedFiles.Select(s => s.Reason)));
}
