namespace Archiver.OperationUi.Core;

/// <summary>
/// T-F593: whether the operation window sizes itself to its content again. A size the user dragged
/// it to stays until the view changes (a prompt or the result comes up); progress updates keep it.
/// </summary>
public static class WindowFit
{
    /// <param name="currentWidth">The client size now, in physical pixels.</param>
    /// <param name="scale">The window's DPI over 96.</param>
    /// <param name="fitted">
    /// The client size the window last fitted itself to, in DIPs (T-F642: in pixels a move to a monitor of another DPI
    /// looked like the user's own resize); null before the first fit.
    /// </param>
    public static bool ShouldFit(bool viewChanged, int currentWidth, int currentHeight, double scale, (double Width, double Height)? fitted) =>
        viewChanged || fitted is not { } last
        || (Math.Abs((currentWidth / scale) - last.Width) <= 1 && Math.Abs((currentHeight / scale) - last.Height) <= 1);

    /// <summary>T-F642: the title bar and the stack's margins, above and below its rows.</summary>
    public const double StackChrome = 48;

    /// <summary>T-F642: the stack's height cap; past it the rows scroll.</summary>
    public const double MaxStackHeight = 560;

    /// <summary>T-F642: the least a stacked window is, so a short work area still shows a whole row and a bit.</summary>
    public const double MinStackHeight = 144;

    /// <summary>
    /// T-F642: the stacked window's height in DIPs: the chrome plus every row as measured, at most
    /// <see cref="MaxStackHeight"/> or three quarters of the work area, never under <see cref="MinStackHeight"/>.
    /// </summary>
    public static double StackHeight(IReadOnlyList<double> rowHeights, double workAreaHeight)
    {
        double cap = Math.Max(MinStackHeight, Math.Min(MaxStackHeight, workAreaHeight * 0.75));
        return Math.Clamp(StackChrome + rowHeights.Sum(), MinStackHeight, cap);
    }

    /// <summary>
    /// T-F642: where the window's top goes when the stack's height changes: it stays put, moves up as far as the
    /// bottom of the work area needs, and never above the work area's top.
    /// </summary>
    public static int StackTop(int top, int height, int workTop, int workBottom) =>
        Math.Max(workTop, Math.Min(top, workBottom - height));
}
