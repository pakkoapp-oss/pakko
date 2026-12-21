using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Archiver.Core.IntegrationTests;
using Archiver.Core.IO;
using Archiver.Core.Models;
using Archiver.Core.Services;
using Archiver.Core.Services.Sandbox;
using Archiver.OperationUi.Protocol;
using Archiver.Shell;
using FluentAssertions;

namespace Archiver.Shell.Tests;

/// <summary>
/// T-F639: several Explorer commands at once on the same files, archives and folder, each with its own window, whose
/// Pause, Resume and Cancel come in a random order. Real commands, engines, sessions and pipes; only the window is
/// played. A failure names its round: PAKKO_FUZZ_SEED and PAKKO_FUZZ_ONLY_ITERATION run the same operations and
/// presses again, though not at the same instant of the work.
/// </summary>
[Collection("StackedOperations")]
public sealed class StackedOperationsTests : IDisposable
{
    private const int DefaultRounds = 4;
    private const int SlowRounds = 40;
    private const int OperationsAtOnce = 5;
    private static readonly TimeSpan RoundLimit = TimeSpan.FromSeconds(45);

    private readonly CultureInfo _originalUiCulture = CultureInfo.CurrentUICulture;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "PakkoStackedOperationsTests", Guid.NewGuid().ToString("N"));
    private readonly PakkoServices _core;
    private int _pausesTaken;
    private int _cancelsTaken;

    public StackedOperationsTests()
    {
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
        var policy = new GroupPolicyOptions();
        _core = PakkoServices.Create(policy, new ZipArchiveService(policy),
            new TarSandboxedService(policy, new ArchiveintGate(policy, ArchiveHelperBuild.ExePath)));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        CultureInfo.CurrentUICulture = _originalUiCulture;
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { /* best-effort temp cleanup */ }
    }

    [Fact]
    public Task PauseResumeCancelInRandomOrder_OverSeveralOperationsAtOnce() => RunRoundsAsync(DefaultRounds);

    [Fact]
    [Trait("Category", "Slow")]
    public Task PauseResumeCancelInRandomOrder_OverSeveralOperationsAtOnce_ManyRounds() => RunRoundsAsync(SlowRounds);

    private async Task RunRoundsAsync(int defaultRounds)
    {
        int rounds = ReadInt("PAKKO_FUZZ_ITERATIONS") ?? defaultRounds;
        int seed = ReadInt("PAKKO_FUZZ_SEED") ?? 20261220;
        int? only = ReadInt("PAKKO_FUZZ_ONLY_ITERATION");
        Stage stage = await PrepareAsync();

        var failures = new List<string>();
        // To the first round that fails: an operation that never ended would hold its files in the next one too.
        for (int round = 0; round < rounds && failures.Count == 0; round++)
        {
            if (only is { } one && one != round)
                continue;
            var random = new Random(HashCode.Of(seed, round));
            List<Operation> operations =
            [
                .. Operation.DrawTwoIntoOneFolder(random, stage.Formats),
                .. Enumerable.Range(2, OperationsAtOnce - 2).Select(_ => Operation.Draw(random, stage.Formats)),
            ];
            foreach (string problem in await RunRoundAsync(stage, operations, round))
                failures.Add($"{problem}\n  in [{string.Join("; ", operations)}] (PAKKO_FUZZ_SEED={seed} PAKKO_FUZZ_ONLY_ITERATION={round})");
        }

        failures.Should().BeEmpty();
        if (only is null)
        {
            _pausesTaken.Should().BePositive("a press that always comes too early or too late checks nothing");
            _cancelsTaken.Should().BePositive("a press that always comes too early or too late checks nothing");
        }
    }

    private async Task<List<string>> RunRoundAsync(Stage stage, List<Operation> operations, int round)
    {
        string folder = Path.Combine(_root, "round" + round.ToString(CultureInfo.InvariantCulture));
        string source = Path.Combine(folder, "content");
        string inbox = Path.Combine(folder, "inbox");
        CopyFolder(stage.Source, source);
        Directory.CreateDirectory(inbox);
        foreach (string archive in stage.Archives.Values)
            File.Copy(archive, Path.Combine(inbox, Path.GetFileName(archive)));

        var problems = new List<string>();
        Outcome[] outcomes;
        try
        {
            outcomes = await Task.WhenAll(operations.Select(o => Task.Run(() => RunOperationAsync(o, stage, source, inbox)))).WaitAsync(RoundLimit);
        }
        catch (Exception ex)
        {
            problems.Add("did not end as it should: " + ex);
            return problems;
        }

        foreach ((Operation operation, Outcome outcome) in operations.Zip(outcomes))
        {
            if (outcome.Problem is { } problem)
                problems.Add($"{operation}: {problem}");
            if (!operation.Cancels && operation.Kind == OperationKind.Test && outcome.Result is null)
                problems.Add($"{operation}: ended without a result");
        }

        Check(CheckSources(source, stage), problems);
        Check(CheckLeftovers(folder), problems);
        Check(CheckExtracted(inbox, stage, operations), problems);
        Check(await CheckCreatedAsync(folder, stage, operations), problems);
        Directory.Delete(folder, recursive: true);
        return problems;
    }

    private static void Check(IEnumerable<string> found, List<string> problems) => problems.AddRange(found);

    private async Task<Outcome> RunOperationAsync(Operation operation, Stage stage, string source, string inbox)
    {
        using var window = new PressedWindow(operation);
        var fallback = new FakeOperationUi();
        // A window late on a busy runner is not what is checked here (HelperOperationUiTests checks it): past
        // ReadyTimeout the shell rightly goes on in its own window, which read as a lost one (CI, 2026-12-21).
        var ui = new HelperOperationUi(window, fallback) { StartDelay = operation.WindowDelay, CloseTimeout = RoundLimit, ReadyTimeout = RoundLimit };
        var commands = new ShellCommands(ui, new ShellServices
        {
            CreateExtractionRouterAsync = _core.CreateExtractionRouterAsync,
            CreateArchiveCreationRouter = () => _core.CreationRouter,
            CreateScanServiceAsync = () => throw new NotSupportedException(),
            CreateRecoveryService = () => _core.RecoveryService,
            LaunchApp = (_, _) => throw new NotSupportedException(),
        });
        string archive = Path.Combine(inbox, Path.GetFileName(stage.Archives[operation.Format]));

        await (operation.Kind switch
        {
            OperationKind.Create => commands.ArchiveAsync([source], operation.Format),
            OperationKind.Test => commands.TestAsync([archive]),
            OperationKind.ExtractHere => commands.ExtractHereAsync([archive]),
            OperationKind.ExtractFlat => commands.ExtractHereFlatAsync([archive]),
            _ => commands.ExtractFolderAsync([archive]),
        });
        Complete? complete = await window.EndedAsync();
        Interlocked.Add(ref _pausesTaken, window.PausesTaken);
        if (window.CancelledBeforeTheEnd)
            Interlocked.Increment(ref _cancelsTaken);

        string? problem = null;
        if (fallback.Sessions.Count > 0 || fallback.Messages.Count > 0)
            problem = "its window was lost: " + string.Join("; ", fallback.Messages.Select(m => m.Text));
        else if (complete?.Result is { Severity: not ResultSeverity.Information } shown)
            problem = $"ended with {shown.Severity}: {shown.Title}: {shown.Text}";
        return new Outcome(complete?.Result, problem);
    }

    // --- What has to hold after a round ---

    private static IEnumerable<string> CheckSources(string source, Stage stage)
    {
        foreach ((string relative, string hash) in stage.Files)
        {
            string path = Path.Combine(source, relative);
            string? now = null;
            try
            {
                using var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                now = Convert.ToHexString(SHA256.HashData(exclusive));
            }
            catch (IOException ex)
            {
                now = ex.Message;
            }
            if (now != hash)
                yield return $"the source {relative} is changed or held: {now}";
        }
        if (Directory.GetFiles(source, "*", SearchOption.AllDirectories).Length != stage.Files.Count)
            yield return "the source folder has other files than before";
    }

    private static IEnumerable<string> CheckLeftovers(string folder) =>
        Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories)
            .Where(e => Path.GetFileName(e).StartsWith(".pakko", StringComparison.OrdinalIgnoreCase))
            // A sandbox's own folder is under %TEMP%; a helper still running would hold it there.
            .Concat(Directory.EnumerateFileSystemEntries(Path.GetTempPath(), "*" + TempOwner.ProcessTag + "*"))
            .Select(e => "left behind: " + e);

    // Two operations may share a destination, so files are counted by content: each extraction puts every file there once.
    private static IEnumerable<string> CheckExtracted(string inbox, Stage stage, List<Operation> operations)
    {
        var archives = stage.Archives.Values.Select(a => Path.Combine(inbox, Path.GetFileName(a))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string[] extracted = [.. Directory.EnumerateFiles(inbox, "*", SearchOption.AllDirectories).Where(f => !archives.Contains(f))];
        List<Operation> extractions = [.. operations.Where(o => o.Kind is OperationKind.ExtractHere or OperationKind.ExtractFlat or OperationKind.ExtractFolder)];
        return CheckCopies(extracted, stage, extractions.Count(o => !o.Cancels), extractions.Count);
    }

    private static IEnumerable<string> CheckCopies(string[] files, Stage stage, int atLeast, int atMost)
    {
        ILookup<string, string> byContent = files.ToLookup(HashOf);
        foreach (IGrouping<string, string> other in byContent.Where(g => !stage.Files.ContainsValue(g.Key)))
            yield return $"not a file of the archive, or not whole: {string.Join(", ", other)}";
        int[] copies = [.. stage.Files.Values.Select(h => byContent[h].Count()).Distinct().Order()];
        if (copies.Length > 1)
            yield return $"part of the files only: between {copies[0]} and {copies[^1]} copies of each";
        if (copies[0] < atLeast || copies[^1] > atMost)
            yield return $"{copies[0]} to {copies[^1]} copies of each file, expected {atLeast} to {atMost}";
    }

    private async Task<List<string>> CheckCreatedAsync(string folder, Stage stage, List<Operation> operations)
    {
        var problems = new List<string>();
        foreach (ArchiveContainerFormat format in stage.Formats)
        {
            List<Operation> creations = [.. operations.Where(o => o.Kind == OperationKind.Create && o.Format == format)];
            string[] made = Directory.GetFiles(folder, "*" + Extension(format));
            int finished = creations.Count(o => !o.Cancels);
            if (made.Length < finished || made.Length > creations.Count)
                problems.Add($"{made.Length} archives {format}, expected {finished} to {creations.Count}");
            foreach (string archive in made)
            {
                string opened = Path.Combine(folder, "opened", Path.GetFileName(archive));
                ArchiveResult result = await (await _core.CreateExtractionRouterAsync()).ExtractAsync(new ExtractOptions
                {
                    ArchivePaths = [archive],
                    DestinationFolder = opened,
                    Mode = ExtractMode.SingleFolder,
                });
                problems.AddRange(result.Errors.Select(e => $"{Path.GetFileName(archive)}: {e.Message}"));
                string[] files = Directory.Exists(opened) ? Directory.GetFiles(opened, "*", SearchOption.AllDirectories) : [];
                problems.AddRange(CheckCopies(files, stage, 1, 1).Select(p => $"{Path.GetFileName(archive)}: {p}"));
            }
        }
        return problems;
    }

    // --- The files ---

    private async Task<Stage> PrepareAsync()
    {
        string source = Path.Combine(_root, "stage", "content");
        Directory.CreateDirectory(Path.Combine(source, "many"));
        var random = new Random(639);
        byte[] noise = new byte[5 * 1024 * 1024];
        random.NextBytes(noise);
        await File.WriteAllBytesAsync(Path.Combine(source, "noise.bin"), noise);
        await File.WriteAllTextAsync(Path.Combine(source, "text.txt"), string.Join('\n', Enumerable.Range(0, 200_000).Select(i => "line " + i * 7919 % 10_007)));
        for (int i = 0; i < 60; i++)
            await File.WriteAllTextAsync(Path.Combine(source, "many", $"f{i:D2}.txt"), new string((char)('a' + i % 26), 500 + i));

        List<ArchiveContainerFormat> formats = [ArchiveContainerFormat.Zip, ArchiveContainerFormat.TarGz];
        if (await _core.TarService.AskSevenZipWriterAsync() == true)
            formats.Add(ArchiveContainerFormat.SevenZip);
        var archives = new Dictionary<ArchiveContainerFormat, string>();
        foreach (ArchiveContainerFormat format in formats)
        {
            ArchiveResult made = await _core.CreationRouter.ArchiveAsync(new ArchiveOptions
            {
                SourcePaths = [source], DestinationFolder = Path.Combine(_root, "stage"), ArchiveName = "packed", Format = format,
            });
            made.Errors.Should().BeEmpty();
            archives[format] = made.CreatedFiles.Should().ContainSingle().Subject;
        }
        Dictionary<string, string> files = Directory.GetFiles(source, "*", SearchOption.AllDirectories).ToDictionary(f => Path.GetRelativePath(source, f), HashOf);
        return new Stage(source, formats, archives, files);
    }

    private static void CopyFolder(string from, string to)
    {
        foreach (string file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            string target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }

    private static string HashOf(string path)
    {
        using FileStream file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file));
    }

    private static string Extension(ArchiveContainerFormat format) => format switch
    {
        ArchiveContainerFormat.Zip => ".zip",
        ArchiveContainerFormat.TarGz => ".tar.gz",
        _ => ".7z",
    };

    private static int? ReadInt(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } raw ? int.Parse(raw, CultureInfo.InvariantCulture) : null;

    private sealed record Stage(
        string Source, IReadOnlyList<ArchiveContainerFormat> Formats,
        IReadOnlyDictionary<ArchiveContainerFormat, string> Archives, Dictionary<string, string> Files);

    private sealed record Outcome(ResultText? Result, string? Problem);

    private static class HashCode
    {
        // Not System.HashCode: its seed differs in every process, and a failure could not be run again.
        public static int Of(int seed, int round) => unchecked(seed * 397 ^ round * 7919);
    }

    private enum OperationKind { Create, Test, ExtractHere, ExtractFlat, ExtractFolder }

    private enum Press { Pause, Resume, Cancel }

    private sealed record Operation(OperationKind Kind, ArchiveContainerFormat Format, TimeSpan WindowDelay, IReadOnlyList<(int AfterMs, Press Press)> Presses)
    {
        public bool Cancels => Presses.Any(p => p.Press == Press.Cancel);

        public static Operation Draw(Random random, IReadOnlyList<ArchiveContainerFormat> formats)
        {
            var presses = new List<(int, Press)>();
            for (int left = random.Next(6); left > 0; left--)
                presses.Add((random.Next(60), random.Next(2) == 0 ? Press.Pause : Press.Resume));
            // Cancelled in whatever state the presses left it, or let go on to its end.
            presses.Add((random.Next(60), random.Next(2) == 0 ? Press.Cancel : Press.Resume));
            return new Operation(
                (OperationKind)random.Next(5), formats[random.Next(formats.Count)],
                random.Next(2) == 0 ? TimeSpan.Zero : TimeSpan.FromMilliseconds(40), presses);
        }

        /// <summary>Two extractions into one folder that both go on to the end, the second a moment after the first.</summary>
        public static IEnumerable<Operation> DrawTwoIntoOneFolder(Random random, IReadOnlyList<ArchiveContainerFormat> formats)
        {
            var kind = (OperationKind)random.Next((int)OperationKind.ExtractHere, (int)OperationKind.ExtractFolder + 1);
            return Enumerable.Range(0, 2).Select(_ =>
            {
                Operation drawn = Draw(random, formats);
                return drawn with { Kind = kind, Presses = [.. drawn.Presses.SkipLast(1), (random.Next(60), Press.Resume)] };
            });
        }

        public override string ToString()
        {
            var text = new StringBuilder($"{Kind} {Format}:");
            foreach ((int afterMs, Press press) in Presses)
                text.Append(CultureInfo.InvariantCulture, $" +{afterMs} {press}");
            return text.ToString();
        }
    }

    /// <summary>One operation's window: presses its buttons by the plan, answers every question, and closes when told the end.</summary>
    private sealed class PressedWindow(Operation operation) : IHelperLauncher, IDisposable
    {
        private readonly FakeHelper _helper = new() { ReadTimeout = RoundLimit };
        private Task<Complete?>? _running;
        private volatile bool _cancelSent;

        public int PausesTaken { get; private set; }

        public bool CancelledBeforeTheEnd { get; private set; }

        public HelperConnection Launch()
        {
            HelperConnection connection = _helper.Launch();
            _running = Task.Run(RunAsync);
            return connection;
        }

        /// <summary>The last message, or null when the operation ended before its window was due.</summary>
        public Task<Complete?> EndedAsync() => _running ?? Task.FromResult<Complete?>(null);

        private async Task<Complete?> RunAsync()
        {
            try
            {
                await _helper.SendReadyAsync();
            }
            catch (Exception e) when (e is ObjectDisposedException or IOException)
            {
                // T-F351: an operation with nothing to show that ends before its window is ready ends that window unasked.
                return null;
            }
            Task pressing = PressAsync();
            Complete? complete = null;
            while (complete is null && await _helper.ReadAsync() is { } message)
            {
                ProtocolMessage? answer = message switch
                {
                    AskConflict ask => new ConflictAnswer(ask.RequestId, ConflictChoice.Rename, ApplyToAll: ask.RequestId % 2 == 0),
                    AskConfirm ask => new ConfirmAnswer(ask.RequestId, true),
                    _ => null,
                };
                if (answer is not null)
                    await SendAsync(answer);
                if (message is PauseState { Paused: true })
                    PausesTaken++;
                complete = message as Complete;
            }
            CancelledBeforeTheEnd = _cancelSent;
            await SendAsync(new WindowClosed());
            await pressing;
            return complete;
        }

        private async Task PressAsync()
        {
            foreach ((int afterMs, Press press) in operation.Presses)
            {
                await Task.Delay(afterMs);
                _cancelSent |= press == Press.Cancel;
                await SendAsync(press == Press.Cancel ? new CancelRequested() : new PauseRequested(press == Press.Pause));
            }
        }

        private async Task SendAsync(ProtocolMessage message)
        {
            try
            {
                await _helper.SendAsync(message);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // The operation ended and took its window with it: a press that came too late.
            }
        }

        public void Dispose() => _helper.Dispose();
    }
}

/// <summary>Alone in its process: it looks for what its operations left under %TEMP%, and times them.</summary>
#pragma warning disable CA1711 // xUnit's own naming for a collection's marker class
[CollectionDefinition("StackedOperations", DisableParallelization = true)]
public sealed class StackedOperationsTestCollection
{
}
#pragma warning restore CA1711
