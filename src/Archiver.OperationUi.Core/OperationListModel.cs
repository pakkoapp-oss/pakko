using Archiver.OperationUi.Protocol;

namespace Archiver.OperationUi.Core;

/// <summary>What the shared window's host does after an input (T-F642).</summary>
public enum ListCommand
{
    None,

    /// <summary>Re-render; rows may have come or gone, so the size is fitted again.</summary>
    Refresh,

    /// <summary>The first row became visible: show the window.</summary>
    Show,

    /// <summary>A prompt came up: render, bring the window forward.</summary>
    Activate,

    /// <summary>The title bar's X with operations unfinished: ask whether to cancel them all.</summary>
    AskCloseAll,

    /// <summary>No row is left to see, but some are not finished: hide the window, the process stays for them.</summary>
    Hide,

    /// <summary>No row is left: hide the window; the host exits after a short wait unless a Shell connects.</summary>
    Close,
}

/// <summary>A message for the Shell behind one row.</summary>
public sealed record Outgoing(int Row, ProtocolMessage Message);

/// <summary>
/// The host's next step, the messages to send first, and the connections to close after sending.
/// </summary>
public sealed record ListUpdate(ListCommand Command, IReadOnlyList<Outgoing> Send, IReadOnlyList<int> EndConnections)
{
    public static readonly ListUpdate Nothing = new(ListCommand.None, [], []);

    /// <summary>With <see cref="ListCommand.Activate"/>: the row whose prompt came up.</summary>
    public int? AskingRow { get; init; }
}

/// <summary>One Shell's operation in the shared window.</summary>
public sealed class ListRow(int id)
{
    public int Id { get; } = id;

    public OperationWindowModel Model { get; } = new();

    /// <summary>Its Shell went away while the row was shown and running (decision 8): only Close is left.</summary>
    public bool EndedUnexpectedly { get; internal set; }

    internal bool IsShown => Model.IsVisible && Model.Phase != WindowPhase.Closed;

    /// <summary>Only its Close is left: a result, or its Shell gone.</summary>
    public bool IsFinished => EndedUnexpectedly || Model.Phase == WindowPhase.Result;
}

/// <summary>
/// T-F642: the one operation window's logic without WinUI. A row per Shell connection, each an
/// <see cref="OperationWindowModel"/> fed only its own Shell's messages; this class decides what the window as a whole
/// does, and closing the whole window (decision 9 of the plan).
/// </summary>
public sealed class OperationListModel
{
    private readonly List<ListRow> _rows = [];
    private bool _exiting;

    /// <summary>Cancel all was chosen and a row still winds down; results left on screen are not waited for.</summary>
    public bool IsClosingAll
    {
        get => field && _rows.Exists(r => !r.IsFinished);
        private set;
    }

    /// <summary>The window has shown two rows at once; it keeps the compact rows until it closes.</summary>
    public bool IsStacked { get; private set; }

    public IReadOnlyList<ListRow> VisibleRows => [.. _rows.Where(r => r.IsShown)];

    /// <summary>Rows still running or not yet shown: the number the close-all question names.</summary>
    public int UnfinishedCount => _rows.Count(r => !r.EndedUnexpectedly && r.Model.Phase is WindowPhase.Starting or WindowPhase.Running);

    public OperationWindowModel? Row(int id) => Find(id)?.Model;

    /// <summary>The taskbar: red while a row shows an error, yellow while one waits or is paused, else the running rows.</summary>
    public TaskbarProgressState IndicatorState
    {
        get
        {
            IReadOnlyList<ListRow> shown = VisibleRows;
            if (shown.Any(r => r.EndedUnexpectedly || r.Model.IndicatorState == TaskbarProgressState.Error))
                return TaskbarProgressState.Error;
            if (shown.Any(r => r.Model.IndicatorState == TaskbarProgressState.Paused))
                return TaskbarProgressState.Paused;
            return shown.Any(r => r.Model.IndicatorState == TaskbarProgressState.Normal)
                ? TaskbarProgressState.Normal
                : TaskbarProgressState.None;
        }
    }

    /// <summary>The mean of the running rows' own percentages (Progress carries no bytes to weigh them by).</summary>
    public int IndicatorPercent
    {
        get
        {
            int[] running = [.. VisibleRows.Where(r => !r.EndedUnexpectedly && r.Model.Phase == WindowPhase.Running)
                .Select(r => r.Model.IndicatorPercent)];
            int mean = running.Length == 0 ? 0 : (int)(running.Sum(p => (long)p) / running.Length);
            return IndicatorState is TaskbarProgressState.Paused or TaskbarProgressState.Error
                ? Math.Max(mean, OperationWindowModel.MinimumVisiblePercent)
                : mean;
        }
    }

