using System.IO.Compression;
using System.Reflection;
using System.Runtime.CompilerServices;
using Archiver.CLI;
using Archiver.Core.Interfaces;
using Archiver.Core.Models;
using Archiver.Core.Services;

// T-F406: whatever escapes the run is a defect; it ends as 7-Zip ends one (stderr, exit 2).
return await CliLastResort.RunAsync(RunCommandAsync, Console.Error).ConfigureAwait(false);

async Task<int> RunCommandAsync()
{
    // T-F51/T-F261: loaded once per invocation; every command gets its services from Core's one
    // factory built with it — Archiver.CLI has no DI container, same as Archiver.Shell.
    // pakko.exe only ships for Windows (tar.exe/AppContainer are already Windows-only throughout
    // this file) despite this project's plain net11.0 (not net11.0-windows) TargetFramework.
    #pragma warning disable CA1416
    var services = PakkoServices.Create(GroupPolicyService.Load());
    #pragma warning restore CA1416

    ParsedCliCommand command = CliArgumentParser.Parse(args);
    if (command.ConsoleCodePage is { } consoleCodePage)
        CliConsoleCharset.Apply(consoleCodePage);
    // T-F408: -bso/-bse, after -scc has set the writers' encoding.
    (TextWriter messages, TextWriter errors) = command.Output.Writers(Console.Out, Console.Error, command.WriteToStdout);
    Console.SetOut(messages);
    Console.SetError(errors);
    (command, string? nameError, bool cannotList) = ResolveNames(command);
    // T-F263: -si/-so staging left by a pakko that was killed (e.g. `x -so` plaintext) goes now.
    if (command.Type is CliCommandType.Extract or CliCommandType.Test or CliCommandType.List or CliCommandType.Archive)
        CliStreamStaging.SweepAbandoned();

    int exitCode = command.Type switch
    {
        CliCommandType.Help => RunHelp(),
        CliCommandType.Version => RunVersion(),
        CliCommandType.Invalid => RunInvalid(command),
        _ when nameError is not null && cannotList => RunCannotList(nameError),
        _ when nameError is not null => RunInvalid(command with { ErrorMessage = nameError }),
        _ when CliArchiveTypeExclusion.FirstUnknown(command.NameSwitches.ExcludedTypes) is { } unknownType => RejectUnknownArchiveType(unknownType),
        _ when command.PromptForPassword && Console.IsInputRedirected => RejectBarePasswordWithoutConsole(),
        _ when command.Type == CliCommandType.Archive && command.WriteToStdout && !Console.IsOutputRedirected => RejectArchiveToConsole(),
        CliCommandType.Extract => await RunExtractAsync(command, services).ConfigureAwait(false),
        CliCommandType.Test => await RunTestAsync(command, services).ConfigureAwait(false),
        CliCommandType.Info => await RunInfoAsync(services).ConfigureAwait(false),
        CliCommandType.Archive => await RunArchiveAsync(command, services).ConfigureAwait(false),
        CliCommandType.List => await RunListAsync(command, services).ConfigureAwait(false),
        CliCommandType.Hash => await RunHashAsync(command).ConfigureAwait(false),
        CliCommandType.Repair => await RunRepairAsync(command, services).ConfigureAwait(false),
        _ => 2,
    };

    // T-F403: a pakko started from the installed package leaves what tar.exe reads for the Explorer
    // menu when that snapshot is missing or stale; a standalone pakko has no package folder to write.
    if (command.Type is CliCommandType.Extract or CliCommandType.Test or CliCommandType.Info or CliCommandType.Archive
        or CliCommandType.List or CliCommandType.Repair)
    {
        // T-F450: the quick probe - a tar.exe that never answers never gets a snapshot, so the
        // patient one would hold up every run of these commands.
        await TarCapabilitySnapshot.RecordIfStaleAsync(services.Policy, services.TarService.DetectCapabilitiesAsync).ConfigureAwait(false);
    }
    await PrintTimeStatsIfAskedAsync(command).ConfigureAwait(false);
    return exitCode;
}

// T-F410: the archives on disk and the filter for the entries inside them, from the name switches;
// a list file that cannot be read or a wildcard that finds no archive is a command-line error; a
// folder the search cannot list is not (CannotList, T-F511).
static (ParsedCliCommand Command, string? Error, bool CannotList) ResolveNames(ParsedCliCommand command)
{
    if (command.Type is not (CliCommandType.Extract or CliCommandType.List or CliCommandType.Test))
        return (command, null, false);
    (IReadOnlyList<string> archives, string? archiveError, bool cannotList) = CliNameSelection.ResolveArchives(command, Directory.GetCurrentDirectory());
    if (archiveError is not null)
        return (command, archiveError, cannotList);
    (CliNameFilter? filter, string? filterError) = CliNameSelection.BuildEntryFilter(command);
    return (command with { ArchivePaths = archives, EntryFilter = filter }, filterError, false);
}

// T-F408: -bt, after the command, as 7-Zip's PrintStat.
static async Task PrintTimeStatsIfAskedAsync(ParsedCliCommand command)
{
    if (!command.Output.ShowTime)
        return;
    foreach (string line in CliTimeStats.ForCurrentProcess())
        await Console.Out.WriteLineAsync(line).ConfigureAwait(false);
}

static int RunHelp()
{
    Console.Out.WriteLine(CliHelpText.Text);
    return 0;
}

static int RunVersion()
{
    // T-F222: the informational version keeps the -dev suffix and the SDK-appended commit that
    // the 4-segment AssemblyVersion drops.
    string? informationalVersion = Assembly.GetExecutingAssembly()
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
    Console.Out.WriteLine(CliVersionText.WithPackage(
        CliVersionText.Format(informationalVersion), CliPackageIdentity.CurrentPackageFullName()));
    return 0;
}

static int RunInvalid(ParsedCliCommand command)
{
    Console.Error.WriteLine($"pakko: {command.ErrorMessage}");
    return 7;
}

// T-F511: a folder the archive search cannot list ends the run before any archive is opened, as
// 7-Zip's scan error does (ERROR: <reason>, exit 2).
static int RunCannotList(string message)
{
    Console.Error.WriteLine($"pakko: error: {message}");
    return 2;
}

// T-F410: 7-Zip's "Unsupported archive type" for a -stx type it does not know is exit 2, not 7.
static int RejectUnknownArchiveType(string type)
{
    Console.Error.WriteLine($"pakko: error: Unsupported archive type: -stx{type}");
    return 2;
}

// T-F410: -stx; an archive of an excluded type is reported and left out, the rest go on, and the
// run then ends with exit 2 at least, as 7-Zip's "Can't open as archive".
static IReadOnlyList<string> WithoutExcludedTypes(IReadOnlyList<string> archivePaths, ParsedCliCommand command, CliReportContext report, out bool anyRefused)
{
    (IReadOnlyList<string> kept, IReadOnlyList<string> refused) = CliArchiveTypeExclusion.Apply(archivePaths, command.NameSwitches.ExcludedTypes);
    foreach (string path in refused)
        Console.Error.WriteLine($"pakko: error: {report.DisplayName(path)}: Cannot open the file as archive");
    anyRefused = refused.Count > 0;
    return kept;
}

static int WithRefusedArchives(int exitCode, bool anyRefused) => anyRefused && exitCode is 0 or 1 ? 2 : exitCode;

// T-F193: the parser can't see whether stdin is a console, so this half of the bare -p rule lives here.
static int RejectBarePasswordWithoutConsole()
{
    Console.Error.WriteLine("pakko: a bare '-p' asks for the password on the console, but stdin is redirected — use -p<pwd>");
    return 7;
}

