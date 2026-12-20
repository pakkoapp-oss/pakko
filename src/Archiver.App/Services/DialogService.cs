using System.Diagnostics;
using System.IO;
using Archiver.App.Core;
using Archiver.Core.Models;
using Archiver.Core.Services;
using Windows.ApplicationModel.Resources;
using Windows.System;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;
using Windows.Storage;
using Windows.ApplicationModel;

namespace Archiver.App.Services;

// Full implementation in T-10. Stub registered here so DI container builds.
public sealed class DialogService : IDialogService
{
    private static readonly ResourceLoader _res = ResourceLoader.GetForViewIndependentUse();

    private readonly DialogTurns _dialogs = new();
    private Window? _window;
    private readonly OperationIndicator _indicator;

    // T-F432: the dialogs tell the taskbar button and tray icon what the run is waiting on.
    public DialogService(OperationIndicator indicator) => _indicator = indicator;

    public void SetWindow(Window window) => _window = window;

    private Task<ContentDialogResult> ShowAsync(ContentDialog dialog) => _dialogs.ShowAsync(() => Open(dialog));

    private static Task<ContentDialogResult> Open(ContentDialog dialog) => dialog.ShowAsync().AsTask();

    public IntPtr OwnerWindowHandle => _window is null ? IntPtr.Zero : WinRT.Interop.WindowNative.GetWindowHandle(_window);

    // T-F207: network, removable and SUBST drives have no Recycle Bin — nothing there is deleted
    // until the user confirms, and the default button keeps the items.
    public async Task<bool> ShowPermanentDeleteConfirmAsync(IReadOnlyList<string> paths)
    {
        var dialog = new ContentDialog
        {
            Title = _res.GetString("PermanentDeleteDialogTitle"),
            Content = BuildPathList(_res.GetString("PermanentDeleteDialogMessage"), paths),
            PrimaryButtonText = _res.GetString("PermanentDeleteDialogDeleteButton"),
            CloseButtonText = _res.GetString("PermanentDeleteDialogKeepButton"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = _window!.Content.XamlRoot,
            FlowDirection = CoreMessageText.FlowDirection
        };
        return await ShowAsync(dialog) == ContentDialogResult.Primary;
    }

    // T-F242: a source "Delete after operation" could not remove (locked, access denied) used to
    // be dropped silently. Items the user chose to keep are not listed. T-F435: grouped by why.
    public async Task ShowNotDeletedAsync(IReadOnlyList<KeptSource> kept)
    {
        var panel = new StackPanel { Spacing = 16 };
        panel.Children.Add(new TextBlock { Text = _res.GetString("NotDeletedDialogMessage"), TextWrapping = TextWrapping.Wrap });
        foreach (IGrouping<KeepReason, KeptSource> group in kept.GroupBy(k => k.Reason).OrderBy(g => g.Key))
            panel.Children.Add(BuildPathPanel(_res.GetString(NotDeletedReasonKey(group.Key)), (string[])[.. group.Select(k => k.Path)]));
        var dialog = new ContentDialog
        {
            Title = _res.GetString("NotDeletedDialogTitle"),
            Content = new ScrollViewer { Content = panel, MaxHeight = 400, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            CloseButtonText = _res.GetString("DialogOkButton"),
            XamlRoot = _window!.Content.XamlRoot,
            FlowDirection = CoreMessageText.FlowDirection
        };
        await ShowAsync(dialog);
    }

    private static string NotDeletedReasonKey(KeepReason reason) => reason switch
    {
        KeepReason.NotFullyProcessed => "NotDeletedReasonNotFullyProcessed",
        KeepReason.HoldsAnOutput => "NotDeletedReasonHoldsAnOutput",
        KeepReason.DriveRoot => "NotDeletedReasonDriveRoot",
        KeepReason.EntryReplaced => "NotDeletedReasonEntryReplaced",
        KeepReason.ChangedSinceStart => "NotDeletedReasonChangedSinceStart",
        KeepReason.OutputMissing => "NotDeletedReasonOutputMissing",
        KeepReason.NotSafeToDelete => "NotDeletedReasonNotSafeToDelete",
        KeepReason.StillOnDisk => "NotDeletedReasonStillOnDisk",
        KeepReason.TrimmedName => "NotDeletedReasonTrimmedName",
        _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, "A KeepReason with no text."),
    };

    private static ScrollViewer BuildPathList(string message, IReadOnlyList<string> paths) =>
        new() { Content = BuildPathPanel(message, paths), MaxHeight = 400, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

    private static StackPanel BuildPathPanel(string message, IReadOnlyList<string> paths)
    {
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
        foreach (string path in paths)
            panel.Children.Add(new TextBlock { Text = path, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(12, 0, 0, 0) });
        return panel;
    }

    public Task ShowErrorAsync(string title, string message)
    {
        _indicator.Finished(failed: true);
        return ShowMessageAsync(title, message);
    }

    private async Task ShowMessageAsync(string title, string message)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = message,
            CloseButtonText = _res.GetString("DialogOkButton"),
            XamlRoot = _window!.Content.XamlRoot,
            FlowDirection = CoreMessageText.FlowDirection
        };
        await ShowAsync(dialog);
    }

