// T-F617: one measured command for scripts/Measure-Comparison.ps1 (loaded with Add-Type). The command
// starts suspended in a Job Object of its own, so every process it starts is counted with it; Pakko's
// sandboxed archive helper and tar.exe do not stay in that job, so the ones whose parent is the started
// process are followed by handle. Not product code: nothing under src/ uses it.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

public sealed class MeasuredResult
{
    public double Seconds { get; init; }
    public double CpuSeconds { get; init; }
    public long PeakBytes { get; init; }
    public int ExitCode { get; init; }
    public int FollowedOutside { get; init; }
}

public static class MeasuredRun
{
    private const uint CreateSuspended = 0x4;
    private const uint CreateNoWindow = 0x08000000;
    private const uint WaitTimeout = 0x102;
    private const int BasicAccountingClass = 1;
    private const int ExtendedLimitClass = 9;
    private static readonly string[] OutsideNames = { "Archiver.ArchiveHelper", "tar" };

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicAccounting { public long TotalUser, TotalKernel, PeriodUser, PeriodKernel; public uint Faults, TotalProcesses, Active, Terminated; }
    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimit { public long PerProcessUser, PerJobUser; public uint Flags; public UIntPtr MinWs, MaxWs; public uint ActiveLimit; public UIntPtr Affinity; public uint Priority, Scheduling; }
    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters { public ulong R, W, O, RB, WB, OB; }
    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimit { public BasicLimit Basic; public IoCounters Io; public UIntPtr ProcessLimit, JobLimit, PeakProcess, PeakJob; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo { public int cb; public string Reserved, Desktop, Title; public int X, Y, W, H, CharsX, CharsY, Fill, Flags; public short Show, Reserved2; public IntPtr Reserved3, StdIn, StdOut, StdErr; }
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation { public IntPtr Process, Thread; public int ProcessId, ThreadId; }
    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes { public int Length; public IntPtr Descriptor; public bool Inherit; }
    [StructLayout(LayoutKind.Sequential)]
    private struct BasicProcessInformation { public IntPtr ExitStatus, PebBase, Affinity, BasePriority, UniqueProcessId, InheritedFromUniqueProcessId; }

    [DllImport("kernel32", SetLastError = true)] private static extern IntPtr CreateJobObjectW(IntPtr attributes, string name);
    [DllImport("kernel32", SetLastError = true)] private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32", SetLastError = true)] private static extern bool QueryInformationJobObject(IntPtr job, int infoClass, out BasicAccounting info, int length, IntPtr returned);
    [DllImport("kernel32", SetLastError = true)] private static extern bool QueryInformationJobObject(IntPtr job, int infoClass, out ExtendedLimit info, int length, IntPtr returned);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessW(string application, StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes, bool inherit, uint flags, IntPtr environment, string directory, ref StartupInfo startup, out ProcessInformation info);
    [DllImport("kernel32", SetLastError = true)] private static extern uint ResumeThread(IntPtr thread);
    [DllImport("kernel32", SetLastError = true)] private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
    [DllImport("kernel32", SetLastError = true)] private static extern bool GetExitCodeProcess(IntPtr process, out int code);
    [DllImport("kernel32", SetLastError = true)] private static extern bool TerminateProcess(IntPtr process, uint code);
    [DllImport("kernel32", SetLastError = true)] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32", SetLastError = true)] private static extern bool CreatePipe(out IntPtr read, out IntPtr write, ref SecurityAttributes attributes, uint size);
    [DllImport("kernel32", SetLastError = true)] private static extern bool SetHandleInformation(IntPtr handle, uint mask, uint flags);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] private static extern IntPtr CreateFileW(string name, uint access, uint share, ref SecurityAttributes attributes, uint disposition, uint flags, IntPtr template);
    [DllImport("ntdll")] private static extern int NtQueryInformationProcess(IntPtr process, int infoClass, out BasicProcessInformation info, int length, IntPtr returned);

    [DllImport("kernel32", SetLastError = true)] private static extern bool IsProcessInJob(IntPtr process, IntPtr job, out bool result);

    public static MeasuredResult Run(string commandLine) => Run(commandLine, null);