// T-F221 item 5: like 7-Zip, gzip and zstd — archive bytes would garble the terminal.
static int RejectArchiveToConsole()
{
    Console.Error.WriteLine("pakko: -so would write the archive's binary data to the terminal; redirect stdout to a file or a pipe");
    return 7;
}

// T-F221 item 4: an empty stdin is said as such, not as a corrupt archive under its temp name.
static int? RejectEmptyStdin(CliStagingFolder? stdinFolder)
{
    if (stdinFolder is null || new FileInfo(Path.Combine(stdinFolder.Path, CliStreamStaging.StdinFileName)).Length > 0)
        return null;
    Console.Error.WriteLine("pakko: error: stdin was empty, so there is no archive to read");
    return 2;
}

static string? StdinPathFor(CliStagingFolder? stdinFolder) =>
    stdinFolder is null ? null : Path.Combine(stdinFolder.Path, CliStreamStaging.StdinFileName);

// -------------------------------------------------------------------------
// x: extract with full paths. SingleFolder mode (not SeparateFolders — that's
// Archiver.Shell's --extract-folder behavior) matches real 7z 'x': every named
// archive's own internal structure goes straight into the destination, no
// synthetic per-archive wrapper folder. Without -o the destination is the
// current directory, as with 7z 'x' (T-F206).
// -------------------------------------------------------------------------
static string? StdinStagingNear(ParsedCliCommand command) =>
    command.WriteToStdout ? null : ResolveExtractDestination(command);

static async Task<int> RunExtractAsync(ParsedCliCommand command, PakkoServices services)
{
    // T-F160: cancelled by the conflict prompt's (Q)uit / end of input, or by Ctrl+C — either way a
    // clean Core cancellation (temp output removed) and exit code 255, 7-Zip's "user stopped".
    using var cancellation = CliCancellation.ListenToConsole();
    using var progress = CliProgress.For(command.Output, command.WriteToStdout, cancellation.Token);
    try
    {
        IExtractionRouter router = await services.CreateExtractionRouterAsync().ConfigureAwait(false);
        foreach (string policyWarning in CliDownloadMark.ExtractPolicyWarnings(command.ApplyDownloadMark, command.KeepDamagedFiles, services.Policy))
            await Console.Error.WriteLineAsync(policyWarning).ConfigureAwait(false);

        // T-F525: next to where the files go; -so's go to %TEMP% anyway.
        using CliStagingFolder? stdinFolder = await StageStdinIfRequestedAsync(
            command, cancellation.Token, near: StdinStagingNear(command)).ConfigureAwait(false);
        if (RejectEmptyStdin(stdinFolder) is { } emptyStdin)
            return emptyStdin;
        using CliStagingFolder? stdoutFolder = command.WriteToStdout ? CliStagingFolder.Create(CliStreamStaging.StdoutRoot) : null;
        string destination = stdoutFolder?.Path ?? ResolveExtractDestination(command);

        var report = new CliReportContext
        {
            StdinPath = StdinPathFor(stdinFolder),
            PasswordGiven = command.Password is not null || command.PromptForPassword,
            KeptExistingByDefault = command.OverwriteMode is null && !command.AssumeYes,
            KeptExistingByChoice = command.OverwriteMode == ConflictBehavior.Skip,
        };
        IReadOnlyList<string> archivePaths = WithoutExcludedTypes(ArchivePathsFor(command, stdinFolder), command, report, out bool anyRefused);
        // Only -stx empties it: the parser and ResolveArchives never hand over an empty list.
        if (archivePaths.Count == 0)
            return 2;
        var passed = new CliFilterCount();
        ExtractOptions options = BuildExtractOptions(command, archivePaths, destination, cancellation.Source, progress, report)
            with { EntryFilter = CountedFilter(command, passed) };

        ArchiveResult result = await router.ExtractAsync(options, progress, cancellation.Token).ConfigureAwait(false);
        progress?.Clear();
        if (cancellation.Token.IsCancellationRequested)
            return ReportUserStopped();
        return WithRefusedArchives(await FinishExtractAsync(command, result, passed, stdoutFolder, report, cancellation.Token).ConfigureAwait(false), anyRefused);
    }
    catch (OperationCanceledException) when (cancellation.Token.IsCancellationRequested)
    {
        progress?.Clear();
        return ReportUserStopped();
    }
}

// T-F410: "No files to process" when the filter let no entry through, and -so then streams nothing.
static async Task<int> FinishExtractAsync(
    ParsedCliCommand command, ArchiveResult result, CliFilterCount passed, CliStagingFolder? stdoutFolder,
    CliReportContext report, CancellationToken cancellationToken)
{
    if (await ReportNoFileToProcessAsync(command, result, passed).ConfigureAwait(false) && stdoutFolder is not null)
        return 0;
    return await ReportAndStreamAsync(result, stdoutFolder, report, cancellationToken).ConfigureAwait(false);
}

// T-F410: the command's name filter, counting what it lets through; null when nothing filters.
static Func<string, bool, bool>? CountedFilter(ParsedCliCommand command, CliFilterCount passed) =>
    command.EntryFilter is { } filter ? passed.Counting(filter.Includes) : null;

// T-F410: 7-Zip's ThereAreNoFiles, when a filter let no entry through (not when the entries that
// passed were all skipped at the conflict prompt). True when it was printed.
static async Task<bool> ReportNoFileToProcessAsync(ParsedCliCommand command, ArchiveResult result, CliFilterCount passed)
{
    if (command.EntryFilter is null || !passed.NothingPassedIn(result))
        return false;
    await Console.Out.WriteLineAsync("No files to process").ConfigureAwait(false);
    return true;
}

// T-F244 item 4: -si stages into a folder this run owns from the moment it exists, so a failed
// or cancelled copy leaves nothing in %TEMP%. Null when the archive is a path argument. T-F525: near
// an extraction's destination when given.
static async Task<CliStagingFolder?> StageStdinIfRequestedAsync(ParsedCliCommand command, CancellationToken cancellationToken, string? near = null)
{
    if (!command.ReadFromStdin)
        return null;
    await using Stream stdin = Console.OpenStandardInput();
    return await CliStreamStaging.StageStdinAsync(CliStreamStaging.StdinRoot, stdin, cancellationToken, near).ConfigureAwait(false);
}

static IReadOnlyList<string> ArchivePathsFor(ParsedCliCommand command, CliStagingFolder? stdinFolder) =>
    stdinFolder is null ? command.ArchivePaths : [Path.Combine(stdinFolder.Path, CliStreamStaging.StdinFileName)];

// T-F206: like `7z x`, no -o means the current directory, not the archive's own folder.
// T-F419 made -o "out2 " the folder "out2", as Windows reads it; with a folder "out2" there, the files
// went into it and -aoa overwrote its own. T-F512 (the user's decision, 2026-11-12): such a name goes
// to Core as typed, which refuses it, as `r -o` already was. A \\?\ path stays literal.
static string ResolveExtractDestination(ParsedCliCommand command)
{
    if (command.OutputDirectory is not { } output)
        return Directory.GetCurrentDirectory();
    return InputPaths.NameTrimmed(output) ? output : FullPathOrAsTyped(output);
}

// A path GetFullPath refuses goes on as typed: Core's entry check reports it (T-F406).
static string FullPathOrAsTyped(string path)
{
    try
    {
        return Path.GetFullPath(path);
    }
    catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
    {
        return path;
    }
}