    /// <summary>A Shell connected. Throws when <paramref name="id"/> is already a row: the host numbers connections.</summary>
    public ListUpdate Connect(int id)
    {
        if (Find(id) is not null)
            throw new InvalidOperationException($"Connection {id} is already a row.");
        if (_exiting || IsClosingAll)
            return Refuse(id, RefusalReason.Closing);
        if (_rows.Count >= SharedWindowName.MostRows)
            return Refuse(id, RefusalReason.Full);

        IsClosingAll = false;
        _rows.Add(new ListRow(id));
        return new ListUpdate(ListCommand.None, [new Outgoing(id, new HelperReady(FrameCodec.ProtocolVersion))], []);
    }

    /// <summary>
    /// The host's wait after the last row went is over. True: exit now, every later connection is refused as
    /// <see cref="RefusalReason.Closing"/>; false: a Shell connected meanwhile, stay.
    /// </summary>
    public bool BeginExit()
    {
        if (_rows.Count > 0)
            return false;
        _exiting = true;
        return true;
    }

    public ListUpdate Receive(int id, ProtocolMessage message) =>
        Find(id) is { EndedUnexpectedly: false } row ? Apply(row, row.Model.Receive(message)) : ListUpdate.Nothing;

    public ListUpdate ShowDelayElapsed(int id) =>
        Find(id) is { } row && !IsClosingAll ? Apply(row, row.Model.ShowDelayElapsed()) : ListUpdate.Nothing;

    public ListUpdate TogglePause(int id) => On(id, m => m.TogglePause());

    public ListUpdate AnswerConflict(int id, ConflictChoice choice, bool applyToAll) => On(id, m => m.AnswerConflict(choice, applyToAll));

    public ListUpdate SubmitPassword(int id, string password, bool applyToRemaining) =>
        On(id, m => m.SubmitPassword(password, applyToRemaining));

    public ListUpdate AnswerConfirm(int id, bool confirmed) => On(id, m => m.AnswerConfirm(confirmed));

    public ListUpdate DeclinePassword(int id) => On(id, m => m.DeclinePassword());

    /// <summary>
    /// Esc answers the focused row's prompt, and closes a lone operation's result as its own window did; otherwise it
    /// does nothing (one key must not cancel or dismiss one of many).
    /// </summary>
    public ListUpdate Escape(int id, bool applyToAllChecked)
    {
        if (Find(id) is not { } row)
            return ListUpdate.Nothing;
        if (row.Model.Prompt is not null)
            return On(id, m => m.Escape(applyToAllChecked));
        return row.IsFinished && !IsStacked ? CloseRow(id) : ListUpdate.Nothing;
    }

    /// <summary>What a person did in one row's view, routed to that row alone.</summary>
    public ListUpdate Act(int id, RowAction action) => action switch
    {
        RowAction.TogglePause => TogglePause(id),
        RowAction.Close => CloseRow(id),
        RowAction.Conflict c => AnswerConflict(id, c.Choice, c.ApplyToAll),
        RowAction.Password p => SubmitPassword(id, p.Value, p.ApplyToRemaining),
        RowAction.DeclinePassword => DeclinePassword(id),
        RowAction.Confirm c => AnswerConfirm(id, c.Yes),
        RowAction.Escape e => Escape(id, e.ApplyToAllChecked),
        _ => throw new InvalidOperationException($"No input for {action.GetType().Name}."),
    };

    /// <summary>A row's Cancel or Close button: cancels its running operation, or removes its result.</summary>
    public ListUpdate CloseRow(int id)
    {
        if (Find(id) is not { } row)
            return ListUpdate.Nothing;
        if (row.EndedUnexpectedly)
            return Removed(row, []);
        return Apply(row, row.Model.UserClosed());
    }

    /// <summary>
    /// The title bar's X or Alt+F4. Operations unfinished: ask. Only results and rows already cancelling left: close
    /// at once, each Shell finishes its cancel on its own.
    /// </summary>
    public ListUpdate CloseAll() =>
        UnfinishedCount > 0 ? new ListUpdate(ListCommand.AskCloseAll, [], []) : CloseEverything();

    /// <summary>The close-all question's Yes (its No changes nothing): decision 9's table, row by row.</summary>
    public ListUpdate ConfirmCloseAll()
    {
        IsClosingAll = true;
        var send = new List<Outgoing>();
        var end = new List<int>();
        foreach (ListRow row in _rows.ToArray())
        {
            if (row.EndedUnexpectedly)
            {
                Forget(row);
                continue;
            }
            // Between its HelperReady and its Begin a Shell takes WindowClosed alone for a window gone, not for a cancel.
            if (row.Model.Phase == WindowPhase.Starting)
                send.Add(new Outgoing(row.Id, new CancelRequested()));
            WindowUpdate update = row.Model.Phase == WindowPhase.Cancelling ? WindowUpdate.Nothing : row.Model.UserClosed();
            send.AddRange(update.Send.Select(m => new Outgoing(row.Id, m)));
            if (update.Command == WindowCommand.Close)
            {
                Forget(row);
                end.Add(row.Id);
            }
        }
        return new ListUpdate(AfterRowsWent(wasShown: true), send, end);
    }

