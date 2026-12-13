using Archiver.App.Core;
using Archiver.App.Services;
using Archiver.App.ViewModels;
using Archiver.Core.Interfaces;
using Archiver.Core.Models;
using Archiver.Core.Services;
using Archiver.Core.Services.Sandbox;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Windows.Storage;

namespace Archiver.App;

public partial class App : Application
{
    public static IServiceProvider Services { get; private set; } = null!;

    private MainWindow? _window;

    public App()
    {
        InitializeComponent();
        // T-F406: the last line of defence, before anything else can throw.
        UnhandledException += (_, e) =>
        {
            e.Handled = true;
            ReportUnexpected(e.Exception, "Unhandled exception");
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            e.SetObserved();
            ReportUnexpected(e.Exception, "Unobserved task exception");
        };
        Services = ConfigureServices();
    }

    // T-F470: the backend line in the log is the device's proof of which reader this package uses.
    private static async Task LogTarReaderAsync(IServiceProvider services)
    {
        ArchiveintDecision decision = await services.GetRequiredService<ArchiveintGate>().DecideAsync().ConfigureAwait(false);
        services.GetRequiredService<ILogService>().Info(decision.Describe());
    }

    /// <summary>
    /// T-F406: an exception nothing else caught. Core reports failures in its results and the
    /// ViewModel catches around each operation, so this is a defect: it is logged and shown, and the
    /// App keeps running — the user's list and choices stay on screen, and closing is theirs to do.
    /// The dialog is best-effort: there is no window to show it in before the first one opens, and
    /// a dialog may already be open.
    /// </summary>
    internal static void ReportUnexpected(Exception exception, string where)
    {
        ILogService? log = Services?.GetService<ILogService>();
        log?.Error(where, exception);
        IDialogService? dialogs = Services?.GetService<IDialogService>();
        if (dialogs is null)
            return;
        _ = ShowUnexpectedAsync(dialogs, log, exception);
    }

