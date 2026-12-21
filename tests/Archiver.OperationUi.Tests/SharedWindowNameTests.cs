using Archiver.OperationUi.Protocol;
using FluentAssertions;

namespace Archiver.OperationUi.Tests;

// T-F642: one window per user, session, integrity level, language and protocol; everything else gets its own.
public sealed class SharedWindowNameTests
{
    private const string Sid = "S-1-5-21-1004336348-1177238915-682003330-1001";
    private const int Medium = 0x2000;

    [Fact]
    public void SameInputs_GiveTheSameName()
    {
        SharedWindowName.Pipe("uk-UA", Medium, 1, Sid).Should().Be(SharedWindowName.Pipe("uk-UA", Medium, 1, Sid));
    }

    [Fact]
    public void Name_CarriesTheProtocolVersion()
    {
        SharedWindowName.Pipe("uk-UA", Medium, 1, Sid)
            .Should().StartWith($"Pakko.OperationWindow.{FrameCodec.ProtocolVersion}.");
    }

    [Theory]
    [InlineData("en-US", Medium, 1, Sid)]
    [InlineData("uk-UA", 0x3000, 1, Sid)]
    [InlineData("uk-UA", 0x1000, 1, Sid)]
    [InlineData("uk-UA", Medium, 2, Sid)]
    [InlineData("uk-UA", Medium, 1, "S-1-5-21-1004336348-1177238915-682003330-1002")]
    public void AnyDifference_GivesAnotherName(string culture, int integrity, int session, string sid)
    {
        SharedWindowName.Pipe(culture, integrity, session, sid)
            .Should().NotBe(SharedWindowName.Pipe("uk-UA", Medium, 1, Sid));
    }

    [Fact]
    public void Name_DoesNotSpellTheSid()
    {
        SharedWindowName.Pipe("uk-UA", Medium, 1, Sid).Should().NotContain("1004336348").And.NotContain("S-1-5");
    }

    [Fact]
    public void StartMutex_IsSessionLocalAndFollowsThePipe()
    {
        string pipe = SharedWindowName.Pipe("uk-UA", Medium, 1, Sid);

        SharedWindowName.StartMutex("uk-UA", Medium, 1, Sid).Should().Be(@"Local\" + pipe + ".Start");
    }

    // --- Boundary ---

    [Fact]
    public void InvariantCulture_StillGivesAWholeName()
    {
        string name = SharedWindowName.Pipe("", Medium, 1, Sid);

        name.Should().NotContain("..").And.NotEndWith(".");
    }

    [Theory]
    [InlineData("uk-UA")]
    [InlineData("sr-Latn-RS")]
    [InlineData("zh-Hant-TW")]
    public void Name_IsShortAndHasNoPathSeparator(string culture)
    {
        string name = SharedWindowName.Pipe(culture, Medium, int.MaxValue, Sid);

        name.Should().NotContain(@"\").And.NotContain("/");
        name.Length.Should().BeLessThan(256);
    }

    // --- Misuse ---

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public void MissingSid_IsRejected(string? sid)
    {
        Action act = () => SharedWindowName.Pipe("uk-UA", Medium, 1, sid!);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void NegativeSession_IsRejected()
    {
        Action act = () => SharedWindowName.Pipe("uk-UA", Medium, -1, Sid);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void ACultureNameWithAPathSeparator_IsRejected()
    {
        Action act = () => SharedWindowName.Pipe(@"..\x", Medium, 1, Sid);

        act.Should().Throw<ArgumentException>();
    }

    // --- This process ---

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void ForThisProcess_IsThePipeOfItsOwnSessionUserAndLevel()
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        int session = System.Diagnostics.Process.GetCurrentProcess().SessionId;

        string name = SharedWindowName.ForThisProcess("uk-UA");

        name.Should().Be(SharedWindowName.Pipe("uk-UA", SharedWindowName.ThisProcessIntegrityLevel(), session, identity.User!.Value));
    }

    [Fact]
    public void ThisProcessIntegrityLevel_IsARealLevel() =>
        SharedWindowName.ThisProcessIntegrityLevel().Should().BeOneOf(0x1000, 0x2000, 0x2100, 0x3000, 0x4000);
}
