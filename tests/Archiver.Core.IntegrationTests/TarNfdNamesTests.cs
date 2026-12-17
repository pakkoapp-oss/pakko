using System.Text;
using Archiver.Core.Models;
using Archiver.Core.Services;
using Archiver.Core.Text;
using FluentAssertions;

namespace Archiver.Core.IntegrationTests;

// T-F466: a tar from macOS stores names in NFD; tar.exe lists them, matches "-T" names and writes
// them in NFC (measured on 3.8.9 and 3.5.2). Pakko's header walk compared the NFD header name with
// the NFC listing and refused every filter and every selection of that entry. Two stored forms of
// one name still refuse a selection: they list alike, and "-T" takes both (measured). T-F622: they
// are two files, kept apart, wherever no selection asks for one of them.
[Collection("TarSandbox")]
public sealed class TarNfdNamesTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    // T-F579: what these tests pin is tar.exe's own handling; .NET reads tar and gzip first in production.
    private readonly TarSandboxedService _sut = new(new GroupPolicyOptions()) { InProcessReading = false };

    public void Dispose() => _temp.Dispose();

    [NfdIntegration]
    public async Task Extract_SelectionOfAnNfdEntry_ItsOwnFile()
    {
        (string nfc, string nfd) = Names();
        string archive = Write(nfdOnly: true, nfd, nfc);
        string dest = Path.Combine(_temp.Path, "out");

        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archive], DestinationFolder = dest, Mode = ExtractMode.SingleFolder, SelectedEntryPaths = [nfc],
        });

        result.Errors.Should().BeEmpty();
        File.ReadAllText(Path.Combine(dest, nfc)).Should().Be("nfd content");
        File.Exists(Path.Combine(dest, "plain.txt")).Should().BeFalse();
    }

    [NfdIntegration]
    public async Task Extract_FilterOverAnNfdEntry_EveryFile()
    {
        (string nfc, string nfd) = Names();
        string archive = Write(nfdOnly: true, nfd, nfc);
        string dest = Path.Combine(_temp.Path, "out");

        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archive], DestinationFolder = dest, Mode = ExtractMode.SingleFolder, EntryFilter = (_, _) => true,
        });

        result.Errors.Should().BeEmpty();
        File.ReadAllText(Path.Combine(dest, nfc)).Should().Be("nfd content");
        File.ReadAllText(Path.Combine(dest, "plain.txt")).Should().Be("plain");
    }

    [NfdIntegration]
    public async Task Test_FilterOverAnNfdEntry_Succeeds()
    {
        (string nfc, string nfd) = Names();
        string archive = Write(nfdOnly: true, nfd, nfc);

        ArchiveResult result = await _sut.TestAsync([archive], entryFilter: (path, _) => path != "plain.txt");

        result.Errors.Should().BeEmpty();
        result.Success.Should().BeTrue();
    }

    [NfdIntegration]
    public async Task Extract_SelectionOfANameStoredInBothForms_Refused()
    {
        (string nfc, string nfd) = Names();
        string archive = Write(nfdOnly: false, nfd, nfc);
        string dest = Path.Combine(_temp.Path, "out");

        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archive], DestinationFolder = dest, Mode = ExtractMode.SingleFolder, SelectedEntryPaths = [nfc],
        });

        result.Success.Should().BeFalse();
        (Directory.Exists(dest) ? Directory.GetFiles(dest, "*", SearchOption.AllDirectories) : []).Should().BeEmpty();
    }

    // T-F622: tar.exe writes both forms to one file. The first comes from the first-copy pass, which
    // names it in the machine's page; the second is numbered beside it, whatever the conflict rule.
    // A letter the page cannot hold refuses the archive whole, as for any name stored twice.
    [Integration]
    public async Task Extract_ANameStoredInBothForms_KeepsBothFiles_OrRefusesWhole()
    {
        foreach (string nfd in Letters)
        {
            string nfc = nfd.Normalize(NormalizationForm.FormC);
            bool reachable = InPage(nfc);
            foreach (ConflictBehavior onConflict in new[] { ConflictBehavior.Overwrite, ConflictBehavior.Skip })
            {
                string archive = WriteEntries($"both-{onConflict}.tar", (nfc, "nfc content"), (nfd, "nfd content"), ("plain.txt", "plain"));
                string dest = Path.Combine(_temp.Path, $"out-{Letters.IndexOf(nfd)}-{onConflict}");

                ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
                {
                    ArchivePaths = [archive], DestinationFolder = dest, Mode = ExtractMode.SingleFolder, OnConflict = onConflict,
                });

                if (!reachable)
                {
                    result.Success.Should().BeFalse(nfc);
                    (Directory.Exists(dest) ? Directory.GetFiles(dest, "*", SearchOption.AllDirectories) : []).Should().BeEmpty();
                    continue;
                }
                result.Errors.Should().BeEmpty(nfc);
                Tree(dest).Should().BeEquivalentTo(new Dictionary<string, string>
                {
                    [nfc] = "nfc content",
                    [Path.GetFileNameWithoutExtension(nfc) + " (1).txt"] = "nfd content",
                    ["plain.txt"] = "plain",
                }, nfc);
            }
        }
    }

    [NfdIntegration]
    public async Task Extract_FilterOverANameStoredInBothForms_KeepsBothFiles()
    {
        (string nfc, string nfd) = Names();
        string archive = Write(nfdOnly: false, nfd, nfc);
        string dest = Path.Combine(_temp.Path, "out");

        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archive], DestinationFolder = dest, Mode = ExtractMode.SingleFolder,
            EntryFilter = (path, _) => path != "plain.txt",
        });

        result.Errors.Should().BeEmpty();
        Tree(dest).Should().BeEquivalentTo(new Dictionary<string, string>
        {
            [nfc] = "nfc content",
            [Path.GetFileNameWithoutExtension(nfc) + " (1).txt"] = "nfd content",
        });
    }

    [NfdIntegration]
    public async Task Test_FilterOverANameStoredInBothForms_Succeeds()
    {
        (string nfc, string nfd) = Names();
        string archive = Write(nfdOnly: false, nfd, nfc);

        ArchiveResult result = await _sut.TestAsync([archive], entryFilter: (path, _) => path != "plain.txt");

        result.Errors.Should().BeEmpty();
        result.Success.Should().BeTrue();
    }

    // One form stored twice is one name stored twice (T-F171): the last copy replaces the first under
    // Overwrite, as before; the headers tell it from two forms.
    [NfdIntegration]
    public async Task Extract_ANameStoredTwiceInOneForm_TheLastReplacesTheFirst()
    {
        (string nfc, _) = Names();
        string archive = WriteEntries("twice.tar", (nfc, "first"), (nfc, "second"));
        string dest = Path.Combine(_temp.Path, "out");

        ArchiveResult result = await _sut.ExtractAsync(new ExtractOptions
        {
            ArchivePaths = [archive], DestinationFolder = dest, Mode = ExtractMode.SingleFolder, OnConflict = ConflictBehavior.Overwrite,
        });

        result.Errors.Should().BeEmpty();
        Tree(dest).Should().BeEquivalentTo(new Dictionary<string, string> { [nfc] = "second" });
    }

    private static readonly List<string> Letters = ["cafe" + (char)0x301 + ".txt", "ka" + (char)0x438 + (char)0x306 + ".txt"];

    private string WriteEntries(string fileName, params (string Name, string Content)[] entries)
    {
        string path = Path.Combine(_temp.Path, fileName);
        TarBuilder.WriteTar(path, [.. entries.SelectMany(e => new[]
        {
            TarBuilder.PaxPath(e.Name),
            new TarBuilder.Entry { Name = "x", Content = Encoding.ASCII.GetBytes(e.Content) },
        })]);
        return path;
    }

    private static Dictionary<string, string> Tree(string root) =>
        Directory.GetFiles(root, "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(root, f), File.ReadAllText);

    private static bool InPage(string name)
    {
        Encoding page = new TextBoundary(MachinePages.Current.Ansi).Strict;
        try
        {
            return page.GetString(page.GetBytes(name)) == name;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }

    private string Write(bool nfdOnly, string nfd, string nfc)
    {
        string path = Path.Combine(_temp.Path, nfdOnly ? "nfd.tar" : "both.tar");
        TarBuilder.WriteTar(path,
        [
            .. (nfdOnly
                ? (TarBuilder.Entry[])[]
                : [TarBuilder.PaxPath(nfc), new TarBuilder.Entry { Name = "nfc", Content = Encoding.ASCII.GetBytes("nfc content") }]),
            TarBuilder.PaxPath(nfd),
            new TarBuilder.Entry { Name = "nfd", Content = Encoding.ASCII.GetBytes("nfd content") },
            new TarBuilder.Entry { Name = "plain.txt", Content = Encoding.ASCII.GetBytes("plain") },
        ]);
        return path;
    }

    // A precomposed letter this machine's ANSI page holds: e-acute (1252, 1250, UTF-8), short i (1251).
    private static (string Nfc, string Nfd)? Pick()
    {
        Encoding page = new TextBoundary(MachinePages.Current.Ansi).Strict;
        foreach (string nfd in new[] { "cafe" + (char)0x301 + ".txt", "ka" + (char)0x438 + (char)0x306 + ".txt" })
        {
            string nfc = nfd.Normalize(NormalizationForm.FormC);
            try
            {
                if (page.GetString(page.GetBytes(nfc)) == nfc)
                    return (nfc, nfd);
            }
            catch (EncoderFallbackException)
            {
                // not in this page: try the next letter
            }
        }
        return null;
    }

    private static (string Nfc, string Nfd) Names() => Pick() ?? throw new InvalidOperationException("no letter; the attribute skips this test");

    private sealed class NfdIntegrationAttribute : FactAttribute
    {
        public NfdIntegrationAttribute()
        {
            Skip = new IntegrationAttribute().Skip;
            if (Skip is null && Pick() is null)
                Skip = $"system page {MachinePages.Current.Ansi} holds none of the precomposed letters";
        }
    }
}