    /// <summary>
    /// Runs <paramref name="commandLine"/>; with <paramref name="producer"/>, that command's stdout is
    /// <paramref name="commandLine"/>'s stdin (7-Zip's `a -ttar -so | a -tgzip -si`), both in the job,
    /// without cmd.exe (which lost a non-ASCII path on the way). The result is the consumer's exit code.
    /// </summary>
    public static MeasuredResult Run(string commandLine, string producer)
    {
        // PowerShell passes $null for a string as "".
        bool piped = !string.IsNullOrEmpty(producer);
        IntPtr job = CreateJobObjectW(IntPtr.Zero, null);
        if (job == IntPtr.Zero)
            throw new Win32Exception();
        var inherit = new SecurityAttributes { Length = Marshal.SizeOf<SecurityAttributes>(), Inherit = true };
        IntPtr pipeRead = IntPtr.Zero, pipeWrite = IntPtr.Zero, nul = IntPtr.Zero;
        ProcessInformation first = default;
        try
        {
            nul = CreateFileW("NUL", 0x40000000 | 0x80000000, 3, ref inherit, 3, 0, IntPtr.Zero);
            if (nul == new IntPtr(-1))
                throw new Win32Exception();
            IntPtr stdIn = nul;
            if (piped)
            {
                if (!CreatePipe(out pipeRead, out pipeWrite, ref inherit, 1 << 20))
                    throw new Win32Exception();
                // The producer must not hold the read end, or it would wait forever on a consumer that died.
                if (!SetHandleInformation(pipeRead, 1, 0))
                    throw new Win32Exception();
                first = Start(job, producer, nul, pipeWrite);
                if (!SetHandleInformation(pipeRead, 1, 1))
                    throw new Win32Exception();
                CloseHandle(pipeWrite);
                pipeWrite = IntPtr.Zero;
                stdIn = pipeRead;
            }
            Stopwatch watch = Stopwatch.StartNew();
            ProcessInformation started = Start(job, commandLine, stdIn, nul);
            if (pipeRead != IntPtr.Zero)
            {
                CloseHandle(pipeRead);
                pipeRead = IntPtr.Zero;
            }
            if (piped)
                ResumeThread(first.Thread);
            try
            {
                ResumeThread(started.Thread);
                var outside = new Dictionary<int, Process>();
                long outsidePeak = 0;
                try
                {
                    while (WaitForSingleObject(started.Process, 100) == WaitTimeout)
                        outsidePeak = Math.Max(outsidePeak, Follow(outside, started.ProcessId, job));
                    watch.Stop();
                    if (!GetExitCodeProcess(started.Process, out int exitCode))
                        throw new Win32Exception();
                    if (!QueryInformationJobObject(job, BasicAccountingClass, out BasicAccounting accounting, Marshal.SizeOf<BasicAccounting>(), IntPtr.Zero)
                        || !QueryInformationJobObject(job, ExtendedLimitClass, out ExtendedLimit limits, Marshal.SizeOf<ExtendedLimit>(), IntPtr.Zero))
                        throw new Win32Exception();
                    double outsideCpu = 0;
                    foreach (Process o in outside.Values)
                    {
                        o.WaitForExit();
                        outsideCpu += o.TotalProcessorTime.TotalSeconds;
                    }
                    return new MeasuredResult
                    {
                        Seconds = watch.Elapsed.TotalSeconds,
                        CpuSeconds = (accounting.TotalUser + accounting.TotalKernel) / 1e7 + outsideCpu,
                        PeakBytes = (long)limits.PeakJob.ToUInt64() + outsidePeak,
                        ExitCode = exitCode,
                        FollowedOutside = outside.Count,
                    };
                }
                finally
                {
                    foreach (Process o in outside.Values)
                        o.Dispose();
                }
            }
            finally
            {
                CloseHandle(started.Thread);
                CloseHandle(started.Process);
            }
        }
        finally
        {
            if (first.Process != IntPtr.Zero)
            {
                WaitForSingleObject(first.Process, 0xFFFFFFFF);
                CloseHandle(first.Thread);
                CloseHandle(first.Process);
            }
            foreach (IntPtr h in new[] { pipeRead, pipeWrite, nul })
                if (h != IntPtr.Zero && h != new IntPtr(-1))
                    CloseHandle(h);
            CloseHandle(job);
        }
    }

    // Starts suspended in the job, with stdin and stdout given and stderr to stdout's NUL-or-pipe.
    private static ProcessInformation Start(IntPtr job, string commandLine, IntPtr stdIn, IntPtr stdOut)
    {
        var startup = new StartupInfo { cb = Marshal.SizeOf<StartupInfo>(), Flags = 0x100, StdIn = stdIn, StdOut = stdOut, StdErr = stdOut };
        if (!CreateProcessW(null, new StringBuilder(commandLine), IntPtr.Zero, IntPtr.Zero, true, CreateSuspended | CreateNoWindow, IntPtr.Zero, null, ref startup, out ProcessInformation info))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateProcessW: " + commandLine);
        if (!AssignProcessToJobObject(job, info.Process))
        {
            int error = Marshal.GetLastWin32Error();
            TerminateProcess(info.Process, 1);
            CloseHandle(info.Thread);
            CloseHandle(info.Process);
            throw new Win32Exception(error, "AssignProcessToJobObject");
        }
        return info;
    }

    // Adds the helper or tar.exe processes the measured process started since the last look, and
    // returns the private bytes of those still running.
    private static long Follow(Dictionary<int, Process> outside, int parentId, IntPtr job)
    {
        foreach (string name in OutsideNames)
        {
            foreach (Process found in Process.GetProcessesByName(name))
            {
                if (outside.ContainsKey(found.Id) || !IsChildOf(found, parentId) || IsInJob(found, job))
                {
                    found.Dispose();
                    continue;
                }
                outside[found.Id] = found;
            }
        }
        long sum = 0;
        foreach (Process o in outside.Values)
        {
            try
            {
                o.Refresh();
                if (!o.HasExited)
                    sum += o.PrivateMemorySize64;
            }
            catch (InvalidOperationException) { /* exited between the two calls */ }
        }
        return sum;
    }

    // T-F656: the helper of an unpackaged pakko.exe stays in the job, whose accounting has it already.
    private static bool IsInJob(Process process, IntPtr job)
    {
        try
        {
            return IsProcessInJob(process.Handle, job, out bool inJob) && inJob;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            return true; // exited or closed to us: nothing to follow
        }
    }

    private static bool IsChildOf(Process process, int parentId)
    {
        try
        {
            return NtQueryInformationProcess(process.Handle, 0, out BasicProcessInformation info, Marshal.SizeOf<BasicProcessInformation>(), IntPtr.Zero) == 0
                && (long)info.InheritedFromUniqueProcessId == parentId;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            return false; // gone, or not ours to open
        }
    }
}
