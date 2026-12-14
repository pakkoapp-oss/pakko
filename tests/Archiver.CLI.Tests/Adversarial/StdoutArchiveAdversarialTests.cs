using System.Buffers.Binary;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using Archiver.CLI.Tests.Subprocess;
using FluentAssertions;

namespace Archiver.CLI.Tests.Adversarial;

// T-F606: `a -so` writes ZIP, tar, tar.gz and tar.zst (where .NET writes it) straight to stdout, as
// 7-Zip does; a bare .gz is staged as before. Whether a run was staged shows in its bytes: a large
// ZIP entry written as it goes has a data descriptor and is never Stored.
public sealed class StdoutArchiveAdversarialTests : IDisposable
{
    private readonly AdversarialScratch _scratch = new();

    public StdoutArchiveAdversarialTests()
    {
        _scratch.WriteFile(@"src\a.txt", "A");
        _scratch.WriteFile(@"src\sub\s.txt", "S");
        File.WriteAllBytes(_scratch.Inside(@"src\big.bin"), Noise(3 * 1024 * 1024));
    }

    public void Dispose() => _scratch.Dispose();

    // --- Happy path ---

    [Fact]
    public void Zip_ALargeFile_GoesOutAsItIsWritten_WithADescriptor()
    {
        (int exitCode, byte[] zip, string stdErr) = PakkoStdoutReadAll("a", "-so", "o.zip", "src");

        exitCode.Should().Be(0, stdErr);
        Contents(zip).Should().ContainKeys("src/a.txt", "src/sub/s.txt", "src/big.bin");
        Contents(zip)["src/big.bin"].Should().Equal(File.ReadAllBytes(_scratch.Inside(@"src\big.bin")));
        (ushort flags, ushort method) = LocalHeaderOf(zip, "src/big.bin");
        (flags & 0x0008).Should().Be(0x0008, "its sizes follow its data: it was not staged in a file");
        method.Should().Be(8);
        File.Exists(_scratch.Inside("o.zip")).Should().BeFalse();
    }

    [Fact]
    public void Zip_Mx0_ALargeFile_IsDeflatesStoredBlocks_NotStored()
    {
        (int exitCode, byte[] zip, string stdErr) = PakkoStdoutReadAll("a", "-so", "-mx0", "o.zip", "src");

        exitCode.Should().Be(0, stdErr);
        LocalHeaderOf(zip, "src/big.bin").Method.Should().Be(8, "Stored data with a descriptor cannot be read as a stream; 7-Zip refuses -mx0 -so");
        Contents(zip)["src/big.bin"].Should().Equal(File.ReadAllBytes(_scratch.Inside(@"src\big.bin")));
    }

    [Theory]
    [InlineData("-ttar", "o.tar")]
    [InlineData("-ttgz", "o.tar.gz")]
    public void ATarFormat_IsTheFilesBytes(string type, string name)
    {
        (int fileCode, _, string fileErr) = _scratch.Pakko("a", type, name, "src");
        (int exitCode, byte[] sent, string stdErr) = PakkoStdoutReadAll("a", "-so", type, "sent-" + name, "src");

        fileCode.Should().Be(0, fileErr);
        exitCode.Should().Be(0, stdErr);
        sent.Should().Equal(File.ReadAllBytes(_scratch.Inside(name)));
    }

    // A bare .gz is a series of members; cut short it would still read as a whole file, so it is staged.
    [Fact]
    public void ABareGzip_IsStaged_AndWhole()
    {
        (int exitCode, byte[] gz, string stdErr) = PakkoStdoutReadAll("a", "-so", "-tgzip", "o.gz", @"src\big.bin");

        exitCode.Should().Be(0, stdErr);
        using var inflate = new GZipStream(new MemoryStream(gz), CompressionMode.Decompress);
        using var back = new MemoryStream();
        inflate.CopyTo(back);
        back.ToArray().Should().Equal(File.ReadAllBytes(_scratch.Inside(@"src\big.bin")));
    }

    // --- Error path ---

    [Fact]
    public void Sse_AnUnreadableFile_SendsNoArchiveEnd_AndExitsTwo()
    {
        _scratch.WriteFile(@"src\z.txt", "Z");
        (int exitCode, byte[] tar, string stdErr) = (0, [], "");
        using (new FileStream(_scratch.Inside(@"src\z.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            (exitCode, tar, stdErr) = PakkoStdoutReadAll("a", "-so", "-sse", "-ttar", "o.tar", "src");

        exitCode.Should().Be(2, stdErr);
        stdErr.Should().Contain("z.txt");
        (tar.Length >= 1024 && !tar.AsSpan(tar.Length - 1024).ContainsAnyExcept((byte)0)).Should().BeFalse("a cut tar must not end as a whole one");
    }

    [Fact]
    public void NothingLeftToArchive_SendsNothing()
    {
        (int exitCode, byte[] zip, string stdErr) = PakkoStdoutReadAll("a", "-so", "-x!*", "o.zip", "src");

        exitCode.Should().NotBe(0, stdErr);
        zip.Should().BeEmpty();
    }

    // Tar entries as .NET reads them back from what was sent: the archive is whole.
    [Fact]
    public void ATar_ReadsBack()
    {
        (int exitCode, byte[] tar, string stdErr) = PakkoStdoutReadAll("a", "-so", "-ttar", "o.tar", "src");

        exitCode.Should().Be(0, stdErr);
        using var reader = new TarReader(new MemoryStream(tar));
        var names = new List<string>();
        while (reader.GetNextEntry() is { } entry)
            names.Add(entry.Name);
        names.Should().Contain(["src/a.txt", "src/big.bin", "src/sub/s.txt"]);
    }

    private static byte[] Noise(int length)
    {
        byte[] bytes = new byte[length];
        new Random(606).NextBytes(bytes);
        return bytes;
    }

    private static Dictionary<string, byte[]> Contents(byte[] zip)
    {
        using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
        var contents = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (ZipArchiveEntry entry in archive.Entries.Where(e => !e.FullName.EndsWith('/')))
        {
            using Stream data = entry.Open();
            using var copy = new MemoryStream();
            data.CopyTo(copy);
            contents[entry.FullName] = copy.ToArray();
        }
        return contents;
    }

    // The flags and method of an entry's local header, found through its central record's offset.
    private static (ushort Flags, ushort Method) LocalHeaderOf(byte[] zip, string name)
    {
        byte[] central = [0x50, 0x4B, 0x01, 0x02];
        for (int at = zip.AsSpan().IndexOf(central); at >= 0; at = NextCentral(zip, at, central))
        {
            int nameLength = BinaryPrimitives.ReadUInt16LittleEndian(zip.AsSpan(at + 28));
            if (System.Text.Encoding.UTF8.GetString(zip, at + 46, nameLength) != name)
                continue;
            int local = (int)BinaryPrimitives.ReadUInt32LittleEndian(zip.AsSpan(at + 42));
            return (BinaryPrimitives.ReadUInt16LittleEndian(zip.AsSpan(local + 6)), BinaryPrimitives.ReadUInt16LittleEndian(zip.AsSpan(local + 8)));
        }
        throw new InvalidOperationException($"'{name}' is not in the archive.");
    }

    private static int NextCentral(byte[] zip, int at, byte[] central)
    {
        int next = zip.AsSpan(at + 4).IndexOf(central);
        return next < 0 ? -1 : at + 4 + next;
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
