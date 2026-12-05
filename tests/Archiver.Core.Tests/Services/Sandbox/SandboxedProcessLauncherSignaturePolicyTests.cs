using System.Diagnostics;
using System.Runtime.InteropServices;
using Archiver.Core.Services.Sandbox;
using FluentAssertions;

namespace Archiver.Core.Tests.Services.Sandbox;

// T-F580: every child starts with the kernel's Microsoft-signed-only image policy, read while it is
// still suspended, before it has loaded a single DLL. The policy itself (a non-Microsoft DLL refused
// with ERROR_INVALID_IMAGE_HASH, archiveint.dll and tar.exe unaffected) was measured on both tar
// builds: docs/DECISIONS.md, "T-F580".
public sealed partial class SandboxedProcessLauncherSignaturePolicyTests : IDisposable
{
    private const int ProcessSignaturePolicy = 8;
    private const uint MicrosoftSignedOnly = 1;

    private readonly AppContainerProfile _profile = new("Pakko.TarSandbox.Test." + Guid.NewGuid());

    public void Dispose()
    {
        try { _profile.Delete(); } catch { /* best-effort: a leftover test profile is harmless */ }
    }

    [Fact]
    public async Task RunAsync_PlainLaunch_ChildAcceptsOnlyMicrosoftSignedImages()
    {
        uint? flags = null;

        (int exitCode, _, _) = await SandboxedProcessLauncher.RunAsync(
            @"C:\Windows\System32\cmd.exe", ["/c", "exit 0"],
            new ProcessLaunchOptions(OnProcessStarted: pid => flags = SignaturePolicyOf(pid)),
            CancellationToken.None);

        exitCode.Should().Be(0);
        flags.Should().NotBeNull();
        (flags!.Value & MicrosoftSignedOnly).Should().Be(MicrosoftSignedOnly);
    }

    [Fact]
    public async Task RunAsync_InsideAppContainer_ChildAcceptsOnlyMicrosoftSignedImages()
    {
        _profile.EnsureExists();
        using SafeSidHandle sid = _profile.GetSid();
        uint? flags = null;

        (int exitCode, string stdOut, _) = await SandboxedProcessLauncher.RunAsync(
            @"C:\Windows\System32\tar.exe", ["--version"],
            new ProcessLaunchOptions(AppContainerSid: sid, OnProcessStarted: pid => flags = SignaturePolicyOf(pid)),
            CancellationToken.None);

        exitCode.Should().Be(0);
        stdOut.Should().Contain("bsdtar");
        flags.Should().NotBeNull();
        (flags!.Value & MicrosoftSignedOnly).Should().Be(MicrosoftSignedOnly);
    }

    // Never throws: OnProcessStarted runs before the launcher's try, so a throw would leave the
    // suspended child behind (T-F582). A failed query leaves the flags null and the test fails on them.
    private static uint? SignaturePolicyOf(int pid)
    {
        using var child = Process.GetProcessById(pid);
        return GetProcessMitigationPolicy(child.Handle, ProcessSignaturePolicy, out uint flags, sizeof(uint)) ? flags : null;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetProcessMitigationPolicy(IntPtr process, int policy, out uint buffer, nint length);
}
