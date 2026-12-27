using System.Collections.Concurrent;
using Archiver.Shell;
using FluentAssertions;

namespace Archiver.Shell.Tests;

/// <summary>
/// T-F663: FiveShellsWhileTheWindowStartsSlowly_AllJoinIt went red twice on CI's runner, four of five Shells in their own
/// windows. With the pool's threads held for longer than every limit of the product, the fake window lets a Shell in
/// late, and what the tests expect of it must still hold.
/// </summary>
[Collection("StarvedThreadPool")]
public sealed class SharedWindowStarvedPoolTests
{
    // Past the product's longest limit, the 5 s it waits for the window's answer.
    private static readonly TimeSpan Held = TimeSpan.FromSeconds(6);
    private const int MoreItemsThanThePoolHasThreads = 500;

    [Fact]
    public async Task FiveShells_JoinTheWindow_WhileThePoolIsHeld()
    {
        string name = "Pakko.Test.Starved." + Guid.NewGuid().ToString("N");
        using var ownWindow = new FakeHelper();
        var windows = new ConcurrentBag<FakeSharedWindow>();
        Func<IStartedWindow> start = () =>
        {
            windows.Add(FakeSharedWindow.Start(name));
            return new StartedFake(() => false);
        };
        HoldThePool();

        HelperConnection[] connections = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Task.Factory.StartNew(
            PatientLauncher.Create(name, @"Local\" + name, start, ownWindow).Launch,
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)));

        foreach (HelperConnection connection in connections)
            connection.Dispose();
        foreach (FakeSharedWindow window in windows)
            window.Dispose();
        windows.Should().HaveCount(1);
        ownWindow.Launches.Should().Be(0);
    }

    // The pool adds a thread or two a second to one whose threads all sleep; every item past Held returns at once.
    private static void HoldThePool()
    {
        long until = Environment.TickCount64 + (long)Held.TotalMilliseconds;
        for (int i = 0; i < MoreItemsThanThePoolHasThreads; i++)
        {
            ThreadPool.UnsafeQueueUserWorkItem(_ =>
            {
                long left = until - Environment.TickCount64;
                if (left > 0)
                    Thread.Sleep((int)left);
            }, null);
        }
    }
}