    /// <summary>A Shell's connection ended (EOF or a broken pipe).</summary>
    public ListUpdate Disconnected(int id)
    {
        if (Find(id) is not { } row)
            return ListUpdate.Nothing;
        if (row.Model.Phase == WindowPhase.Result || row.EndedUnexpectedly)
            return ListUpdate.Nothing;
        if (row.IsShown && row.Model.Phase == WindowPhase.Running)
        {
            row.EndedUnexpectedly = true;
            return new ListUpdate(ListCommand.Refresh, [], []);
        }
        row.Model.ShellDisconnected();
        return Removed(row, []);
    }

    /// <summary>
    /// The row whose default button takes the keyboard focus after a render, or null to leave it where it is.
    /// </summary>
    /// <param name="focused">The row that had the focus before the render; null when none had.</param>
    /// <param name="asking">The row whose prompt just came up.</param>
    /// <param name="changed">The rows whose view changed: a prompt answered, a result, an unexpected end.</param>
    /// <remarks>
    /// A key press aimed at one row must never answer another (decision 11): a prompt takes the focus unless the focused
    /// row has a question of its own open, and a result only within its own row.
    /// </remarks>
    public int? FocusTarget(int? focused, int? asking, IReadOnlyList<int> changed)
    {
        if (asking is { } row)
            return focused is { } other && other != row && Find(other)?.Model.Prompt is not null ? null : row;
        if (focused is { } current)
            return changed.Contains(current) ? current : null;
        return changed.Count > 0 ? changed[0] : null;
    }

    private ListUpdate On(int id, Func<OperationWindowModel, WindowUpdate> input) =>
        Find(id) is { EndedUnexpectedly: false } row ? Apply(row, input(row.Model)) : ListUpdate.Nothing;

    private ListUpdate Apply(ListRow row, WindowUpdate update)
    {
        Outgoing[] send = [.. update.Send.Select(m => new Outgoing(row.Id, m))];
        switch (update.Command)
        {
            case WindowCommand.Close:
                return Removed(row, send);
            case WindowCommand.Show:
                bool windowShown = _shownBefore.Count > 0;
                _shownBefore.Add(row.Id);
                if (_shownBefore.Count > 1)
                    IsStacked = true;
                if (!windowShown)
                    return new ListUpdate(ListCommand.Show, send, []);
                // A row whose question came before its show delay: the window may be behind Explorer.
                return row.Model.Prompt is null ? new ListUpdate(ListCommand.Refresh, send, []) : Asking(row, send);
            case WindowCommand.Activate:
                return Asking(row, send);
            case WindowCommand.Refresh:
                return new ListUpdate(ListCommand.Refresh, send, []);
            case WindowCommand.None:
                return send.Length == 0 ? ListUpdate.Nothing : new ListUpdate(ListCommand.None, send, []);
            default:
                throw new InvalidOperationException($"No list command for {update.Command}.");
        }
    }

    // Rows the window has shown, in the order they came; a row's model forgets IsVisible once closed.
    private readonly HashSet<int> _shownBefore = [];

    private static ListUpdate Asking(ListRow row, Outgoing[] send) =>
        new(ListCommand.Activate, send, []) { AskingRow = row.Id };

    private ListUpdate Removed(ListRow row, Outgoing[] send)
    {
        bool wasShown = Forget(row);
        return new ListUpdate(AfterRowsWent(wasShown), send, [row.Id]);
    }

    // True when the window had shown it.
    private bool Forget(ListRow row)
    {
        _rows.Remove(row);
        return _shownBefore.Remove(row.Id);
    }

    private ListCommand AfterRowsWent(bool wasShown)
    {
        if (_rows.Count == 0)
            return Closed();
        if (!wasShown)
            return ListCommand.None;
        if (_shownBefore.Count > 0)
            return ListCommand.Refresh;
        // Only rows not shown yet are left: an empty window would stand there until one is. The next starts it afresh.
        IsStacked = false;
        return ListCommand.Hide;
    }

    private ListUpdate CloseEverything()
    {
        var send = new List<Outgoing>();
        var end = new List<int>();
        foreach (ListRow row in _rows)
        {
            if (!row.EndedUnexpectedly && row.Model.Phase != WindowPhase.Closed)
                send.Add(new Outgoing(row.Id, new WindowClosed()));
            end.Add(row.Id);
        }
        _rows.Clear();
        return new ListUpdate(Closed(), send, end);
    }

    private ListCommand Closed()
    {
        // Hidden and empty, the window still takes a Shell that comes before the host's wait ends.
        _shownBefore.Clear();
        IsStacked = false;
        IsClosingAll = false;
        return ListCommand.Close;
    }

    private static ListUpdate Refuse(int id, RefusalReason reason) =>
        new(ListCommand.None, [new Outgoing(id, new Refused(reason))], [id]);

    private ListRow? Find(int id) => _rows.Find(r => r.Id == id);
}
