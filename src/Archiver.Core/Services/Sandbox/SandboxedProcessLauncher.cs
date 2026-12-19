using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Archiver.Core.Services.Sandbox;

/// <summary>
/// Raw CreateProcessW + STARTUPINFOEX launcher for every tar.exe launch — managed Process.Start
/// cannot express PROC_THREAD_ATTRIBUTE_SECURITY_CAPABILITIES or PROC_THREAD_ATTRIBUTE_HANDLE_LIST.
/// Every process is created CREATE_SUSPENDED, assigned to a Job Object (the caller's, or its own, T-F581), then resumed —
/// this closes the race where a fast child could otherwise start running (and potentially spawn
/// its own children) before AssignProcessToJobObject takes effect. The child inherits exactly its
/// own stdout/stderr pipe ends and nothing else (T-F244 item 5): with bInheritHandles = TRUE alone
/// it inherited every inheritable handle in this process, including another launch's pipes.
/// </summary>
internal static partial class SandboxedProcessLauncher
{
    private const uint STARTF_USESTDHANDLES = 0x00000100;
    // T-F507: no console at all. CREATE_NO_WINDOW still gave every tar.exe and helper a hidden
    // conhost.exe in the same job, about 2,000 page faults and 30-50 ms each; the child's standard
    // handles are pipes from STARTUPINFO either way.
    private const uint DETACHED_PROCESS = 0x00000008;
    private const uint CREATE_SUSPENDED = 0x00000004;
    private const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
    private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    private const uint HANDLE_FLAG_INHERIT = 0x00000001;
    private const uint DUPLICATE_SAME_ACCESS = 0x00000002;
    private static readonly IntPtr CurrentProcess = new(-1); // GetCurrentProcess()'s pseudo-handle, never closed

    // How long a terminated child gets to actually go away before the call returns anyway.
    private const uint TerminateWaitMilliseconds = 5000;

    private const int DiscardBufferBytes = 81920;

