using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using Archiver.Core.IntegrationTests;
using Archiver.Core.Interfaces;
using Archiver.Core.Models;
using Archiver.Core.Recovery;
using Archiver.Core.Services;
using Archiver.Core.Services.Sandbox;
using Archiver.OperationUi.Core;
using Archiver.OperationUi.Protocol;
using Archiver.Shell;
using FluentAssertions;

namespace Archiver.Shell.Tests;

/// <summary>
/// T-F642: every Explorer command that shows the operation window (plan, section A), run for real, joins the one shared
/// window where another operation's row already runs: its own row, its own kind of progress, Pause only where the
/// command has it, the end the table gives it, and the other row untouched. The window is its own row model and pipe
/// server (<see cref="FakeSharedWindow"/>); the command, its engine, session, launcher and pipe are the real ones.
/// </summary>
[Collection("StackedOperations")]
public sealed class SharedWindowCommandTests : IDisposable
{
    private const string Neighbour = "Neighbour";
    private const string Password = "secret-642";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private readonly CultureInfo _originalUiCulture = CultureInfo.CurrentUICulture;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "PakkoSharedWindowCommandTests", Guid.NewGuid().ToString("N"));
    private readonly string _pipe = "Pakko.Test.Commands." + Guid.NewGuid().ToString("N");
    private readonly string _mutex = @"Local\Pakko.Test.Commands." + Guid.NewGuid().ToString("N");
    private readonly PakkoServices _core;
    private readonly FakeSharedWindow _window;
    private readonly FakeOperationUi _win32 = new();
    private readonly FakeHelper _ownWindow = new() { FailToLaunch = true };
    private readonly List<IDisposable> _owned = [];
    private int _launchAppCalls;

    public SharedWindowCommandTests()
    {
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
        var policy = new GroupPolicyOptions();
        _core = PakkoServices.Create(policy, new ZipArchiveService(policy),
            new TarSandboxedService(policy, new ArchiveintGate(policy, ArchiveHelperBuild.ExePath)));
        Directory.CreateDirectory(_root);
        _window = FakeSharedWindow.Start(_pipe);
        _window.ShowAtOnce = true;
    }

    public void Dispose()
    {
        foreach (IDisposable item in _owned)
            item.Dispose();
        _window.Dispose();
        _ownWindow.Dispose();
        CultureInfo.CurrentUICulture = _originalUiCulture;
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { /* best-effort temp cleanup */ }
    }

    public enum Command
    {
        ExtractHere,
        ExtractFlat,
        ExtractFolder,
        ArchiveZip,
        ArchiveTarGz,
        ArchiveSevenZip,
        ArchiveTar,
        Test,
        RecoveryVerify,
        RecoveryRepair,
        HashCrc32,
        HashSha256,
        Scan,
    }

    public enum Ending
    {
        /// <summary>A clean end: the row goes without a result.</summary>
        Clean,

        /// <summary>Always a result, kept until Close.</summary>
        Result,

        /// <summary>Repair: a result, or a clean end when there was nothing to say.</summary>
        ResultOrClean,
    }

    // Plan, section A: the command, its kind of progress, whether it pauses, how it ends.
    public static TheoryData<Command, ProgressKind, bool, Ending> EveryCommand() => new()
    {
        { Command.ExtractHere, ProgressKind.Bytes, true, Ending.Clean },
        { Command.ExtractFlat, ProgressKind.Bytes, true, Ending.Clean },
        { Command.ExtractFolder, ProgressKind.Bytes, true, Ending.Clean },
        { Command.ArchiveZip, ProgressKind.Bytes, true, Ending.Clean },
        { Command.ArchiveTarGz, ProgressKind.Bytes, true, Ending.Clean },
        { Command.ArchiveSevenZip, ProgressKind.Bytes, true, Ending.Clean },
        { Command.ArchiveTar, ProgressKind.Bytes, true, Ending.Clean },
        { Command.Test, ProgressKind.Bytes, true, Ending.Result },
        { Command.RecoveryVerify, ProgressKind.Bytes, true, Ending.Result },
        { Command.RecoveryRepair, ProgressKind.Bytes, false, Ending.ResultOrClean },
        { Command.HashCrc32, ProgressKind.Bytes, false, Ending.Result },
        { Command.HashSha256, ProgressKind.Bytes, false, Ending.Result },
        { Command.Scan, ProgressKind.Percent, false, Ending.Result },
    };

    // --- Happy path: each action in the stack ---

    [Theory]
    [MemberData(nameof(EveryCommand))]
    public async Task EachCommand_JoinsTheStack_AsItsOwnRow_EndingAsTheTableSays(Command command, ProgressKind kind, bool pauses, Ending end)
    {
        int neighbour = await StartNeighbourAsync();
        Fixture fixture = MakeFixture(command);

        var run = Task.Run(() => RunAsync(command, fixture));
        int row = await RowOtherThanAsync(neighbour);
        ResultText? result = await CloseResultIfAnyAsync(row, run);
        await run.WaitAsync(Wait);

        Begin begin = Sent<Begin>(row).Single();
        begin.Kind.Should().Be(kind);
        begin.Title.Should().NotBe(Neighbour);
        (Sent<PauseState>(row).Any(p => p.Available)).Should().Be(pauses, "Pause is offered only where the command has it");
        switch (end)
        {
            case Ending.Clean:
                result.Should().BeNull();
                Sent<Complete>(row).Should().ContainSingle().Which.Result.Should().BeNull();
                break;
            case Ending.Result:
                result.Should().NotBeNull();
                result!.Severity.Should().Be(ResultSeverity.Information, result.Text);
                break;
        }
        _window.Locked(l => l.IsStacked).Should().BeTrue("the row showed beside the other one");
        NeighbourIsUntouched(neighbour);
        NoWin32Window();
        fixture.Check?.Invoke(result);
    }

    [Theory]
    [InlineData(Command.Test)]
    [InlineData(Command.ArchiveZip)]
    [InlineData(Command.HashSha256)]
    public async Task ACommandCancelledBeforeItsBegin_EndsWithoutAnyWindow(Command command)
    {
        _window.CancelOnConnect = true;

        await Task.Run(() => RunAsync(command, MakeFixture(command))).WaitAsync(Wait);

        NoWin32Window();
    }

    // --- The prompts, each in its own row ---

    // Extract here (an archive of one file lands beside it) and Extract here without a folder write where files may be.
    [Theory]
    [InlineData(Command.ExtractHere)]
    [InlineData(Command.ExtractFlat)]
    public async Task AConflict_IsAskedInItsOwnRow_AndAnsweredThere(Command command)
    {
        int neighbour = await StartNeighbourAsync();
        string archive = MakeZip(command == Command.ExtractHere ? "single.zip" : "a.zip", 1, files: command == Command.ExtractHere ? 1 : 3);
        string existing = Path.Combine(_root, "one.bin");
        File.WriteAllText(existing, "kept");

        var run = Task.Run(() => RunAsync(command, new Fixture([archive], _root)));
        int row = await RowOtherThanAsync(neighbour);
        await WithinAsync(() => _window.Locked(l => l.Row(row)?.Prompt is AskConflict));
        _window.Locked(l => l.Row(neighbour)!.Prompt).Should().BeNull();

        _window.Act(row, new RowAction.Conflict(ConflictChoice.Skip, ApplyToAll: true));
        await CloseResultIfAnyAsync(row, run);
        await run.WaitAsync(Wait);

        File.ReadAllText(existing).Should().Be("kept");
        NeighbourIsUntouched(neighbour);
        NoWin32Window();
    }

    // Extract to "name\" always takes a folder of its own (a free name), so it has no conflict to ask.
    [Fact]
    public async Task ExtractToAFolder_NeverConflicts_ItTakesAFreeFolder()
    {
        int neighbour = await StartNeighbourAsync();
        string archive = MakeZip("a.zip", 1);
        Directory.CreateDirectory(Path.Combine(_root, "a"));
        File.WriteAllText(Path.Combine(_root, "a", "one.bin"), "kept");

        var run = Task.Run(() => RunAsync(Command.ExtractFolder, new Fixture([archive], null)));
        int row = await RowOtherThanAsync(neighbour);
        await run.WaitAsync(Wait);

        Sent<Complete>(row).Should().ContainSingle().Which.Result.Should().BeNull();
        File.ReadAllText(Path.Combine(_root, "a", "one.bin")).Should().Be("kept");
        NoWin32Window();
    }

    [Theory]
    [InlineData(Command.ExtractHere)]
    [InlineData(Command.ExtractFlat)]
    [InlineData(Command.ExtractFolder)]
    [InlineData(Command.Test)]
    [InlineData(Command.RecoveryVerify)]
    public async Task APassword_IsAskedInItsOwnRow_AndTheAnswerGoesToItsCommand(Command command)
    {
        int neighbour = await StartNeighbourAsync();
        Fixture fixture = await MakeEncryptedFixtureAsync(command);

        var run = Task.Run(() => RunAsync(command, fixture));
        int row = await RowOtherThanAsync(neighbour);
        await WithinAsync(() => _window.Locked(l => l.Row(row)?.Prompt is AskPassword));
        _window.Locked(l => l.Row(neighbour)!.Prompt).Should().BeNull();

        _window.Act(row, new RowAction.Password(Password, ApplyToRemaining: false));
        ResultText? result = await CloseResultIfAnyAsync(row, run);
        await run.WaitAsync(Wait);

        if (result is not null)
            result.Severity.Should().Be(ResultSeverity.Information, result.Text);
        if (command is Command.ExtractHere or Command.ExtractFlat or Command.ExtractFolder)
            File.ReadAllText(Path.Combine(fixture.Destination!, "secret.txt")).Should().Be("S");
        NeighbourIsUntouched(neighbour);
        NoWin32Window();
    }

    [Fact]
    public async Task ThePasswordForScan_IsAskedInItsOwnRow()
    {
        int neighbour = await StartNeighbourAsync();
        Fixture fixture = await MakeEncryptedFixtureAsync(Command.Scan);
        bool asked = false;

        var run = Task.Run(() => RunAsync(Command.Scan, fixture, scanAsks: () => asked = true));
        int row = await RowOtherThanAsync(neighbour);
        await WithinAsync(() => _window.Locked(l => l.Row(row)?.Prompt is AskPassword));

        _window.Act(row, new RowAction.Password(Password, ApplyToRemaining: false));
        await CloseResultIfAnyAsync(row, run);
        await run.WaitAsync(Wait);

        asked.Should().BeTrue();
        NeighbourIsUntouched(neighbour);
        NoWin32Window();
    }

    [Theory]
    [InlineData(Command.ExtractHere)]
    [InlineData(Command.ExtractFlat)]
    [InlineData(Command.ExtractFolder)]
    public async Task ASuspectedBomb_IsAskedInItsOwnRow_NoExtractsNothing(Command command)
    {
        int neighbour = await StartNeighbourAsync();
        string bomb = MakeBombZip("bomb.zip");
        var fixture = new Fixture([bomb], Path.Combine(_root, command == Command.ExtractFolder ? "bomb" : ""));

        var run = Task.Run(() => RunAsync(command, fixture));
        int row = await RowOtherThanAsync(neighbour);
        await WithinAsync(() => _window.Locked(l => l.Row(row)?.Prompt is AskConfirm));

        _window.Act(row, new RowAction.Confirm(Yes: false));
        await CloseResultIfAnyAsync(row, run);
        await run.WaitAsync(Wait);

        File.Exists(Path.Combine(fixture.Destination!, "zeros.bin")).Should().BeFalse();
        NeighbourIsUntouched(neighbour);
        NoWin32Window();
    }

    // Two rows ask at once; each answer reaches the command that asked, by its own connection and request.
    [Fact]
    public async Task TwoRowsAskingAtOnce_EachAnswerGoesToItsOwnCommand()
    {
        string first = await MakeEncryptedZipAsync("first", "secret.txt", "1");
        string second = await MakeEncryptedZipAsync("second", "secret.txt", "2");

        var runFirst = Task.Run(() => RunAsync(Command.ExtractFolder, new Fixture([first], null)));
        int rowFirst = await RowOtherThanAsync();
        await WithinAsync(() => _window.Locked(l => l.Row(rowFirst)?.Prompt is AskPassword));
        var runSecond = Task.Run(() => RunAsync(Command.ExtractFolder, new Fixture([second], null)));
        int rowSecond = await RowOtherThanAsync(rowFirst);
        await WithinAsync(() => _window.Locked(l => l.Row(rowSecond)?.Prompt is AskPassword));

        _window.Act(rowSecond, new RowAction.Password(Password, ApplyToRemaining: false));
        await runSecond.WaitAsync(Wait);
        _window.Locked(l => l.Row(rowFirst)?.Prompt).Should().BeOfType<AskPassword>("only the second row was answered");
        _window.Act(rowFirst, new RowAction.Password(Password, ApplyToRemaining: false));
        await runFirst.WaitAsync(Wait);

        File.ReadAllText(Path.Combine(_root, "first", "secret.txt")).Should().Be("1");
        File.ReadAllText(Path.Combine(_root, "second", "secret.txt")).Should().Be("2");
        NoWin32Window();
    }

    // --- Variations ---

    [Fact]
    public async Task SeveralArchivesToExtract_OneRow_NamesEachArchive()
    {
        int neighbour = await StartNeighbourAsync();
        string[] archives = [MakeZip("one.zip", 1), MakeZip("two.zip", 2), MakeZip("three.zip", 3)];

        var run = Task.Run(() => RunAsync(Command.ExtractHere, new Fixture(archives, null)));
        int row = await RowOtherThanAsync(neighbour);
        await run.WaitAsync(Wait);

        Sent<Begin>(row).Should().ContainSingle();
        Sent<Item>(row).Select(i => (i.Index, i.Count)).Should().Equal((1, 3), (2, 3), (3, 3));
        _window.Locked(l => l.Row(neighbour)!.CancelLabel).Should().Be(WindowLabel(WindowStrings.Cancel), "the other row has one archive");
        NeighbourIsUntouched(neighbour);
        NoWin32Window();
    }

    // Test names the count in its title and gives one result for all of them.
    [Fact]
    public async Task SeveralArchivesToTest_OneRow_OneResult()
    {
        int neighbour = await StartNeighbourAsync();
        string[] archives = [MakeZip("one.zip", 1), MakeZip("two.zip", 2), MakeZip("three.zip", 3)];

        var run = Task.Run(() => RunAsync(Command.Test, new Fixture(archives, null)));
        int row = await RowOtherThanAsync(neighbour);
        ResultText? result = await CloseResultIfAnyAsync(row, run);
        await run.WaitAsync(Wait);

        Sent<Begin>(row).Should().ContainSingle().Which.Title.Should().Contain("3");
        result.Should().NotBeNull();
        result!.Severity.Should().Be(ResultSeverity.Information, result.Text);
        NeighbourIsUntouched(neighbour);
        NoWin32Window();
    }

    [Theory]
    [InlineData(Command.HashCrc32)]
    [InlineData(Command.HashSha256)]
    public async Task AHash_CopiesItsOwnRowsValue(Command command)
    {
        int neighbour = await StartNeighbourAsync();
        Fixture fixture = MakeFixture(command);
        string expected = command == Command.HashSha256
            ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(fixture.Paths[0])))
            : Crc32Hex(File.ReadAllBytes(fixture.Paths[0]));

        var run = Task.Run(() => RunAsync(command, fixture));
        int row = await RowOtherThanAsync(neighbour);
        await WithinAsync(() => _window.Locked(l => l.Row(row)?.Phase == WindowPhase.Result));

        _window.Locked(l => l.Row(row)!.CopyText).Should().ContainEquivalentOf(expected);
        _window.Locked(l => l.Row(neighbour)!.CopyText).Should().BeNull();
        _window.Act(row, new RowAction.Close());
        await run.WaitAsync(Wait);
    }

    [Fact]
    public async Task OpenInPakko_MakesNoRow()
    {
        int neighbour = await StartNeighbourAsync();
        int connections = _window.Connections;

        await Task.Run(() => Commands().OpenUi(LaunchOperation.Browse, [MakeZip("open.zip", 4)]));

        _launchAppCalls.Should().Be(1);
        _window.Connections.Should().Be(connections);
        NeighbourIsUntouched(neighbour);
    }

    [Fact]
    public async Task CancelInItsRow_CancelsOnlyThatCommand()
    {
        int neighbour = await StartNeighbourAsync();
        string big = MakeZip("big.zip", 5, files: 40);

        var run = Task.Run(() => RunAsync(Command.ExtractHere, new Fixture([big], Path.Combine(_root, "big"))));
        int row = await RowOtherThanAsync(neighbour);
        _window.Act(row, new RowAction.Close());
        await run.WaitAsync(Wait);

        Sent<CancelRequested>(neighbour).Should().BeEmpty();
        _window.Locked(l => l.Row(neighbour)!.Phase).Should().Be(WindowPhase.Running);
        NoWin32Window();
    }

    // --- Helpers ---

    private sealed record Fixture(IReadOnlyList<string> Paths, string? Destination, Action<ResultText?>? Check = null);

    private ShellCommands Commands(Action? scanAsks = null) => new(
        new HelperOperationUi(Launcher(), _win32) { StartDelay = TimeSpan.Zero, ReadyTimeout = Wait, CloseTimeout = Wait },
        new ShellServices
        {
            CreateExtractionRouterAsync = _core.CreateExtractionRouterAsync,
            CreateArchiveCreationRouter = () => _core.CreationRouter,
            CreateScanServiceAsync = () => Task.FromResult<IAntivirusScanService>(new CleanScan(scanAsks)),
            CreateRecoveryService = () => _core.RecoveryService,
            LaunchApp = (_, _) =>
            {
                Interlocked.Increment(ref _launchAppCalls);
                return AppLaunchResult.Launched;
            },
        });

    private SharedWindowLauncher Launcher() =>
        new(_pipe, _mutex, () => throw new InvalidOperationException("The window runs already."), _ => true, _ownWindow);

    private Task RunAsync(Command command, Fixture fixture, Action? scanAsks = null)
    {
        ShellCommands commands = Commands(scanAsks);
        IReadOnlyList<string> paths = fixture.Paths;
        return command switch
        {
            Command.ExtractHere => commands.ExtractHereAsync(paths),
            Command.ExtractFlat => commands.ExtractHereFlatAsync(paths),
            Command.ExtractFolder => commands.ExtractFolderAsync(paths),
            Command.ArchiveZip => commands.ArchiveAsync(paths, ArchiveContainerFormat.Zip),
            Command.ArchiveTarGz => commands.ArchiveAsync(paths, ArchiveContainerFormat.TarGz),
            Command.ArchiveSevenZip => commands.ArchiveAsync(paths, ArchiveContainerFormat.SevenZip),
            Command.ArchiveTar => commands.ArchiveAsync(paths, ArchiveContainerFormat.Tar),
            Command.Test => commands.TestAsync(paths),
            Command.RecoveryVerify => commands.VerifyRecoveryAsync(paths),
            Command.RecoveryRepair => commands.RepairRecoveryAsync(paths),
            Command.HashCrc32 => commands.HashAsync(paths, HashAlgorithmKind.Crc32),
            Command.HashSha256 => commands.HashAsync(paths, HashAlgorithmKind.Sha256),
            Command.Scan => commands.ScanAsync(paths),
            _ => throw new ArgumentOutOfRangeException(nameof(command), command, null),
        };
    }

    // Another Explorer command's row, already running and shown when the one under test comes.
    private async Task<int> StartNeighbourAsync()
    {
        HelperConnection connection = Launcher().Launch();
        _owned.Add(connection);
        var writer = new MessageWriter(connection.ToHelper);
        _owned.Add(writer);
        await writer.WriteAsync(OperationWindowText.CreateHello(), CancellationToken.None);
        await writer.WriteAsync(new Begin(Neighbour, ProgressKind.Bytes), CancellationToken.None);
        await writer.WriteAsync(new OperationUi.Protocol.Progress(40, "a.bin", "40%"), CancellationToken.None);
        int id = 0;
        await WithinAsync(() =>
        {
            id = _window.Received.FirstOrDefault(r => r.Message is Begin { Title: Neighbour }).Id;
            return id != 0 && _window.Locked(l => l.Row(id)?.IsVisible == true && l.Row(id)!.Percent == 40);
        });
        return id;
    }

    private void NeighbourIsUntouched(int neighbour)
    {
        OperationWindowModel row = _window.Locked(l => l.Row(neighbour))!;
        row.Phase.Should().Be(WindowPhase.Running);
        row.Title.Should().Be(Neighbour);
        row.Percent.Should().Be(40);
        row.Prompt.Should().BeNull();
        row.IsPaused.Should().BeFalse();
    }

    private void NoWin32Window()
    {
        _win32.Sessions.Should().BeEmpty("every window of the command was its row in the shared window");
        _win32.Messages.Should().BeEmpty();
    }

    private async Task<int> RowOtherThanAsync(params int[] others)
    {
        int id = 0;
        await WithinAsync(() =>
        {
            id = _window.Received.FirstOrDefault(r => r.Message is Begin && !others.Contains(r.Id)).Id;
            return id != 0;
        });
        return id;
    }

    // A command that ends with a result waits until it is closed; one that ends clean does not.
    private async Task<ResultText?> CloseResultIfAnyAsync(int row, Task run)
    {
        ResultText? result = null;
        await WithinAsync(() =>
        {
            result = _window.Locked(l => l.Row(row)?.Phase == WindowPhase.Result ? l.Row(row)!.Result : null);
            return result is not null || run.IsCompleted;
        });
        if (result is not null)
            _window.Act(row, new RowAction.Close());
        return result;
    }

    private IEnumerable<T> Sent<T>(int row) where T : ProtocolMessage =>
        _window.Received.Where(r => r.Id == row).Select(r => r.Message).OfType<T>();

    private static string WindowLabel(string key) => OperationWindowText.CreateHello().Strings[key];

    private static async Task WithinAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(Wait);
        while (!condition())
            await Task.Delay(10, timeout.Token);
    }

    private Fixture MakeFixture(Command command)
    {
        switch (command)
        {
            case Command.ExtractHere:
            case Command.ExtractFolder:
                return new Fixture([MakeZip("a.zip", 1)], Path.Combine(_root, "a"));
            case Command.ExtractFlat:
                return new Fixture([MakeZip("a.zip", 1)], _root);
            case Command.ArchiveZip or Command.ArchiveTarGz or Command.ArchiveSevenZip or Command.ArchiveTar:
                string source = MakeFolder("content", 1);
                string archive = Path.Combine(_root, "content" + command switch
                {
                    Command.ArchiveZip => ".zip",
                    Command.ArchiveTarGz => ".tar.gz",
                    Command.ArchiveSevenZip => ".7z",
                    _ => ".tar",
                });
                return new Fixture([source], _root, _ => File.Exists(archive).Should().BeTrue(archive));
            case Command.RecoveryVerify or Command.RecoveryRepair:
                string zip = MakeZip("protected.zip", 1);
                Par2Creator.Create(zip, Par2Creator.ChooseParameters(new FileInfo(zip).Length, 5)!.Value, null, CancellationToken.None);
                return new Fixture([zip], null);
            default:
                return new Fixture([MakeZip("a.zip", 1)], null);
        }
    }

    private async Task<Fixture> MakeEncryptedFixtureAsync(Command command)
    {
        string zip = await MakeEncryptedZipAsync("locked", "secret.txt", "S");
        if (command == Command.RecoveryVerify)
            Par2Creator.Create(zip, Par2Creator.ChooseParameters(new FileInfo(zip).Length, 5)!.Value, null, CancellationToken.None);
        // An archive of one file: Extract here puts it beside the archive, as without a folder.
        return new Fixture([zip], command == Command.ExtractFolder ? Path.Combine(_root, "locked") : _root);
    }

    // Three files of noise: big enough that the engines report progress, and Pause with it.
    private string MakeZip(string name, int seed, int files = 3)
    {
        string path = Path.Combine(_root, name);
        using ZipArchive archive = ZipFile.Open(path, ZipArchiveMode.Create);
        string[] names = ["one.bin", "two.bin", "three.bin"];
        for (int i = 0; i < files; i++)
        {
            using Stream entry = archive.CreateEntry(i < names.Length ? names[i] : $"file{i}.bin", CompressionLevel.NoCompression).Open();
            entry.Write(Noise(1024 * 1024, seed * 100 + i));
        }
        return path;
    }

    private string MakeFolder(string name, int seed)
    {
        string folder = Path.Combine(_root, name);
        Directory.CreateDirectory(folder);
        for (int i = 0; i < 3; i++)
            File.WriteAllBytes(Path.Combine(folder, $"file{i}.bin"), Noise(1024 * 1024, seed * 100 + i));
        return folder;
    }

    // 50 MB of zeros deflates past the 1000:1 ratio that triggers the compression-bomb check (T-F94).
    private string MakeBombZip(string name)
    {
        string path = Path.Combine(_root, name);
        using ZipArchive archive = ZipFile.Open(path, ZipArchiveMode.Create);
        using Stream stream = archive.CreateEntry("zeros.bin", CompressionLevel.SmallestSize).Open();
        byte[] block = new byte[1024 * 1024];
        for (int i = 0; i < 50; i++)
            stream.Write(block);
        return path;
    }

    private async Task<string> MakeEncryptedZipAsync(string archiveName, string entryName, string content)
    {
        string source = Path.Combine(_root, "src-" + archiveName);
        Directory.CreateDirectory(source);
        string file = Path.Combine(source, entryName);
        await File.WriteAllTextAsync(file, content);
        ArchiveResult result = await new ZipArchiveService(new GroupPolicyOptions()).ArchiveAsync(new ArchiveOptions
        {
            SourcePaths = [file],
            DestinationFolder = _root,
            ArchiveName = archiveName,
            ResolvePasswordAsync = _ => Task.FromResult(new PasswordDecision { Password = Password }),
        });
        result.Success.Should().BeTrue();
        Directory.Delete(source, recursive: true);
        return Path.Combine(_root, archiveName + ".zip");
    }

    private static byte[] Noise(int length, int seed)
    {
        byte[] bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static string Crc32Hex(byte[] data)
    {
        using var stream = new MemoryStream(data);
        return Archiver.Core.IO.Crc32.Compute(stream).ToString("X8", CultureInfo.InvariantCulture);
    }

    // AMSI is not what is tested here: a scan that reports and finds the archive clean, asking its password once.
    private sealed class CleanScan(Action? asked) : IAntivirusScanService
    {
        public async Task<ThreatScanResult> ScanAsync(AntivirusScanOptions options, IProgress<ProgressReport>? progress = null,
            CancellationToken cancellationToken = default)
        {
            progress?.Report(new ProgressReport { Percent = 50 });
            if (asked is not null && options.ResolvePasswordAsync is { } resolve)
            {
                asked();
                await resolve(new PasswordPromptInfo { ArchiveName = Path.GetFileName(options.ArchivePaths[0]), Purpose = PasswordPurpose.Decrypt });
            }
            return new ThreatScanResult { OverallVerdict = ThreatVerdict.Clean, CleanEntries = 3 };
        }
    }
}
