using System.Globalization;
using Archiver.OperationUi.Protocol;

namespace Archiver.OperationUi.Core;

/// <summary>Where the operation window is in its life.</summary>
public enum WindowPhase
{
    /// <summary>Started, no <see cref="Begin"/> yet.</summary>
    Starting,

    /// <summary>The operation runs; the window may still be hidden.</summary>
    Running,

    /// <summary>Cancel was pressed: Shell stops the run and cleans up, then closes the window.</summary>
    Cancelling,

    /// <summary>A result is shown and waits for Close.</summary>
    Result,

    Closed,
}

/// <summary>What the window host does after an input.</summary>
public enum WindowCommand
{
    None,

    /// <summary>Re-render, still in the same visibility.</summary>
    Refresh,

    /// <summary>Make the window visible (first time) and render.</summary>
    Show,

    /// <summary>Close the window and exit.</summary>
    Close,

    /// <summary>A prompt came up in the shown window: render, bring it forward, focus the prompt.</summary>
    Activate,
}

/// <summary>
/// The host's next step and the messages to send Shell first. Whenever the command is
/// <see cref="WindowCommand.Close"/> and Shell is still there, the messages end with
/// <see cref="WindowClosed"/>: EOF without it means a crash to Shell (T-F268).
/// </summary>
public sealed record WindowUpdate(WindowCommand Command, IReadOnlyList<ProtocolMessage> Send)
{
    public static readonly WindowUpdate Nothing = new(WindowCommand.None, []);
}

/// <summary>
/// The operation window's logic without WinUI (T-F268 step 4): Archiver.OperationUi only renders
/// this state and executes the returned <see cref="WindowUpdate"/>.
/// <para>
/// Nothing shows for a fast clean operation: the window stays hidden until
/// <see cref="ShowDelay"/> has passed since <see cref="Begin"/> (the host's timer calls
/// <see cref="ShowDelayElapsed"/>), or a prompt or a result arrives.
/// </para>
/// <para>
/// Prompts (T-F268 step 5) show one at a time, in the order Shell asked them. A typed password
/// only passes through <see cref="SubmitPassword"/> into the answer; the model keeps no copy.
/// </para>
/// </summary>
public sealed class OperationWindowModel
{
    /// <summary>Gate 0: shown 1 s after the operation starts, a clean operation under that shows nothing.</summary>
    public static readonly TimeSpan ShowDelay = TimeSpan.FromSeconds(1);

    /// <summary>
    /// T-F356: Shell may start the helper only after the operation has run a while; that time
    /// comes off the delay, so the window shows when it would have with a helper started at once.
    /// </summary>
    public static TimeSpan ShowDelayFor(Begin begin)
    {
        TimeSpan left = ShowDelay - TimeSpan.FromMilliseconds(Math.Max(0, begin.ElapsedMs));
        return left > MinimumShowDelay ? left : MinimumShowDelay;
    }

    // A dispatcher timer needs a positive interval.
    private static readonly TimeSpan MinimumShowDelay = TimeSpan.FromMilliseconds(1);

    private IReadOnlyDictionary<string, string> _strings = new Dictionary<string, string>();
    private readonly Queue<ProtocolMessage> _prompts = new();
    private int _itemCount;
    private int _itemIndex;

    public WindowPhase Phase { get; private set; } = WindowPhase.Starting;

    public bool IsVisible { get; private set; }

    public string Culture { get; private set; } = "";

    public bool RightToLeft { get; private set; }

    public string Title { get; private set; } = "";

    public ProgressKind Kind { get; private set; }

    /// <summary>"2 of 5 · name.zip"; null for a single archive.</summary>
    public string? ItemLine { get; private set; }

    public int Percent { get; private set; }

    public string? CurrentFile { get; private set; }

