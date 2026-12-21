using Archiver.OperationUi.Core;
using Archiver.Taskbar;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Graphics;

namespace Archiver.OperationUi;

/// <summary>
/// The window of one operation over its own two pipes (T-F268): one <see cref="OperationView"/> in full, built in
/// code. Every decision comes back from the model as a <see cref="WindowUpdate"/> for <see cref="HelperApp"/> to carry
/// out. The window itself is <see cref="OperationWindowFrame"/>'s, shared with the stacked window (T-F642).
/// </summary>
internal sealed partial class OperationWindow : IDisposable
{
    private readonly OperationWindowModel _model;
    private readonly Action<WindowUpdate> _execute;
    private readonly OperationWindowFrame _frame;
    private readonly OperationView _view;
    private readonly TaskbarButton _taskbar;
    private DispatcherQueueTimer? _showTimer;
    private (double Width, double Height)? _fittedClient;

    public OperationWindow(OperationWindowModel model, Action<WindowUpdate> execute)
    {
        _model = model;
        _execute = execute;
        _frame = new OperationWindowFrame();
        _view = new OperationView(model, action => _execute(action.ApplyTo(_model)));
        _frame.SetContent(_view.Root);
        _frame.ThemeChanged += _view.ApplyThemeBrushes;
        _view.ApplyThemeBrushes();
        // An open prompt: Esc is its own "cancel" (Skip / no password); without one it cancels, as it always has here.
        _frame.EscapePressed += _view.Escape;
        _frame.CopyPressed += _view.TryCopy;
        // The title bar's X is the same as Cancel while the operation runs (T-F269), and Close after.
        _frame.CloseRequested += () => _execute(_model.UserClosed());
        _frame.DpiChanged += () => Render();
        _taskbar = new TaskbarButton(_frame.Hwnd);
    }

    public DispatcherQueue DispatcherQueue => _frame.Window.DispatcherQueue;

    public void StartShowTimer(TimeSpan delay)
    {
        _showTimer = _frame.Window.DispatcherQueue.CreateTimer();
        _showTimer.Interval = delay;
        _showTimer.IsRepeating = false;
        _showTimer.Tick += (_, _) => _execute(_model.ShowDelayElapsed());
        _showTimer.Start();
    }

    public void Render()
    {
        _frame.Window.Title = _model.Title;
        // T-F432: before the window shows there is no button yet; TaskbarButton shows it then.
        _taskbar.Show((uint)_model.IndicatorState, _model.IndicatorPercent);
        _frame.SetRightToLeft(_model.RightToLeft);

        // The view changed under the focused control (an answered prompt's button, or Cancel when
        // the result arrives): move focus to the new view's default so Enter and Esc keep working.
        bool viewChanged = _view.Render(endedUnexpectedly: false);
        AppWindow appWindow = _frame.Window.AppWindow;
        if (appWindow.IsVisible)
        {
            SizeInt32 client = appWindow.ClientSize;
            if (WindowFit.ShouldFit(viewChanged, client.Width, client.Height, _frame.Scale(), _fittedClient))
                _fittedClient = _frame.FitOneOperation();
            if (viewChanged)
                _view.FocusDefault();
        }
    }

    /// <summary>A prompt came up while the window shows: bring it forward and focus the prompt.</summary>
    public void ActivatePrompt()
    {
        Render();
        _frame.Window.Activate();
        _view.FocusDefault();
    }

    /// <summary>First show: size to the content, center on the work area, take the foreground.</summary>
    public void ShowNow()
    {
        Render();
        _fittedClient = _frame.FitOneOperation();
        _frame.CenterOnWorkArea();
        _frame.Window.Activate();
        _view.FocusDefault();
    }

    public void CloseNow()
    {
        _showTimer?.Stop();
        Dispose();
        _frame.Close();
    }

    public void Dispose() => _taskbar.Dispose();
}
