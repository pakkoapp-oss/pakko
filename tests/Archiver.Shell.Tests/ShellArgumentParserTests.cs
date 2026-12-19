using Archiver.Core.Models;
using FluentAssertions;

namespace Archiver.Shell.Tests;

public sealed class ShellArgumentParserTests
{
    // --- Valid: --extract-here ---

    [Fact]
    public void ExtractHere_SingleFile_ReturnsExtractHere()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--extract-here", "archive.zip"]);

        result.Type.Should().Be(CommandType.ExtractHere);
        result.Files.Should().Equal("archive.zip");
        result.ErrorMessage.Should().BeNull();
    }

    [Fact]
    public void ExtractHere_MultipleFiles_ReturnsAllFiles()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--extract-here", "a.zip", "b.zip", "c.zip"]);

        result.Type.Should().Be(CommandType.ExtractHere);
        result.Files.Should().Equal("a.zip", "b.zip", "c.zip");
    }

    // --- Valid: --extract-flat (T-F115) ---

    [Fact]
    public void ExtractFlat_SingleFile_ReturnsExtractHereFlat()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--extract-flat", "archive.zip"]);

        result.Type.Should().Be(CommandType.ExtractHereFlat);
        result.Files.Should().Equal("archive.zip");
        result.ErrorMessage.Should().BeNull();
    }

    [Fact]
    public void ExtractFlat_MultipleFiles_ReturnsAllFiles()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--extract-flat", "a.zip", "b.zip", "c.zip"]);

        result.Type.Should().Be(CommandType.ExtractHereFlat);
        result.Files.Should().Equal("a.zip", "b.zip", "c.zip");
    }

    [Fact]
    public void ExtractFlat_NoFiles_ReturnsInvalid()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--extract-flat"]);

        result.Type.Should().Be(CommandType.Invalid);
    }

    // --- Valid: --extract-folder ---

    [Fact]
    public void ExtractFolder_SingleFile_ReturnsExtractFolder()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--extract-folder", "archive.zip"]);

        result.Type.Should().Be(CommandType.ExtractFolder);
        result.Files.Should().Equal("archive.zip");
        result.ErrorMessage.Should().BeNull();
    }

    [Fact]
    public void ExtractFolder_MultipleFiles_ReturnsAllFiles()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--extract-folder", "a.zip", "b.zip"]);

        result.Type.Should().Be(CommandType.ExtractFolder);
        result.Files.Should().Equal("a.zip", "b.zip");
    }

    // --- Valid: --archive ---

    [Fact]
    public void Archive_SingleFile_ReturnsArchive()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--archive", "document.txt"]);

        result.Type.Should().Be(CommandType.Archive);
        result.Files.Should().Equal("document.txt");
        result.ErrorMessage.Should().BeNull();
    }

    [Fact]
    public void Archive_MultipleFiles_ReturnsAllFiles()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--archive", "file1.txt", "file2.docx", "image.png"]);

        result.Type.Should().Be(CommandType.Archive);
        result.Files.Should().Equal("file1.txt", "file2.docx", "image.png");
    }

    [Fact]
    public void Archive_NoFormatFlag_DefaultsToZip()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--archive", "document.txt"]);

        result.Format.Should().Be(ArchiveContainerFormat.Zip);
    }

    // --- Valid: --archive --format (T-F105) ---

    [Fact]
    public void Archive_FormatZip_ReturnsZipFormatAndFiles()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--archive", "--format", "zip", "document.txt"]);

        result.Type.Should().Be(CommandType.Archive);
        result.Format.Should().Be(ArchiveContainerFormat.Zip);
        result.Files.Should().Equal("document.txt");
        result.ErrorMessage.Should().BeNull();
    }

    [Fact]
    public void Archive_FormatTar_ReturnsTarFormatAndFiles()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--archive", "--format", "tar", "document.txt"]);

        result.Type.Should().Be(CommandType.Archive);
        result.Format.Should().Be(ArchiveContainerFormat.Tar);
        result.Files.Should().Equal("document.txt");
        result.ErrorMessage.Should().BeNull();
    }

    [Fact]
    public void Archive_FormatTarMultipleFiles_ReturnsAllFiles()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--archive", "--format", "tar", "a.txt", "b.txt"]);

        result.Type.Should().Be(CommandType.Archive);
        result.Format.Should().Be(ArchiveContainerFormat.Tar);
        result.Files.Should().Equal("a.txt", "b.txt");
    }

    // T-F631: what Explorer's "Add to X.tar.gz" sends.
    [Fact]
    public void Archive_FormatTarGz_ReturnsTarGzFormatAndFiles()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--archive", "--format", "tar.gz", "a.txt", "b.txt"]);

        result.Type.Should().Be(CommandType.Archive);
        result.Format.Should().Be(ArchiveContainerFormat.TarGz);
        result.Files.Should().Equal("a.txt", "b.txt");
    }

    [Theory]
    [InlineData("TAR.GZ")]
    [InlineData("tgz")]
    [InlineData("gzip")]
    [InlineData(".tar.gz")]
    public void Archive_AnotherSpellingOfTarGz_ReturnsInvalid(string value) =>
        ShellArgumentParser.Parse(["--archive", "--format", value, "document.txt"]).Type.Should().Be(CommandType.Invalid);

    [Fact]
    public void Archive_FormatSevenZip_ReturnsArchiveCommandWithSevenZipFormat()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--archive", "--format", "7z", "document.txt"]);

        result.Type.Should().Be(CommandType.Archive);
        result.Format.Should().Be(ArchiveContainerFormat.SevenZip);
        result.Files.Should().Equal("document.txt");
    }

    [Theory]
    [InlineData("7Z")]
    [InlineData("sevenzip")]
    [InlineData(".7z")]
    public void Archive_AnotherSpellingOfSevenZip_ReturnsInvalid(string value)
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--archive", "--format", value, "document.txt"]);

        result.Type.Should().Be(CommandType.Invalid);
    }

    [Fact]
    public void Archive_UnknownFormatValue_ReturnsInvalid()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--archive", "--format", "tar.xz", "document.txt"]);

        result.Type.Should().Be(CommandType.Invalid);
        result.ErrorMessage.Should().NotBeNull();
    }

    [Fact]
    public void Archive_FormatFlagMissingValue_ReturnsInvalid()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--archive", "--format"]);

        result.Type.Should().Be(CommandType.Invalid);
        result.ErrorMessage.Should().NotBeNull();
    }

    [Fact]
    public void Archive_FormatFlagWithNoFilesAfterValue_ReturnsInvalid()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--archive", "--format", "tar"]);

        result.Type.Should().Be(CommandType.Invalid);
        result.ErrorMessage.Should().NotBeNull();
    }

    // --- Valid: --test ---

    [Fact]
    public void Test_SingleFile_ReturnsTest()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--test", "archive.zip"]);

        result.Type.Should().Be(CommandType.Test);
        result.Files.Should().Equal("archive.zip");
        result.ErrorMessage.Should().BeNull();
    }

    [Fact]
    public void Test_MultipleFiles_ReturnsAllFiles()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--test", "a.zip", "b.zip"]);

        result.Type.Should().Be(CommandType.Test);
        result.Files.Should().Equal("a.zip", "b.zip");
    }

    [Fact]
    public void Test_NoFiles_ReturnsInvalid()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--test"]);

        result.Type.Should().Be(CommandType.Invalid);
        result.ErrorMessage.Should().NotBeNullOrEmpty();
    }

    // --- Valid: --recovery-verify (T-F275 step 3b) ---

    [Fact]
    public void RecoveryVerify_Files_ReturnsRecoveryVerify()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--recovery-verify", "a.tar.gz", "a.tar.gz.par2"]);

        result.Type.Should().Be(CommandType.RecoveryVerify);
        result.Files.Should().Equal("a.tar.gz", "a.tar.gz.par2");
        result.ErrorMessage.Should().BeNull();
    }

    [Theory]
    [InlineData("--recovery-verify")]
    [InlineData("--recovery-verify", "a.zip", "--paths-stdin")]
    [InlineData("--recovery-Verify", "a.zip")]
    [InlineData("--recovery", "a.zip")]
    public void RecoveryVerify_Misuse_ReturnsInvalid(params string[] args)
    {
        ParsedCommand result = ShellArgumentParser.Parse(args);

        result.Type.Should().Be(CommandType.Invalid);
        result.ErrorMessage.Should().NotBeNullOrEmpty();
    }

    // --- Valid: --recovery-repair (T-F275 step 4b) ---

    [Fact]
    public void RecoveryRepair_Files_ReturnsRecoveryRepair()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--recovery-repair", "a.tar.gz", "a.tar.gz.par2"]);

        result.Type.Should().Be(CommandType.RecoveryRepair);
        result.Files.Should().Equal("a.tar.gz", "a.tar.gz.par2");
        result.ErrorMessage.Should().BeNull();
    }

    [Theory]
    [InlineData("--recovery-repair")]
    [InlineData("--recovery-repair", "a.zip", "--paths-stdin")]
    [InlineData("--recovery-Repair", "a.zip")]
    [InlineData("--repair", "a.zip")]
    public void RecoveryRepair_Misuse_ReturnsInvalid(params string[] args)
    {
        ParsedCommand result = ShellArgumentParser.Parse(args);

        result.Type.Should().Be(CommandType.Invalid);
        result.ErrorMessage.Should().NotBeNullOrEmpty();
    }

    // --- Valid: --scan (T-F146) ---

    [Fact]
    public void Scan_SingleFile_ReturnsScan()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--scan", "archive.zip"]);

        result.Type.Should().Be(CommandType.Scan);
        result.Files.Should().Equal("archive.zip");
        result.ErrorMessage.Should().BeNull();
    }

    [Fact]
    public void Scan_MultipleFiles_ReturnsAllFiles()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--scan", "a.zip", "b.tar.gz"]);

        result.Type.Should().Be(CommandType.Scan);
        result.Files.Should().Equal("a.zip", "b.tar.gz");
    }

    [Fact]
    public void Scan_NoFiles_ReturnsInvalid()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--scan"]);

        result.Type.Should().Be(CommandType.Invalid);
        result.ErrorMessage.Should().NotBeNullOrEmpty();
    }

    // --- Valid: --hash (T-F128) ---

    [Fact]
    public void Hash_Crc32SingleFile_ReturnsHashAndAlgorithm()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--hash", "--algorithm", "crc32", "document.txt"]);

        result.Type.Should().Be(CommandType.Hash);
        result.Algorithm.Should().Be(HashAlgorithmKind.Crc32);
        result.Files.Should().Equal("document.txt");
        result.ErrorMessage.Should().BeNull();
    }

    [Fact]
    public void Hash_Sha256MultipleFiles_ReturnsHashAndAllFiles()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--hash", "--algorithm", "sha256", "a.txt", "b.txt"]);

        result.Type.Should().Be(CommandType.Hash);
        result.Algorithm.Should().Be(HashAlgorithmKind.Sha256);
        result.Files.Should().Equal("a.txt", "b.txt");
    }

    [Fact]
    public void Hash_MissingAlgorithmFlag_ReturnsInvalid()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--hash", "document.txt"]);

        result.Type.Should().Be(CommandType.Invalid);
        result.ErrorMessage.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void Hash_UnknownAlgorithmValue_ReturnsInvalid()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--hash", "--algorithm", "sha1", "document.txt"]);

        result.Type.Should().Be(CommandType.Invalid);
        result.ErrorMessage.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void Hash_AlgorithmFlagMissingValue_ReturnsInvalid()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--hash", "--algorithm"]);

        result.Type.Should().Be(CommandType.Invalid);
        result.ErrorMessage.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void Hash_AlgorithmFlagWithNoFilesAfterValue_ReturnsInvalid()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--hash", "--algorithm", "crc32"]);

        result.Type.Should().Be(CommandType.Invalid);
        result.ErrorMessage.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void Hash_NoArgumentsAtAll_ReturnsInvalid()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--hash"]);

        result.Type.Should().Be(CommandType.Invalid);
        result.ErrorMessage.Should().NotBeNullOrEmpty();
    }

    // --- Valid: --open-ui --extract ---

    [Fact]
    public void OpenUiExtract_SingleFile_ReturnsOpenUiExtract()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--open-ui", "--extract", "archive.zip"]);

        result.Type.Should().Be(CommandType.OpenUiExtract);
        result.Files.Should().Equal("archive.zip");
        result.ErrorMessage.Should().BeNull();
    }

    [Fact]
    public void OpenUiExtract_MultipleFiles_ReturnsAllFiles()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--open-ui", "--extract", "a.zip", "b.zip"]);

        result.Type.Should().Be(CommandType.OpenUiExtract);
        result.Files.Should().Equal("a.zip", "b.zip");
    }

    // --- Valid: --open-ui --archive ---

    [Fact]
    public void OpenUiArchive_SingleFile_ReturnsOpenUiArchive()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--open-ui", "--archive", "document.txt"]);

        result.Type.Should().Be(CommandType.OpenUiArchive);
        result.Files.Should().Equal("document.txt");
        result.ErrorMessage.Should().BeNull();
    }

    [Fact]
    public void OpenUiArchive_MultipleFiles_ReturnsAllFiles()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--open-ui", "--archive", "file1.txt", "file2.docx"]);

        result.Type.Should().Be(CommandType.OpenUiArchive);
        result.Files.Should().Equal("file1.txt", "file2.docx");
    }

    // --- Valid: --open-ui --browse (T-F03) ---

    [Fact]
    public void OpenUiBrowse_SingleFile_ReturnsOpenUiBrowse()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--open-ui", "--browse", "archive.zip"]);

        result.Type.Should().Be(CommandType.OpenUiBrowse);
        result.Files.Should().Equal("archive.zip");
        result.ErrorMessage.Should().BeNull();
    }

    [Fact]
    public void OpenUiBrowse_NoFiles_ReturnsInvalid()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--open-ui", "--browse"]);

        result.Type.Should().Be(CommandType.Invalid);
        result.ErrorMessage.Should().NotBeNullOrEmpty();
    }

    // --- Invalid: no arguments ---

    [Fact]
    public void NoArguments_ReturnsInvalid()
    {
        ParsedCommand result = ShellArgumentParser.Parse([]);

        result.Type.Should().Be(CommandType.Invalid);
        result.ErrorMessage.Should().NotBeNullOrEmpty();
    }

    // --- Invalid: missing file arguments ---

    [Fact]
    public void ExtractHere_NoFiles_ReturnsInvalid()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--extract-here"]);

        result.Type.Should().Be(CommandType.Invalid);
        result.ErrorMessage.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void ExtractFolder_NoFiles_ReturnsInvalid()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--extract-folder"]);

        result.Type.Should().Be(CommandType.Invalid);
        result.ErrorMessage.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void Archive_NoFiles_ReturnsInvalid()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--archive"]);

        result.Type.Should().Be(CommandType.Invalid);
        result.ErrorMessage.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void OpenUi_NoSubCommand_ReturnsInvalid()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--open-ui"]);

        result.Type.Should().Be(CommandType.Invalid);
        result.ErrorMessage.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void OpenUiExtract_NoFiles_ReturnsInvalid()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--open-ui", "--extract"]);

        result.Type.Should().Be(CommandType.Invalid);
        result.ErrorMessage.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void OpenUiArchive_NoFiles_ReturnsInvalid()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--open-ui", "--archive"]);

        result.Type.Should().Be(CommandType.Invalid);
        result.ErrorMessage.Should().NotBeNullOrEmpty();
    }

    // --- Invalid: unknown commands ---

    [Fact]
    public void UnknownTopLevelCommand_ReturnsInvalid()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--unknown", "file.zip"]);

        result.Type.Should().Be(CommandType.Invalid);
        result.ErrorMessage.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void OpenUi_UnknownSubCommand_ReturnsInvalid()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--open-ui", "--unknown", "file.zip"]);

        result.Type.Should().Be(CommandType.Invalid);
        result.ErrorMessage.Should().NotBeNullOrEmpty();
    }

    // --- Adversarial inputs: path content ---

    [Fact]
    public void Archive_PathWithSpaces_ParsedCorrectly()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--archive", @"C:\My Documents\Annual Report.pdf"]);

        result.Type.Should().Be(CommandType.Archive);
        result.Files.Should().Equal(@"C:\My Documents\Annual Report.pdf");
    }

    [Fact]
    public void Archive_PathWithCyrillicChars_ParsedCorrectly()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--archive", @"C:\Документи\звіт_2024.docx"]);

        result.Type.Should().Be(CommandType.Archive);
        result.Files.Should().Equal(@"C:\Документи\звіт_2024.docx");
    }

    [Fact]
    public void Archive_PathWithSpecialChars_ParsedCorrectly()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--archive", @"C:\Work (2024)\[DRAFT] report.v1.pdf"]);

        result.Type.Should().Be(CommandType.Archive);
        result.Files.Should().Equal(@"C:\Work (2024)\[DRAFT] report.v1.pdf");
    }

    [Fact]
    public void ExtractHere_PathExceeding260Chars_ParsedCorrectlyNoTruncation()
    {
        string longPath = @"C:\" + new string('a', 128) + @"\" + new string('b', 128) + @"\archive.zip";
        longPath.Length.Should().BeGreaterThan(260);

        ParsedCommand result = ShellArgumentParser.Parse(["--extract-here", longPath]);

        result.Type.Should().Be(CommandType.ExtractHere);
        result.Files.Should().HaveCount(1);
        result.Files[0].Should().Be(longPath, "the full path must not be truncated");
        result.Files[0].Length.Should().BeGreaterThan(260);
    }

    [Fact]
    public void Archive_EmptyStringFileArg_AcceptedByParser()
    {
        // The parser dispatches commands but does not validate file path content.
        // An empty string is passed through; content validation is the caller's responsibility.
        ParsedCommand result = ShellArgumentParser.Parse(["--archive", ""]);

        result.Should().NotBeNull();
        result.Type.Should().Be(CommandType.Archive);
        result.Files.Should().HaveCount(1).And.Contain("");
    }

    [Fact]
    public void WhitespaceOnlyCommand_ReturnsInvalid()
    {
        // A whitespace-only first argument does not match any known command → Invalid.
        ParsedCommand result = ShellArgumentParser.Parse(["   ", "file.zip"]);

        result.Type.Should().Be(CommandType.Invalid);
        result.ErrorMessage.Should().NotBeNullOrEmpty();
    }

    // --- T-F235: the selection arrives on stdin ---

    [Theory]
    [InlineData(new[] { "--extract-here", "--paths-stdin" }, CommandType.ExtractHere)]
    [InlineData(new[] { "--extract-flat", "--paths-stdin" }, CommandType.ExtractHereFlat)]
    [InlineData(new[] { "--extract-folder", "--paths-stdin" }, CommandType.ExtractFolder)]
    [InlineData(new[] { "--archive", "--paths-stdin" }, CommandType.Archive)]
    [InlineData(new[] { "--test", "--paths-stdin" }, CommandType.Test)]
    [InlineData(new[] { "--recovery-verify", "--paths-stdin" }, CommandType.RecoveryVerify)]
    [InlineData(new[] { "--recovery-repair", "--paths-stdin" }, CommandType.RecoveryRepair)]
    [InlineData(new[] { "--scan", "--paths-stdin" }, CommandType.Scan)]
    [InlineData(new[] { "--hash", "--algorithm", "crc32", "--paths-stdin" }, CommandType.Hash)]
    [InlineData(new[] { "--open-ui", "--extract", "--paths-stdin" }, CommandType.OpenUiExtract)]
    [InlineData(new[] { "--open-ui", "--archive", "--paths-stdin" }, CommandType.OpenUiArchive)]
    [InlineData(new[] { "--open-ui", "--browse", "--paths-stdin" }, CommandType.OpenUiBrowse)]
    public void PathsStdin_EveryCommand_ReadsFilesFromStdin(string[] args, CommandType expected)
    {
        ParsedCommand result = ShellArgumentParser.Parse(args);

        result.Type.Should().Be(expected);
        result.FilesFromStdin.Should().BeTrue();
        result.Files.Should().BeEmpty();
        result.ErrorMessage.Should().BeNull();
    }

    [Fact]
    public void PathsStdin_TarArchive_KeepsFormat()
    {
        ParsedCommand result = ShellArgumentParser.Parse(["--archive", "--format", "tar", "--paths-stdin"]);

        result.Type.Should().Be(CommandType.Archive);
        result.Format.Should().Be(ArchiveContainerFormat.Tar);
        result.FilesFromStdin.Should().BeTrue();
    }

    [Fact]
    public void PathArguments_DoNotReadStdin()
    {
        ShellArgumentParser.Parse(["--archive", "C:\\a.txt"]).FilesFromStdin.Should().BeFalse();
    }

    [Theory]
    [InlineData("--archive --paths-stdin C:\\a.txt")]
    [InlineData("--extract-here C:\\a.zip --paths-stdin")]
    [InlineData("--open-ui --archive C:\\a.txt --paths-stdin")]
    [InlineData("--hash --algorithm sha256 --paths-stdin --paths-stdin")]
    public void PathsStdin_MixedWithPathArguments_ReturnsInvalid(string commandLine)
    {
        ParsedCommand result = ShellArgumentParser.Parse(commandLine.Split(' '));

        result.Type.Should().Be(CommandType.Invalid);
        result.ErrorMessage.Should().NotBeNullOrEmpty();
    }
}