    /// <summary>
    /// T-F432: the taskbar button. Yellow while a prompt waits or the run is paused (T-F578), red on a result with errors (the
    /// App's rule: warnings are not red), nothing before the start, after a clean result or once closed.
    /// </summary>
    public TaskbarProgressState IndicatorState => Phase switch
    {
        WindowPhase.Running => Prompt is null && !IsPaused ? TaskbarProgressState.Normal : TaskbarProgressState.Paused,
        WindowPhase.Result => Result?.Severity == ResultSeverity.Error ? TaskbarProgressState.Error : TaskbarProgressState.None,
        // T-F432: as the App's, a cancel clears the taskbar button at once.
        WindowPhase.Starting or WindowPhase.Cancelling or WindowPhase.Closed => TaskbarProgressState.None,
        _ => throw new InvalidOperationException($"No taskbar state for {Phase}."),
    };

    /// <summary>
    /// T-F564: the least a yellow or red taskbar bar fills, so its colour shows at 0 % (the bar is
    /// only a grey track there).
    /// </summary>
    public const int MinimumVisiblePercent = 25;

    /// <summary>
    /// T-F432: the whole batch, as Explorer's copy shows it: the archives done plus this one's share;
    /// at least <see cref="MinimumVisiblePercent"/> while yellow or red (T-F564).
    /// </summary>
    public int IndicatorPercent
    {
        get
        {
            int percent = Percent;
            if (_itemCount > 1)
            {
                long done = Math.Clamp(_itemIndex, 1, _itemCount) - 1L;
                percent = (int)Math.Clamp((done * 100 + Percent) / _itemCount, 0, 100);
            }
            return IndicatorState is TaskbarProgressState.Paused or TaskbarProgressState.Error
                ? Math.Max(percent, MinimumVisiblePercent)
                : percent;
        }
    }

    /// <summary>
    /// Shell's status line; while paused, with the paused word after it (as the App's status line);
    /// after Cancel, only that the run is cancelling.
    /// </summary>
    public string? Status
    {
        get
        {
            if (Phase == WindowPhase.Cancelling)
                return Text(WindowStrings.Cancelling);
            if (!IsPaused)
                return field;
            return field is null ? Text(WindowStrings.Paused) : field + "  ·  " + Text(WindowStrings.Paused);
        }
        private set;
    }

    /// <summary>T-F578: the last <see cref="PauseState"/> from Shell, which owns the run's gate.</summary>
    public bool IsPaused { get; private set; }

    /// <summary>The last <see cref="PauseState"/>'s <see cref="PauseState.Available"/>.</summary>
    public bool PauseAvailable { get; private set; }

    /// <summary>The Pause/Resume button shows: the run can pause, or is paused.</summary>
    public bool CanTogglePause => Phase == WindowPhase.Running && (PauseAvailable || IsPaused);

    public string PauseLabel => Text(IsPaused ? WindowStrings.Resume : WindowStrings.Pause);

    public ResultText? Result { get; private set; }

    /// <summary>What Ctrl+C copies from a shown result (as MessageBoxW allowed); null while running.</summary>
    public string? CopyText =>
        Result is null ? null : Result.Title + Environment.NewLine + Environment.NewLine + Result.Text;

    /// <summary>Cancel is enabled: the run goes on and nothing has cancelled it yet.</summary>
    public bool CanCancel => Phase == WindowPhase.Running;

    public string CancelLabel => Text(_itemCount > 1 ? WindowStrings.CancelAll : WindowStrings.Cancel);

    public string CloseLabel => Text(WindowStrings.Close);

    /// <summary>The <see cref="AskConflict"/>, <see cref="AskPassword"/> or <see cref="AskConfirm"/> on screen; null while none is.</summary>
    public ProtocolMessage? Prompt => _prompts.Count > 0 ? _prompts.Peek() : null;

    /// <summary>The password prompt's sentence, naming the archive.</summary>
    public string? PasswordMessage => Prompt is AskPassword ask
        ? string.Format(CultureInfo.CurrentCulture, Text(WindowStrings.PasswordMessage), ask.ArchiveName)
        : null;

    /// <summary>The incoming file's details, marked when it is the newer file.</summary>
    public string? IncomingDetails
    {
        get
        {
            if (Prompt is not AskConflict ask)
                return null;
            if (ask.IncomingIsNewer && ask.IncomingDetails is { } details)
                return details + " · " + Text(WindowStrings.Newer);
            return ask.IncomingDetails;
        }
    }

