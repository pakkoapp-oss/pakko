using Archiver.Core.Services.Sandbox;
using FluentAssertions;

namespace Archiver.Core.Tests.Services.Sandbox;

// Step 3 of T-F52's build order: prove the raw CreateProcessW + STARTUPINFOEX + pipe plumbing
// works at all before layering AppContainer security capabilities (step 4) or a Job Object
// (step 5) on top — no attributeList, no jobObject here.
public sealed class SandboxedProcessLauncherTests
{
    [Fact]
    public async Task RunAsync_EchoCommand_CapturesStdOutAndExitCode()
    {
        (int exitCode, string? stdOut, string? stdErr) = await SandboxedProcessLauncher.RunAsync(
            @"C:\Windows\System32\cmd.exe",
            ["/c", "echo hello sandbox"],
            new ProcessLaunchOptions(),
            CancellationToken.None);

        exitCode.Should().Be(0);
        stdOut.Should().Contain("hello sandbox");
        stdErr.Should().BeEmpty();
    }

    // --- T-F576: stdin fed as the child reads it, stderr into a file Pakko opened ---

    [Fact]
    public async Task RunAsync_StdInWriter_ReachesTheChildPieceByPiece()
    {
        (int exitCode, string stdOut, _) = await SandboxedProcessLauncher.RunAsync(
            @"C:\Windows\System32\findstr.exe", ["x"],
            new ProcessLaunchOptions(StdInWriter: async (stream, token) =>
            {
                await stream.WriteAsync("xa\nyb\n"u8.ToArray(), token);
                await stream.WriteAsync("xc\n"u8.ToArray(), token);
            }),
            CancellationToken.None);

        exitCode.Should().Be(0);
        stdOut.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries).Should().Equal("xa", "xc");
    }

    // A writer that fails closes the child's stdin, so the child ends, and its exception reaches the caller.
    [Fact]
    public async Task RunAsync_StdInWriterThrows_TheChildEndsAndTheExceptionPropagates()
    {
        System.Diagnostics.Process? child = null;
        try
        {
            Task<(int, string, string)> run = SandboxedProcessLauncher.RunAsync(
                @"C:\Windows\System32\findstr.exe", ["x"],
                new ProcessLaunchOptions(
                    OnProcessStarted: pid => child = System.Diagnostics.Process.GetProcessById(pid),
                    StdInWriter: async (stream, token) =>
                    {
                        await stream.WriteAsync("xa\n"u8.ToArray(), token);
                        throw new InvalidDataException("the source changed");
                    }),
                CancellationToken.None);

            await run.Invoking(r => r).Should().ThrowAsync<InvalidDataException>();
            child!.WaitForExit(TimeSpan.FromSeconds(5)).Should().BeTrue();
        }
        finally
        {
            child?.Dispose();
        }
    }

    // T-F630: what the writer writes may be memory its caller frees once the call is over, so no end of
    // the call, a cancel or a failure, may come before the writer's own.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunAsync_CancelledOrFailed_ReturnsOnlyOnceTheStdInWriterEnded(bool cancelled)
    {
        using var cancel = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool ended = false;

        Task<(int, string, string)> run = SandboxedProcessLauncher.RunAsync(
            @"C:\Windows\System32\cmd.exe", cancelled ? ["/c", "set /p x="] : ["/c", "echo x"],
            new ProcessLaunchOptions(
                OnStdOutBytes: cancelled ? null : _ => throw new InvalidDataException("not the output expected"),
                StdInWriter: async (_, token) =>
                {
                    started.SetResult();
                    try { await Task.Delay(Timeout.Infinite, token); }
                    catch (OperationCanceledException) { /* the end of the run, as a writer between two writes sees it */ }
                    await Task.Delay(300, CancellationToken.None);
                    ended = true;
                }),
            cancel.Token);
        await started.Task;
        if (cancelled)
            await cancel.CancelAsync();

        await run.Invoking(r => r.WaitAsync(TimeSpan.FromSeconds(30))).Should().ThrowAsync<Exception>()
            .Where(ex => cancelled ? ex is OperationCanceledException : ex is InvalidDataException);
        ended.Should().BeTrue();
    }

    [Fact]
    public async Task RunAsync_StdErrFile_TakesTheChildsStdErr()
    {
        string path = Path.Combine(Path.GetTempPath(), "Pakko launcher stderr " + Guid.NewGuid() + ".txt");
        try
        {
            using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                (int exitCode, _, string stdErr) = await SandboxedProcessLauncher.RunAsync(
                    @"C:\Windows\System32\cmd.exe", ["/c", "echo to-the-file 1>&2"],
                    new ProcessLaunchOptions(StdErrFile: file.SafeFileHandle), CancellationToken.None);

                exitCode.Should().Be(0);
                stdErr.Should().BeEmpty();
            }
            File.ReadAllText(path).Should().Contain("to-the-file");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task RunAsync_StdInWriterWithStdInData_IsRefused()
    {
        Func<Task> act = () => SandboxedProcessLauncher.RunAsync(
            @"C:\Windows\System32\findstr.exe", ["x"],
            new ProcessLaunchOptions(StdInData: [1], StdInWriter: (_, _) => Task.CompletedTask), CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task RunAsync_NonZeroExitCommand_ReturnsExitCode()
    {
        (int exitCode, _, _) = await SandboxedProcessLauncher.RunAsync(
            @"C:\Windows\System32\cmd.exe",
            ["/c", "exit 7"],
            new ProcessLaunchOptions(),
            CancellationToken.None);

        exitCode.Should().Be(7);
    }

    [Fact]
    public async Task RunAsync_ArgumentContainingSpaces_StaysOneArgument()
    {
        // cmd.exe's own "echo" builtin doesn't parse argv (it just echoes the raw command-tail
        // text back, quotes and all), so it can't prove BuildCommandLine's quoting. "type"
        // instead genuinely requires its filename argument to arrive as one unsplit token — if
        // the embedded space were to split it into two argv entries, "type" would look for a
        // wrong/truncated path and fail non-zero.
        string tempFile = Path.Combine(Path.GetTempPath(), "Pakko sandbox launcher test " + Guid.NewGuid() + ".txt");
        File.WriteAllText(tempFile, "ABC123");
        try
        {
            (int exitCode, string? stdOut, _) = await SandboxedProcessLauncher.RunAsync(
                @"C:\Windows\System32\cmd.exe",
                ["/c", "type", tempFile],
                new ProcessLaunchOptions(),
                CancellationToken.None);

            exitCode.Should().Be(0);
            stdOut.Should().Contain("ABC123");
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task RunAsync_LargeStdOutput_DoesNotDeadlock()
    {
        // Regression guard for the classic pipe-deadlock bug: a child writing enough output to
        // fill the pipe buffer before the parent starts reading would hang forever without
        // async draining of both streams.
        (int exitCode, string? stdOut, _) = await SandboxedProcessLauncher.RunAsync(
            @"C:\Windows\System32\cmd.exe",
            ["/c", "for /L %i in (1,1,2000) do @echo line %i"],
            new ProcessLaunchOptions(),
            CancellationToken.None);

        exitCode.Should().Be(0);
        stdOut.Should().Contain("line 2000");
    }

    // T-F244 item 1: TerminateProcess returns before the process is gone; TarSandboxScope.Dispose
    // then deleted the quarantine while tar.exe still held files in it (a flaky leftover
    // %TEMP%\PakkoTarSandbox\<guid>). A cancelled call now returns only once the child is gone.
    [Fact]
    public async Task RunAsync_Cancelled_ChildHasExitedWhenCallReturns()
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            int pid = 0;
            using var cts = new CancellationTokenSource();
            Task<(int, string, string)> child = SandboxedProcessLauncher.RunAsync(
                @"C:\Windows\System32\ping.exe",
                ["-n", "30", "127.0.0.1"],
                new ProcessLaunchOptions(OnProcessStarted: p => pid = p),
                cts.Token);

            await Task.Delay(300);
            cts.Cancel();
            await FluentActions.Awaiting(() => child).Should().ThrowAsync<OperationCanceledException>();

            pid.Should().NotBe(0);
            ProcessHasExited(pid).Should().BeTrue();
        }
    }

    // T-F582: a callback that throws reaches the caller, and the suspended child is not left behind.
    [Fact]
    public async Task RunAsync_OnProcessStartedThrows_ChildHasExitedWhenCallReturns()
    {
        int pid = 0;
        Func<Task> run = () => SandboxedProcessLauncher.RunAsync(
            @"C:\Windows\System32\ping.exe",
            ["-n", "30", "127.0.0.1"],
            new ProcessLaunchOptions(OnProcessStarted: p =>
            {
                pid = p;
                throw new InvalidOperationException("callback failed");
            }),
            CancellationToken.None);

        await run.Should().ThrowAsync<InvalidOperationException>().WithMessage("callback failed");

        pid.Should().NotBe(0);
        ProcessHasExited(pid).Should().BeTrue();
    }

    // T-F581: a launch without a Job of the caller's still runs in one that ends with the call. The
    // child starts a grandchild, which inherits the child's pipes and keeps the call waiting; a cancel
    // ends only the child, so only the Job's kill-on-close can end the grandchild (as it does when
    // Pakko's process dies).
    [Fact]
    public async Task RunAsync_WithoutCallersJob_WhatTheChildLeftEndsWithTheCall()
    {
        // waitfor.exe: nothing else in the suite starts one, so a new one is this test's grandchild.
        HashSet<int> before = [.. WaitforIds()];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        Func<Task> run = () => SandboxedProcessLauncher.RunAsync(
            @"C:\Windows\System32\cmd.exe",
            ["/c", "start", "/b", @"C:\Windows\System32\waitfor.exe", "/t", "60", "PakkoT581Grandchild"],
            new ProcessLaunchOptions(),
            cts.Token);

        await run.Should().ThrowAsync<OperationCanceledException>();
        int[] left = [];
        try
        {
            for (int wait = 0; wait < 50; wait++)
            {
                left = [.. WaitforIds().Where(id => !before.Contains(id))];
                if (left.Length == 0)
                    break;
                await Task.Delay(100);
            }
            left.Should().BeEmpty();
        }
        finally
        {
            foreach (int id in left.Where(id => !ProcessHasExited(id)))
            {
                using var process = System.Diagnostics.Process.GetProcessById(id);
                process.Kill();
            }
        }
    }

    private static IEnumerable<int> WaitforIds()
    {
        foreach (System.Diagnostics.Process process in System.Diagnostics.Process.GetProcessesByName("waitfor"))
        {
            using (process)
                yield return process.Id;
        }
    }

    private static bool ProcessHasExited(int pid)
    {
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            return p.HasExited;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }
}
