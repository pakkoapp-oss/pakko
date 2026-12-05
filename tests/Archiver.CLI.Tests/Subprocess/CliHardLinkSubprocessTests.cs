using System.ComponentModel;
using System.Runtime.InteropServices;
using FluentAssertions;

namespace Archiver.CLI.Tests.Subprocess;

/// <summary>
/// T-F392: 'pakko a -ttar' over a folder holding two names of one file, through the real exe (the
/// AOT build in CI) and the real tar.exe. 7-Zip stores both names as files here; tar.exe would
/// store a link entry Pakko refuses, so Pakko refuses the creation and names both. T-F576: where the
/// exe's gate trusts the archive helper's writer, Pakko feeds the helper itself and stores both names
/// as files, as ZIP does; which one writes is asked of the exe under test (<see cref="WritesThroughHelper"/>).
/// </summary>
public sealed partial class CliHardLinkSubprocessTests : IAsyncLifetime
{
    private readonly TestTempFolder _temp = new("pakko-cli-hardlink-");

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => _temp.DeleteAsync();

    private (string Folder, string First, string Second) LinkedPair()
    {
        string folder = Path.Combine(_temp.Path, "src");
        Directory.CreateDirectory(folder);
        string first = Path.Combine(folder, "first.txt");
        File.WriteAllText(first, "one file, two names");
        string second = Path.Combine(folder, "second.txt");
        if (!CreateHardLinkW(second, first, 0))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        return (folder, first, second);
    }

    // The exe's own answer: a name tar.exe cannot be given (U+10E6) goes into a tar only through the helper.
    private bool WritesThroughHelper()
    {
        string folder = Path.Combine(_temp.Path, "route");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, char.ConvertFromUtf32(0x10E6) + ".txt"), "r");
        string archive = Path.Combine(_temp.Path, "route.tar");
        (int exitCode, _, _) = CliProcessRunner.Run("a", "-ttar", archive, folder);
        return exitCode == 0 && File.Exists(archive);
    }

    [RequiresTarExe]
    public void Tar_FolderWithTwoNamesOfOneFile_ByTarExe_IsExitTwoNamesBothAndWritesNothing_ByHelper_StoresBoth()
    {
        bool byHelper = WritesThroughHelper();
        (string folder, string first, string second) = LinkedPair();
        string archive = Path.Combine(_temp.Path, "out.tar");

        (int exitCode, _, string stdErr) = CliProcessRunner.Run("a", "-ttar", archive, folder);

        if (byHelper)
        {
            exitCode.Should().Be(0, stdErr);
            string output = Path.Combine(_temp.Path, "out");
            (int extracted, _, string extractErr) = CliProcessRunner.Run("x", archive, "-o" + output);
            extracted.Should().Be(0, extractErr);
            File.ReadAllText(Path.Combine(output, "src", "first.txt")).Should().Be("one file, two names");
            File.ReadAllText(Path.Combine(output, "src", "second.txt")).Should().Be("one file, two names");
            return;
        }
        exitCode.Should().Be(2, stdErr);
        stdErr.Should().Contain(first).And.Contain(second).And.Contain("ZIP or 7z");
        File.Exists(archive).Should().BeFalse();
    }

    [RequiresTarExe]
    public void Zip_FolderWithTwoNamesOfOneFile_StoresBoth()
    {
        (string folder, _, _) = LinkedPair();
        string archive = Path.Combine(_temp.Path, "out.zip");

        (int exitCode, _, string stdErr) = CliProcessRunner.Run("a", "-tzip", archive, folder);

        exitCode.Should().Be(0, stdErr);
        File.Exists(archive).Should().BeTrue();
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateHardLinkW(string fileName, string existingFileName, nint securityAttributes);
}