    /// <summary>A label sent by Shell in <see cref="Hello"/>; the key itself when missing.</summary>
    public string Text(string key) => _strings.TryGetValue(key, out string? value) ? value : key;

    /// <summary>A message from Shell.</summary>
    public WindowUpdate Receive(ProtocolMessage message)
    {
        if (Phase == WindowPhase.Closed)
            return WindowUpdate.Nothing;

        switch (message)
        {
            case Hello hello:
                _strings = hello.Strings;
                Culture = hello.Culture;
                RightToLeft = hello.RightToLeft;
                return WindowUpdate.Nothing;

            case Begin begin when Phase == WindowPhase.Starting:
                Title = begin.Title;
                Kind = begin.Kind;
                Phase = WindowPhase.Running;
                return Rendered();

            case Item item when Phase == WindowPhase.Running:
                _itemCount = item.Count;
                _itemIndex = item.Index;
                ItemLine = item.Count > 1
                    ? string.Format(CultureInfo.CurrentCulture, Text(WindowStrings.ItemOfCount), item.Index, item.Count, item.Name)
                    : null;
                Percent = 0;
                CurrentFile = null;
                Status = null;
                return Rendered();

            case Progress progress when Phase == WindowPhase.Running:
                Percent = Math.Clamp(progress.Percent, 0, 100);
                CurrentFile = progress.CurrentFile;
                Status = progress.Status;
                return Rendered();

            case PauseState state when Phase == WindowPhase.Running:
                PauseAvailable = state.Available;
                IsPaused = state.Paused;
                return Rendered();

            case AskConflict or AskPassword or AskConfirm when Phase == WindowPhase.Running:
                _prompts.Enqueue(message);
                return _prompts.Count > 1 ? WindowUpdate.Nothing : Prompted();

            case Complete { Result: null }:
                return CloseNow([]);

            case Complete complete:
                _prompts.Clear();
                PauseAvailable = false;
                IsPaused = false;
                Result = complete.Result;
                Phase = WindowPhase.Result;
                return ShowOrRefresh();

            default:
                return WindowUpdate.Nothing;
        }
    }

    /// <summary>What a person did in the own window (T-F268): Esc without a prompt cancels as it always did.</summary>
    public WindowUpdate Act(RowAction action) => action switch
    {
        RowAction.TogglePause => TogglePause(),
        RowAction.Close => UserClosed(),
        RowAction.Conflict c => AnswerConflict(c.Choice, c.ApplyToAll),
        RowAction.Password p => SubmitPassword(p.Value, p.ApplyToRemaining),
        RowAction.DeclinePassword => DeclinePassword(),
        RowAction.Confirm c => AnswerConfirm(c.Yes),
        RowAction.Escape e => Escape(e.ApplyToAllChecked),
        _ => throw new InvalidOperationException($"No input for {action.GetType().Name}."),
    };

    /// <summary>
    /// T-F578: Pause or Resume pressed. Asks Shell for the other state and changes nothing here: the
    /// button changes when Shell's <see cref="PauseState"/> says the gate did.
    /// </summary>
    public WindowUpdate TogglePause() =>
        CanTogglePause ? new WindowUpdate(WindowCommand.None, [new PauseRequested(!IsPaused)]) : WindowUpdate.Nothing;

    /// <summary>The conflict prompt's buttons.</summary>
    public WindowUpdate AnswerConflict(ConflictChoice choice, bool applyToAll) =>
        Prompt is AskConflict ask ? Answered(new ConflictAnswer(ask.RequestId, choice, applyToAll)) : WindowUpdate.Nothing;

    /// <summary>OK or Enter in the password prompt. <paramref name="password"/> is sent as typed, empty included.</summary>
    public WindowUpdate SubmitPassword(string password, bool applyToRemaining) =>
        Prompt is AskPassword ask
            ? Answered(new PasswordAnswer(ask.RequestId, password, applyToRemaining && ask.CanApplyToRemaining))
            : WindowUpdate.Nothing;

    /// <summary>The yes/no question's buttons (T-F217).</summary>
    public WindowUpdate AnswerConfirm(bool confirmed) =>
        Prompt is AskConfirm ask ? Answered(new ConfirmAnswer(ask.RequestId, confirmed)) : WindowUpdate.Nothing;