    // T-F241: a plain message with OK (the App's Test result).
    public Task ShowInfoAsync(string title, string message)
    {
        _indicator.Finished(failed: false);
        return ShowMessageAsync(title, message);
    }

    public Task<bool> ShowConfirmAsync(string title, string message) => WhilePromptOpen(() => ShowConfirmCoreAsync(title, message));

    // T-F432: the bar is yellow for as long as any prompt waits; prompts can overlap (Core's workers).
    private async Task<T> WhilePromptOpen<T>(Func<Task<T>> show)
    {
        _indicator.PromptOpened();
        try
        {
            return await show();
        }
        finally
        {
            _indicator.PromptClosed();
        }
    }

    private async Task<bool> ShowConfirmCoreAsync(string title, string message)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = message,
            PrimaryButtonText = _res.GetString("DialogYesButton"),
            CloseButtonText = _res.GetString("DialogNoButton"),
            XamlRoot = _window!.Content.XamlRoot,
            FlowDirection = CoreMessageText.FlowDirection
        };
        ContentDialogResult result = await ShowAsync(dialog);
        return result == ContentDialogResult.Primary;
    }

    // T-F94: the archive extractors call this from a thread-pool thread (ZipArchiveService's
    // Task.Run, TarProcessService's ConfigureAwait(false) chain) — ContentDialog.ShowAsync()
    // requires the calling thread to own the window's DispatcherQueue, so the dialog itself must
    // be built and shown on the UI thread via DispatcherQueue.TryEnqueue, not called directly
    // from wherever this method happens to run. See DECISIONS.md's T-F94 entry.
    public Task<bool> ShowCompressionBombConfirmAsync(CompressionBombWarning warning) =>
        WhilePromptOpen(() => ShowCompressionBombConfirmCoreAsync(warning));

    private Task<bool> ShowCompressionBombConfirmCoreAsync(CompressionBombWarning warning)
    {
        var tcs = new TaskCompletionSource<bool>();

        bool enqueued = _window!.DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                var dialog = new ContentDialog
                {
                    Title = _res.GetString("CompressionBombDialogTitle"),
                    Content = _res.GetString("CompressionBombDialogMessage")
                        .Replace("{0}", FileItem.FormatSize(warning.DeclaredUncompressedSize))
                        .Replace("{1}", warning.Ratio.ToString()),
                    PrimaryButtonText = _res.GetString("DialogYesButton"),
                    CloseButtonText = _res.GetString("DialogNoButton"),
                    XamlRoot = _window!.Content.XamlRoot,
                    FlowDirection = CoreMessageText.FlowDirection
                };
                ContentDialogResult result = await ShowAsync(dialog);
                tcs.SetResult(result == ContentDialogResult.Primary);
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        });

        if (!enqueued)
            tcs.SetResult(false);

        return tcs.Task;
    }

    // T-F06: same DispatcherQueue-marshaling need as ShowCompressionBombConfirmAsync above — the
    // extraction/archive services call ResolveConflictAsync from a background thread.
    public Task<ConflictDecision> ShowConflictDialogAsync(ConflictInfo conflict, Action? cancelOperation = null) =>
        WhilePromptOpen(() => ShowConflictDialogCoreAsync(conflict, cancelOperation));

    private Task<ConflictDecision> ShowConflictDialogCoreAsync(ConflictInfo conflict, Action? cancelOperation)
    {
        var tcs = new TaskCompletionSource<ConflictDecision>();

        bool enqueued = _window!.DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                var applyToAllCheck = new CheckBox
                {
                    Content = _res.GetString("ConflictDialogApplyToAllCheck"),
                    Margin = new Thickness(0, 12, 0, 0)
                };

                var panel = new StackPanel { Spacing = 8 };
                panel.Children.Add(new TextBlock
                {
                    Text = _res.GetString("ConflictDialogMessage")
                        .Replace("{0}", Path.GetFileName(conflict.ExistingPath)),
                    TextWrapping = TextWrapping.Wrap
                });
                // T-F220 item 2: both files' size and date, as the Explorer window shows them.
                (long? existingSize, DateTimeOffset? existingModified) = ConflictText.Existing(conflict.ExistingPath);
                AddDetailsLine(panel, "ConflictExistingFile", ConflictText.Details(existingSize, existingModified));
                AddDetailsLine(panel, "ConflictIncomingFile", ConflictText.Details(conflict.IncomingSize, conflict.IncomingModified));
                panel.Children.Add(applyToAllCheck);

                ContentDialog? shown = null;
                bool cancelled = false;
                if (cancelOperation is not null)
                {
                    // A ContentDialog has three buttons, all taken; "cancel the whole operation"
                    // is a link under them.
                    var cancelAll = new HyperlinkButton { Content = _res.GetString("ConflictCancelAll"), Padding = new Thickness(0) };
                    cancelAll.Click += (_, _) =>
                    {
                        cancelled = true;
                        cancelOperation();
                        shown?.Hide();
                    };
                    panel.Children.Add(cancelAll);
                }

                var dialog = new ContentDialog
                {
                    Title = _res.GetString("ConflictDialogTitle"),
                    Content = panel,
                    PrimaryButtonText = _res.GetString("ConflictDialogOverwriteButton"),
                    SecondaryButtonText = _res.GetString("ConflictDialogRenameButton"),
                    CloseButtonText = _res.GetString("ConflictDialogSkipButton"),
                    DefaultButton = ContentDialogButton.Close, // Enter resolves to Skip, not Overwrite
                    XamlRoot = _window!.Content.XamlRoot,
                    FlowDirection = CoreMessageText.FlowDirection
                };
                shown = dialog;
                ContentDialogResult result = await ShowAsync(dialog);
                // Cancelled: the operation ends here as a cancel (T-F260), even when this was its
                // last conflict and Core would not look at the token again.
                if (cancelled)
                {
                    tcs.SetCanceled();
                    return;
                }

                ConflictResolution resolution = result switch
                {
                    ContentDialogResult.Primary => ConflictResolution.Overwrite,
                    ContentDialogResult.Secondary => ConflictResolution.Rename,
                    _ => ConflictResolution.Skip
                };
                tcs.SetResult(new ConflictDecision
                {
                    Resolution = resolution,
                    ApplyToAll = applyToAllCheck.IsChecked == true
                });
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        });

        if (!enqueued)
            tcs.SetResult(new ConflictDecision { Resolution = ConflictResolution.Skip });

        return tcs.Task;
    }

    private static void AddDetailsLine(StackPanel panel, string labelKey, string? details)
    {
        if (details is null)
            return;
        panel.Children.Add(new TextBlock
        {
            Text = $"{_res.GetString(labelKey)}: {details}",
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.8,
        });
    }

    // T-F190: same DispatcherQueue-marshaling need as ShowConflictDialogAsync above — ZipArchiveService
    // calls ResolvePasswordAsync from a background thread, once per encrypted archive, before its
    // entry loop runs (see docs/DECISIONS.md's T-F189 entry). canApplyToRemaining is decided by the
    // caller (a batch of >1 ArchivePaths) rather than carried on PasswordPromptInfo itself, since
    // Archiver.Core has no notion of "frontend batch shape" — Archiver.Shell's future T-F192 loop
    // calls ExtractAsync once per archive and would always see Count==1 there.
    public Task<PasswordDecision> ShowPasswordPromptAsync(PasswordPromptInfo info, bool canApplyToRemaining) =>
        WhilePromptOpen(() => ShowPasswordPromptCoreAsync(info, canApplyToRemaining));

    private Task<PasswordDecision> ShowPasswordPromptCoreAsync(PasswordPromptInfo info, bool canApplyToRemaining)
    {
        // T-F199 step 5: the new-archive password is typed inline in the window. This one-field
        // prompt has no confirmation, so a typo would lock the archive: never ask it for Encrypt.
        if (info.Purpose == PasswordPurpose.Encrypt)
            return Task.FromResult(new PasswordDecision { Password = null });

        var tcs = new TaskCompletionSource<PasswordDecision>();

        bool enqueued = _window!.DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                var passwordBox = new PasswordBox();
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(passwordBox, _res.GetString("EncryptPasswordPlaceholder"));

                var panel = new StackPanel { Spacing = 8 };
                panel.Children.Add(new TextBlock
                {
                    Text = _res.GetString("PasswordDialogMessage").Replace("{0}", info.ArchiveName),
                    TextWrapping = TextWrapping.Wrap
                });
                panel.Children.Add(passwordBox);

                // T-F202: parity with the Explorer prompt's reveal toggle.
                var showPasswordCheck = new CheckBox { Content = _res.GetString("PasswordDialogShowPasswordCheck") };
                showPasswordCheck.Checked += (_, _) => passwordBox.PasswordRevealMode = PasswordRevealMode.Visible;
                showPasswordCheck.Unchecked += (_, _) => passwordBox.PasswordRevealMode = PasswordRevealMode.Hidden;
                panel.Children.Add(showPasswordCheck);

                if (info.PreviousAttemptWasWrong)
                {
                    panel.Children.Add(new TextBlock
                    {
                        Text = _res.GetString("PasswordDialogWrongPasswordHint"),
                        Foreground = new SolidColorBrush(Microsoft.UI.Colors.Red),
                        TextWrapping = TextWrapping.Wrap
                    });
                }

                CheckBox? applyToRemainingCheck = null;
                if (canApplyToRemaining)
                {
                    applyToRemainingCheck = new CheckBox
                    {
                        Content = _res.GetString("PasswordDialogApplyToRemainingCheck"),
                        Margin = new Thickness(0, 4, 0, 0)
                    };
                    panel.Children.Add(applyToRemainingCheck);
                }

                var dialog = new ContentDialog
                {
                    Title = _res.GetString("PasswordDialogTitle"),
                    Content = panel,
                    PrimaryButtonText = _res.GetString("PasswordDialogOkButton"),
                    CloseButtonText = _res.GetString("PasswordDialogCancelButton"),
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = _window!.Content.XamlRoot,
                    FlowDirection = CoreMessageText.FlowDirection
                };
                // Without this, focus lands on the primary button and the user has to click into
                // the box before typing — a real papercut on a dialog whose only real input is the
                // password field.
                dialog.Opened += (_, _) => passwordBox.Focus(FocusState.Programmatic);

                ContentDialogResult result = await ShowAsync(dialog);

                tcs.SetResult(result == ContentDialogResult.Primary
                    ? new PasswordDecision
                    {
                        Password = passwordBox.Password,
                        ApplyToRemaining = applyToRemainingCheck?.IsChecked == true
                    }
                    : new PasswordDecision { Password = null });
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        });

        if (!enqueued)
            tcs.SetResult(new PasswordDecision { Password = null });

        return tcs.Task;
    }

    // T-F97: opens an Archive Browser preview file with the OS's default handler for its type.
    // Process.Start(UseShellExecute=true), not Launcher.LaunchFileAsync/StorageFile — confirmed
    // on-device that the WinRT Storage broker rejects an arbitrary %TEMP% path from this app's
    // full-trust packaged identity even though classic File I/O (which created the file) has no
    // trouble with the same path. Process.Start with shell execution is the same mechanism this
    // codebase already uses for "open destination folder" (ExtractionRouter/TarSandboxedService)
    // and needs no WinRT capability at all.
    public Task<bool> OpenFileWithDefaultAppAsync(string filePath)
    {
        try
        {
            Process.Start(new ProcessStartInfo(filePath) { UseShellExecute = true });
            return Task.FromResult(true);
        }
        catch
        {
            return Task.FromResult(false);
        }
    }

    public async Task<string?> PickDestinationFolderAsync()
    {
        var picker = new FolderPicker();
        picker.SuggestedStartLocation = PickerLocationId.Desktop;
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(_window));
        StorageFolder folder = await picker.PickSingleFolderAsync();
        return folder?.Path;
    }

    public async Task<IReadOnlyList<string>> PickFilesAsync()
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(_window));
        IReadOnlyList<StorageFile> files = await picker.PickMultipleFilesAsync();
        return files?.Select(f => f.Path).ToList() ?? [];
    }

    public async Task<IReadOnlyList<string>> PickFoldersAsync()
    {
        var picker = new FolderPicker();
        picker.SuggestedStartLocation = PickerLocationId.Desktop;
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(_window));
        StorageFolder? folder = await picker.PickSingleFolderAsync();
        return folder is null ? (string[])[] : (string[])[folder.Path];
    }

    public async Task ShowOperationSummaryAsync(string operationName, ArchiveResult result)
    {
        // T-F432: red only where this summary lists errors.
        _indicator.Finished(failed: result.Errors.Count > 0);
        if (result.Outcome == OperationOutcome.Completed)
            return;

        var panel = new StackPanel { Spacing = 8 };

        if (result.Errors.Count > 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = $"\u2717 {_res.GetString("ErrorSectionHeader")} ({result.Errors.Count})",
                FontWeight = FontWeights.SemiBold
            });

            foreach (ArchiveError error in result.Errors)
            {
                var itemPanel = new StackPanel { Margin = new Thickness(12, 0, 0, 4) };
                itemPanel.Children.Add(new TextBlock
                {
                    Text = Path.GetFileName(error.SourcePath),
                    FontWeight = FontWeights.SemiBold
                });
                itemPanel.Children.Add(new TextBlock
                {
                    Text = CoreMessageText.Of(error),
                    TextWrapping = TextWrapping.Wrap,
                    Opacity = 0.7
                });
                panel.Children.Add(itemPanel);
            }
        }

        if (result.SkippedFiles.Count > 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = $"\u2298 {_res.GetString("SkippedSectionHeader")} ({result.SkippedFiles.Count})",
                FontWeight = FontWeights.SemiBold
            });

            foreach (SkippedFile skipped in result.SkippedFiles)
            {
                var itemPanel = new StackPanel { Margin = new Thickness(12, 0, 0, 4) };
                itemPanel.Children.Add(new TextBlock
                {
                    // A folder entry is reported as "j\" (T-F37).
                    Text = Path.GetFileName(Path.TrimEndingDirectorySeparator(skipped.Path)),
                    FontWeight = FontWeights.SemiBold
                });
                itemPanel.Children.Add(new TextBlock
                {
                    Text = CoreMessageText.Of(skipped),
                    TextWrapping = TextWrapping.Wrap,
                    Opacity = 0.7
                });
                panel.Children.Add(itemPanel);
            }
        }

        // T-F280: shown whatever the outcome - a warning never replaces the errors or the skips.
        if (result.Warnings.Count > 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = $"\u26A0 {_res.GetString("WarningSectionHeader")} ({result.Warnings.Count})",
                FontWeight = FontWeights.SemiBold
            });

            foreach (ArchiveWarning warning in result.Warnings)
            {
                var itemPanel = new StackPanel { Margin = new Thickness(12, 0, 0, 4) };
                itemPanel.Children.Add(new TextBlock
                {
                    Text = Path.GetFileName(warning.SourcePath),
                    FontWeight = FontWeights.SemiBold
                });
                itemPanel.Children.Add(new TextBlock
                {
                    Text = CoreMessageText.Of(warning),
                    TextWrapping = TextWrapping.Wrap,
                    Opacity = 0.7
                });
                panel.Children.Add(itemPanel);
            }
        }

        var dialog = new ContentDialog
        {
            Title = _res.GetString("ErrorDialogTitle"),
            Content = new ScrollViewer
            {
                Content = panel,
                MaxHeight = 400,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            },
            CloseButtonText = _res.GetString("DialogOkButton"),
            XamlRoot = _window!.Content.XamlRoot,
            FlowDirection = CoreMessageText.FlowDirection
        };

        await ShowAsync(dialog);
    }

    // T-F146. Clean copy is deliberately "No threats found in this archive" -- never "safe" --
    // Pakko doesn't recurse into nested archives and can't make that broader claim (docs/
    // DECISIONS.md's T-F146 entry). Threats/Inconclusive get their own sections, mirroring
    // ShowOperationSummaryAsync's Errors/SkippedFiles two-section pattern above -- ThreatScanResult
    // deliberately isn't ArchiveResult, but the presentation shape (grouped problem list) is the
    // same established pattern.
    public async Task ShowThreatScanResultAsync(ThreatScanResult result)
    {
        _indicator.Finished(failed: false);
        if (result.OverallVerdict == ThreatVerdict.Clean)
        {
            var cleanDialog = new ContentDialog
            {
                Title = _res.GetString("ScanResultDialogTitle"),
                Content = _res.GetString("ScanNoThreatsFound"),
                CloseButtonText = _res.GetString("DialogOkButton"),
                XamlRoot = _window!.Content.XamlRoot,
                FlowDirection = CoreMessageText.FlowDirection
            };
            await ShowAsync(cleanDialog);
            return;
        }

        var panel = new StackPanel { Spacing = 8 };
        var threats = result.Findings.Where(f => f.Verdict == ThreatVerdict.ThreatDetected).ToList();
        var inconclusive = result.Findings.Where(f => f.Verdict == ThreatVerdict.Inconclusive).ToList();

        void AddSection(string header, IReadOnlyList<ThreatFinding> findings, Func<ThreatFinding, string> detailSelector)
        {
            if (findings.Count == 0) return;

            panel.Children.Add(new TextBlock
            {
                Text = $"⚠ {header} ({findings.Count})",
                FontWeight = FontWeights.SemiBold
            });

            foreach (ThreatFinding finding in findings)
            {
                var itemPanel = new StackPanel { Margin = new Thickness(12, 0, 0, 4) };
                itemPanel.Children.Add(new TextBlock
                {
                    Text = finding.EntryPath is { } entry
                        ? $"{Path.GetFileName(finding.ArchivePath)}/{entry}"
                        : Path.GetFileName(finding.ArchivePath),
                    FontWeight = FontWeights.SemiBold
                });
                itemPanel.Children.Add(new TextBlock
                {
                    Text = detailSelector(finding),
                    TextWrapping = TextWrapping.Wrap,
                    Opacity = 0.7
                });
                panel.Children.Add(itemPanel);
            }
        }

        AddSection(
            $"{_res.GetString("ScanThreatSectionHeader")}",
            threats,
            f => f.ThreatName ?? _res.GetString("ScanThreatDetectedGeneric"));

        // Reason is always set for an Inconclusive finding by AntivirusScanService -- this
        // fallback is defensive only, should never actually be shown.
        AddSection(
            $"{_res.GetString("ScanInconclusiveSectionHeader")}",
            inconclusive,
            f => CoreMessageText.Of(f.ReasonText, f.Reason ?? "unknown"));

        var dialog = new ContentDialog
        {
            Title = _res.GetString("ScanResultDialogTitle"),
            Content = new ScrollViewer
            {
                Content = panel,
                MaxHeight = 400,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            },
            CloseButtonText = _res.GetString("DialogOkButton"),
            XamlRoot = _window!.Content.XamlRoot,
            FlowDirection = CoreMessageText.FlowDirection
        };

        await ShowAsync(dialog);
    }

    // T-F164: routes through FileHashService.ComputeAsync (the same engine Archiver.Shell's
    // --hash and Archiver.CLI's pakko h already use) instead of an ad-hoc inline
    // SHA256.HashDataAsync call — fixes a real three-way inconsistency (Shell/CLI default to
    // CRC-32 and let the user pick; this dialog was SHA-256-only with no way to pick CRC-32).
    // Deliberately kept SHA-256-only, not given an algorithm picker — a product decision, see
    // docs/DECISIONS.md's T-F164 entry.
    // T-F219: the pending list when it has items, else a file picker.
    public async Task ShowFileHashAsync(IReadOnlyList<string> listed)
    {
        IReadOnlyList<string> files = HashReport.SourcesFor(listed) ?? await PickFilesAsync();
        if (files.Count == 0)
            return;

        if (await HashShowingProgressAsync(files) is not { } result)
            return;

        var panel = new StackPanel { Spacing = 12 };

        foreach (HashEntry entry in result.Entries)
        {
            var itemPanel = new StackPanel { Spacing = 2 };
            itemPanel.Children.Add(new TextBlock
            {
                Text = HashReport.DisplayName(entry.SourcePath, files),
                FontWeight = FontWeights.SemiBold
            });

            itemPanel.Children.Add(new TextBlock
            {
                Text = entry.Hash ?? $"{_res.GetString("DialogErrorTitle")}: {CoreMessageText.Of(entry.ErrorText, entry.Error ?? string.Empty)}",
                FontFamily = new FontFamily("Consolas"),
                IsTextSelectionEnabled = true,
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.85
            });
            panel.Children.Add(itemPanel);
        }

        string copyText = HashReport.CopyText(result, files);
        var dialog = new ContentDialog
        {
            Title = "SHA-256",
            Content = new ScrollViewer
            {
                Content = panel,
                MaxHeight = 400,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            },
            PrimaryButtonText = copyText.Length > 0 ? _res.GetString("HashCopyButton") : string.Empty,
            CloseButtonText = _res.GetString("DialogOkButton"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = _window!.Content.XamlRoot,
            FlowDirection = CoreMessageText.FlowDirection
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            // Copying keeps the dialog open.
            args.Cancel = true;
            var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
            package.SetText(copyText);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
        };
        await ShowAsync(dialog);
    }

    // T-F634: a large file takes minutes, and nothing said so or could stop it. Null when the user cancelled.
    private async Task<HashResult?> HashShowingProgressAsync(IReadOnlyList<string> files)
    {
        var bar = new ProgressBar { Maximum = 100, MinWidth = 320 };
        AutomationProperties.SetName(bar, "SHA-256");
        var read = new TextBlock { Opacity = 0.85 };
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(bar);
        panel.Children.Add(read);
        var progress = new Progress<ProgressReport>(report =>
        {
            bar.Value = report.Percent;
            read.Text = $"{DisplayText.FormatSize(report.BytesTransferred)} / {DisplayText.FormatSize(report.TotalBytes)}";
        });
        var dialog = new ContentDialog
        {
            Title = "SHA-256",
            Content = panel,
            CloseButtonText = _res.GetString("PasswordDialogCancelButton"),
            XamlRoot = _window!.Content.XamlRoot,
            FlowDirection = CoreMessageText.FlowDirection
        };

        using var cancel = new CancellationTokenSource();
        // Off the UI thread from the start: a folder is listed before the first file is read.
        Task<HashResult> hashing = Task.Run(() => FileHashService.ComputeAsync(files, HashAlgorithmKind.Sha256, progress, cancel.Token));
        try
        {
            // A small file's hash comes before a dialog could be read.
            if (await Task.WhenAny(hashing, Task.Delay(500, cancel.Token)) != hashing)
            {
                // Another dialog came first: without this one nothing would show the reading or stop it.
                if (!_dialogs.TryShow(() => Open(dialog), out Task<ContentDialogResult>? closed))
                    return null;
                if (await Task.WhenAny(hashing, closed) == hashing)
                    dialog.Hide();
                else
                    await cancel.CancelAsync();
                await closed;
            }
            HashResult result = await hashing;
            return cancel.IsCancellationRequested ? null : result; // cancelled just as the hash was ready
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        finally
        {
            await cancel.CancelAsync(); // the dialog could not be shown: the reading must not go on unseen
        }
    }

    public async Task ShowAboutAsync()
    {
        string version;
        try
        {
            PackageVersion v = Windows.ApplicationModel.Package.Current.Id.Version;
            version = $"{v.Major}.{v.Minor}.{v.Build}.{v.Revision}";
        }
        catch
        {
            version = "dev";
        }

        string githubUrl = _res.GetString("AboutGitHubUrl");
        string privacyUrl = _res.GetString("AboutPrivacyUrl");
        string kofiUrl = _res.GetString("AboutKofiUrl");

        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(new TextBlock
        {
            Text = $"Pakko  v{version}",
            FontSize = 18,
            FontWeight = FontWeights.SemiBold
        });
        panel.Children.Add(new TextBlock
        {
            Text = _res.GetString("AboutTagline"),
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(new TextBlock
        {
            Text = _res.GetString("AboutLicense"),
            Opacity = 0.7
        });

        var githubBtn = new HyperlinkButton { Content = "GitHub", Padding = new Thickness(0) };
        githubBtn.Click += async (_, _) => await Launcher.LaunchUriAsync(new Uri(githubUrl));

        var privacyBtn = new HyperlinkButton { Content = _res.GetString("AboutPrivacyLinkText"), Padding = new Thickness(0) };
        privacyBtn.Click += async (_, _) => await Launcher.LaunchUriAsync(new Uri(privacyUrl));

        // T-F93: same visual weight and style as GitHub/Privacy Policy, deliberately — a donate
        // link that stands out more than the other links would read as a nag, not a small link.
        var kofiBtn = new HyperlinkButton { Content = "Ko-fi", Padding = new Thickness(0) };
        kofiBtn.Click += async (_, _) => await Launcher.LaunchUriAsync(new Uri(kofiUrl));

        var linksPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16 };
        linksPanel.Children.Add(githubBtn);
        linksPanel.Children.Add(privacyBtn);
        linksPanel.Children.Add(kofiBtn);
        panel.Children.Add(linksPanel);

        var dialog = new ContentDialog
        {
            Title = _res.GetString("AboutDialogTitle"),
            Content = panel,
            CloseButtonText = _res.GetString("AboutCloseButtonText"),
            XamlRoot = _window!.Content.XamlRoot,
            FlowDirection = CoreMessageText.FlowDirection
        };
        // Asked for again by a click: one that waited would open by itself later.
        if (_dialogs.TryShow(() => Open(dialog), out Task<ContentDialogResult>? closed))
            await closed;
    }
}
