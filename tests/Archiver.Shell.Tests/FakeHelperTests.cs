using FluentAssertions;

namespace Archiver.Shell.Tests;

public sealed class FakeHelperTests
{
    // T-F657: Shell may end the window between its HelperReady and its first read (T-F351).
    [Fact]
    public async Task ReadAsync_AfterShellKilledTheWindow_IsTheEndOfThePipe()
    {
        using var helper = new FakeHelper();
        using HelperConnection connection = helper.Launch();
        await helper.SendReadyAsync();

        connection.Kill();

        (await helper.ReadAsync()).Should().BeNull();
    }
}
