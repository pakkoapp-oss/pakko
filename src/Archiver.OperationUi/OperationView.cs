using Archiver.OperationUi.Core;
using Archiver.OperationUi.Protocol;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using VirtualKey = Windows.System.VirtualKey;

namespace Archiver.OperationUi;

/// <summary>
/// One operation, built in code (no XAML pages in this exe). It only renders <see cref="OperationWindowModel"/> and
/// reports what the person did as a <see cref="RowAction"/>; its window decides what that does. Full: the approved
/// step 3 mockup (heading, archive line, bar, file, status, buttons), the whole own window or a shared window with one
/// operation. Compact (T-F642, two operations and more in the shared window): a row of about 96 DIPs, the name with
/// icon buttons for Pause and Cancel beside it. A conflict, password (step 5) or yes/no (T-F217) prompt replaces the
/// progress part until answered, in either.
/// </summary>
internal sealed class OperationView
{
    // Segoe Fluent Icons code points, built from numbers so no private-use glyph sits in the source.
    private static readonly string SuccessGlyph = char.ConvertFromUtf32(0xE930);
    private static readonly string WarningGlyph = char.ConvertFromUtf32(0xE7BA);
    private static readonly string ErrorGlyph = char.ConvertFromUtf32(0xEA39);
    private static readonly string PauseGlyph = char.ConvertFromUtf32(0xE769);
    private static readonly string ResumeGlyph = char.ConvertFromUtf32(0xE768);
    private static readonly string CancelGlyph = char.ConvertFromUtf32(0xE711);

