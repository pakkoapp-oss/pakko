using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.Versioning;
using Archiver.Core.Models;
using Archiver.Core.Services;
using Archiver.Core.Services.Sandbox;
using FluentAssertions;

namespace Archiver.Core.IntegrationTests;

/// <summary>
/// T-F584: NTFS holds a name with half a surrogate pair; UTF-8 cannot. Every writer replaced it with
/// U+FFFD without a word, so the archive held a name that was not the file's. Such a name is now
/// refused with an error naming it, by every engine, and the rest of the run goes on.
/// </summary>
[SupportedOSPlatform("windows")]
[Collection("TarSandbox")]
public sealed class LoneSurrogateNameTests : IDisposable
{
    private const string Literal = @"\\?\";
    private static readonly string Half = "a" + (char)0xD800 + ".txt";
    private static readonly GroupPolicyOptions Policy = new();
    private static readonly Lazy<ArchiveintGate> Gate = new(() => HelperBackend.Gate);
    private readonly TempDirectory _temp = new();
    private readonly PakkoServices _services = PakkoServices.Create(Policy);

    public void Dispose()
    {
        _temp.Dispose();
        if (Directory.Exists(Literal + _temp.Path))
            Directory.Delete(Literal + _temp.Path, recursive: true);
    }

    // The helper's rows run only where its writer is trusted, as TarHelperCreationTests'; elsewhere the
    // helper's route is tar.exe's, the "tarexe" row.
    public static TheoryData<string> Engines() => ["zip", "dotnet", "tarexe"];

    [HelperWriterFact]
    public Task Helper_AFileInsideASource() => AFileInsideASource_IsRefusedByName_NeverWrittenUnderAnother("helper");

    [HelperWriterFact]
    public Task Helper_AFolderInsideASource() => AFolderInsideASource_IsRefused_AndNothingBelowItGoesIn("helper");

    [HelperWriterFact]
    public Task Helper_ASourceNamedSo() => ASourceNamedSo_IsRefused_TheOthersGoIn("helper");

    [HelperWriterFact]
    public Task Helper_AFolderAboveTheSource() => AFolderAboveTheSource_IsNoReasonToRefuseIt("helper");

    [Theory, MemberData(nameof(Engines))]
    public async Task AFileInsideASource_IsRefusedByName_NeverWrittenUnderAnother(string engine)
    {
        string src = Folder("in-" + engine, "src");
        string half = WriteLiteral(Path.Combine(src, Half), "HALF");
        WriteLiteral(Path.Combine(src, "ok.txt"), "OK");
        string other = WriteLiteral(Path.Combine(_temp.Path, "in-" + engine, "other.txt"), "OTHER");

        ArchiveResult result = await CreateAsync(engine, src, other);

        ArchiveError error = result.Errors.Should().ContainSingle().Subject;
        error.Text!.Code.Should().Be(MessageCode.SourceNameNotUnicode);
        // tar.exe takes a folder whole (T-F509, T-F559): the source is refused, not one file in it.
        error.SourcePath.Should().Be(engine == "tarexe" ? src : half);
        result.FullyProcessedSources.Should().NotContain(src);
        Dictionary<string, string> contents = Contents(result, engine);
        contents.Keys.Should().OnlyContain(name => !name.Contains((char)0xFFFD) && !name.Any(char.IsSurrogate));
        contents.Values.Should().NotContain("HALF");
        contents.Should().Contain("other.txt", "OTHER");
        if (engine != "tarexe")
            contents.Should().Contain("src/ok.txt", "OK");
    }

    [Theory, MemberData(nameof(Engines))]
    public async Task AFolderInsideASource_IsRefused_AndNothingBelowItGoesIn(string engine)
    {
        string src = Folder("dir-" + engine, "src");
        WriteLiteral(Path.Combine(src, "d" + (char)0xDC00, "in.txt"), "BELOW");
        WriteLiteral(Path.Combine(src, "ok.txt"), "OK");

        ArchiveResult result = await CreateAsync(engine, src);

        result.Errors.Should().NotBeEmpty().And.OnlyContain(e => e.Text!.Code == MessageCode.SourceNameNotUnicode);
        result.FullyProcessedSources.Should().NotContain(src);
        if (result.CreatedFiles.Count == 0)
            return;
        Dictionary<string, string> contents = Contents(result, engine);
        contents.Keys.Should().OnlyContain(name => !name.Contains((char)0xFFFD) && !name.Any(char.IsSurrogate));
        contents.Values.Should().NotContain("BELOW");
    }

    [Theory, MemberData(nameof(Engines))]
    public async Task ASourceNamedSo_IsRefused_TheOthersGoIn(string engine)
    {
        string folder = Folder("top-" + engine);
        string half = WriteLiteral(Path.Combine(folder, Half), "HALF");
        string other = WriteLiteral(Path.Combine(folder, "other.txt"), "OTHER");

        ArchiveResult result = await CreateAsync(engine, half, other);

        ArchiveError error = result.Errors.Should().ContainSingle().Subject;
        error.Text!.Code.Should().Be(MessageCode.SourceNameNotUnicode);
        error.SourcePath.Should().Be(half);
        result.FullyProcessedSources.Should().Equal(other);
        Contents(result, engine).Should().Equal(new Dictionary<string, string> { ["other.txt"] = "OTHER" });
    }

