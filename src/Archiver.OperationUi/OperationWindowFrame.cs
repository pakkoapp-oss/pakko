using System.Runtime.InteropServices;
using Archiver.OperationUi.Core;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.Graphics;
using Windows.UI;
using VirtualKey = Windows.System.VirtualKey;
using VirtualKeyModifiers = Windows.System.VirtualKeyModifiers;

namespace Archiver.OperationUi;

/// <summary>
/// The operation window as a window, for one operation (<see cref="OperationWindow"/>) or many
/// (<see cref="SharedOperationWindow"/>, T-F642): the title bar, the backdrop and theme, Esc, Ctrl+C and the X
/// reported to the host, and the size, kept in DIPs so a move to a monitor of another DPI fits it again.
/// </summary>
internal sealed partial class OperationWindowFrame
{
    public const double WidthDip = 520;
    private const double TitleBarDip = 32;
    private const double MinHeightDip = 200;
    private const double MaxHeightDip = 560;

    private readonly Grid _root = new();
    private readonly Border _content = new();
    private readonly TextBlock _titleBarText = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Text = "Pakko" };
    private bool _solidBackground;
    private bool _allowClose;
    private double _rasterizationScale;

    public OperationWindowFrame()
    {
        Window = new Window { Content = _root };
        BuildLayout();
        ConfigureWindow();
        Hwnd = Win32Interop.GetWindowFromWindowId(Window.AppWindow.Id);
    }

    public Window Window { get; }

    public IntPtr Hwnd { get; }

    /// <summary>The theme changed: every brush set in code is read again (T-F340).</summary>
    public event Action? ThemeChanged;

    public event Action? EscapePressed;

    /// <summary>Ctrl+C; true when the host copied something, so the key goes no further.</summary>
    public event Func<bool>? CopyPressed;

    /// <summary>The title bar's X or Alt+F4; the window stays until the host calls <see cref="Close"/>.</summary>
    public event Action? CloseRequested;

    /// <summary>T-F642: the window is on a monitor of another DPI now; the host fits it again.</summary>
    public event Action? DpiChanged;

    public void SetContent(UIElement content) => _content.Child = content;

    public void SetRightToLeft(bool rightToLeft) =>
        _content.FlowDirection = rightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;

    /// <summary>Sizes the window to one operation's content; returns the client size it took, in DIPs.</summary>
    public (double Width, double Height) FitOneOperation()
    {
        _root.Measure(new Size(WidthDip, double.PositiveInfinity));
        return Resize(Math.Clamp(_root.DesiredSize.Height, MinHeightDip, MaxHeightDip), keepTop: false);
    }

    /// <summary>
    /// T-F642: the stacked window's height in DIPs, title bar included. The top stays where it is unless the bottom would
    /// leave the work area.
    /// </summary>
    public (double Width, double Height) FitStack(double heightDip) => Resize(heightDip, keepTop: true);

    /// <summary>Each row's height in DIPs at the window's width, measured as the content lays it out.</summary>
    public static double MeasuredHeight(UIElement element)
    {
        element.Measure(new Size(WidthDip, double.PositiveInfinity));
        return element.DesiredSize.Height;
    }

    /// <summary>The work area's height in DIPs, for <see cref="WindowFit.StackHeight"/>.</summary>
    public double WorkAreaHeightDip() => WorkArea().Height / Scale();

    public void CenterOnWorkArea()
    {
        AppWindow appWindow = Window.AppWindow;
        RectInt32 area = WorkArea();
        SizeInt32 size = appWindow.Size;
        appWindow.Move(new PointInt32(area.X + ((area.Width - size.Width) / 2), area.Y + ((area.Height - size.Height) / 2)));
    }

    public void Close()
    {
        _allowClose = true;
        Window.Close();
    }

    // AppWindow sizes are physical pixels; the layout is in DIPs.
    public double Scale()
    {
        uint dpi = GetDpiForWindow(Hwnd);
        return dpi == 0 ? 1.0 : dpi / 96.0;
    }

    private (double Width, double Height) Resize(double heightDip, bool keepTop)
    {
        AppWindow appWindow = Window.AppWindow;
        double scale = Scale();
        appWindow.ResizeClient(new SizeInt32((int)Math.Round(WidthDip * scale), (int)Math.Round(heightDip * scale)));
        if (keepTop)
        {
            RectInt32 area = WorkArea();
            PointInt32 position = appWindow.Position;
            int top = WindowFit.StackTop(position.Y, appWindow.Size.Height, area.Y, area.Y + area.Height);
            if (top != position.Y)
                appWindow.Move(new PointInt32(position.X, top));
        }
        SizeInt32 client = appWindow.ClientSize;
        return (client.Width / scale, client.Height / scale);
    }

    private RectInt32 WorkArea() =>
        DisplayArea.GetFromWindowId(Window.AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;

    private void BuildLayout()
    {
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(TitleBarDip) });
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // T-F487: the caption buttons stay on the right in every language, so the title bar stays
        // left to right as the App's AppTitleBar does; RightToLeft content would lay "Pakko" under them.
        var titleBar = new Grid { Padding = new Thickness(12, 0, 0, 0), FlowDirection = FlowDirection.LeftToRight };
        titleBar.Children.Add(_titleBarText);
        _root.Children.Add(titleBar);
        Grid.SetRow(_content, 1);
        _root.Children.Add(_content);

        var escape = new KeyboardAccelerator { Key = VirtualKey.Escape };
        escape.Invoked += (_, e) =>
        {
            e.Handled = true;
            EscapePressed?.Invoke();
        };
        _root.KeyboardAccelerators.Add(escape);
        // Accelerators on the root would otherwise pop an "Esc" tooltip over the window.
        _root.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;

        // MessageBoxW copied its text on Ctrl+C; users copy hashes that way.
        var copy = new KeyboardAccelerator { Key = VirtualKey.C, Modifiers = VirtualKeyModifiers.Control };
        copy.Invoked += (_, e) => e.Handled = CopyPressed?.Invoke() == true;
        _root.KeyboardAccelerators.Add(copy);

        Window.ExtendsContentIntoTitleBar = true;
        Window.SetTitleBar(titleBar);
    }

    private void ConfigureWindow()
    {
        AppWindow appWindow = Window.AppWindow;
        if (appWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsResizable = false;
            // With both off the caption shows only X, as a dialog's does (user decision).
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
        }

        // Mica where Windows supports it (11); the theme's solid background elsewhere.
        if (MicaController.IsSupported())
            Window.SystemBackdrop = new MicaBackdrop();
        else
            _solidBackground = true;
        ApplyBackground();

        // Content extends into the title bar, so its caption buttons follow the theme by hand.
        // ActualTheme is only settled once the content has loaded (the window loads while hidden).
        ApplyCaptionColors();
        _root.Loaded += (_, _) =>
        {
            ApplyCaptionColors();
            _rasterizationScale = _root.XamlRoot.RasterizationScale;
            _root.XamlRoot.Changed += (root, _) =>
            {
                if (root.RasterizationScale == _rasterizationScale)
                    return;
                _rasterizationScale = root.RasterizationScale;
                DpiChanged?.Invoke();
            };
        };
        _root.ActualThemeChanged += (_, _) =>
        {
            ApplyCaptionColors();
            ApplyBackground();
            ThemeChanged?.Invoke();
        };

        appWindow.Closing += (_, e) =>
        {
            if (_allowClose)
                return;
            e.Cancel = true;
            CloseRequested?.Invoke();
        };
    }

    private void ApplyBackground()
    {
        if (_solidBackground)
            _root.Background = WinRT.CastExtensions.As<Brush>(Application.Current.Resources["SolidBackgroundFillColorBaseBrush"]);
    }

    private void ApplyCaptionColors()
    {
        AppWindowTitleBar titleBar = Window.AppWindow.TitleBar;
        Color foreground = _root.ActualTheme == ElementTheme.Dark ? Colors.White : Colors.Black;
        titleBar.ButtonForegroundColor = foreground;
        titleBar.ButtonHoverForegroundColor = foreground;
        titleBar.ButtonPressedForegroundColor = foreground;
        titleBar.ButtonBackgroundColor = Colors.Transparent;
        titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
    }

    /// <summary>
    /// T-F642: whether the pointer is over this window, its title bar included. Asked of Windows, not of XAML's pointer events:
    /// an empty area of a panel without a background gets none, so the window would not know the pointer rests on it.
    /// </summary>
    public bool PointerIsOver() =>
        // Either call failing: not over, so nothing is held; a row going at once is what happened before the hold.
        GetCursorPos(out NativePoint at) && GetWindowRect(Hwnd, out NativeRect window)
        && at.X >= window.Left && at.X < window.Right && at.Y >= window.Top && at.Y < window.Bottom;

    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForWindow(IntPtr hwnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetCursorPos(out NativePoint point);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetWindowRect(IntPtr hwnd, out NativeRect rect);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }
}
