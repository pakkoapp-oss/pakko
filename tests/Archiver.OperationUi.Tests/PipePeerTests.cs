using System.IO.Pipes;
using Archiver.OperationUi.Protocol;
using FluentAssertions;

namespace Archiver.OperationUi.Tests;

// T-F642: each end of the shared window's pipe checks which program is on the other end; CurrentUserOnly alone lets any
// process of the same user in (DECISIONS, T-F642 step 0).
public sealed class PipePeerTests
{
    private static string NewName() => "Pakko.Test.PipePeer." + Guid.NewGuid().ToString("N");

    private static async Task<(NamedPipeServerStream Server, NamedPipeClientStream Client)> ConnectedPairAsync(string name)
    {
        var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        Task accepted = server.WaitForConnectionAsync();
        await client.ConnectAsync(5000);
        await accepted;
        return (server, client);
    }

    [Fact]
    public async Task TheServer_SeesTheClientsProgram()
    {
        (NamedPipeServerStream server, NamedPipeClientStream client) = await ConnectedPairAsync(NewName());
        using (server)
        using (client)
            PipePeer.ClientImage(server.SafePipeHandle).Should().Be(Environment.ProcessPath);
    }

    [Fact]
    public async Task TheClient_SeesTheServersProgram()
    {
        (NamedPipeServerStream server, NamedPipeClientStream client) = await ConnectedPairAsync(NewName());
        using (server)
        using (client)
            PipePeer.ServerImage(client.SafePipeHandle).Should().Be(Environment.ProcessPath);
    }

    [Fact]
    public async Task APeerThatHasGone_IsNobody()
    {
        (NamedPipeServerStream server, NamedPipeClientStream client) = await ConnectedPairAsync(NewName());
        using (server)
        {
            client.Dispose();

            PipePeer.ClientImage(server.SafePipeHandle).Should().BeNull();
        }
    }

    [Fact]
    public void ANeverConnectedPipe_IsNobody()
    {
        using var server = new NamedPipeServerStream(NewName(), PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

        PipePeer.ClientImage(server.SafePipeHandle).Should().BeNull();
    }

    [Theory]
    [InlineData(@"C:\Program Files\WindowsApps\P_1\Archiver.Shell.exe", @"C:\Program Files\WindowsApps\P_1\Archiver.Shell.exe", true)]
    [InlineData(@"c:\program files\windowsapps\p_1\archiver.shell.exe", @"C:\Program Files\WindowsApps\P_1\Archiver.Shell.exe", true)]
    [InlineData(@"C:\Program Files\WindowsApps\P_2\Archiver.Shell.exe", @"C:\Program Files\WindowsApps\P_1\Archiver.Shell.exe", false)]
    [InlineData(@"C:\Users\x\Archiver.Shell.exe", @"C:\Program Files\WindowsApps\P_1\Archiver.Shell.exe", false)]
    [InlineData(@"C:\Program Files\WindowsApps\P_1\sub\..\Archiver.Shell.exe", @"C:\Program Files\WindowsApps\P_1\Archiver.Shell.exe", false)]
    [InlineData(null, @"C:\Program Files\WindowsApps\P_1\Archiver.Shell.exe", false)]
    [InlineData("", @"C:\Program Files\WindowsApps\P_1\Archiver.Shell.exe", false)]
    public void IsProgram_ComparesTheWholePathIgnoringCaseOnly(string? image, string expected, bool same) =>
        PipePeer.IsProgram(image, expected).Should().Be(same);
}
