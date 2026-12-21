using Archiver.OperationUi.Core;
using Archiver.OperationUi.Protocol;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace Archiver.OperationUi;

/// <summary>
/// Archiver.OperationUi.exe's two command lines (<see cref="WindowArguments"/>): <c>--in/--out</c>, one operation's own
/// window over the two anonymous pipe handles Archiver.Shell passes (T-F268), or <c>--serve --culture</c>, the one
/// shared window (T-F642). Nothing else is ever on the command line.
/// </summary>
internal static class Program
{
    private const int BadArguments = 2;

    /// <summary>Another shared window, or a process squatting its name: the Shell that started this one uses its own.</summary>
    private const int NameTaken = 3;

    [STAThread]
    private static int Main(string[] args)
    {
        switch (WindowArguments.Parse(args))
        {
            case WindowArguments.OwnWindow own:
                StartWinUi(() => _ = new HelperApp(own.InHandle, own.OutHandle));
                return 0;

            case WindowArguments.SharedWindow shared:
                return Serve(shared.Culture);

            default:
                return BadArguments;
        }
    }

    // The pipe exists before WinUI starts, so the Shell that started this process (it holds the start mutex) finds it
    // within milliseconds; what Shells send meanwhile waits in the inbox.
    private static int Serve(string culture)
    {
        var inbox = new UiInbox<ServerEvent>();
        SharedWindowServer server;
        try
        {
            server = SharedWindowServer.Start(
                SharedWindowName.ForThisProcess(culture),
                SharedWindowAdmission.IsShell,
                id => inbox.Post(new ServerEvent(id, Connected: true, null)),
                (id, message) => inbox.Post(new ServerEvent(id, Connected: false, message)));
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return NameTaken;
        }

        StartWinUi(() => _ = new SharedWindowApp(server, inbox));
        return 0;
    }

    private static void StartWinUi(Action createApp)
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(callback =>
        {
            SynchronizationContext.SetSynchronizationContext(
                new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            createApp();
        });
    }
}