    public static async Task<(int ExitCode, string StdOut, string StdErr)> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        ProcessLaunchOptions options,
        CancellationToken cancellationToken)
    {
        // T-F266: refused before anything is created — tar.exe would receive it altered.
        TarCommandLineEncoding.EnsureRepresentable([fileName, .. arguments]);

        // T-F581: a launch the caller gives no Job runs in one of its own, so nothing it leaves outlives
        // the call or this process. Not inheritable (no security attributes), so the child cannot keep it open.
        using SafeJobObjectHandle? ownJob = options.Job is null ? CreateOwnJob() : null;
        if (ownJob is not null)
            options = options with { Job = ownJob };

        // T-F244 item 1: each pipe end is owned by a SafeHandle from the moment it exists, so a
        // failure anywhere below releases every handle created so far.
        SafeFileHandle? stdInRead = null, stdInWrite = null;
        int stdInSources = (options.StdIn is null ? 0 : 1) + (options.StdInData is null ? 0 : 1) + (options.StdInWriter is null ? 0 : 1);
        if (stdInSources > 1)
            throw new ArgumentException("StdIn, StdInData and StdInWriter are exclusive.", nameof(options));
        if (options.StdInData is not null || options.StdInWriter is not null)
        {
            CreateInheritablePipe(out stdInRead, out stdInWrite, "stdin", childReads: true);
            options = options with { StdIn = stdInRead };
        }
        using (stdInRead)
        using (stdInWrite)
        {
            CreateInheritablePipe(out SafeFileHandle stdOutRead, out SafeFileHandle stdOutWrite, "stdout");
            using (stdOutRead)
            using (stdOutWrite)
            {
                // T-F576: a file given as stderr goes to the child as it is, and nothing reads it.
                SafeFileHandle? stdErrRead = null;
                SafeFileHandle stdErrWrite;
                if (options.StdErrFile is { } stdErrFile)
                    stdErrWrite = DuplicateInheritable(stdErrFile);
                else
                    CreateInheritablePipe(out stdErrRead, out stdErrWrite, "stderr");
                using (stdErrRead)
                using (stdErrWrite)
                {
                    PROCESS_INFORMATION processInfo = CreateSuspendedProcess(fileName, arguments, options, stdOutWrite, stdErrWrite);

                    // The child holds its own copies of the write ends now — ours must close, otherwise
                    // the read ends never see EOF (classic pipe-handle-leak deadlock).
                    stdOutWrite.Dispose();
                    stdErrWrite.Dispose();
                    stdInRead?.Dispose();

                    using var processHandle = new SafeProcessOrThreadHandle(processInfo.hProcess);
                    using var threadHandle = new SafeProcessOrThreadHandle(processInfo.hThread);
                    try
                    {
                        options.OnProcessStarted?.Invoke(processInfo.dwProcessId);
                        return await RunCreatedProcessAsync(processHandle, threadHandle, options, stdInWrite, stdOutRead, stdErrRead, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch
                    {
                        // Any failure or a cancel: the child must be gone before this returns — a
                        // caller then deletes the folders it was writing into (T-F244 item 1).
                        TerminateAndWait(processHandle);
                        throw;
                    }
                }
            }
        }
    }

    private static SafeJobObjectHandle CreateOwnJob()
    {
        try
        {
            return SandboxJobObject.CreateKillOnClose();
        }
        catch (InvalidOperationException ex)
        {
            // Same shape as a failed launch for every caller.
            throw new IOException(ex.Message, ex);
        }
    }

    // CreateProcessW with STARTUPINFOEX: the attribute list (AppContainer, handle list, image policy) and every
    // raw value it holds stay pinned until CreateProcessW has returned (S3869) — the list stores
    // raw handle/SID values, not SafeHandles the marshaller could pin by itself.
    private static PROCESS_INFORMATION CreateSuspendedProcess(
        string fileName, IReadOnlyList<string> arguments, ProcessLaunchOptions options,
        SafeFileHandle stdOutWrite, SafeFileHandle stdErrWrite)
    {
        // char[] (not StringBuilder) -- avoids the extra native<->managed StringBuilder marshaling
        // copy CA1838 flags; CreateProcessW's real lpCommandLine is a writable LPWSTR buffer, so
        // this still needs to be a genuinely mutable array, not a string.
        string commandLine = BuildCommandLine(fileName, arguments);
        char[] commandLineBuffer = new char[commandLine.Length + 1];
        commandLine.CopyTo(0, commandLineBuffer, 0, commandLine.Length);
        // Null (no overrides) passes NULL: the child then inherits this process's environment as before.
        char[]? environment = options.EnvironmentOverrides is null ? null : ProcessEnvironmentBlock.Build(options.EnvironmentOverrides);

        // T-F426: the child gets an inheritable duplicate of the caller's stdin, closed once
        // CreateProcessW has returned. Marking the caller's own handle inheritable left it so while
        // tar.exe ran, and any Process.Start in this process (bInheritHandles TRUE, no handle list)
        // took the user's archive along, open without delete sharing, for its whole life.
        using SafeFileHandle? stdInForChild = options.StdIn is null ? null : DuplicateInheritable(options.StdIn);

        bool outRef = false, errRef = false, sidRef = false, inRef = false;
        try
        {
            stdOutWrite.DangerousAddRef(ref outRef);
            stdErrWrite.DangerousAddRef(ref errRef);
            options.AppContainerSid?.DangerousAddRef(ref sidRef);
            stdInForChild?.DangerousAddRef(ref inRef);
            IntPtr rawStdOut = stdOutWrite.DangerousGetHandle(); // NOSONAR: S3869 — raw value goes into STARTUPINFO and the handle list; pinned by DangerousAddRef above until CreateProcessW returns
            IntPtr rawStdErr = stdErrWrite.DangerousGetHandle(); // NOSONAR: S3869 — same
            IntPtr rawSid = options.AppContainerSid?.DangerousGetHandle() ?? IntPtr.Zero; // NOSONAR: S3869 — PSID struct field, pinned the same way
            IntPtr rawStdIn = stdInForChild?.DangerousGetHandle() ?? IntPtr.Zero; // NOSONAR: S3869 — same

            List<IntPtr> inherited = [rawStdOut, rawStdErr];
            if (rawStdIn != IntPtr.Zero)
                inherited.Add(rawStdIn);

            using var attributes = LaunchAttributeList.Create(rawSid, inherited);

            bool attrRef = false;
            try
            {
                attributes.AttributeList.DangerousAddRef(ref attrRef);
                var startupInfoEx = new STARTUPINFOEX();
                // Must be sizeof(STARTUPINFOEX), not sizeof(STARTUPINFO) — CreateProcessW uses this
                // field to detect the extended struct is present, and a wrong size here is a
                // documented easy mistake (see TASKS.md's T-F52 design notes).
                startupInfoEx.StartupInfo.cb = Marshal.SizeOf<STARTUPINFOEX>();
                startupInfoEx.StartupInfo.dwFlags = STARTF_USESTDHANDLES;
                startupInfoEx.StartupInfo.hStdOutput = rawStdOut;
                startupInfoEx.StartupInfo.hStdError = rawStdErr;
                startupInfoEx.StartupInfo.hStdInput = rawStdIn;
                startupInfoEx.lpAttributeList = attributes.AttributeList.DangerousGetHandle(); // NOSONAR: S3869 — struct field, pinned by DangerousAddRef above

                bool created = NativeMethods.CreateProcessW(
                    lpApplicationName: null,
                    commandLineBuffer,
                    lpProcessAttributes: IntPtr.Zero,
                    lpThreadAttributes: IntPtr.Zero,
                    bInheritHandles: true,
                    DETACHED_PROCESS | CREATE_SUSPENDED | EXTENDED_STARTUPINFO_PRESENT | (environment is null ? 0 : CREATE_UNICODE_ENVIRONMENT),
                    environment,
                    options.WorkingDirectory,
                    ref startupInfoEx,
                    out PROCESS_INFORMATION processInfo);

                if (!created)
                    throw new IOException($"CreateProcessW failed for '{fileName}' (Win32 error {Marshal.GetLastWin32Error()}).");
                return processInfo;
            }
            finally
            {
                if (attrRef)
                    attributes.AttributeList.DangerousRelease();
            }
        }
        catch (InvalidOperationException ex)
        {
            // Attribute-list setup failure — same shape as a failed launch for every caller.
            throw new IOException(ex.Message, ex);
        }
        finally
        {
            if (inRef)
                stdInForChild!.DangerousRelease();
            if (sidRef)
                options.AppContainerSid!.DangerousRelease();
            if (errRef)
                stdErrWrite.DangerousRelease();
            if (outRef)
                stdOutWrite.DangerousRelease();
        }
    }

    // T-F138: every native call below takes processHandle/threadHandle/job directly as
    // SafeHandle-typed P/Invoke parameters — the CLR marshaller pins/releases each one itself.
    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunCreatedProcessAsync(
        SafeProcessOrThreadHandle processHandle, SafeProcessOrThreadHandle threadHandle, ProcessLaunchOptions options,
        SafeFileHandle? stdInWrite, SafeFileHandle stdOutRead, SafeFileHandle? stdErrRead, CancellationToken cancellationToken)
    {
        if (options.Job is not null && !NativeMethods.AssignProcessToJobObject(options.Job, processHandle))
            throw new IOException($"AssignProcessToJobObject failed (Win32 error {Marshal.GetLastWin32Error()}).");

        if (NativeMethods.ResumeThread(threadHandle) == uint.MaxValue)
            throw new IOException($"ResumeThread failed (Win32 error {Marshal.GetLastWin32Error()}).");

        // T-F428: a cancel kills the child itself, on the cancelling thread — the reads below see a
        // cancel only through pool threads, or not at all while a callback of theirs is busy.
        // Registered after the resume: on a token already cancelled it runs at once, and a child
        // killed while suspended would fail AssignProcessToJobObject instead of cancelling. Disposed
        // before this method returns, so before RunAsync closes the handle. The result is dropped:
        // it fails harmlessly once the child has exited, and the catch's TerminateAndWait waits.
        using CancellationTokenRegistration killOnCancel = cancellationToken.Register(
            () => _ = NativeMethods.TerminateProcess(processHandle, 1));

        using var stdInStop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task stdInTask = StartStdIn(stdInWrite, options, stdInStop.Token);
        try
        {
            return await ReadUntilExitAsync(processHandle, options, stdInTask, stdOutRead, stdErrRead, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // T-F630: the writer may be writing memory its caller frees after this call. With the child
            // gone its write fails, and its token ends whatever else it waits for.
            TerminateAndWait(processHandle);
            await stdInStop.CancelAsync().ConfigureAwait(false);
            try { await stdInTask.ConfigureAwait(false); }
            catch { /* the exception in flight is what the caller needs */ }
            throw;
        }
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> ReadUntilExitAsync(
        SafeProcessOrThreadHandle processHandle, ProcessLaunchOptions options, Task stdInTask,
        SafeFileHandle stdOutRead, SafeFileHandle? stdErrRead, CancellationToken cancellationToken)
    {
        using var stdOutFile = new FileStream(stdOutRead, FileAccess.Read);
        using Stream stdOutStream = options.StdOutLimit is { } limit
            ? new LimitedStdOut(stdOutFile, limit, () => _ = NativeMethods.TerminateProcess(processHandle, 1))
            : stdOutFile;
        using Stream stdErrFile = stdErrRead is null ? Stream.Null : new FileStream(stdErrRead, FileAccess.Read);
        using Stream stdErrStream = options.StdErrBytesRead is { } stdErrCounter ? new CountedRead(stdErrFile, stdErrCounter) : stdErrFile;
        Encoding outputEncoding = options.OutputEncoding ?? Encoding.UTF8;
        using var stdOutReader = new StreamReader(stdOutStream, outputEncoding);
        using var stdErrReader = new StreamReader(stdErrStream, outputEncoding);

        Task<string> stdOutTask;
        if (options.StdOutLines is { } lines)
            stdOutTask = ReadStdOutLinesAsync(stdOutStream, lines, processHandle, cancellationToken);
        else if (options.OnStdOutDiscarded is { } onDiscarded)
            stdOutTask = DiscardAsync(stdOutStream, onDiscarded, cancellationToken);
        else if (options.OnStdOutBytes is { } onBytes)
            stdOutTask = ReadBytesAsync(stdOutStream, outputEncoding, onBytes, cancellationToken);
        else
            stdOutTask = stdOutReader.ReadToEndAsync(cancellationToken);
        Task<string> stdErrTask = stdErrRead is null
            ? Task.FromResult(string.Empty)
            : StartStdErr(stdErrStream, stdErrReader, options, cancellationToken);
        await Task.WhenAll(stdOutTask, stdErrTask).ConfigureAwait(false);

        await WaitForExitAsync(processHandle, cancellationToken).ConfigureAwait(false);
        try
        {
            await stdInTask.ConfigureAwait(false);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            // The cancel killed the child mid-feed; the cancel is what the caller hears, below.
        }

        // A child the cancel killed can signal its exit before the wait sees the cancel; its exit
        // code 1 must not reach the caller as tar.exe's own.
        cancellationToken.ThrowIfCancellationRequested();

        if (!NativeMethods.GetExitCodeProcess(processHandle, out uint exitCode))
            throw new IOException($"GetExitCodeProcess failed (Win32 error {Marshal.GetLastWin32Error()}).");

        return ((int)exitCode, stdOutTask.Result, stdErrTask.Result);
    }

    private static Task StartStdIn(SafeFileHandle? stdInWrite, ProcessLaunchOptions options, CancellationToken cancellationToken)
    {
        if (stdInWrite is null)
            return Task.CompletedTask;
        return options.StdInWriter is { } writer
            ? FeedStdIn(stdInWrite, writer, cancellationToken)
            : WriteStdIn(stdInWrite, options.StdInData!);
    }

    private static Task<string> StartStdErr(Stream stdErrStream, StreamReader stdErrReader, ProcessLaunchOptions options, CancellationToken cancellationToken)
    {
        if (options.DiscardStdErr)
            return DiscardAsync(stdErrStream, static _ => { }, cancellationToken);
        return options.OnStdErrLine is { } onLine
            ? ReadLinesAsync(stdErrReader, onLine, cancellationToken)
            : stdErrReader.ReadToEndAsync(cancellationToken);
    }

    // Written on its own thread and not awaited with the readers: a child that stops reading must
    // not keep a cancel waiting. Terminating the child breaks the pipe, which ends the write; only
    // then is it awaited.
    private static Task WriteStdIn(SafeFileHandle stdInWrite, byte[] data)
    {
        FileStream stream = StdInStream(stdInWrite);
        return Task.Run(() =>
        {
            using (stream)
            {
                try { stream.Write(data); }
                catch (IOException) { /* the child exited without reading all of its stdin */ }
            }
        });
    }

    private static FileStream StdInStream(SafeFileHandle stdInWrite) => new(stdInWrite, FileAccess.Write, bufferSize: 0);

    // T-F576: the caller's writer feeds the pipe on its own task. The pipe closes when it ends, a
    // throw included, so the child sees the end of its input and exits; its exception is rethrown
    // by the caller's await after the child has ended.
    private static Task FeedStdIn(SafeFileHandle stdInWrite, Func<Stream, CancellationToken, Task> writer, CancellationToken cancellationToken)
    {
        FileStream stream = StdInStream(stdInWrite);
        return Task.Run(async () =>
        {
            await using (stream)
                await writer(stream, cancellationToken).ConfigureAwait(false);
        }, CancellationToken.None);
    }

    // T-F397: "tar -x -O" writes every file's content to stdout. Read, so tar.exe never waits on a
    // full pipe, and dropped, so an archive's whole content is never held in memory.
    private static async Task<string> DiscardAsync(Stream stream, Action<int> onDiscarded, CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(DiscardBufferBytes);
        try
        {
            int read;
            while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                onDiscarded(read);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
        return string.Empty;
    }

    // T-F470: a child whose output breaks the limits or the caller's checks is killed at once. Left
    // running, it would block on a full stdout pipe, and stderr - read until the child exits - would
    // never end.
    private static async Task<string> ReadStdOutLinesAsync(
        Stream stream, StdOutLines lines, SafeProcessOrThreadHandle processHandle, CancellationToken cancellationToken)
    {
        try
        {
            await ReadLinesWithinAsync(stream, lines, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _ = NativeMethods.TerminateProcess(processHandle, 1);
            throw;
        }
        return string.Empty;
    }

    internal static async Task ReadLinesWithinAsync(Stream stream, StdOutLines lines, CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(DiscardBufferBytes);
        byte[] line = ArrayPool<byte>.Shared.Rent(lines.MaxLineBytes);
        try
        {
            int lineLength = 0;
            long total = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                total += read;
                if (total > lines.MaxTotalBytes)
                    throw new IOException($"The child wrote more than {lines.MaxTotalBytes} bytes to stdout.");
                for (int i = 0; i < read; i++)
                {
                    byte b = buffer[i];
                    if (b == (byte)'\n')
                    {
                        lines.OnLine(line.AsSpan(0, lineLength));
                        lineLength = 0;
                    }
                    else if (lineLength >= lines.MaxLineBytes)
                    {
                        throw lines.LineTooLong?.Invoke() ?? new IOException($"The child wrote a stdout line longer than {lines.MaxLineBytes} bytes.");
                    }
                    else
                    {
                        line[lineLength++] = b;
                    }
                }
            }
            if (lineLength > 0 && !lines.LastLineMayBeOpen)
                throw new IOException("The child's stdout ended inside a line.");
            if (lineLength > 0)
                lines.OnLine(line.AsSpan(0, lineLength));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(line);
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // T-F465: the bytes first, then the text decoded from exactly those bytes.
    private static async Task<string> ReadBytesAsync(Stream stream, Encoding encoding, Action<byte[]> onBytes, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
        byte[] bytes = buffer.ToArray();
        onBytes(bytes);
        return encoding.GetString(bytes);
    }

    // T-F513: stdout counted as it is read. Past the limit the child is killed first - left running
    // it would block on a full pipe while stderr's reader waits for it to exit - then the read fails.
    // T-F561: what a stream gives its reader, added to a counter another thread reads.
    internal sealed class CountedRead(Stream inner, ByteCounter counter) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Counted(inner.Read(buffer, offset, count));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Counted(await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        private int Counted(int read)
        {
            counter.Add(read);
            return read;
        }

        public override void Flush() { /* read-only */ }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                inner.Dispose();
            base.Dispose(disposing);
        }
    }

    internal sealed class LimitedStdOut(Stream inner, StdOutLimit limit, Action kill) : Stream
    {
        private long _lines;
        private long _bytes;
        private bool _lineOpen;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Count(buffer.AsSpan(offset, inner.Read(buffer, offset, count)));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            return Count(buffer.Span[..read]);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        private int Count(ReadOnlySpan<byte> read)
        {
            _bytes += read.Length;
            _lines += read.Count((byte)'\n');
            if (!read.IsEmpty)
                _lineOpen = read[^1] != (byte)'\n';
            // T-F543: a last line with no '\n' yet is a line too.
            if (_lines + (_lineOpen ? 1 : 0) > limit.MaxLines)
            {
                kill();
                throw limit.TooManyLines();
            }
            if (_bytes > limit.MaxBytes)
            {
                kill();
                throw limit.TooManyBytes();
            }
            return read.Length;
        }

        public override void Flush() { /* read-only */ }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                inner.Dispose();
            base.Dispose(disposing);
        }
    }

    // tar.exe's "-v" writes one "a <name>" line per entry to stderr during creation — streamed so
    // the caller can report progress while the process runs.
    private static async Task<string> ReadLinesAsync(StreamReader reader, Action<string> onLine, CancellationToken cancellationToken)
    {
        var all = new StringBuilder();
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            all.AppendLine(line);
            if (line.Length > 0)
                onLine(line);
        }
        return all.ToString();
    }

    private static void TerminateAndWait(SafeProcessOrThreadHandle processHandle)
    {
        try
        {
            // Terminate fails harmlessly if the child already exited; the wait covers both cases.
            _ = NativeMethods.TerminateProcess(processHandle, 1);
            _ = NativeMethods.WaitForSingleObject(processHandle, TerminateWaitMilliseconds);
        }
        catch { /* best-effort — the original exception is what the caller needs */ }
    }

    // Pure pipe-pair setup. Our end is not inheritable; the child's end (the write end, or the read
    // end for stdin) is, but only a launch whose handle list names it can actually receive it.
    private static void CreateInheritablePipe(out SafeFileHandle readEnd, out SafeFileHandle writeEnd, string pipeName, bool childReads = false)
    {
        var pipeSecurity = new SECURITY_ATTRIBUTES
        {
            nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(),
            lpSecurityDescriptor = IntPtr.Zero,
            bInheritHandle = 1,
        };
        if (!NativeMethods.CreatePipe(out readEnd, out writeEnd, ref pipeSecurity, 0))
            throw new IOException($"CreatePipe ({pipeName}) failed (Win32 error {Marshal.GetLastWin32Error()}).");
        if (!NativeMethods.SetHandleInformation(childReads ? writeEnd : readEnd, HANDLE_FLAG_INHERIT, 0))
        {
            int error = Marshal.GetLastWin32Error();
            readEnd.Dispose();
            writeEnd.Dispose();
            throw new IOException($"SetHandleInformation ({pipeName} parent end) failed (Win32 error {error}).");
        }
    }

    // A buffer of a decompressor's block or so: the helper keeps writing while .NET parses.
    private const uint DataPipeBytes = 1 << 20;

    /// <summary>
    /// T-F622: a pipe neither end of which a child inherits; a launch hands an end over through
    /// <see cref="ProcessLaunchOptions.StdErrFile"/>, which gives the child its own duplicate.
    /// </summary>
    internal static void CreateDataPipe(out SafeFileHandle readEnd, out SafeFileHandle writeEnd)
    {
        var pipeSecurity = new SECURITY_ATTRIBUTES
        {
            nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(),
            lpSecurityDescriptor = IntPtr.Zero,
            bInheritHandle = 0,
        };
        if (!NativeMethods.CreatePipe(out readEnd, out writeEnd, ref pipeSecurity, DataPipeBytes))
        {
            int error = Marshal.GetLastWin32Error();
            readEnd.Dispose();
            writeEnd.Dispose();
            throw new IOException($"CreatePipe (decompressed stream) failed (Win32 error {error}).");
        }
    }

    private static SafeFileHandle DuplicateInheritable(SafeFileHandle handle)
    {
        if (!NativeMethods.DuplicateHandle(CurrentProcess, handle, CurrentProcess, out SafeFileHandle duplicate, 0,
                bInheritHandle: true, DUPLICATE_SAME_ACCESS))
        {
            int error = Marshal.GetLastWin32Error();
            duplicate.Dispose();
            throw new IOException($"DuplicateHandle (stdin) failed (Win32 error {error}).");
        }
        return duplicate;
    }

    // Waits for the process handle to become signaled (process exit) without blocking a
    // dedicated thread for the duration — ThreadPool.RegisterWaitForSingleObject schedules the
    // continuation only once the kernel object actually signals.
    private static Task WaitForExitAsync(SafeProcessOrThreadHandle processHandle, CancellationToken cancellationToken)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // The raw handle backs a second, non-owning SafeWaitHandle the OS wait dereferences for
        // the whole wait — so the reference taken here is held until the wait is unregistered,
        // not just for the read (T-F244 item 1, S3869). ManualResetEvent.SafeWaitHandle needs an
        // already-constructed SafeWaitHandle, not a P/Invoke parameter the marshaller could pin.
        bool refAdded = false;
        processHandle.DangerousAddRef(ref refAdded);
        IntPtr rawHandle = processHandle.DangerousGetHandle(); // NOSONAR: S3869 — pinned by DangerousAddRef until the continuation below releases it

        var waitHandle = new ManualResetEvent(false)
        {
            SafeWaitHandle = new SafeWaitHandle(rawHandle, ownsHandle: false),
        };

        RegisteredWaitHandle registeredWait = ThreadPool.RegisterWaitForSingleObject(
            waitHandle,
            (_, _) => tcs.TrySetResult(),
            state: null,
            timeout: Timeout.InfiniteTimeSpan,
            executeOnlyOnce: true);

        CancellationTokenRegistration ctr = cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));

        return tcs.Task.ContinueWith(t =>
        {
            // On a cancel the wait is still pending — only once the pool confirms it let go of the
            // raw handle may the reference below be released.
            using (var unregistered = new ManualResetEvent(false))
            {
                if (registeredWait.Unregister(unregistered))
                    unregistered.WaitOne();
            }
            ctr.Dispose();
            waitHandle.Dispose();
            if (refAdded)
                processHandle.DangerousRelease();
            return t;
        }, TaskScheduler.Default).Unwrap();
    }

    // Standard Win32 command-line quoting (the same algorithm the Windows C runtime's argv parser
    // expects): only quote an argument when needed, and escape a run of backslashes based on
    // whether it's immediately followed by a literal quote.
    private static string BuildCommandLine(string fileName, IReadOnlyList<string> arguments)
    {
        var sb = new StringBuilder();
        AppendArgument(sb, fileName);
        foreach (string argument in arguments)
        {
            sb.Append(' ');
            AppendArgument(sb, argument);
        }
        return sb.ToString();
    }

    private static void AppendArgument(StringBuilder sb, string argument)
    {
        if (argument.Length != 0 && argument.IndexOfAny([' ', '\t', '\n', '\v', '"']) < 0)
        {
            sb.Append(argument);
            return;
        }

        sb.Append('"');
        for (int i = 0; i < argument.Length;)
        {
            char c = argument[i++];
            if (c == '\\')
                AppendBackslashRun(sb, argument, ref i);
            else if (c == '"')
                sb.Append('\\').Append('"');
            else
                sb.Append(c);
        }
        sb.Append('"');
    }

    // A run of backslashes must be doubled when followed by a literal quote (so the quote itself
    // still escapes correctly), or left as-is otherwise -- one already-consumed backslash plus
    // however many more immediately follow it. `i` is the index right after the already-consumed
    // backslash; advanced in place to just past the run this call accounts for.
    private static void AppendBackslashRun(StringBuilder sb, string argument, ref int i)
    {
        int backslashCount = 1;
        while (i < argument.Length && argument[i] == '\\')
        {
            backslashCount++;
            i++;
        }

        if (i == argument.Length)
            sb.Append('\\', backslashCount * 2);
        else if (argument[i] == '"')
        {
            sb.Append('\\', backslashCount * 2 + 1);
            sb.Append('"');
            i++;
        }
        else
            sb.Append('\\', backslashCount);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES // NOSONAR: S101 — mirrors the real Win32 SDK struct name (see docs/CONVENTIONS.md)
    {
        public int nLength;
        public IntPtr lpSecurityDescriptor;
        public int bInheritHandle; // Win32 BOOL; an int keeps the struct blittable for [LibraryImport]
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO // NOSONAR: S101 — mirrors the real Win32 SDK struct name (see docs/CONVENTIONS.md)
    {
        public int cb;
        public IntPtr lpReserved;
        public IntPtr lpDesktop;
        public IntPtr lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public uint dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFOEX // NOSONAR: S101 — mirrors the real Win32 SDK struct name (see docs/CONVENTIONS.md)
    {
        public STARTUPINFO StartupInfo;
        public IntPtr lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION // NOSONAR: S101 — mirrors the real Win32 SDK struct name (see docs/CONVENTIONS.md)
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    private static partial class NativeMethods
    {
        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool CreatePipe(
            out SafeFileHandle hReadPipe, out SafeFileHandle hWritePipe, ref SECURITY_ATTRIBUTES lpPipeAttributes, uint nSize);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool SetHandleInformation(SafeFileHandle hObject, uint dwMask, uint dwFlags);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool DuplicateHandle(
            IntPtr hSourceProcessHandle, SafeFileHandle hSourceHandle, IntPtr hTargetProcessHandle,
            out SafeFileHandle lpTargetHandle, uint dwDesiredAccess,
            [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwOptions);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        public static partial uint WaitForSingleObject(SafeProcessOrThreadHandle hHandle, uint dwMilliseconds);

        [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool CreateProcessW(
            string? lpApplicationName,
            [In] char[] lpCommandLine,
            IntPtr lpProcessAttributes,
            IntPtr lpThreadAttributes,
            [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
            uint dwCreationFlags,
            [In] char[]? lpEnvironment,
            string? lpCurrentDirectory,
            ref STARTUPINFOEX lpStartupInfo,
            out PROCESS_INFORMATION lpProcessInformation);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        public static partial uint ResumeThread(SafeProcessOrThreadHandle hThread);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool TerminateProcess(SafeProcessOrThreadHandle hProcess, uint uExitCode);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool GetExitCodeProcess(SafeProcessOrThreadHandle hProcess, out uint lpExitCode);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool AssignProcessToJobObject(SafeJobObjectHandle hJob, SafeProcessOrThreadHandle hProcess);
    }
}