static ExtractOptions BuildExtractOptions(
    ParsedCliCommand command, IReadOnlyList<string> archivePaths, string destination, CancellationTokenSource quit,
    CliProgress? progress, CliReportContext report)
{
    // T-F160: like real 7-Zip, ask on a conflict only when nothing else decided it (-ao/-y) and a
    // person can actually answer: stdin is a real console, not redirected and not -si's archive
    // bytes. Otherwise the pre-T-F160 non-interactive Skip stays (pinned by T-F179's test).
    bool askInteractively = command.OverwriteMode is null && !command.AssumeYes
        && !command.ReadFromStdin && !Console.IsInputRedirected;

    return new()
    {
        ArchivePaths = archivePaths,
        DestinationFolder = destination,
        Mode = ExtractMode.SingleFolder,
        OnConflict = ChooseExtractConflictBehavior(command, askInteractively),
        ResolveConflictAsync = askInteractively
            ? ClearingProgress<ConflictInfo, ConflictDecision>(progress, CliConflictPrompt.CreateResolver(ReadConflictAnswer, Console.Error.Write, quit).ResolveAsync)
            : null,
        ConfirmCompressionBombExtraction = command.AssumeYes ? (_ => Task.FromResult(true)) : null,
        ResolvePasswordAsync = BuildPasswordResolver(command, command.AssumeYes, progress, report),
        ApplyDownloadMark = command.ApplyDownloadMark ?? true,
        KeepDamagedFiles = command.KeepDamagedFiles,
        DuplicateRootName = command.DropRootNamedLikeOutput ? OutputFolderName(command.OutputDirectory) : null,
        OnItemExtracted = command.Output.LogLevel >= 1 ? NameExtractedItem(destination, progress) : null,
    };
}

// T-F411: -spe's root name - the last part of -o as typed, never resolved (7-Zip's
// SplitPathToParts_Smart: "-o." names ".", which no root folder has). No -o: nothing is dropped.
static string? OutputFolderName(string? outputDirectory)
{
    if (outputDirectory is null)
        return null;
    string trimmed = outputDirectory.TrimEnd('\\', '/');
    string name = trimmed[(trimmed.LastIndexOfAny(['\\', '/', ':']) + 1)..];
    return name.Length == 0 ? null : name;
}

// T-F408: -bb1 and up print 7-Zip's "- <name>" line (ExtractCallbackConsole.cpp, PrepareOperation)
// for each item, relative to the destination, a folder with a trailing '\'. Unlike 7-Zip the
// lines come after the archive's entries are in place, in the order they were moved in, and a
// renamed file (-aou) is named as written: Chocolatey records these names as installed files.
static Action<string> NameExtractedItem(string destination, CliProgress? progress) => path =>
{
    progress?.Clear();
    Console.Out.WriteLine("- " + Path.GetRelativePath(destination, path));
};

// A prompt starts on a clean line, not after the progress percentage.
static Func<T, Task<TResult>> ClearingProgress<T, TResult>(CliProgress? progress, Func<T, Task<TResult>> prompt)
{
    return value =>
    {
        progress?.Clear();
        return prompt(value);
    };
}

// -ao wins over -y when both are given; -y only needs to override the safe defaults, never set them.
static ConflictBehavior ChooseExtractConflictBehavior(ParsedCliCommand command, bool askInteractively)
{
    if (command.OverwriteMode is { } overwriteMode)
        return overwriteMode;
    if (command.AssumeYes)
        return ConflictBehavior.Overwrite;
    return askInteractively ? ConflictBehavior.Ask : ConflictBehavior.Skip;
}

// T-F160: key by key with TreatControlCAsInput, exactly like the password prompt below — a plain
// Console.ReadLine keeps blocking after a Ctrl+C that CancelKeyPress cancelled (confirmed on
// device), so Ctrl+C at the prompt has to arrive as a key (CliLineInput maps it to quit).
static string? ReadConflictAnswer()
{
    bool previousTreatControlCAsInput = Console.TreatControlCAsInput;
    Console.TreatControlCAsInput = true;
    try
    {
        string? answer = CliLineInput.Read(() => Console.ReadKey(intercept: true), EchoTypedChar, mask: false);
        Console.Error.WriteLine();
        return answer;
    }
    finally
    {
        Console.TreatControlCAsInput = previousTreatControlCAsInput;
    }
}

static void EchoTypedChar(char c) => Console.Error.Write(c == '\b' ? "\b \b" : c.ToString());

static int ReportUserStopped()
{
    Console.Error.WriteLine("pakko: operation stopped by user");
    return 255;
}

// -------------------------------------------------------------------------
// T-F191: -p{pwd} support for x/t. Three shapes, in order of precedence:
//   1. -p<pwd> given                  -> try it once; a second call (wrong password) reports a
//                                         specific "incorrect password" line before declining, so
//                                         the CLI-known fact "a password WAS supplied" isn't lost
//                                         in Core's generic "password-protected" message (Core's
//                                         PasswordResolver collapses never-wired/cancelled/
//                                         exhausted-attempts into the same null result — see
//                                         docs/DECISIONS.md's T-F191 entry).
//   2. no -p, stdin redirected or -y  -> no resolver at all, preserving the exact pre-T-F191
//                                         "password-protected and cannot be extracted/tested"
//                                         message (also covers -si, since stdin is already
//                                         consumed by the piped archive bytes in that case).
//   3. no -p, real interactive stdin  -> masked Console.ReadKey prompt, retried by Core's own
//                                         PasswordResolver up to its maxAttempts.
// -------------------------------------------------------------------------
// T-F193: a bare -p asks even under -y — the user explicitly requested a prompt. RejectBarePasswordWithoutConsole
// has already ruled out redirected stdin by the time this runs.
static Func<PasswordPromptInfo, Task<PasswordDecision>>? BuildPasswordResolver(
    ParsedCliCommand command, bool assumeYes, CliProgress? progress, CliReportContext report)
{
    if (command.Password is { } password)
        return ClearingProgress<PasswordPromptInfo, PasswordDecision>(progress, info => Task.FromResult(ResolveFixedPassword(info, password, report)));

    if (!command.PromptForPassword && (Console.IsInputRedirected || assumeYes))
        return null;

    return ClearingProgress<PasswordPromptInfo, PasswordDecision>(progress, info => Task.FromResult(PromptForPasswordInteractively(info, report)));
}

// T-F221 item 2: the wrong -p is reported here, once; Core's generic "password-protected" line for
// the same archive is then left out (CliReportContext.IsAlreadyReported).
static PasswordDecision ResolveFixedPassword(PasswordPromptInfo info, string password, CliReportContext report)
{
    if (info.AttemptNumber > 1)
    {
        Console.Error.WriteLine($"pakko: error: {report.DisplayArchiveName(info.ArchiveName)}: incorrect password (-p)");
        report.WrongPasswordArchives.Add(info.ArchiveName);
        return new PasswordDecision { Password = null };
    }
    return new PasswordDecision { Password = password };
}

static PasswordDecision PromptForPasswordInteractively(PasswordPromptInfo info, CliReportContext report)
{
    if (info.PreviousAttemptWasWrong)
        Console.Error.WriteLine("pakko: incorrect password, try again");

    Console.Error.Write($"Password for {report.DisplayArchiveName(info.ArchiveName)}: ");

    bool previousTreatControlCAsInput = Console.TreatControlCAsInput;
    Console.TreatControlCAsInput = true;
    try
    {
        string? password = CliPasswordPrompt.Read(() => Console.ReadKey(intercept: true), EchoMaskChar);
        Console.Error.WriteLine();
        return new PasswordDecision { Password = password };
    }
    finally
    {
        Console.TreatControlCAsInput = previousTreatControlCAsInput;
    }
}