    private static async Task ShowUnexpectedAsync(IDialogService dialogs, ILogService? log, Exception exception)
    {
        try
        {
            var res = Windows.ApplicationModel.Resources.ResourceLoader.GetForViewIndependentUse();
            await dialogs.ShowErrorAsync(res.GetString("DialogErrorTitle"), $"{exception.GetType().Name}: {exception.Message}");
        }
        catch (Exception ex)
        {
            // Best-effort: no window yet, or a dialog already open. The log has the first exception.
            log?.Warn($"Could not show the unexpected-error dialog: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static ServiceProvider ConfigureServices()
    {
        var services = new ServiceCollection();

        // T-F51: eager, synchronous registry read — registered before every consumer below so
        // ActivatorUtilities can inject it into their optional GroupPolicyOptions? ctor params.
        GroupPolicyOptions policy = GroupPolicyService.Load();
        services.AddSingleton(policy);
        services.AddSingleton<ILogService, LogService>();
        services.AddSingleton<IArchiveService, ZipArchiveService>();
        // T-F432: one per process; the dialogs and the view model feed it, the window shows it.
        services.AddSingleton<OperationIndicator>();
        services.AddSingleton<IDialogService, DialogService>();

        // T-F347: the tar.exe probe (signature check + tar.exe --version, ~100 ms) starts here on
        // the thread pool and runs beside XAML loading; the first consumer (MainViewModel, built
        // after the window's LoadComponent) takes its result, waiting only if it is not ready yet.
        // T-F470: one gate per process, shared by every tar-family reader; decided beside XAML loading
        // and logged, so the device shows which backend this package reads with.
        var archiveintGate = new ArchiveintGate(policy);
        var tarService = new TarSandboxedService(policy, archiveintGate);
        Task<TarCapabilities> tarProbe = Task.Run(tarService.DetectCapabilitiesAsync);
        services.AddSingleton<ITarService>(tarService);
        services.AddSingleton(archiveintGate);
        // T-F342: whether tar.exe writes 7z is found by running it once more. Started here so the
        // "New archive" card has the answer early; it also goes to a file, for the Explorer menu.
        // T-F403: with what it reads, so the menu offers no archive item tar.exe cannot open.
        _ = Task.Run(async () => TarCapabilitySnapshot.TryRecord(
            policy, await tarService.AskSevenZipWriterAsync().ConfigureAwait(false), await tarProbe.ConfigureAwait(false)));
        services.AddSingleton<TarCapabilities>(_ => tarProbe.GetAwaiter().GetResult());
        services.AddSingleton<IExtractionRouter, ExtractionRouter>();
        services.AddSingleton<IArchiveListingRouter, ArchiveListingRouter>();
        services.AddSingleton<IArchiveCreationRouter, ArchiveCreationRouter>();
        // T-F275 step 4c: repair and the PAR2 lookups, with the same policy and the same router the
        // Test button uses.
        services.AddSingleton<IRecoveryService>(sp => new RecoveryService(
            policy, () => Task.FromResult(sp.GetRequiredService<IExtractionRouter>())));
        services.AddSingleton<IAntivirusScanService>(sp => new AntivirusScanService(
            sp.GetRequiredService<TarCapabilities>(), policy, sp.GetRequiredService<ArchiveintGate>()));
        // T-F207: "Delete after operation" — the owner window is read at delete time, after
        // SetWindow has run.
        services.AddSingleton(sp => new SourceRecycler(new Win32SourceDeleteOperations(
            () => sp.GetRequiredService<IDialogService>().OwnerWindowHandle)));
        services.AddTransient<MainViewModel>();

        return services.BuildServiceProvider();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        // T-F198: App.Core's list words come from the App's own resources, before any list shows.
        var res = Windows.ApplicationModel.Resources.ResourceLoader.GetForViewIndependentUse();
        DisplayText.Configure(res.GetString("TypeFolder"), res.GetString("TypeFile"), res.GetString("SizeBytes"),
            res.GetString("SizeKB"), res.GetString("SizeMB"), res.GetString("SizeGB"));
        ProgressText.Configure(res.GetString("SpeedPerSecond"), res.GetString("RemainingTime"), DurationWords.Parse(
            res.GetString("DurationSeconds"), res.GetString("DurationMinutes"), res.GetString("DurationHours"), res.GetString("DurationHoursMinutes")));
        ConflictText.Configure(res.GetString("ConflictModified"));

        // T-F252: previews and nested archives a crashed or killed Pakko left in %TEMP%.
        _ = Task.Run(() =>
        {
            PreviewCache.SweepStale();
            NestedArchiveCache.SweepStale();
        });

        // T-F83: this activation is never delivered as an event on cold start (there is no
        // AppInstance.Activated subscriber — see DECISIONS.md's T-F88 entry: Pakko is
        // deliberately multi-instance, one process per launch, matching 7-Zip/WinRAR/NanaZip) —
        // it must be pulled explicitly here, including File/Protocol kinds. Without this, a cold
        // "Extract…"/double-click launch fell through to a blank window, silently ignoring the
        // files it was invoked with.
        HandleActivation(AppInstance.GetCurrent().GetActivatedEventArgs(), "Pakko started");

        // T-F490: after the window, so the sandboxed probe does not compete with building it. DecideAsync
        // never faults; a log write that throws reaches the UnobservedTaskException handler.
        _ = LogTarReaderAsync(Services);
    }

    private void HandleActivation(AppActivationArguments args, string defaultLogMessage)
    {
        switch (args.Kind)
        {
            case ExtendedActivationKind.File:
                if (args.Data is not Windows.ApplicationModel.Activation.IFileActivatedEventArgs fileArgs) { EnsureWindow(defaultLogMessage); return; }
                var paths = fileArgs.Files.OfType<StorageFile>().Select(f => f.Path).ToList();
                if (paths.Count == 0) { EnsureWindow(defaultLogMessage); return; }
                EnsureWindow("Pakko started via file activation");

                // T-F100: a single recognized archive enters the browser (T-F05) instead of the
                // archive-creation list; multi-file activation keeps the existing AddPaths behavior
                // (browsing only makes sense for one archive at a time).
                // T-F106: deferred via ActivationGate — EnsureWindow's Activate() returns before
                // RootGrid's first Loaded/layout pass, and mutating ViewModel state before that
                // point left ListView rows permanently blank (see DeferredActionGate's doc comment).
                FileActivationDecision decision = FileActivationRouter.Decide(paths);
                MainWindow window = _window!;
                if (decision.Mode == FileActivationMode.Browse)
                    window.ActivationGate.RunOrDefer(() => _ = EnterBrowseSafelyAsync(window, decision.BrowsePath!));
                else
                    window.ActivationGate.RunOrDefer(() => window.ViewModel.AddPaths(paths));
                break;

            // T-F232: Archiver.Shell hands its Explorer selection over as Launch arguments
            // (ActivateApplication), not a pakko:// URI — a registered scheme was launchable by any
            // web page or document link. A plain Start-menu launch parses to null.
            case ExtendedActivationKind.Launch:
                LaunchActivationDecision? launchDecision = LaunchActivationRouter.Decide(
                    (args.Data as Windows.ApplicationModel.Activation.ILaunchActivatedEventArgs)?.Arguments);
                if (launchDecision is null) { EnsureWindow(defaultLogMessage); return; }
                EnsureWindow("Pakko started via Explorer");
                MainWindow launchWindow = _window!;

                // T-F03: --browse skips the pending-list/extract-options view and enters the Archive
                // Browser (T-F05) directly, the same destination FileActivationRouter already routes
                // a double-clicked single archive to (T-F100).
                if (launchDecision.Mode == FileActivationMode.Browse)
                    launchWindow.ActivationGate.RunOrDefer(() => _ = EnterBrowseSafelyAsync(launchWindow, launchDecision.BrowsePath!));
                else
                    launchWindow.ActivationGate.RunOrDefer(() => launchWindow.ViewModel.AddPaths(launchDecision.Paths));
                break;

            default:
                EnsureWindow(defaultLogMessage);
                break;
        }
    }

    // T-F106: deferred through ActivationGate, EnterBrowseModeAsync now runs un-awaited (no caller
    // observes its Task). MainViewModel.EnterBrowseModeAsync itself already catches and recovers
    // from any exception (resets IsBrowsingArchive, shows an error dialog — added during this same
    // fix's code-review pass, since an uncaught exception there used to crash loudly but would
    // otherwise now leave the ViewModel stuck in a blank browse view with no visible error). This
    // is a last-resort net in case that guarantee is ever violated by a future change.
    private static async Task EnterBrowseSafelyAsync(MainWindow window, string path)
    {
        try
        {
            await window.ViewModel.EnterBrowseModeAsync(path);
        }
        catch (Exception ex)
        {
            Services.GetRequiredService<ILogService>().Error("Deferred EnterBrowseModeAsync failed", ex);
        }
    }

    private void EnsureWindow(string logMessage)
    {
        if (_window is null)
        {
            Services.GetRequiredService<ILogService>().Info(logMessage);
            _window = new MainWindow();
            var dialogService = (DialogService)Services.GetRequiredService<IDialogService>();
            dialogService.SetWindow((Microsoft.UI.Xaml.Window)_window);
            _window.Activate();
        }
        else
        {
            _window.Activate();
        }
    }
}
