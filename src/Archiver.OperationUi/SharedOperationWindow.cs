using System.Globalization;
using Archiver.OperationUi.Core;
using Archiver.OperationUi.Protocol;
using Archiver.Taskbar;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;

namespace Archiver.OperationUi;

/// <summary>
/// T-F642: the one window of every Explorer operation, a row per Shell. It only renders
/// <see cref="OperationListModel"/>; what a person does goes back to <see cref="SharedWindowApp"/>. One operation shows
/// as the own window always did; from two on, compact rows stacked top to bottom, newest last, scrolling past
/// <see cref="WindowFit.MaxStackHeight"/>. Rows are built in code in a StackPanel: no templates or bindings (AOT), and
/// 64 rows need no virtualization.
/// </summary>
internal sealed partial class SharedOperationWindow : IDisposable
{
    private readonly OperationListModel _list;
    private readonly Action<int, RowAction> _act;
    private readonly OperationWindowFrame _frame;
    private readonly TaskbarButton _taskbar;
    private readonly StackPanel _rows = new();
    private readonly ScrollViewer _scroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly Dictionary<int, (OperationView View, Border Container)> _views = [];
    private readonly StackPanel _question = new() { Padding = new Thickness(16, 8, 16, 12), Spacing = 10, Visibility = Visibility.Collapsed };
    private readonly TextBlock _questionText = new() { FontSize = 14, TextWrapping = TextWrapping.Wrap };
    private readonly Button _cancelAll = new() { MinWidth = 120 };
    private readonly Button _keepRunning = new() { MinWidth = 120 };
    private string _layout = "";
    private (double Width, double Height)? _fittedClient;
    // Plan C: a row that ended clean stays in place while the pointer is over the stack (LeavingRows).
    private readonly LeavingRows _leaving = new();
    private readonly Dictionary<int, Border> _held = [];
    private readonly HashSet<int> _closedByHand = [];
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _holdTimer;

    /// <param name="act">A row's view reported what the person did.</param>
    /// <param name="closeAll">The title bar's X or Alt+F4.</param>
    /// <param name="confirmCloseAll">The close-all question's Cancel all.</param>
    public SharedOperationWindow(OperationListModel list, Action<int, RowAction> act, Action closeAll, Action confirmCloseAll)
    {
        _list = list;
        _act = act;
        _frame = new OperationWindowFrame();

        var content = new Grid();
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var questionButtons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        questionButtons.Children.Add(_cancelAll);
        questionButtons.Children.Add(_keepRunning);
        _question.Children.Add(_questionText);
        _question.Children.Add(questionButtons);
        // Keeping the operations is the accent and the default: Enter never cancels them all.
        _keepRunning.Style = WinRT.CastExtensions.As<Style>(Application.Current.Resources["AccentButtonStyle"]);
        _keepRunning.Click += (_, _) => HideQuestion();
        _cancelAll.Click += (_, _) =>
        {
            HideQuestion();
            confirmCloseAll();
        };
        AutomationProperties.SetAutomationId(_cancelAll, "CancelAllOperations");
        AutomationProperties.SetAutomationId(_keepRunning, "KeepRunning");
        _scroll.Content = _rows;
        Grid.SetRow(_scroll, 1);
        content.PointerEntered += (_, _) => _leaving.PointerMoved(inside: true);
        // A window shown or brought forward under a resting pointer gets no PointerEntered: its first move counts too.
        content.PointerMoved += (_, _) => _leaving.PointerMoved(inside: true);
        // PointerExited bubbles up from every button and text the pointer leaves: only a point outside the content is outside.
        content.PointerExited += (_, e) =>
        {
            Windows.Foundation.Point at = e.GetCurrentPoint(content).Position;
            if (at.X < 0 || at.Y < 0 || at.X >= content.ActualWidth || at.Y >= content.ActualHeight)
                Drop(_leaving.PointerMoved(inside: false));
        };
        content.Children.Add(_question);
        content.Children.Add(_scroll);
        _frame.SetContent(content);

        _frame.ThemeChanged += () =>
        {
            foreach ((OperationView view, Border container) in _views.Values)
            {
                view.ApplyThemeBrushes();
                container.BorderBrush = Separator();
            }
        };
        _frame.EscapePressed += Escape;
        _frame.CopyPressed += () => FocusedRow() is { } id && _views[id].View.TryCopy();
        _frame.CloseRequested += closeAll;
        _frame.DpiChanged += () =>
        {
            _layout = "";
            Render();
        };
        _taskbar = new TaskbarButton(_frame.Hwnd);
    }

