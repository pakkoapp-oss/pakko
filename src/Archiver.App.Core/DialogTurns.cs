namespace Archiver.App.Core;

/// <summary>
/// T-F637: one dialog at a time. WinUI opens one <c>ContentDialog</c> per window and throws for a second one: with About
/// open, an ending operation's summary could not open, and neither could the error after it. A dialog never opens
/// another one from inside itself here: that one would wait for its own opener to close.
/// </summary>
public sealed class DialogTurns
{
    private readonly Lock _sync = new();
    private Task _last = Task.CompletedTask;

    /// <summary>Opens after every dialog asked for before it has closed. One that fails to open does not hold the next.</summary>
    public Task<T> ShowAsync<T>(Func<Task<T>> show)
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task before;
        lock (_sync)
        {
            before = _last;
            _last = closed.Task;
        }
        return ShowAfterAsync(before, closed, show);
    }

    /// <summary>Null, and nothing opens, while another dialog is open or waits: for what the user can simply ask for again.</summary>
    public Task<T>? TryShow<T>(Func<Task<T>> show)
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_sync)
        {
            if (!_last.IsCompleted)
                return null;
            _last = closed.Task;
        }
        return ShowAfterAsync(Task.CompletedTask, closed, show);
    }

    private static async Task<T> ShowAfterAsync<T>(Task before, TaskCompletionSource closed, Func<Task<T>> show)
    {
        try
        {
            await before;
            return await show();
        }
        finally
        {
            closed.SetResult();
        }
    }
}
