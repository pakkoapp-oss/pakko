using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using Archiver.CLI.Tests.Subprocess;
using FluentAssertions;

namespace Archiver.CLI.Tests.Adversarial;

// T-F603: `a -stest` tests each archive before it is kept. A damaged archive is Core's to catch
// (ArchiveTestBeforeCommitTests, through its seam); here the switch reaches Core, and -so is staged
// so the archive is tested before a byte is sent.
public sealed class TestArchiveSwitchAdversarialTests : IDisposable
{
    private readonly AdversarialScratch _scratch = new();

    public TestArchiveSwitchAdversarialTests()
    {
        _scratch.WriteFile(@"src\a.txt", "A");
        byte[] noise = new byte[3 * 1024 * 1024];
        new Random(603).NextBytes(noise);
        File.WriteAllBytes(_scratch.Inside(@"src\big.bin"), noise);
    }

    public void Dispose() => _scratch.Dispose();

    [Fact]
    public void Zip_IsTestedAndKept()
    {
        (int exitCode, _, string stdErr) = _scratch.Pakko("a", "-stest", "o.zip", "src");

        exitCode.Should().Be(0, stdErr);
        using ZipArchive zip = ZipFile.OpenRead(_scratch.Inside("o.zip"));
        zip.Entries.Select(e => e.FullName).Should().Contain(["src/a.txt", "src/big.bin"]);
    }

    // A tar holds no checksum of its data: Test says so, and the run carries the warning (exit 1).
    [Fact]
    public void Tar_IsKept_WithTheStructureOnlyWarning()
    {
        (int exitCode, _, string stdErr) = _scratch.Pakko("a", "-stest", "-ttar", "o.tar", "src");

        exitCode.Should().Be(1, stdErr);
        stdErr.Should().Contain("Only the archive's structure was checked");
        File.Exists(_scratch.Inside("o.tar")).Should().BeTrue();
    }

    // Sent while written, an archive cannot be held back; with -stest it is staged and tested first,
    // which its bytes show: the large file's sizes come before its data.
    [Fact]
    public void Stdout_IsStagedTestedThenSent()
    {
        (int exitCode, byte[] zip, string stdErr) = PakkoStdoutReadAll("a", "-stest", "-so", "o.zip", "src");

        exitCode.Should().Be(0, stdErr);
        using (var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read))
            archive.Entries.Select(e => e.FullName).Should().Contain(["src/a.txt", "src/big.bin"]);
        (LocalFlagsOf(zip, "src/big.bin") & 0x0008).Should().Be(0, "a staged archive knows its sizes before the data");
        File.Exists(_scratch.Inside("o.zip")).Should().BeFalse();
    }

    private static ushort LocalFlagsOf(byte[] zip, string name)
    {
        byte[] central = [0x50, 0x4B, 0x01, 0x02];
        for (int at = zip.AsSpan().IndexOf(central); at >= 0;)
        {
            int nameLength = BinaryPrimitives.ReadUInt16LittleEndian(zip.AsSpan(at + 28));
            if (System.Text.Encoding.UTF8.GetString(zip, at + 46, nameLength) == name)
                return BinaryPrimitives.ReadUInt16LittleEndian(zip.AsSpan((int)BinaryPrimitives.ReadUInt32LittleEndian(zip.AsSpan(at + 42)) + 6));
            int next = zip.AsSpan(at + 4).IndexOf(central);
            at = next < 0 ? -1 : at + 4 + next;
        }
        throw new InvalidOperationException($"'{name}' is not in the archive.");
    }

    private (int ExitCode, byte[] StdOut, string StdErr) PakkoStdoutReadAll(params string[] args)
    {
        var startInfo = new ProcessStartInfo(CliProcessRunner.ExePath)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = _scratch.Root,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (string arg in args)
            startInfo.ArgumentList.Add(arg);
        using Process process = Process.Start(startInfo) ?? throw new InvalidOperationException("pakko did not start");
        process.StandardInput.Close();
        Task<string> stdErr = process.StandardError.ReadToEndAsync();
        using var stdOut = new MemoryStream();
        process.StandardOutput.BaseStream.CopyTo(stdOut);
        process.WaitForExit();
        return (process.ExitCode, stdOut.ToArray(), stdErr.GetAwaiter().GetResult());
    }
}