    /// <summary>Skip archive: this archive stays closed, the operation goes on.</summary>
    public WindowUpdate DeclinePassword() =>
        Prompt is AskPassword ask ? Answered(new PasswordAnswer(ask.RequestId, null, false)) : WindowUpdate.Nothing;

    /// <summary>
    /// Esc answers an open prompt the way the Win32 dialogs' IDCANCEL did (Skip with the checkbox as
    /// ticked; no password; no to a question); without a prompt it is <see cref="UserClosed"/>.
    /// </summary>
    public WindowUpdate Escape(bool applyToAllChecked) => Prompt switch
    {
        AskConflict => AnswerConflict(ConflictChoice.Skip, applyToAllChecked),
        AskPassword => DeclinePassword(),
        AskConfirm => AnswerConfirm(false),
        _ => UserClosed(),
    };

    /// <summary>The host's one-shot timer, started when <see cref="Begin"/> arrived.</summary>
    public WindowUpdate ShowDelayElapsed() =>
        Phase == WindowPhase.Running && !IsVisible ? ShowOrRefresh() : WindowUpdate.Nothing;

    /// <summary>
    /// Cancel, Close, Esc or the title bar's X. While the operation runs this cancels it: the whole
    /// Explorer command stops (T-F269), and the window says so until Shell has stopped the run and
    /// cleaned up, then closes on its <see cref="Complete"/>. Closed again meanwhile, it closes at
    /// once: a wind-down that never ends must not leave a window nobody can close. Before its <see cref="Begin"/> it is
    /// cancelled and closed in one: Shell takes <see cref="WindowClosed"/> alone for a window gone, and works on without it.
    /// </summary>
    public WindowUpdate UserClosed() => Phase switch
    {
        WindowPhase.Closed => WindowUpdate.Nothing,
        WindowPhase.Running => StartCancelling(),
        WindowPhase.Starting => CloseNow([new CancelRequested()]),
        _ => CloseNow([]),
    };

    // Shell answers an open prompt itself once told to cancel, and what the run still reports is
    // no longer news: the window drops both.
    private WindowUpdate StartCancelling()
    {
        Phase = WindowPhase.Cancelling;
        _prompts.Clear();
        PauseAvailable = false;
        IsPaused = false;
        CurrentFile = null;
        return new WindowUpdate(IsVisible ? WindowCommand.Refresh : WindowCommand.None, [new CancelRequested()]);
    }

    /// <summary>
    /// Shell's end of the pipe closed. A result already on screen stays until the user closes it;
    /// anything else has nobody left to report to.
    /// </summary>
    public WindowUpdate ShellDisconnected()
    {
        if (Phase is WindowPhase.Result or WindowPhase.Closed)
            return WindowUpdate.Nothing;
        Phase = WindowPhase.Closed;
        return new WindowUpdate(WindowCommand.Close, []);
    }

    private WindowUpdate Rendered() =>
        IsVisible ? new WindowUpdate(WindowCommand.Refresh, []) : WindowUpdate.Nothing;

    private WindowUpdate Prompted()
    {
        if (IsVisible)
            return new WindowUpdate(WindowCommand.Activate, []);
        IsVisible = true;
        return new WindowUpdate(WindowCommand.Show, []);
    }

    private WindowUpdate Answered(ProtocolMessage answer)
    {
        _prompts.Dequeue();
        WindowCommand next = _prompts.Count > 0 ? WindowCommand.Activate : WindowCommand.Refresh;
        return new WindowUpdate(next, [answer]);
    }

    private WindowUpdate ShowOrRefresh()
    {
        if (IsVisible)
            return new WindowUpdate(WindowCommand.Refresh, []);
        IsVisible = true;
        return new WindowUpdate(WindowCommand.Show, []);
    }

    private WindowUpdate CloseNow(ProtocolMessage[] first)
    {
        Phase = WindowPhase.Closed;
        return new WindowUpdate(WindowCommand.Close, [.. first, new WindowClosed()]);
    }
}