    // Both ZIP writers: the sequential one, the parallel one past its file count, and a separate archive each.
    [Theory]
    [InlineData("sequential", 3)]
    [InlineData("many", 70)]
    [InlineData("fastest", 3)]
    [InlineData("separate", 3)]
    [InlineData("separate", 70)]
    public async Task Zip_EveryRoute_RefusesTheFileAndAnEmptyFolderSoNamed(string writer, int files)
    {
        string src = Folder("z" + writer + files, "src");
        string half = WriteLiteral(Path.Combine(src, Half), "HALF");
        string emptyHalf = Path.Combine(src, "e" + (char)0xDBFF);
        Directory.CreateDirectory(Literal + emptyHalf);
        for (int i = 0; i < files; i++)
            WriteLiteral(Path.Combine(src, $"f{i:D2}.txt"), "OK " + i);

        ArchiveResult result = await _services.CreationRouter.ArchiveAsync(new ArchiveOptions
        {
            SourcePaths = [src], DestinationFolder = Path.Combine(_temp.Path, "out-z" + writer + files), ArchiveName = "x",
            CompressionLevel = writer == "fastest" ? CompressionLevel.Fastest : CompressionLevel.Optimal,
            Mode = writer == "separate" ? ArchiveMode.SeparateArchives : ArchiveMode.SingleArchive,
        });

        result.Errors.Select(e => (e.Text!.Code, e.SourcePath)).Should().BeEquivalentTo(
            [(MessageCode.SourceNameNotUnicode, half), (MessageCode.SourceNameNotUnicode, emptyHalf)]);
        result.FullyProcessedSources.Should().NotContain(src);
        using ZipArchive zip = ZipFile.OpenRead(result.CreatedFiles.Single());
        zip.Entries.Select(e => e.FullName).Should().HaveCount(files)
            .And.OnlyContain(name => !name.Contains((char)0xFFFD) && !name.Any(char.IsSurrogate));
    }

    // Only the name the archive holds counts: a folder above the source, outside that name, is no reason.
    [Theory, MemberData(nameof(Engines))]
    public async Task AFolderAboveTheSource_IsNoReasonToRefuseIt(string engine)
    {
        string src = Folder("up-" + engine, "p" + (char)0xD800, "src");
        WriteLiteral(Path.Combine(src, "ok.txt"), "OK");

        ArchiveResult result = await CreateAsync(engine, src);

        // tar.exe is given the folder above by its path, which its command line cannot carry (T-F266):
        // refused as before, and ZIP, which can take it, is named.
        if (engine == "tarexe")
        {
            result.Errors.Should().ContainSingle().Which.Text!.Code.Should().Be(MessageCode.TarNameNotRepresentable);
            return;
        }
        result.Errors.Should().BeEmpty();
        Contents(result, engine).Should().Equal(new Dictionary<string, string> { ["src/ok.txt"] = "OK" });
    }

    private Task<ArchiveResult> CreateAsync(string engine, params string[] sources)
    {
        var options = new ArchiveOptions
        {
            SourcePaths = sources,
            DestinationFolder = Path.Combine(_temp.Path, "out-" + Guid.NewGuid().ToString("N")[..6]),
            ArchiveName = "x",
            Format = engine == "zip" ? ArchiveContainerFormat.Zip : ArchiveContainerFormat.TarGz,
        };
        return engine switch
        {
            "zip" or "dotnet" => _services.CreationRouter.ArchiveAsync(options),
            "helper" => new TarSandboxedService(Policy, Gate.Value) { InProcessWriting = false }.CompressAsync(options),
            _ => new TarSandboxedService(Policy) { InProcessWriting = false }.CompressAsync(options),
        };
    }

    private string Folder(params string[] parts)
    {
        string folder = Path.Combine([_temp.Path, .. parts]);
        Directory.CreateDirectory(folder);
        return folder;
    }

    private static string WriteLiteral(string path, string content)
    {
        Directory.CreateDirectory(Literal + Path.GetDirectoryName(path));
        File.WriteAllText(Literal + path, content);
        return path;
    }

    // Entry name -> content; folder entries are left out.
    private static Dictionary<string, string> Contents(ArchiveResult result, string engine)
    {
        result.CreatedFiles.Should().ContainSingle();
        var contents = new Dictionary<string, string>(StringComparer.Ordinal);
        if (engine == "zip")
        {
            using ZipArchive zip = ZipFile.OpenRead(result.CreatedFiles[0]);
            foreach (ZipArchiveEntry entry in zip.Entries.Where(e => !e.FullName.EndsWith('/')))
            {
                using var reader = new StreamReader(entry.Open());
                contents.Add(entry.FullName, reader.ReadToEnd());
            }
            return contents;
        }
        using Stream file = File.OpenRead(result.CreatedFiles[0]);
        using var tar = new TarReader(new GZipStream(file, CompressionMode.Decompress));
        while (tar.GetNextEntry() is { } entry)
        {
            if (entry.DataStream is null || entry.EntryType is TarEntryType.ExtendedAttributes or TarEntryType.GlobalExtendedAttributes)
                continue;
            using var reader = new StreamReader(entry.DataStream);
            contents.Add(entry.Name, reader.ReadToEnd());
        }
        return contents;
    }
}
