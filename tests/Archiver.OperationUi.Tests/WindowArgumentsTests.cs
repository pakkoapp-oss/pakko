using Archiver.OperationUi.Core;
using FluentAssertions;

namespace Archiver.OperationUi.Tests;

// T-F642: Archiver.OperationUi.exe is either one operation's window (--in/--out, T-F268) or the shared one (--serve).
public sealed class WindowArgumentsTests
{
    [Fact]
    public void Pipes_AreOneOperationsWindow()
    {
        WindowArguments.Parse(["--in", "1234", "--out", "5678"])
            .Should().Be(new WindowArguments.OwnWindow("1234", "5678"));
    }

    [Theory]
    [InlineData("uk-UA")]
    [InlineData("ar-SA")]
    [InlineData("sr-Latn-RS")]
    public void Serve_IsTheSharedWindowInThatLanguage(string culture)
    {
        WindowArguments.Parse(["--serve", "--culture", culture]).Should().Be(new WindowArguments.SharedWindow(culture));
    }

    [Fact]
    public void Serve_InvariantCulture_IsAllowed()
    {
        WindowArguments.Parse(["--serve", "--culture", ""]).Should().Be(new WindowArguments.SharedWindow(""));
    }

    // --- Misuse ---

    [Theory]
    [InlineData]
    [InlineData("--serve")]
    [InlineData("--serve", "--culture")]
    [InlineData("--serve", "--culture", "xx-NOTREAL")]
    [InlineData("--serve", "--culture", @"..\uk-UA")]
    [InlineData("--serve", "--culture", "uk-UA", "--extra")]
    [InlineData("--culture", "uk-UA", "--serve")]
    [InlineData("--in", "12", "--out")]
    [InlineData("--in", "x", "--out", "5")]
    [InlineData("--in", "1", "--out", "2", "--serve")]
    public void AnythingElse_IsRejected(params string[] args)
    {
        WindowArguments.Parse(args).Should().BeNull();
    }
}