static CliPasswordPrompt.NewPasswordResult PromptForNewPasswordInteractively()
{
    bool previousTreatControlCAsInput = Console.TreatControlCAsInput;
    Console.TreatControlCAsInput = true;
    try
    {
        return CliPasswordPrompt.ReadNewPassword(() => Console.ReadKey(intercept: true), Console.Error.Write, EchoMaskChar);
    }
    finally
    {
        Console.TreatControlCAsInput = previousTreatControlCAsInput;
    }
}

static void EchoMaskChar(char c) => Console.Error.Write(c == '\b' ? "\b \b" : "*");

// Shared by RunExtractAsync and RunArchiveAsync: report the result, then, for -so, stream the
// single staged output file to stdout once the operation has succeeded.
static async Task<int> ReportAndStreamAsync(
    ArchiveResult result, CliStagingFolder? stdoutFolder, CliReportContext report, CancellationToken cancellationToken)
{
    int code = ReportResult(result, report);
    if (stdoutFolder is null || code == 2)
        return code;

    string? streamError = await CliStreamStaging.StreamSingleFileToStdoutAsync(stdoutFolder.Path, cancellationToken).ConfigureAwait(false);
    if (streamError is null)
        return code;
    await Console.Error.WriteLineAsync($"pakko: error: {streamError}", CancellationToken.None).ConfigureAwait(false);
    return 2;
}

// -------------------------------------------------------------------------
// t: test integrity — ZIP only (ITarService has no Test method at all). T-F261: the router
// classifies (Group Policy included) and reports tar-family paths as skipped with the specific
// reason, never silently dropped, matching CLI.md's three-way rule. T-F275: each archive is also
// checked against a PAR2 set next to it (a tar-family one by the set alone), and a .par2 path
// checks the archive it protects; a staged stdin has no neighbours, so it is not looked at.
// -------------------------------------------------------------------------
static async Task<int> RunTestAsync(ParsedCliCommand command, PakkoServices services)
{
    using var cancellation = CliCancellation.ListenToConsole();
    // T-F295 item 1: declared outside the try, so a cancel clears the percentage first.
    using var progress = CliProgress.For(command.Output, command.WriteToStdout, cancellation.Token);
    try
    {
        using CliStagingFolder? stdinFolder = await StageStdinIfRequestedAsync(command, cancellation.Token).ConfigureAwait(false);
        if (RejectEmptyStdin(stdinFolder) is { } emptyStdin)
            return emptyStdin;
        var report = new CliReportContext
        {
            StdinPath = StdinPathFor(stdinFolder),
            PasswordGiven = command.Password is not null || command.PromptForPassword,
        };
        IReadOnlyList<string> archivePaths = WithoutExcludedTypes(ArchivePathsFor(command, stdinFolder), command, report, out bool anyRefused);
        // Only -stx empties it: the parser and ResolveArchives never hand over an empty list.
        if (archivePaths.Count == 0)
            return 2;
        IExtractionRouter router = await services.CreateExtractionRouterAsync().ConfigureAwait(false);
        var passed = new CliFilterCount();
        ArchiveResult result = await router.TestAsync(
            archivePaths,
            progress,
            resolvePasswordAsync: BuildPasswordResolver(command, command.AssumeYes, progress, report),
            verifyRecoveryData: stdinFolder is null,
            entryFilter: CountedFilter(command, passed),
            cancellationToken: cancellation.Token).ConfigureAwait(false);
        progress?.Clear();
        await ReportNoFileToProcessAsync(command, result, passed).ConfigureAwait(false);
        foreach (RecoveryCheck check in result.RecoveryChecks.Where(c => c.State == RecoveryState.Intact))
            await Console.Out.WriteLineAsync($"{report.DisplayName(check.ArchivePath)}: recovery data intact (blocks: {check.Blocks}, recovery blocks: {check.RecoveryBlocks})").ConfigureAwait(false);
        return WithRefusedArchives(ReportResult(result, report), anyRefused);
    }
    catch (OperationCanceledException) when (cancellation.Token.IsCancellationRequested)
    {
        progress?.Clear();
        return ReportUserStopped();
    }
}

// -------------------------------------------------------------------------
// r: repair from PAR2 recovery data (T-F275 step 4). Each damaged archive is rebuilt into a new
// file next to it, or in -o<dir>; the archive itself is only read. Exit code 0 when every archive
// was repaired or needed nothing, 1 for a warning, 2 when one could not be repaired.
// -------------------------------------------------------------------------
static async Task<int> RunRepairAsync(ParsedCliCommand command, PakkoServices services)
{
    using var cancellation = CliCancellation.ListenToConsole();
    using var progress = CliProgress.For(command.Output, command.WriteToStdout, cancellation.Token);
    try
    {
        var report = new CliReportContext();
        ArchiveResult result = await services.RecoveryService.RepairAsync(
            new RepairOptions { Paths = command.ArchivePaths, OutputDirectory = command.OutputDirectory },
            progress,
            cancellation.Token).ConfigureAwait(false);
        progress?.Clear();
        foreach (RecoveryCheck check in result.RecoveryChecks)
        {
            if (check.State == RecoveryState.Repaired)
                await Console.Out.WriteLineAsync($"{report.DisplayName(check.ArchivePath)}: repaired (rebuilt blocks: {check.DamagedBlocks} of {check.Blocks}): {check.RepairedPath}").ConfigureAwait(false);
            else if (check.State == RecoveryState.Intact)
                await Console.Out.WriteLineAsync($"{report.DisplayName(check.ArchivePath)}: nothing to repair, recovery data intact (blocks: {check.Blocks}, recovery blocks: {check.RecoveryBlocks})").ConfigureAwait(false);
        }
        return ReportResult(result, report);
    }
    catch (OperationCanceledException) when (cancellation.Token.IsCancellationRequested)
    {
        progress?.Clear();
        return ReportUserStopped();
    }
}