    private readonly OperationWindowModel _model;
    private readonly Action<RowAction> _act;
    private readonly StackPanel _body = new();
    // Its gap is its own margin, not the grid's column spacing: collapsed, it must not push the heading off the text under it.
    private readonly FontIcon _severityIcon = new() { FontSize = 22, Margin = new Thickness(0, 0, 10, 0), Visibility = Visibility.Collapsed };
    private readonly TextBlock _heading = new() { FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
    // T-F642: in the stack the row keeps the operation's name as its heading, so which command asks is never lost; the
    // prompt's own heading goes on this line under it.
    private readonly TextBlock _promptTitle = new() { FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
    private string _promptHeading = "";
    private readonly TextBlock _itemLine = new() { FontSize = 14, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap };
    private readonly ProgressBar _bar = new() { Minimum = 0, Maximum = 100 };
    private readonly TextBlock _file = new() { FontSize = 14, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap };
    // T-F642: a long status line ran past the window's edge.
    private readonly TextBlock _status = new() { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap };
    private readonly TextBlock _resultText = new() { FontSize = 14, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    private readonly ScrollViewer _resultScroll = new();
    private readonly FontFamily _monospaceFont = new("Cascadia Mono, Consolas");
    private readonly FontFamily _proportionalFont;
    // T-F578: Pause/Resume, left of Cancel, while Shell says the run can pause or is paused.
    private readonly Button _pause = new() { MinWidth = 120 };
    private readonly Button _cancel = new() { MinWidth = 120 };
    private readonly Button _close = new() { MinWidth = 120 };
    // T-F642: the compact row's Pause and Cancel, icons beside the name; their names come from the same labels.
    private readonly Button _pauseIcon = IconButton();
    private readonly Button _cancelIcon = IconButton();
    private readonly FontIcon _pauseIconGlyph = new() { FontSize = 14 };
    private readonly StackPanel _iconButtons = new() { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Top };
    private readonly StackPanel _buttons = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };

    private readonly StackPanel _conflictPanel = new() { Spacing = 8 };
    private readonly TextBlock _conflictPath = new() { FontSize = 14, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    private readonly TextBlock _existingLabel = new() { FontSize = 12, FontWeight = FontWeights.SemiBold };
    private readonly TextBlock _existingDetails = new() { FontSize = 14, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _incomingLabel = new() { FontSize = 12, FontWeight = FontWeights.SemiBold };
    private readonly TextBlock _incomingDetails = new() { FontSize = 14, TextWrapping = TextWrapping.Wrap };
    private readonly CheckBox _applyToAll = new();
    private readonly Button _overwrite = new() { MinWidth = 100 };
    private readonly Button _rename = new() { MinWidth = 100 };
    private readonly Button _skip = new() { MinWidth = 100 };

    private readonly StackPanel _passwordPanel = new() { Spacing = 8 };
    private readonly TextBlock _passwordMessage = new() { FontSize = 14, TextWrapping = TextWrapping.Wrap };

    // No MaxLength: a long password is never cut (T-F255).
    // T-F385: a label of its own, not PasswordBox.Header. The header's part of the box is not
    // realized when the window is measured for its first page, so the window came out a line
    // short and cut the buttons.
    private readonly TextBlock _passwordLabel = new() { FontSize = 14 };
    private readonly PasswordBox _passwordBox = new();
    private readonly TextBlock _wrongPassword = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly CheckBox _applyToRemaining = new();
    private readonly Button _passwordOk = new() { MinWidth = 120 };
    private readonly Button _skipArchive = new() { MinWidth = 120 };

    // T-F217: a yes/no question; every text comes with it from Shell.
    private readonly TextBlock _confirmMessage = new() { FontSize = 14, TextWrapping = TextWrapping.Wrap };
    private readonly Button _confirm = new() { MinWidth = 120 };
    private readonly Button _decline = new() { MinWidth = 120 };
    private readonly List<Border> _cards = [];
    private ProtocolMessage? _renderedPrompt;
    private bool _renderedResult;
    private bool _renderedEnded;
    private bool _compact;

    /// <param name="automationSuffix">The shared window's row number, appended to each button's AutomationId.</param>
    public OperationView(OperationWindowModel model, Action<RowAction> act, string? automationSuffix = null)
    {
        _model = model;
        _act = act;
        _proportionalFont = _resultText.FontFamily;
        BuildLayout(automationSuffix);
        SetCompact(false);
    }

    public UIElement Root => _body;

    /// <summary>The window's title: the operation, or the prompt's or result's heading.</summary>
    public string Heading => _heading.Text;

    /// <summary>The row's checkbox Esc answers a conflict with, as the Win32 dialog's IDCANCEL did.</summary>
    public bool ApplyToAllChecked => _applyToAll.IsChecked == true;

    public void SetCompact(bool compact)
    {
        _compact = compact;
        _body.Padding = compact ? new Thickness(16, 10, 16, 10) : new Thickness(24, 8, 24, 24);
        _body.Spacing = compact ? 4 : 10;
        _heading.FontSize = compact ? 14 : 20;
        // A name of two lines at most (T-F642): a long archive name no longer makes the window taller.
        _heading.MaxLines = compact ? 1 : 2;
        _heading.TextWrapping = compact ? TextWrapping.NoWrap : TextWrapping.Wrap;
        _bar.Margin = new Thickness(0, compact ? 2 : 6, 0, 0);
        _resultScroll.MaxHeight = compact ? 120 : 300;
        _buttons.Margin = new Thickness(0, compact ? 6 : 14, 0, 0);
    }

    /// <summary>
    /// Shows the model's state. True when the view changed under the focused control (an answered prompt, the result,
    /// the end): the host fits the window and moves focus to <see cref="FocusDefault"/>.
    /// </summary>
    public bool Render(bool endedUnexpectedly)
    {
        bool ended = endedUnexpectedly;
        bool result = !ended && _model.Phase == WindowPhase.Result && _model.Result is not null;
        ProtocolMessage? prompt = result || ended ? null : _model.Prompt;
        bool progress = !result && !ended && prompt is null;
        SetVisible(_itemLine, !result && !ended && _model.ItemLine is not null);
        SetVisible(_bar, progress);
        SetVisible(_file, progress && !string.IsNullOrEmpty(_model.CurrentFile));
        SetVisible(_status, (progress && !string.IsNullOrEmpty(_model.Status)) || ended);
        SetVisible(_pause, !_compact && progress && _model.CanTogglePause);
        SetVisible(_cancel, !_compact && progress);
        SetVisible(_iconButtons, _compact && progress);
        SetVisible(_pauseIcon, _model.CanTogglePause);
        SetVisible(_promptTitle, _compact && prompt is not null);
        SetVisible(_conflictPanel, prompt is AskConflict);
        SetVisible(_overwrite, prompt is AskConflict);
        SetVisible(_rename, prompt is AskConflict);
        SetVisible(_skip, prompt is AskConflict);
        SetVisible(_passwordPanel, prompt is AskPassword);
        SetVisible(_passwordOk, prompt is AskPassword);
        SetVisible(_skipArchive, prompt is AskPassword);
        SetVisible(_confirmMessage, prompt is AskConfirm);
        SetVisible(_confirm, prompt is AskConfirm);
        SetVisible(_decline, prompt is AskConfirm);
        SetVisible(_resultScroll, result);
        SetVisible(_close, result || ended);
        SetVisible(_severityIcon, result || ended);
        SetVisible(_buttons, !_compact || !progress);

        if (ended)
        {
            _heading.Text = _model.Title;
            _status.Text = _model.Text(WindowStrings.EndedUnexpectedly);
            _severityIcon.Glyph = ErrorGlyph;
            _severityIcon.Foreground = SeverityBrush(ResultSeverity.Error);
            _close.Content = _model.CloseLabel;
        }
        else if (result)
        {
            ResultText r = _model.Result!;
            _heading.Text = r.Title;
            _resultText.Text = r.Text;
            // A hash is 64-73 characters: no font fits it in the window's width, and a break
            // inside it makes it unreadable. The same controls show every other result wrapped.
            _resultText.FontFamily = r.Preformatted ? _monospaceFont : _proportionalFont;
            _resultText.TextWrapping = r.Preformatted ? TextWrapping.NoWrap : TextWrapping.Wrap;
            _resultScroll.HorizontalScrollMode = r.Preformatted ? ScrollMode.Enabled : ScrollMode.Disabled;
            _resultScroll.HorizontalScrollBarVisibility = r.Preformatted ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
            _severityIcon.Glyph = r.Severity switch
            {
                ResultSeverity.Error => ErrorGlyph,
                ResultSeverity.Warning => WarningGlyph,
                _ => SuccessGlyph,
            };
            _severityIcon.Foreground = SeverityBrush(r.Severity);
            _close.Content = _model.CloseLabel;
        }
        else if (prompt is not null)
        {
            _itemLine.Text = _model.ItemLine ?? "";
            if (!ReferenceEquals(prompt, _renderedPrompt))
                RenderPrompt(prompt);
            _heading.Text = _compact ? _model.Title : _promptHeading;
            _promptTitle.Text = _promptHeading;
        }
        else
        {
            _heading.Text = _model.Title;
            _itemLine.Text = _model.ItemLine ?? "";
            _bar.Value = _model.Percent;
            // After Cancel the run winds down for an unknown while: the bar moves without a percent.
            _bar.IsIndeterminate = _model.Phase == WindowPhase.Cancelling;
            _file.Text = _model.CurrentFile ?? "";
            _status.Text = _model.Status ?? "";
            _pause.Content = _model.PauseLabel;
            _cancel.Content = _model.CancelLabel;
            _cancel.IsEnabled = _model.CanCancel;
            _pauseIconGlyph.Glyph = _model.IsPaused ? ResumeGlyph : PauseGlyph;
            Name(_pauseIcon, _model.PauseLabel);
            Name(_cancelIcon, _model.CancelLabel);
            _cancelIcon.IsEnabled = _model.CanCancel;
            AutomationProperties.SetName(_bar, _model.ItemLine ?? _model.Title);
        }

        if (_renderedPrompt is AskPassword && prompt is not AskPassword)
            ForgetPassword();
        bool viewChanged = (_renderedPrompt is not null && prompt is null) || (result && !_renderedResult) || (ended && !_renderedEnded);
        _renderedPrompt = prompt;
        _renderedResult = result;
        _renderedEnded = ended;
        return viewChanged;
    }

    /// <summary>The question went away unanswered (Cancel, its Shell gone): what was typed for it goes too.</summary>
    public void ForgetPassword() => _passwordBox.Password = "";

    // Skip is the conflict's default, as in the Win32 dialog (Enter never overwrites).
    public void FocusDefault()
    {
        Control target = _model.Prompt switch
        {
            _ when _close.Visibility == Visibility.Visible => _close,
            AskConflict => _skip,
            AskPassword => _passwordBox,
            AskConfirm => _decline,
            _ => _compact ? _cancelIcon : _cancel,
        };
        target.Focus(FocusState.Programmatic);
    }

    /// <summary>Esc: the open prompt's own "cancel" (Skip / no password / no), as in the Win32 dialogs.</summary>
    public void Escape()
    {
        _passwordBox.Password = "";
        _act(new RowAction.Escape(ApplyToAllChecked));
    }

    /// <summary>Ctrl+C: the result's text, as MessageBoxW copied it; a selection inside it copies only what was selected.</summary>
    public bool TryCopy()
    {
        if (_model.CopyText is not { } text || !string.IsNullOrEmpty(_resultText.SelectedText))
            return false;
        var package = new DataPackage();
        package.SetText(text);
        Clipboard.SetContent(package);
        return true;
    }

    // T-F340: a brush read from Application.Resources belongs to the theme of that moment, so
    // every one set in code is read again when the theme changes.
    public void ApplyThemeBrushes()
    {
        Brush secondary = Brush("TextFillColorSecondaryBrush");
        foreach (TextBlock text in new[] { _itemLine, _status, _existingLabel, _incomingLabel })
            text.Foreground = secondary;
        _wrongPassword.Foreground = Brush("SystemFillColorCriticalBrush");
        foreach (Border card in _cards)
        {
            card.BorderBrush = Brush("CardStrokeColorDefaultBrush");
            card.Background = Brush("CardBackgroundFillColorDefaultBrush");
        }
        if (_renderedResult)
            _severityIcon.Foreground = SeverityBrush(_model.Result!.Severity);
        if (_renderedEnded)
            _severityIcon.Foreground = SeverityBrush(ResultSeverity.Error);
    }

    // Only when a new prompt comes up, so progress refreshes never reset what the user is typing.
    private void RenderPrompt(ProtocolMessage prompt)
    {
        _passwordBox.Password = "";
        _applyToAll.IsChecked = false;
        _applyToRemaining.IsChecked = false;
        switch (prompt)
        {
            case AskConflict ask:
                _promptHeading = _model.Text(WindowStrings.ConflictTitle);
                _conflictPath.Text = ask.ExistingPath;
                _existingLabel.Text = _model.Text(WindowStrings.ExistingFile);
                _existingDetails.Text = ask.ExistingDetails ?? "";
                _incomingLabel.Text = _model.Text(WindowStrings.IncomingFile);
                _incomingDetails.Text = _model.IncomingDetails ?? "";
                SetVisible(_existingDetails, ask.ExistingDetails is not null);
                SetVisible(_incomingDetails, ask.IncomingDetails is not null);
                _applyToAll.Content = _model.Text(WindowStrings.ApplyToAll);
                _overwrite.Content = _model.Text(WindowStrings.Overwrite);
                _rename.Content = _model.Text(WindowStrings.Rename);
                _skip.Content = _model.Text(WindowStrings.Skip);
                break;

            case AskPassword ask:
                _promptHeading = _model.Text(WindowStrings.PasswordTitle);
                _passwordMessage.Text = _model.PasswordMessage ?? "";
                _passwordLabel.Text = _model.Text(WindowStrings.PasswordLabel);
                AutomationProperties.SetName(_passwordBox, _passwordLabel.Text);
                _wrongPassword.Text = _model.Text(WindowStrings.WrongPassword);
                SetVisible(_wrongPassword, ask.PreviousAttemptWasWrong);
                _applyToRemaining.Content = _model.Text(WindowStrings.ApplyToRemaining);
                SetVisible(_applyToRemaining, ask.CanApplyToRemaining);
                _passwordOk.Content = _model.Text(WindowStrings.PasswordOk);
                _skipArchive.Content = _model.Text(WindowStrings.SkipArchive);
                break;

            case AskConfirm ask:
                _promptHeading = ask.Title;
                _confirmMessage.Text = ask.Message;
                _confirm.Content = ask.ConfirmLabel;
                _decline.Content = ask.DeclineLabel;
                break;
        }
    }

    // The typed password goes straight into the answer; the box is emptied before anything else runs.
    private void SubmitPassword()
    {
        string password = _passwordBox.Password;
        _passwordBox.Password = "";
        _act(new RowAction.Password(password, _applyToRemaining.IsChecked == true));
    }

    private void BuildConflictPanel()
    {
        _conflictPanel.Children.Add(_conflictPath);
        _conflictPanel.Children.Add(Card(_existingLabel, _existingDetails));
        _conflictPanel.Children.Add(Card(_incomingLabel, _incomingDetails));
        _conflictPanel.Children.Add(_applyToAll);
        _overwrite.Click += (_, _) => _act(new RowAction.Conflict(ConflictChoice.Overwrite, ApplyToAllChecked));
        _rename.Click += (_, _) => _act(new RowAction.Conflict(ConflictChoice.Rename, ApplyToAllChecked));
        _skip.Click += (_, _) => _act(new RowAction.Conflict(ConflictChoice.Skip, ApplyToAllChecked));
        _skip.Style = WinRT.CastExtensions.As<Style>(Application.Current.Resources["AccentButtonStyle"]);
    }

    private void BuildPasswordPanel()
    {
        _passwordPanel.Children.Add(_passwordMessage);
        _passwordPanel.Children.Add(_passwordLabel);
        _passwordPanel.Children.Add(_passwordBox);
        _passwordPanel.Children.Add(_wrongPassword);
        _passwordPanel.Children.Add(_applyToRemaining);
        _passwordBox.KeyDown += (_, e) =>
        {
            if (e.Key != VirtualKey.Enter)
                return;
            e.Handled = true;
            SubmitPassword();
        };
        _passwordOk.Click += (_, _) => SubmitPassword();
        _skipArchive.Click += (_, _) =>
        {
            _passwordBox.Password = "";
            _act(new RowAction.DeclinePassword());
        };
        _passwordOk.Style = WinRT.CastExtensions.As<Style>(Application.Current.Resources["AccentButtonStyle"]);
    }

    private Border Card(TextBlock label, TextBlock details)
    {
        var content = new StackPanel { Spacing = 2 };
        content.Children.Add(label);
        content.Children.Add(details);
        var card = new Border
        {
            Child = content,
            Padding = new Thickness(12, 8, 12, 8),
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
        };
        _cards.Add(card);
        return card;
    }

    private static Brush SeverityBrush(ResultSeverity severity) => Brush(severity switch
    {
        ResultSeverity.Error => "SystemFillColorCriticalBrush",
        ResultSeverity.Warning => "SystemFillColorCautionBrush",
        _ => "SystemFillColorSuccessBrush",
    });

    private void BuildLayout(string? automationSuffix)
    {
        _pauseIcon.Content = _pauseIconGlyph;
        _cancelIcon.Content = new FontIcon { FontSize = 14, Glyph = CancelGlyph };
        _iconButtons.Children.Add(_pauseIcon);
        _iconButtons.Children.Add(_cancelIcon);

        var heading = new Grid();
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_heading, 1);
        Grid.SetColumn(_iconButtons, 2);
        _iconButtons.Margin = new Thickness(10, 0, 0, 0);
        heading.Children.Add(_severityIcon);
        heading.Children.Add(_heading);
        heading.Children.Add(_iconButtons);

        _resultScroll.Content = _resultText;
        // T-F339: the viewer took its content's text as its own name, so UI Automation had the
        // result twice; only the text itself stays in the control view.
        AutomationProperties.SetAccessibilityView(_resultScroll, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        _close.Style = WinRT.CastExtensions.As<Style>(Application.Current.Resources["AccentButtonStyle"]);
        _pause.Click += (_, _) => _act(new RowAction.TogglePause());
        _pauseIcon.Click += (_, _) => _act(new RowAction.TogglePause());
        _cancel.Click += (_, _) => _act(new RowAction.Close());
        _cancelIcon.Click += (_, _) => _act(new RowAction.Close());
        _close.Click += (_, _) => _act(new RowAction.Close());

        BuildConflictPanel();
        BuildPasswordPanel();
        // Declining is the accent and the default: Enter never extracts a suspected bomb.
        _confirm.Click += (_, _) => _act(new RowAction.Confirm(true));
        _decline.Click += (_, _) => _act(new RowAction.Confirm(false));
        _decline.Style = WinRT.CastExtensions.As<Style>(Application.Current.Resources["AccentButtonStyle"]);
        foreach (Button button in new[] { _overwrite, _rename, _skip, _passwordOk, _skipArchive, _confirm, _decline, _pause, _cancel, _close })
            _buttons.Children.Add(button);
        // T-F639: a script finds them in any language; in the shared window, inside the row's own AutomationId.
        foreach ((Control control, string id) in new (Control, string)[]
            { (_pause, "Pause"), (_cancel, "Cancel"), (_pauseIcon, "Pause"), (_cancelIcon, "Cancel"), (_close, "Close"), (_rename, "Rename") })
            AutomationProperties.SetAutomationId(control, automationSuffix is null ? id : id + "-" + automationSuffix);

        foreach (UIElement element in new UIElement[] { heading, _promptTitle, _itemLine, _bar, _file, _status, _conflictPanel, _passwordPanel, _confirmMessage, _resultScroll, _buttons })
            _body.Children.Add(element);
    }

    private static Button IconButton() => new()
    {
        Width = 32,
        Height = 32,
        Padding = new Thickness(0),
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
        BorderThickness = new Thickness(0),
    };

    // The icon button's tooltip and the name a screen reader says are the text button's label.
    private static void Name(Button button, string label)
    {
        AutomationProperties.SetName(button, label);
        ToolTipService.SetToolTip(button, label);
    }

    private static Brush Brush(string key) => WinRT.CastExtensions.As<Brush>(Application.Current.Resources[key]);

    private static void SetVisible(UIElement element, bool visible) =>
        element.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
}
