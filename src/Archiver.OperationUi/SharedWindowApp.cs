using Archiver.OperationUi.Core;
using Archiver.OperationUi.Protocol;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.XamlTypeInfo;

namespace Archiver.OperationUi;

/// <summary>What the shared window's pipe reported: a Shell connected, sent a message, or (null) went away.</summary>
internal sealed record ServerEvent(int Id, bool Connected, ProtocolMessage? Message);

/// <summary>
/// T-F642: <c>--serve</c>, the code-only WinUI application of the one shared operation window. Everything happens on
/// the UI thread: the pipe's events arrive through <see cref="UiInbox{T}"/>, <see cref="OperationListModel"/> decides,
/// this class sends, closes connections, times each row's show delay, and exits a while after the last row went.
/// </summary>
internal sealed partial class SharedWindowApp : Application, IXamlMetadataProvider, IDisposable
{
    /// <summary>Hidden and empty this long, the window exits; a command run right after the last keeps it (decision 6).</summary>
    public static readonly TimeSpan ExitDelay = TimeSpan.FromSeconds(3);

    // The Shell that started this process connects at once; none for this long means it gave up.
    private static readonly TimeSpan FirstShellDelay = TimeSpan.FromSeconds(10);

    private readonly XamlControlsXamlMetaDataProvider _provider = new();
    private readonly SharedWindowServer _server;
    private readonly UiInbox<ServerEvent> _inbox;
    private readonly OperationListModel _list = new();
    private readonly Dictionary<int, DispatcherQueueTimer> _showTimers = [];
    private SharedOperationWindow? _window;
    private DispatcherQueueTimer? _exitTimer;
    private bool _progressToRender;

    public SharedWindowApp(SharedWindowServer server, UiInbox<ServerEvent> inbox)
    {
        _server = server;
        _inbox = inbox;
    }

    public IXamlType GetXamlType(Type type) => _provider.GetXamlType(type);

    public IXamlType GetXamlType(string fullName) => _provider.GetXamlType(fullName);

    public XmlnsDefinition[] GetXmlnsDefinitions() => _provider.GetXmlnsDefinitions();

    public void Dispose()
    {
        _server.Dispose();
        _window?.Dispose();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        Resources.MergedDictionaries.Add(new XamlControlsResources());
        _window = new SharedOperationWindow(
            _list,
            (id, action) => Execute(_list.Act(id, action)),
            () => Execute(_list.CloseAll()),
            () => Execute(_list.ConfirmCloseAll()));

        DispatcherQueue dispatcher = _window.DispatcherQueue;
        _exitTimer = dispatcher.CreateTimer();
        _exitTimer.IsRepeating = false;
        _exitTimer.Tick += (_, _) => ExitIfEmpty();
        StartExitTimer(FirstShellDelay);
        _inbox.Attach(e => dispatcher.TryEnqueue(() => OnServerEvent(e)));
    }

    private void OnServerEvent(ServerEvent e)
    {
        if (e.Connected)
        {
            Execute(_list.Connect(e.Id));
            return;
        }
        if (e.Message is null)
        {
            StopShowTimer(e.Id);
            Execute(_list.Disconnected(e.Id));
            return;
        }
        if (e.Message is Begin begin && _list.Row(e.Id) is { Phase: WindowPhase.Starting })
            StartShowTimer(e.Id, OperationWindowModel.ShowDelayFor(begin));
        ListUpdate update = _list.Receive(e.Id, e.Message);
        if (e.Message is Progress && update is { Command: ListCommand.Refresh, Send: [], EndConnections: [] })
            RenderProgressSoon();
        else
            Execute(update);
    }

    // Many rows report many times a second, and a render draws them all: the reports waiting in the queue get one render
    // together. Only progress waits; a question, a result or a click is drawn before anything else can be pressed.
    private void RenderProgressSoon()
    {
        if (_progressToRender)
            return;
        _progressToRender = _window!.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            _progressToRender = false;
            if (_list.VisibleRows().Count > 0)
                _window!.Render();
        });
    }

    private void Execute(ListUpdate update)
    {
        foreach (Outgoing outgoing in update.Send)
            _server.Send(outgoing.Row, outgoing.Message);
        foreach (int id in update.EndConnections)
        {
            StopShowTimer(id);
            _server.End(id);
        }

        switch (update.Command)
        {
            case ListCommand.None:
                break;
            case ListCommand.Refresh:
                _window!.Render();
                break;
            case ListCommand.Show:
                _window!.Show();
                break;
            case ListCommand.Activate:
                _window!.ActivatePrompt(update.AskingRow);
                break;
            case ListCommand.AskCloseAll:
                _window!.AskCloseAll();
                break;
            case ListCommand.Hide:
                _window!.Hide();
                break;
            case ListCommand.Close:
                _window!.Hide();
                StartExitTimer(ExitDelay);
                break;
            default:
                throw new InvalidOperationException($"No window command for {update.Command}.");
        }
    }

    private void StartShowTimer(int id, TimeSpan delay)
    {
        StopShowTimer(id);
        DispatcherQueueTimer timer = _window!.DispatcherQueue.CreateTimer();
        timer.Interval = delay;
        timer.IsRepeating = false;
        timer.Tick += (_, _) =>
        {
            StopShowTimer(id);
            Execute(_list.ShowDelayElapsed(id));
        };
        _showTimers[id] = timer;
        timer.Start();
    }

    private void StopShowTimer(int id)
    {
        if (_showTimers.Remove(id, out DispatcherQueueTimer? timer))
            timer.Stop();
    }

    private void StartExitTimer(TimeSpan delay)
    {
        _exitTimer!.Stop();
        _exitTimer.Interval = delay;
        _exitTimer.Start();
    }

    // A Shell that connected meanwhile keeps the window; otherwise later ones are refused as Closing and start a new one.
    private void ExitIfEmpty()
    {
        if (!_list.BeginExit())
            return;
        _server.StopAccepting();
        _window!.Close();
        Dispose();
        Exit();
    }
}