// -------------------------------------------------------------------------
// i: report supported formats/codecs on this system. T-F261: each line's status comes from
// Core's shared classifier (Group Policy, then the live TarCapabilities probe), not a table
// kept here. Under DisableTarExtraction the probe never runs.
// -------------------------------------------------------------------------
static async Task<int> RunInfoAsync(PakkoServices services)
{
    TarCapabilities capabilities = await services.GetTarCapabilitiesAsync().ConfigureAwait(false);
    GroupPolicyOptions policy = services.Policy;

    await Console.Out.WriteLineAsync("Pakko CLI — supported formats on this system:").ConfigureAwait(false);
    const string CreateExtractList = CliInfoText.CreateExtractList;
    await PrintFormatLineAsync("zip", "create, extract, test, list", ArchiveFormat.Zip).ConfigureAwait(false);
    // T-F403: a tar format reads and writes with the same codec, so the status (Core's one rule) covers both.
    await PrintFormatLineAsync("tar", CreateExtractList, ArchiveFormat.Tar).ConfigureAwait(false);
    await PrintFormatLineAsync("tar.gz", CreateExtractList, ArchiveFormat.GZip).ConfigureAwait(false);
    await PrintFormatLineAsync("tar.bz2", CreateExtractList, ArchiveFormat.Bz2).ConfigureAwait(false);
    await PrintFormatLineAsync("tar.xz", CreateExtractList, ArchiveFormat.Xz).ConfigureAwait(false);
    await PrintFormatLineAsync("tar.zst", CreateExtractList, ArchiveFormat.Zstd).ConfigureAwait(false);
    await PrintFormatLineAsync("tar.lzma", CreateExtractList, ArchiveFormat.Lzma).ConfigureAwait(false);
    // T-F342: whether this tar.exe writes 7z is found by running its writer once, and only where
    // policy lets tar.exe run for 7z at all.
    bool sevenZipWriter = !ArchiveFormatPolicy.IsBlockedByPolicy(ArchiveFormat.SevenZip, policy)
        && await services.TarService.CanCreateSevenZipAsync(CancellationToken.None).ConfigureAwait(false);
    await PrintFormatLineAsync("7z", CliInfoText.SevenZipActions(sevenZipWriter), ArchiveFormat.SevenZip).ConfigureAwait(false);
    if (sevenZipWriter && ArchiveFormatPolicy.GetTarCreationRefusalReason(ArchiveContainerFormat.SevenZip, SevenZipMethod.Copy, capabilities) is null)
        await Console.Out.WriteLineAsync(CliInfoText.SevenZipMethodsLine(ArchiveFormatPolicy.CreatableSevenZipMethods(capabilities))).ConfigureAwait(false);
    await PrintFormatLineAsync("rar", CliInfoText.ExtractList, ArchiveFormat.Rar).ConfigureAwait(false);
    // T-F442: read-only formats tar.exe opens, each by what this tar.exe reads.
    await PrintFormatLineAsync("iso", CliInfoText.ExtractList, ArchiveFormat.Iso).ConfigureAwait(false);
    await PrintFormatLineAsync("cab", CliInfoText.ExtractList, ArchiveFormat.Cab).ConfigureAwait(false);
    await PrintFormatLineAsync("cpio", CliInfoText.ExtractList, ArchiveFormat.Cpio).ConfigureAwait(false);
    await PrintFormatLineAsync("ar (.deb)", CliInfoText.ExtractList, ArchiveFormat.Ar).ConfigureAwait(false);
    await PrintFormatLineAsync("tar.Z", CliInfoText.ExtractList, ArchiveFormat.Compress).ConfigureAwait(false);
    await PrintFormatLineAsync("tar.lz", CliInfoText.ExtractList, ArchiveFormat.Lzip).ConfigureAwait(false);
    await Console.Out.WriteLineAsync().ConfigureAwait(false);
    await PrintBackendsAsync(services, capabilities).ConfigureAwait(false);
    return 0;

    Task PrintFormatLineAsync(string format, string capabilitiesText, ArchiveFormat archiveFormat)
    {
        string status;
        if (ArchiveFormatPolicy.IsBlockedByPolicy(archiveFormat, policy))
            status = "blocked by Group Policy";
        else if (ArchiveFormatPolicy.GetRefusalReason(archiveFormat, capabilities, policy) is null)
            status = "supported";
        else
            status = "not supported";
        return Console.Out.WriteLineAsync($"  {format,-9} {capabilitiesText,-27}  ({status})");
    }
}

// The last lines of `i`: tar.exe's version, and which backend reads and which creates tar-family
// archives in this process - the device's proof.
static async Task PrintBackendsAsync(PakkoServices services, TarCapabilities capabilities)
{
    string tarVersion = services.Policy.DisableTarExtraction ? "disabled by Group Policy" : $"version {capabilities.Version}";
    await Console.Out.WriteLineAsync($"tar.exe: C:\\Windows\\System32\\tar.exe ({tarVersion})").ConfigureAwait(false);
    // T-F470: the reader.
    if (services.GetTarReaderAsync() is { } reader)
        await Console.Out.WriteLineAsync((await reader.ConfigureAwait(false)).Describe()).ConfigureAwait(false);
    // T-F576: the writer - the helper wherever its writer's round trip passed, else tar.exe; T-F625:
    // .NET writes tar, tar.gz and tar.zst ahead of both; T-F624: and a tar.bz2 around the helper's bzip2.
    if (services.GetTarWriterIsHelperAsync() is { } writer)
    {
        string line = await writer.ConfigureAwait(false)
            ? "archive helper (tar, tar.gz and tar.zst: .NET; tar.bz2: .NET, its bzip2 in helper chunks)"
            : "tar.exe (tar, tar.gz and tar.zst: .NET)";
        await Console.Out.WriteLineAsync($"tar-family writer: {line}").ConfigureAwait(false);
    }
}

// -------------------------------------------------------------------------
// a: create a new archive. Always SingleArchive (7z 'a' packs every named source into one
// archive) — SeparateArchives has no 7z-'a'-shaped equivalent and stays out of scope.
// -------------------------------------------------------------------------
static async Task<int> RunArchiveAsync(ParsedCliCommand command, PakkoServices services)
{
    if (RejectUnusableEncryptionPassword(command) is { } commandLineError)
        return commandLineError;
    if (RejectMissingWorkingFolder(command) is { } workingFolderError)
        return workingFolderError;

    using var cancellation = CliCancellation.ListenToConsole();
    // T-F295 item 1: declared outside the try, so a cancel clears the percentage first. The
    // encryption password is asked before any work starts, so no percentage is on screen then.
    using var progress = CliProgress.For(command.Output, command.WriteToStdout, cancellation.Token);
    try
    {
        return await ArchiveResolvedSourcesAsync(command, services, progress, cancellation.Token).ConfigureAwait(false);
    }
    catch (OperationCanceledException) when (cancellation.Token.IsCancellationRequested)
    {
        progress?.Clear();
        return ReportUserStopped();
    }
}

static async Task<int> ArchiveResolvedSourcesAsync(
    ParsedCliCommand command, PakkoServices services, CliProgress? progress, CancellationToken cancellationToken)
{
    (CliArchiveSourceList? sources, CliNameFilter? excludes, int sourcesCode) = await ResolveArchiveSourcesAsync(command).ConfigureAwait(false);
    if (sources is null)
        return sourcesCode;
    if (RejectUnsafeDeletion(command, sources) is { } deletionError)
        return deletionError;
    CliSourceSnapshot? toDelete = SnapshotToDelete(command, sources);

    IArchiveCreationRouter router = services.CreationRouter;

    StrongBox<CliPasswordPrompt.NewPasswordResult?> prompt = new();
    ArchiveOptions options = BuildArchiveOptions(command, sources, ResolveArchiveDestination(command), prompt) with
    {
        EntryFilter = excludes is null ? null : excludes.Includes,
    };
    if (MemoryUseWarning(options) is { } memoryWarning)
        await Console.Error.WriteLineAsync(memoryWarning.AsMemory(), cancellationToken).ConfigureAwait(false);
    await using Stream? stdout = await OpenDirectStdoutAsync(command, router, options, cancellationToken).ConfigureAwait(false);
    using CliStagingFolder? stdoutFolder = StdoutStaging(command, stdout);
    if (stdoutFolder is not null)
        options = options with { DestinationFolder = stdoutFolder.Path };
    options = options with { OutputStream = stdout };

    ArchiveResult result = await router.ArchiveAsync(options, progress, cancellationToken).ConfigureAwait(false);
    progress?.Clear();
    int code = await ReportArchiveResultAsync(result, prompt.Value, sourcesCode, stdoutFolder, options, cancellationToken).ConfigureAwait(false);
    return toDelete is null ? code : await DeleteArchivedSourcesAsync(toDelete, result, code).ConfigureAwait(false);
}

// T-F411: -sdel deletes from what was there before archiving, never from what is there after.
static CliSourceSnapshot? SnapshotToDelete(ParsedCliCommand command, CliArchiveSourceList sources) =>
    command.DeleteSourcesAfter ? CliSourceSnapshot.Take(sources.Sources.Select(source => source.FullPath)) : null;

// T-F606: -so writes what Core makes in its own process straight to stdout; the rest is staged.
static async Task<Stream?> OpenDirectStdoutAsync(
    ParsedCliCommand command, IArchiveCreationRouter router, ArchiveOptions options, CancellationToken cancellationToken) =>
    command.WriteToStdout && await router.WritesToStreamAsync(options, cancellationToken).ConfigureAwait(false)
        ? CliStreamStaging.OpenStdout()
        : null;

