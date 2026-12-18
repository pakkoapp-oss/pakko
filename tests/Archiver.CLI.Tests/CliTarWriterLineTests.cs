using FluentAssertions;

namespace Archiver.CLI.Tests;

/// <summary>T-F624: <c>pakko i</c>'s writer line says a tar.bz2 is .NET's around the helper's bzip2 only
/// where the helper writes bzip2: Windows 10's archiveint.dll (3.5.2, zlib only) does not, and there a
/// tar.bz2 is refused, as before.</summary>
public sealed class CliTarWriterLineTests
{
    [Theory]
    [InlineData(true, true, "archive helper (tar, tar.gz and tar.zst: .NET; tar.bz2: .NET, its bzip2 in helper chunks)")]
    [InlineData(true, false, "archive helper (tar, tar.gz and tar.zst: .NET)")]
    [InlineData(false, false, "tar.exe (tar, tar.gz and tar.zst: .NET)")]
    public void TheLine_NamesBzip2Chunks_OnlyWhereTheHelperWritesBzip2(bool helper, bool helperWritesBzip2, string expected) =>
        CliTarWriterLine.Describe(helper, helperWritesBzip2).Should().Be(expected);
}
