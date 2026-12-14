using FluentAssertions;

namespace Archiver.CLI.Tests;

// T-F603: -stest, Pakko's own switch (7-Zip has none; WinRAR's -t and Info-ZIP's -T are 7-Zip's
// -t{type} to a parser that ignores case): each archive is tested before it is kept.
public sealed class CliTestArchiveSwitchTests
{
    // --- Happy path ---

    [Theory]
    [InlineData("-stest")]
    [InlineData("-STEST")]
    [InlineData("-sTest")]
    public void Archive_Test_IsTaken_InAnyCase(string token)
    {
        ParsedCliCommand result = CliArgumentParser.Parse(["a", token, "out.zip", "f.txt"]);

        result.Type.Should().Be(CliCommandType.Archive, result.ErrorMessage);
        result.TestArchive.Should().BeTrue();
    }

    [Fact]
    public void Archive_WithoutIt_TestsNothing()
    {
        CliArgumentParser.Parse(["a", "out.zip", "f.txt"]).TestArchive.Should().BeFalse();
    }

    [Fact]
    public void Archive_TestWithStdout_IsTaken()
    {
        ParsedCliCommand result = CliArgumentParser.Parse(["a", "-stest", "-so", "out.zip", "f.txt"]);

        result.Type.Should().Be(CliCommandType.Archive, result.ErrorMessage);
        result.TestArchive.Should().BeTrue();
        result.WriteToStdout.Should().BeTrue();
    }

    // --- Security & Boundary: no other switch is read differently ---

    [Theory]
    [InlineData("-ttar")]
    [InlineData("-tzip")]
    [InlineData("-tzstd")]
    [InlineData("-ttzst")]
    [InlineData("-stl")]
    [InlineData("-sse")]
    public void ExistingSwitches_StillMeanWhatTheyDid(string token)
    {
        string name = token switch { "-ttar" => "out.tar", "-tzstd" => "f.txt.zst", "-ttzst" => "out.tar.zst", _ => "out.zip" };
        ParsedCliCommand result = CliArgumentParser.Parse(["a", token, name, "f.txt"]);

        result.Type.Should().Be(CliCommandType.Archive, result.ErrorMessage);
        result.TestArchive.Should().BeFalse();
    }

    // --- Misuse ---

    [Theory]
    [InlineData("a", "-stest-", "-stest takes no value")]
    [InlineData("a", "-stestx", "-stest takes no value")]
    [InlineData("x", "-stest", "not supported on this command")]
    [InlineData("t", "-stest", "not supported on this command")]
    [InlineData("l", "-stest", "not supported on this command")]
    public void Test_WithAPostfixOrOnAnotherCommand_IsRefused(string command, string token, string reason)
    {
        ParsedCliCommand result = CliArgumentParser.Parse([command, token, "a.zip", "f.txt"]);

        result.Type.Should().Be(CliCommandType.Invalid);
        result.ErrorMessage.Should().Contain(reason);
    }

    [Fact]
    public void Test_GivenTwice_IsRefused()
    {
        ParsedCliCommand result = CliArgumentParser.Parse(["a", "-stest", "-STEST", "out.zip", "f.txt"]);

        result.Type.Should().Be(CliCommandType.Invalid);
        result.ErrorMessage.Should().Be("Multiple instances for switch: -STEST");
    }
}
