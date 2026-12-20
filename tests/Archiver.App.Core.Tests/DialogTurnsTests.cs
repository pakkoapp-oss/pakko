using System.Text.RegularExpressions;
using FluentAssertions;

namespace Archiver.App.Core.Tests;

// T-F637: WinUI throws for a second ContentDialog, so every one goes through the turns.
public sealed partial class DialogTurnsTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Show_WhileAnotherIsOpen_WaitsForItToClose()
    {
        var turns = new DialogTurns();
        var about = new TaskCompletionSource<int>();
        bool summaryOpened = false;

        Task<int> first = turns.ShowAsync(() => about.Task);
        Task<int> second = turns.ShowAsync(() => { summaryOpened = true; return Task.FromResult(2); });

        second.IsCompleted.Should().BeFalse();
        summaryOpened.Should().BeFalse();
        about.SetResult(1);
        (await first.WaitAsync(Limit)).Should().Be(1);
        (await second.WaitAsync(Limit)).Should().Be(2);
    }

    [Fact]
    public async Task Show_KeepsTheOrderAsked()
    {
        var turns = new DialogTurns();
        var first = new TaskCompletionSource<int>();
        var opened = new List<int>();

        List<Task<int>> shown = [turns.ShowAsync(() => first.Task)];
        for (int i = 0; i < 20; i++)
        {
            int number = i;
            shown.Add(turns.ShowAsync(() => { opened.Add(number); return Task.FromResult(number); }));
        }
        first.SetResult(0);
        await Task.WhenAll(shown).WaitAsync(Limit);

        opened.Should().Equal(Enumerable.Range(0, 20));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Show_OneThatFails_DoesNotHoldTheNext(bool beforeItOpens)
    {
        var turns = new DialogTurns();
        var failure = new InvalidOperationException("no window");

        Func<Task> failed = () => turns.ShowAsync(() => beforeItOpens ? throw failure : Task.FromException<int>(failure));

        (await failed.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(failure);
        (await turns.ShowAsync(() => Task.FromResult(3)).WaitAsync(Limit)).Should().Be(3);
    }

    [Fact]
    public async Task TryShow_OpensOnlyWhenNoOtherIsOpenOrWaits()
    {
        var turns = new DialogTurns();
        var open = new TaskCompletionSource<int>();
        turns.TryShow(() => open.Task, out Task<int>? first).Should().BeTrue();

        turns.TryShow(() => Task.FromResult(0), out _).Should().BeFalse();
        open.SetResult(1);
        await first!.WaitAsync(Limit);

        turns.TryShow(() => Task.FromResult(2), out Task<int>? later).Should().BeTrue();
        (await later!.WaitAsync(Limit)).Should().Be(2);
    }

    [Fact]
    public async Task Show_FromManyThreads_OpensOneAtATime()
    {
        var turns = new DialogTurns();
        int open = 0, most = 0;

        await Task.WhenAll(Enumerable.Range(0, 64).Select(_ => Task.Run(() => turns.ShowAsync(async () =>
        {
            most = Math.Max(most, Interlocked.Increment(ref open));
            await Task.Yield();
            Interlocked.Decrement(ref open);
            return 0;
        })))).WaitAsync(Limit);

        most.Should().Be(1);
    }

    [Fact]
    public void TheApp_OpensAContentDialogInOnePlace()
    {
        string app = Path.Combine(FindRepoRoot(), "src", "Archiver.App");
        IEnumerable<string> calls = Directory.EnumerateFiles(app, "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                        && !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .SelectMany(file => File.ReadLines(file)
                .Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal) && RawShow().IsMatch(line))
                .Select(_ => Path.GetFileName(file)));

        calls.Should().Equal(["DialogService.cs"], "a dialog opened beside the queue throws while another one is open (T-F637)");
    }

    // Nothing or a placement: the queue's own takes what to open.
    [GeneratedRegex(@"\.ShowAsync\((\)|ContentDialogPlacement)")]
    private static partial Regex RawShow();

    private static string FindRepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "windows-archiver-wrapper.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found above " + AppContext.BaseDirectory);
    }
}