    public Microsoft.UI.Dispatching.DispatcherQueue DispatcherQueue => _frame.Window.DispatcherQueue;

    public void Render()
    {
        IReadOnlyList<ListRow> rows = _list.VisibleRows;
        bool compact = _list.IsStacked;
        _frame.Window.Title = rows.Count == 1 && !compact ? rows[0].Model.Title : "Pakko";
        _taskbar.Show((uint)_list.IndicatorState, _list.IndicatorPercent);
        if (rows.Count > 0)
            _frame.SetRightToLeft(rows[0].Model.RightToLeft);

        SyncViews(rows);
        bool anyViewChanged = false;
        int? changedRow = null;
        for (int i = 0; i < rows.Count; i++)
        {
            ListRow row = rows[i];
            (OperationView view, Border container) = _views[row.Id];
            view.SetCompact(compact);
            container.BorderThickness = new Thickness(0, 0, 0, compact && i < rows.Count - 1 ? 1 : 0);
            if (view.Render(row.EndedUnexpectedly))
            {
                anyViewChanged = true;
                changedRow ??= row.Id;
            }
        }
        RenderQuestionText();

        // Fitted again only when a row came or went or changed its kind, never on progress (plan, section C).
        string layout = Layout(rows, compact);
        bool layoutChanged = layout != _layout;
        _layout = layout;
        AppWindow appWindow = _frame.Window.AppWindow;
        if (appWindow.IsVisible && rows.Count > 0)
        {
            if (compact)
            {
                if (layoutChanged || anyViewChanged)
                    FitStack();
            }
            else
            {
                SizeInt32 client = appWindow.ClientSize;
                if (WindowFit.ShouldFit(anyViewChanged || layoutChanged, client.Width, client.Height, _frame.Scale(), _fittedClient))
                    _fittedClient = _frame.FitOneOperation();
            }
            if (changedRow is { } id && !AnotherRowIsTyping(id))
                _views[id].View.FocusDefault();
        }
    }

    /// <summary>The first row became visible: size, center (first show only), take the foreground.</summary>
    public void Show()
    {
        _layout = "";
        Render();
        if (_list.IsStacked)
            FitStack();
        else
            _fittedClient = _frame.FitOneOperation();
        _frame.CenterOnWorkArea();
        _frame.Window.Activate();
        if (_list.VisibleRows is [var first, ..])
            _views[first.Id].View.FocusDefault();
    }

    /// <summary>
    /// A prompt came up: render and bring the window forward. Focus goes to the first row asking, unless a password is
    /// being typed in another row: what is typed is never taken away (decision 11).
    /// </summary>
    public void ActivatePrompt()
    {
        Render();
        _frame.Window.Activate();
        if (_list.VisibleRows.FirstOrDefault(r => r.Model.Prompt is not null) is { } asking && !AnotherRowIsTyping(asking.Id))
            _views[asking.Id].View.FocusDefault();
    }

    /// <summary>Decision 9: the X with operations unfinished asks, inside the window, whether to cancel them all.</summary>
    public void AskCloseAll()
    {
        _question.Visibility = Visibility.Visible;
        RenderQuestionText();
        _layout = "";
        Render();
        _frame.Window.Activate();
        _keepRunning.Focus(FocusState.Programmatic);
    }

    /// <summary>No row is left: hide until the next Shell, or the host's exit.</summary>
    public void Hide()
    {
        HideQuestion();
        _holdTimer?.Stop();
        _leaving.Release();
        _held.Clear();
        _closedByHand.Clear();
        _frame.Window.AppWindow.Hide();
        _rows.Children.Clear();
        _views.Clear();
        _layout = "";
        _fittedClient = null;
        _taskbar.Show((uint)TaskbarProgressState.None, 0);
    }

    public void Close()
    {
        _holdTimer?.Stop();
        Dispose();
        _frame.Close();
    }

    public void Dispose() => _taskbar.Dispose();