static CliStagingFolder? StdoutStaging(ParsedCliCommand command, Stream? directStdout) =>
    command.WriteToStdout && directStdout is null ? CliStagingFolder.Create(CliStreamStaging.StdoutRoot) : null;

// T-F606: an archive was written - into a file, or whole into stdout.
static bool ArchiveWritten(ArchiveResult result) => result.CreatedFiles.Count > 0 || result.StreamedArchive;

// T-F411: -sdel on a volume root or the current folder (or one holding it) is a command-line
// error, found before anything is written.
static int? RejectUnsafeDeletion(ParsedCliCommand command, CliArchiveSourceList sources)
{
    if (!command.DeleteSourcesAfter
        || CliSourceDeleter.Refusal(sources.Sources.Select(source => source.FullPath), Environment.CurrentDirectory) is not { } refusal)
        return null;
    Console.Error.WriteLine($"pakko: error: {refusal}");
    return 7;
}

// T-F411: -sdel, once the archive is complete (written and, with -so, streamed): only the sources
// Core reports fully archived (T-F260), and of those only what did not change meanwhile.
static async Task<int> DeleteArchivedSourcesAsync(CliSourceSnapshot snapshot, ArchiveResult result, int code)
{
    if (code >= 2 || !ArchiveWritten(result))
    {
        await Console.Error.WriteLineAsync("pakko: warning: -sdel deleted nothing: the archive was not written in full").ConfigureAwait(false);
        return Math.Max(code, 1);
    }
    var completed = new HashSet<string>(result.FullyProcessedSources.Select(SourceKey.Of).OfType<string>(), StringComparer.Ordinal);
    CliDeleteOutcome outcome = snapshot.DeleteUnchanged(completed);
    var kept = new List<(string Path, string Reason)>();
    kept.AddRange(snapshot.SourcePaths.Where(source => !completed.Contains(source)).Select(source => (source, "not all of it went into the archive")));
    kept.AddRange(outcome.Kept.Select(path => (path, "it changed while it was being archived")));
    kept.AddRange(outcome.Links.Select(path => (path, "a link is never deleted")));
    kept.AddRange(outcome.Unlisted.Select(path => (path, "a folder in it could not be listed")));
    kept.AddRange(outcome.TrimmedNames.Select(path => (path, "its name or a name in it ends in a space or a dot, which Windows drops: extracting the archive cannot give it back")));
    foreach ((string path, string reason) in kept)
        await Console.Error.WriteLineAsync($"pakko: warning: -sdel kept {path}: {reason}").ConfigureAwait(false);
    foreach ((string path, string reason) in outcome.Failed)
        await Console.Error.WriteLineAsync($"pakko: error: -sdel could not delete {path}: {reason}").ConfigureAwait(false);
    if (outcome.Failed.Count > 0)
        return 2;
    return kept.Count > 0 ? Math.Max(code, 1) : code;
}

// The exit code of a finished 'a', after the prompt's outcome, the report and the streamed archive.
static async Task<int> ReportArchiveResultAsync(
    ArchiveResult result, CliPasswordPrompt.NewPasswordResult? promptResult, int sourcesCode,
    CliStagingFolder? stdoutFolder, ArchiveOptions options, CancellationToken ct)
{
    if (ReportNewPasswordPromptOutcome(promptResult) is { } promptExitCode)
        return promptExitCode;
    // T-F410: -x can leave out everything there was; Core then writes no archive and reports nothing.
    if (!ArchiveWritten(result) && result.Outcome == OperationOutcome.Completed)
        return await ReportNothingToArchiveAsync().ConfigureAwait(false);
    int code = Math.Max(sourcesCode, await ReportAndStreamAsync(result, stdoutFolder, new CliReportContext(), ct).ConfigureAwait(false));
    // T-F419: every source was a link, which is never archived - no archive, as with no source left.
    if (!ArchiveWritten(result) && result.Errors.Count == 0 && result.SkippedFiles.Count > 0
        && result.SkippedFiles.All(s => s.Text?.Code is MessageCode.LinkNotArchived or MessageCode.FolderLinkNotFollowed or MessageCode.ReparsePointNotArchived))
        return Math.Max(code, await ReportNothingToArchiveAsync().ConfigureAwait(false));
    // T-F411: Core's errors name the file; this says why nothing else was archived.
    if (options.StopOnUnreadableSource && !ArchiveWritten(result) && result.Errors.Count > 0)
        await Console.Error.WriteLineAsync("pakko: error: no archive written: -sse stops at a file that cannot be read", CancellationToken.None).ConfigureAwait(false);
    return stdoutFolder is null && options.OutputStream is null ? await ReportTakenNameAsync(code, options, result).ConfigureAwait(false) : code;
}

// T-F325: the archive is complete but not where the caller will look for it - exit 1.
static async Task<int> ReportTakenNameAsync(int code, ArchiveOptions options, ArchiveResult result)
{
    string requestedPath = Path.Combine(options.DestinationFolder, ArchiveNaming.SingleArchiveFileName(options));
    if (CliCreatedName.TakenLine(requestedPath, result.CreatedFiles, options.SourcePaths) is not { } nameTaken)
        return code;
    await Console.Error.WriteLineAsync(nameTaken).ConfigureAwait(false);
    return Math.Max(code, 1);
}

// T-F410/T-F414: the sources of 'a', or the exit code when there are none. A list file that cannot
// be read is a command-line error (7), as for x; a name that adds nothing is a warning (1), as in
// 7-Zip; with nothing left there is no archive (Pakko never writes an empty one), exit 2.
static async Task<(CliArchiveSourceList? Sources, CliNameFilter? Excludes, int Code)> ResolveArchiveSourcesAsync(ParsedCliCommand command)
{
    (IReadOnlyList<CliNameMask> includes, CliNameFilter? excludes, string? maskError) = CliNameSelection.BuildArchiveMasks(command);
    if (maskError is not null)
    {
        await Console.Error.WriteLineAsync($"pakko: error: {maskError}").ConfigureAwait(false);
        return (null, null, 7);
    }
    CliArchiveSourceList sources = CliArchiveSources.Resolve(
        includes, excludes, command.NameSwitches.CaseSensitive, Environment.CurrentDirectory, ArchiveFilePath(command));
    foreach (CliSourceProblem problem in sources.Problems)
        await Console.Error.WriteLineAsync($"pakko: warning: {problem.Name}: {problem.Reason}").ConfigureAwait(false);
    if (sources.Sources.Count == 0)
        return (null, null, await ReportNothingToArchiveAsync().ConfigureAwait(false));
    return (sources, excludes, sources.Problems.Count > 0 ? 1 : 0);
}

static async Task<int> ReportNothingToArchiveAsync()
{
    await Console.Error.WriteLineAsync("pakko: error: nothing to archive").ConfigureAwait(false);
    return 2;
}

// T-F411: 7-Zip fails 'a' when -w names a folder that is not there (exit 2, no archive).
static int? RejectMissingWorkingFolder(ParsedCliCommand command)
{
    if (command.WorkingFolder is not { Length: > 0 } folder || Directory.Exists(folder))
        return null;
    Console.Error.WriteLine($"pakko: error: -w: the working folder does not exist: {folder}");
    return 2;
}

// T-F193: a -p<pwd> Pakko cannot encrypt with is a command-line error, found before any work.
static int? RejectUnusableEncryptionPassword(ParsedCliCommand command)
{
    if (command.Password is not { } fixedPassword
        || CliPasswordPrompt.DescribeEncryptProblem(EncryptionPasswordRule.Check(fixedPassword)) is not { } problem)
        return null;
    Console.Error.WriteLine($"pakko: -p: {problem}");
    return 7;
}

