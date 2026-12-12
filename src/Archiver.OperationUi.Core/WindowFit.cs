namespace Archiver.OperationUi.Core;

/// <summary>
/// T-F593: whether the operation window sizes itself to its content again. A size the user dragged
/// it to stays until the view changes (a prompt or the result comes up); progress updates keep it.
/// </summary>
public static class WindowFit
{
    /// <param name="fitted">The client size the window last fitted itself to, in physical pixels; null before the first fit.</param>
    public static bool ShouldFit(bool viewChanged, int currentWidth, int currentHeight, (int Width, int Height)? fitted) =>
        viewChanged || fitted is not { } last || (last.Width == currentWidth && last.Height == currentHeight);
}
