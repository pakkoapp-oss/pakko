using Archiver.OperationUi.Core;
using FluentAssertions;

namespace Archiver.OperationUi.Tests;

// T-F642: the shared window's pipe takes Shells before WinUI has a UI thread to hand their messages to.
public sealed class UiInboxTests
{
    [Fact]
    public void BeforeAttach_KeepsEverything_ThenDeliversInOrder()
    {
        var inbox = new UiInbox<int>();
        inbox.Post(1);
        inbox.Post(2);
        var seen = new List<int>();

        inbox.Attach(seen.Add);
        inbox.Post(3);

        seen.Should().Equal(1, 2, 3);
    }

    [Fact]
    public void AfterAttach_DeliversAtOnce()
    {
        var inbox = new UiInbox<string>();
        var seen = new List<string>();
        inbox.Attach(seen.Add);

        inbox.Post("a");

        seen.Should().Equal("a");
    }

    [Fact]
    public void AttachTwice_Throws()
    {
        var inbox = new UiInbox<int>();
        inbox.Attach(_ => { });

        FluentActions.Invoking(() => inbox.Attach(_ => { })).Should().Throw<InvalidOperationException>();
    }

    // --- Concurrency: posts racing the attach lose nothing and keep each poster's order ---

    [Fact]
    public async Task PostsRacingTheAttach_AllArrive_EachThreadInOrder()
    {
        var inbox = new UiInbox<(int Thread, int N)>();
        var seen = new List<(int Thread, int N)>();
        Task[] posters = [.. Enumerable.Range(0, 4).Select(t => Task.Run(() =>
        {
            for (int n = 0; n < 2000; n++)
                inbox.Post((t, n));
        }))];

        inbox.Attach(item =>
        {
            lock (seen)
                seen.Add(item);
        });
        await Task.WhenAll(posters);

        seen.Should().HaveCount(8000);
        foreach (IGrouping<int, (int Thread, int N)> thread in seen.GroupBy(s => s.Thread))
            thread.Select(s => s.N).Should().BeInAscendingOrder();
    }
}