static string ResolveArchiveDestination(ParsedCliCommand command)
{
    string? dir = Path.GetDirectoryName(command.ArchivePathArg!);
    return string.IsNullOrEmpty(dir) ? "." : dir;
}

static bool ArchiveNameHasExtension(ParsedCliCommand command) => command.ArchiveNameMode switch
{
    CliArchiveNameMode.Exact => true,
    CliArchiveNameMode.Always => false, // T-F411: -saa, "n.tar" becomes "n.tar.tar" as in 7-Zip
    _ => Path.GetFileName(command.ArchivePathArg!).Contains('.'), // T-F294: ".gz" too, as 7-Zip writes it
};

// T-F410: the file 'a' writes (before a clash renames it), so a mask never takes it as a source.
static string ArchiveFilePath(ParsedCliCommand command) =>
    ArchiveNameHasExtension(command) ? command.ArchivePathArg! : command.ArchivePathArg! + ArchiveNaming.GetExtension(command.ArchiveFormat);

// T-F221 item 6 (user decision 2026-09-28, 7-Zip's rule): a name with an extension is written
// exactly as typed ("-ttar x.gz" makes a tar named x.gz); a name without one gets the format's,
// unless -sae says to write it as typed; -saa adds the format's to any name (T-F411).
static ArchiveOptions BuildArchiveOptions(
    ParsedCliCommand command, CliArchiveSourceList sources, string destFolder, StrongBox<CliPasswordPrompt.NewPasswordResult?> prompt)
{
    string fileName = Path.GetFileName(command.ArchivePathArg!);
    bool hasExtension = ArchiveNameHasExtension(command);
    return new()
    {
        SourcePaths = [.. sources.Sources.Select(source => source.FullPath)],
        SourceNameParts = [.. sources.Sources.Select(source => source.NameParts)],
        DestinationFolder = destFolder,
        ArchiveName = hasExtension ? null : fileName,
        ExactFileName = hasExtension ? fileName : null,
        Mode = ArchiveMode.SingleArchive,
        OnConflict = command.AssumeYes ? ConflictBehavior.Overwrite : ConflictBehavior.Skip,
        CompressionLevel = command.CompressionLevel ?? CompressionLevel.Optimal,
        Format = command.ArchiveFormat,
        SevenZipMethod = command.SevenZipMethod ?? SevenZipMethod.Lzma2,
        ResolvePasswordAsync = BuildNewPasswordResolver(command, prompt),
        RecoveryPercent = command.RecoveryPercent,
        MaxThreads = command.MaxThreads,
        MemoryLimitBytes = MemoryUseBytes(command),
        SetArchiveTimeFromNewestEntry = command.SetArchiveTime,
        ReadFilesOpenForWriting = command.ReadFilesOpenForWriting,
        StopOnUnreadableSource = command.StopOnUnreadableSource,
        TestArchive = command.TestArchive,
    };
}

// T-F618: -mmemuse's size, its percent read against this machine's memory; 0 is Core's default.
static long MemoryUseBytes(ParsedCliCommand command) =>
    command.MemoryUsePercent > 0 ? Math.Max(1, MemoryBudget.PercentOfMemory(command.MemoryUsePercent)) : command.MemoryUseBytes;

// T-F618: a bound above the default is the user's choice, said once before the work starts; Core
// holds it to the machine's budget, and the line names what it holds it to.
static string? MemoryUseWarning(ArchiveOptions options)
{
    if (options.MemoryLimitBytes <= 0)
        return null;
    long held = MemoryBudget.CreationLimit(options.MemoryLimitBytes);
    return held > MemoryBudget.DefaultCreation
        ? $"pakko: warning: -mmemuse lets this archive take up to {held >> 20} MB of memory (Pakko's default is {MemoryBudget.DefaultCreation >> 20} MB); other programs may slow down"
        : null;
}

// The interactive prompt records its own outcome in `prompt`: that, never Core's English message,
// decides the report, since Core only sees a null password either way.
static Func<PasswordPromptInfo, Task<PasswordDecision>>? BuildNewPasswordResolver(
    ParsedCliCommand command, StrongBox<CliPasswordPrompt.NewPasswordResult?> prompt)
{
    if (command.Password is { } password)
        return _ => Task.FromResult(new PasswordDecision { Password = password });
    if (!command.PromptForPassword)
        return null;
    return _ =>
    {
        CliPasswordPrompt.NewPasswordResult result = PromptForNewPasswordInteractively();
        prompt.Value = result;
        return Task.FromResult(new PasswordDecision { Password = result.Password });
    };
}

static int? ReportNewPasswordPromptOutcome(CliPasswordPrompt.NewPasswordResult? promptResult)
{
    if (promptResult is { Cancelled: true })
        return ReportUserStopped();
    if (promptResult?.Error is not { } promptError)
        return null;
    Console.Error.WriteLine($"pakko: error: {promptError}");
    return 2;
}

// -------------------------------------------------------------------------
// l: list contents. IArchiveListingRouter takes one archive at a time; looped here for
// multiple archive paths, matching real 7z's own multi-archive 'l' behavior.
// -------------------------------------------------------------------------
static async Task<int> RunListAsync(ParsedCliCommand command, PakkoServices services)
{
    using var cancellation = CliCancellation.ListenToConsole();
    try
    {
        IArchiveListingRouter router = await services.CreateListingRouterAsync().ConfigureAwait(false);

        using CliStagingFolder? stdinFolder = await StageStdinIfRequestedAsync(command, cancellation.Token).ConfigureAwait(false);
        if (RejectEmptyStdin(stdinFolder) is { } emptyStdin)
            return emptyStdin;
        var report = new CliReportContext { StdinPath = StdinPathFor(stdinFolder) };
        IReadOnlyList<string> archivePaths = WithoutExcludedTypes(ArchivePathsFor(command, stdinFolder), command, report, out bool anyFailed);

        bool multiple = archivePaths.Count > 1;

        foreach (string archivePath in archivePaths)
        {
            bool header = !command.Output.DisableHeaders;
            var listing = new ListingLayout(multiple && header && !command.TechListing, header, command.TechListing);
            if (!await PrintArchiveListingAsync(archivePath, router, listing, command.EntryFilter, report, cancellation.Token).ConfigureAwait(false))
                anyFailed = true;
        }

        return anyFailed ? 2 : 0;
    }
    catch (OperationCanceledException) when (cancellation.Token.IsCancellationRequested)
    {
        return ReportUserStopped();
    }
}