    private void SyncViews(IReadOnlyList<ListRow> rows)
    {
        var visible = new HashSet<int>(rows.Select(r => r.Id));
        foreach (int gone in _views.Keys.Where(id => !visible.Contains(id)).ToArray())
        {
            Border container = _views[gone].Container;
            _views.Remove(gone);
            // A row closed by hand goes at once: the click that closed it is the one the person aimed.
            if (!_closedByHand.Remove(gone) && _leaving.Leave(gone, _list.IsStacked))
            {
                container.IsHitTestVisible = false;
                container.Opacity = 0.5;
                _held[gone] = container;
                StartHoldTimer();
            }
            else
            {
                _rows.Children.Remove(container);
            }
        }
        foreach (ListRow row in rows)
        {
            if (_views.ContainsKey(row.Id))
                continue;
            int id = row.Id;
            var view = new OperationView(row.Model, action =>
            {
                if (action is RowAction.Close)
                    _closedByHand.Add(id);
                _act(id, action);
            }, automationSuffix: id.ToString(CultureInfo.InvariantCulture));
            view.ApplyThemeBrushes();
            var container = new Border { Child = view.Root, BorderBrush = Separator() };
            _views[id] = (view, container);
            _rows.Children.Add(container);
        }
    }

    private void StartHoldTimer()
    {
        if (_holdTimer is null)
        {
            _holdTimer = DispatcherQueue.CreateTimer();
            _holdTimer.Interval = LeavingRows.HoldAtMost;
            _holdTimer.IsRepeating = false;
            _holdTimer.Tick += (_, _) => Drop(_leaving.Release());
        }
        if (!_holdTimer.IsRunning)
            _holdTimer.Start();
    }

    // The held rows go together, and the stack is fitted once for all of them.
    private void Drop(IReadOnlyList<int> released)
    {
        bool any = false;
        foreach (int id in released)
        {
            if (_held.Remove(id, out Border? container))
            {
                _rows.Children.Remove(container);
                any = true;
            }
        }
        if (!any)
            return;
        _holdTimer?.Stop();
        _layout = "";
        Render();
    }

    private void FitStack()
    {
        var heights = new List<double>(_views.Count + 1);
        foreach (UIElement child in _rows.Children)
            heights.Add(OperationWindowFrame.MeasuredHeight(child));
        if (_question.Visibility == Visibility.Visible)
            heights.Add(OperationWindowFrame.MeasuredHeight(_question));
        _fittedClient = _frame.FitStack(WindowFit.StackHeight(heights, _frame.WorkAreaHeightDip()));
    }

    // What decides the window's size: which rows, and what each shows; not their percentages.
    private string Layout(IReadOnlyList<ListRow> rows, bool compact) =>
        (compact ? "c" : "f") + (_question.Visibility == Visibility.Visible ? "q" : "") + string.Concat(rows.Select(r =>
            $"|{r.Id}:{r.Model.Phase}:{r.Model.Prompt?.GetType().Name}:{r.EndedUnexpectedly}:{r.Model.ItemLine is null}:{r.Model.CanTogglePause}"));

    private void RenderQuestionText()
    {
        if (_question.Visibility != Visibility.Visible || _list.VisibleRows is not [var first, ..])
            return;
        OperationWindowModel strings = first.Model;
        _questionText.Text = string.Format(CultureInfo.CurrentCulture, strings.Text(WindowStrings.CloseAllQuestion), _list.UnfinishedCount);
        _cancelAll.Content = strings.Text(WindowStrings.CancelAll);
        _keepRunning.Content = strings.Text(WindowStrings.KeepRunning);
    }

    private void HideQuestion()
    {
        if (_question.Visibility == Visibility.Collapsed)
            return;
        _question.Visibility = Visibility.Collapsed;
        _layout = "";
        Render();
    }

    // Esc closes the question, or answers the focused row's prompt; in the stack it never cancels (decision 10).
    private void Escape()
    {
        if (_question.Visibility == Visibility.Visible)
        {
            HideQuestion();
            return;
        }
        if (FocusedRow() is { } id)
            _views[id].View.Escape();
    }

    // The row holding the keyboard focus; with one row shown, that row.
    private int? FocusedRow()
    {
        if (FocusManager.GetFocusedElement(_frame.Window.Content.XamlRoot) is DependencyObject focused)
        {
            for (DependencyObject? node = focused; node is not null; node = VisualTreeHelper.GetParent(node))
            {
                foreach ((int id, (OperationView _, Border container)) in _views)
                {
                    if (ReferenceEquals(node, container))
                        return id;
                }
            }
        }
        return _views.Count == 1 ? _views.Keys.First() : null;
    }

    private bool AnotherRowIsTyping(int id) => _views.Any(v => v.Key != id && v.Value.View.IsTypingPassword);

    private static Brush Separator() => WinRT.CastExtensions.As<Brush>(Application.Current.Resources["DividerStrokeColorDefaultBrush"]);
}