// Prints one archive's listing (or its error) to stdout/stderr. Returns false on failure. -ba (T-F408)
// leaves the column header and the multi-archive lines out; -slt (T-F412) prints 7-Zip's blocks.
static async Task<bool> PrintArchiveListingAsync(
    string archivePath, IArchiveListingRouter router, ListingLayout layout, CliNameFilter? filter, CliReportContext report, CancellationToken cancellationToken)
{
    if (layout.Multiple)
        await Console.Out.WriteLineAsync($"# archive: {archivePath}", cancellationToken).ConfigureAwait(false);

    // T-F418: a name holds what the archive stores; 7-Zip's rule keeps it on one line.
    bool terminal = !Console.IsOutputRedirected;
    ArchiveFormat format = ArchiveFormatDetector.Detect(archivePath);
    string shownName = report.StdinPath is not null ? "(stdin)" : archivePath;
    Func<IReadOnlyList<string>>? header = layout.Header
        ? () => ListingHeader(archivePath, shownName, format, layout.Technical, terminal)
        : null;

    // T-F540: each row printed as the listing reads it, the header before the first; T-F410: the
    // names after the archive, -i and -x pick the rows, as 7-Zip's l.
    (ArchiveListSummary listed, long printed) = await CliListingPrinter.PrintAsync(
        onEntry => router.ListEntriesAsync(archivePath, onEntry, cancellationToken),
        header,
        entry => filter?.Includes(entry.Path, entry.IsDirectory) ?? true,
        entry => ListingRows(entry, layout.Technical, format, terminal),
        Console.Out).ConfigureAwait(false);
    if (!listed.Success)
    {
        // The rows already printed stay; the error follows them, as 7-Zip's.
        await Console.Error.WriteLineAsync($"pakko: error: {shownName}: {listed.ErrorMessage}", CancellationToken.None).ConfigureAwait(false);
        return false;
    }

    if (layout.Multiple)
        await Console.Out.WriteLineAsync($"# total: {printed} entries", cancellationToken).ConfigureAwait(false);

    return true;
}

// One entry's lines: -slt's block or l's row (split out of PrintArchiveListingAsync, S3776).
static IReadOnlyList<string> ListingRows(ArchiveEntryInfo entry, bool technical, ArchiveFormat format, bool terminal) =>
    technical
        ? CliTechListing.EntryBlock(entry, format, terminal)
        : [CliEntryFormatter.FormatRow(entry with { Path = CliTechListing.ForConsole(entry.Path, terminal) })];

// The column header, or -slt's archive block, made as its first row is printed (T-F540), after
// Core opened the archive: a missing or locked one is the listing's own localized error (T-F545).
static IReadOnlyList<string> ListingHeader(string archivePath, string shownName, ArchiveFormat format, bool technical, bool terminal) =>
    technical
        ? CliTechListing.ArchiveHeader(shownName, format, ArchiveLength(archivePath), terminal)
        : [CliEntryFormatter.Header];

// Null when the size cannot be read even after the listing read the archive: -slt leaves it out.
static long? ArchiveLength(string archivePath)
{
    try
    {
        return new FileInfo(archivePath).Length;
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        return null; // gone since the listing read it: the block says nothing it does not know
    }
}

// -------------------------------------------------------------------------
// h: hash arbitrary files/a single folder (T-F128/T-F09 follow-up) — real 7z 'h' hashes files on
// disk, unrelated to archive entries (CLI.md's original row description of this command predated
// T-F128 and was corrected alongside this). Maps directly onto FileHashService.ComputeAsync,
// exactly the same engine the Explorer context-menu "Хеш-суми" submenu uses.
//
// -si is a genuine single-pass stream here, unlike x/t/l's -si — CRC-32/SHA-256 need no seeking,
// so stdin is hashed directly via FileHashService.ComputeStreamDigestAsync with no intermediate
// temp file (contrast CliStreamStaging.StageStdinAsync, which x/t/l genuinely need because ZIP's
// central directory / tar.exe's pre-scan require a real seekable file).
// -------------------------------------------------------------------------
static async Task<int> RunHashAsync(ParsedCliCommand command)
{
    if (command.ReadFromStdin)
        return await RunHashStdinAsync(command.HashAlgorithm).ConfigureAwait(false);

    HashResult result = await FileHashService.ComputeAsync(command.SourcePaths, command.HashAlgorithm, progress: null, CancellationToken.None).ConfigureAwait(false);

    // T-F221 item 10: a folder's files are named relative to the folder's parent ("docs\sub\a.txt"),
    // the same names its "data and names" sum covers, not as absolute paths.
    string? folderParent = result.Folder is null ? null : Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(command.SourcePaths[0])));
    int errorCount = await PrintHashEntriesAsync(result.Entries, folderParent).ConfigureAwait(false);

    if (result.Folder is { } folder)
    {
        string label = command.HashAlgorithm == HashAlgorithmKind.Crc32 ? "CRC32" : "SHA256";
        await PrintHashFolderSummaryAsync(folder, label).ConfigureAwait(false);
    }

    if (errorCount == result.Entries.Count)
        return 2;
    return errorCount > 0 ? 1 : 0;
}

static async Task<int> RunHashStdinAsync(HashAlgorithmKind algorithm)
{
    await using Stream stdin = Console.OpenStandardInput();
    string hash = await FileHashService.ComputeStreamDigestAsync(stdin, algorithm, CancellationToken.None).ConfigureAwait(false);
    await Console.Out.WriteLineAsync($"{hash}  (stdin)").ConfigureAwait(false);
    return 0;
}

static async Task<int> PrintHashEntriesAsync(IReadOnlyList<HashEntry> entries, string? folderParent)
{
    int errorCount = 0;
    foreach (HashEntry entry in entries)
    {
        string name = folderParent is null ? entry.SourcePath : Path.GetRelativePath(folderParent, entry.SourcePath);
        if (entry.Error is not null)
        {
            await Console.Error.WriteLineAsync($"pakko: error: {name}: {entry.Error}").ConfigureAwait(false);
            errorCount++;
        }
        else
        {
            await Console.Out.WriteLineAsync($"{entry.Hash}  {name}").ConfigureAwait(false);
        }
    }
    return errorCount;
}

static async Task PrintHashFolderSummaryAsync(FolderHashSummary folder, string label)
{
    await Console.Out.WriteLineAsync().ConfigureAwait(false);
    await Console.Out.WriteLineAsync($"Files: {folder.FileCount}").ConfigureAwait(false);
    await Console.Out.WriteLineAsync($"{label} for data:           {folder.DataSum}").ConfigureAwait(false);
    await Console.Out.WriteLineAsync($"{label} for data and names: {folder.NamesSum}").ConfigureAwait(false);
}

// -------------------------------------------------------------------------
// Shared: prints errors/skipped files to stderr, maps ArchiveResult onto the exit-code table
// (0 clean success, 1 success with warnings, 2 operation failed).
// -------------------------------------------------------------------------
// T-F221 items 2-3: the way forward, not only what went wrong. T-F296: keyed on each cause code.
static void PrintHints(ArchiveResult result, CliReportContext report)
{
    IReadOnlyList<string> hints = CliHints.For(
        [.. result.Errors.Select(e => e.Text?.Code)],
        [.. result.SkippedFiles.Concat(result.KeptExistingFiles).Select(s => s.Text?.Code)],
        report.PasswordGiven, report.KeptExistingByDefault);
    foreach (string hint in hints)
        Console.Error.WriteLine(hint);
}

static int ReportResult(ArchiveResult result, CliReportContext report)
{
    foreach (ArchiveError error in result.Errors.Where(e => !report.IsAlreadyReported(e)))
        Console.Error.WriteLine($"pakko: error: {report.DisplayName(error.SourcePath)}: {error.Message}");
    // T-F313: a ZIP names the files it kept apart from its skips; pakko reports both alike.
    foreach (SkippedFile skipped in result.SkippedFiles.Concat(result.KeptExistingFiles))
    {
        string name = report.StdinPath is not null && skipped.Path == report.StdinPath ? "(stdin)" : skipped.Path;
        Console.Error.WriteLine($"pakko: skipped: {name}: {skipped.Reason}");
    }
    // T-F280: the operation did what was asked; the exit code is 1, as 7-Zip's for a warning.
    foreach (ArchiveWarning warning in result.Warnings)
        Console.Error.WriteLine($"pakko: warning: {report.DisplayName(warning.SourcePath)}: {warning.Message}");

    PrintHints(result, report);
    return CliExitCode.For(result, report.KeptExistingByChoice);
}
