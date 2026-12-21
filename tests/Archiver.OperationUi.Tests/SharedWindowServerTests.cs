using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Pipes;
using Archiver.OperationUi.Core;
using Archiver.OperationUi.Protocol;
using FluentAssertions;

namespace Archiver.OperationUi.Tests;

// T-F642 step 3: the shared window's end of the pipe, over a real named pipe.
public sealed class SharedWindowServerTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private readonly string _name = "Pakko.Test.Server." + Guid.NewGuid().ToString("N");
    private readonly ConcurrentQueue<int> _connected = new();
    private readonly ConcurrentQueue<(int Id, ProtocolMessage? Message)> _received = new();
    private readonly List<IDisposable> _owned = [];

    public void Dispose()
    {
        foreach (IDisposable item in _owned)
            item.Dispose();
    }

    private SharedWindowServer Start(Func<SafePipeHandleCheck, bool>? admit = null)
    {
        var server = SharedWindowServer.Start(
            _name,
            pipe => admit?.Invoke(new SafePipeHandleCheck(PipePeer.ClientImage(pipe))) ?? true,
            id => _connected.Enqueue(id),
            (id, message) => _received.Enqueue((id, message)));
        _owned.Add(server);
        return server;
    }

    private async Task<NamedPipeClientStream> ConnectAsync()
    {
        var client = new NamedPipeClientStream(".", _name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        _owned.Add(client);
        await client.ConnectAsync((int)Wait.TotalMilliseconds);
        return client;
    }

    private static async Task<T> Within<T>(Func<T?> probe) where T : class
    {
        using var timeout = new CancellationTokenSource(Wait);
        while (true)
        {
            if (probe() is { } value)
                return value;
            await Task.Delay(10, timeout.Token);
        }
    }

    private async Task<int> NextConnectionAsync() =>
        (await Within(() => _connected.TryDequeue(out int id) ? new StrongBox<int>(id) : null)).Value;

    // The next message the server reported, from any connection or from one.
    private async Task<(int Id, ProtocolMessage? Message)> NextReceivedAsync(int? from = null) =>
        (await Within(() => _received.TryDequeue(out (int Id, ProtocolMessage? Message) r) && (from is null || r.Id == from)
            ? new StrongBox<(int Id, ProtocolMessage? Message)>(r)
            : null)).Value;

    private static async Task<ProtocolMessage?> ReadAsync(Stream stream)
    {
        using var timeout = new CancellationTokenSource(Wait);
        return await FrameCodec.ReadAsync(stream, timeout.Token);
    }

    // --- Happy path ---

    [Fact]
    public async Task AClient_IsAConnectionBothWays()
    {
        SharedWindowServer server = Start();
        NamedPipeClientStream client = await ConnectAsync();
        int id = await NextConnectionAsync();

        server.Send(id, new HelperReady(FrameCodec.ProtocolVersion));
        (await ReadAsync(client)).Should().Be(new HelperReady(FrameCodec.ProtocolVersion));

        await client.WriteAsync(FrameCodec.Encode(new Begin("Видобування", ProgressKind.Bytes)));
        (await NextReceivedAsync())
            .Should().Be((id, new Begin("Видобування", ProgressKind.Bytes)));
    }

    [Fact]
    public async Task TwoClients_AreTwoConnections()
    {
        SharedWindowServer server = Start();
        NamedPipeClientStream first = await ConnectAsync();
        int firstId = await NextConnectionAsync();
        NamedPipeClientStream second = await ConnectAsync();
        int secondId = await NextConnectionAsync();

        server.Send(secondId, new Item("b.zip", 1, 1));
        server.Send(firstId, new Item("a.zip", 1, 1));

        firstId.Should().NotBe(secondId);
        (await ReadAsync(first)).Should().Be(new Item("a.zip", 1, 1));
        (await ReadAsync(second)).Should().Be(new Item("b.zip", 1, 1));
    }

    [Fact]
    public async Task End_SendsWhatIsQueuedThenCloses()
    {
        SharedWindowServer server = Start();
        NamedPipeClientStream client = await ConnectAsync();
        int id = await NextConnectionAsync();

        server.Send(id, new Refused(RefusalReason.Full));
        server.End(id);

        (await ReadAsync(client)).Should().Be(new Refused(RefusalReason.Full));
        (await ReadAsync(client)).Should().BeNull();
    }

    [Fact]
    public async Task AClientClosing_IsReportedAsNull()
    {
        Start();
        NamedPipeClientStream client = await ConnectAsync();
        int id = await NextConnectionAsync();

        client.Dispose();

        (await NextReceivedAsync())
            .Should().Be((id, (ProtocolMessage?)null));
    }

    // --- Security & boundary ---

    [Fact]
    public async Task AClientThatIsNotShell_GetsNotAByte()
    {
        Start(admit: _ => false);
        NamedPipeClientStream client = await ConnectAsync();

        (await ReadAsync(client)).Should().BeNull();
        _connected.Should().BeEmpty();
    }

    [Fact]
    public async Task TheAdmissionCheck_SeesTheClientsProgram()
    {
        string? seen = null;
        Start(admit: check => { seen = check.Image; return true; });
        await ConnectAsync();
        await NextConnectionAsync();

        seen.Should().Be(Environment.ProcessPath);
    }

    // The check Program gives the server: the test host is not Archiver.Shell.exe beside the window's exe.
    [Fact]
    public async Task TheRealAdmission_RefusesAProgramThatIsNotShell()
    {
        _owned.Add(SharedWindowServer.Start(_name, SharedWindowAdmission.IsShell, id => _connected.Enqueue(id), (_, _) => { }));
        NamedPipeClientStream client = await ConnectAsync();

        (await ReadAsync(client)).Should().BeNull();
        _connected.Should().BeEmpty();
    }

    [Fact]
    public async Task TheRealAdmission_TakesTheProgramItNames()
    {
        string host = Environment.ProcessPath!;
        _owned.Add(SharedWindowServer.Start(
            _name,
            pipe => SharedWindowAdmission.IsProgramIn(pipe, Path.GetDirectoryName(host)!, Path.GetFileName(host)),
            id => _connected.Enqueue(id),
            (_, _) => { }));
        await ConnectAsync();

        (await NextConnectionAsync()).Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task TheRealAdmission_RefusesTheSameNameInAnotherFolder()
    {
        string host = Environment.ProcessPath!;
        _owned.Add(SharedWindowServer.Start(
            _name,
            pipe => SharedWindowAdmission.IsProgramIn(pipe, Path.GetTempPath(), Path.GetFileName(host)),
            id => _connected.Enqueue(id),
            (_, _) => { }));
        NamedPipeClientStream client = await ConnectAsync();

        (await ReadAsync(client)).Should().BeNull();
        _connected.Should().BeEmpty();
    }

    [Fact]
    public void ASecondServerOfTheSameName_FailsToStart()
    {
        Start();

        Action second = () => SharedWindowServer.Start(_name, _ => true, _ => { }, (_, _) => { }).Dispose();

        second.Should().Throw<UnauthorizedAccessException>();
    }

    [Fact]
    public async Task AfterTheFirst_MoreClientsAreTaken()
    {
        Start();
        for (int i = 0; i < 5; i++)
        {
            await ConnectAsync();
            await NextConnectionAsync();
        }
        _connected.Should().BeEmpty();
    }

    [Fact]
    public async Task StopAccepting_LeavesConnectionsAndRefusesNewOnes()
    {
        SharedWindowServer server = Start();
        NamedPipeClientStream client = await ConnectAsync();
        int id = await NextConnectionAsync();

        server.StopAccepting();

        var late = new NamedPipeClientStream(".", _name, PipeDirection.InOut, PipeOptions.Asynchronous);
        _owned.Add(late);
        Func<Task> connect = () => late.ConnectAsync(300);
        await connect.Should().ThrowAsync<TimeoutException>();
        server.Send(id, new WindowClosed());
        (await ReadAsync(client)).Should().Be(new WindowClosed());
    }

    [Fact]
    public async Task GarbageFromOneClient_EndsOnlyIt()
    {
        SharedWindowServer server = Start();
        NamedPipeClientStream bad = await ConnectAsync();
        int badId = await NextConnectionAsync();
        NamedPipeClientStream good = await ConnectAsync();
        int goodId = await NextConnectionAsync();

        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, FrameCodec.MaxFrameBytes + 1);
        await bad.WriteAsync(header);

        (await NextReceivedAsync())
            .Should().Be((badId, (ProtocolMessage?)null));
        server.Send(goodId, new PauseState(true, false));
        (await ReadAsync(good)).Should().Be(new PauseState(true, false));
    }

    [Fact]
    public async Task AClientThatDoesNotRead_DoesNotHoldUpTheOthers()
    {
        SharedWindowServer server = Start();
        await ConnectAsync();
        int stuckId = await NextConnectionAsync();
        NamedPipeClientStream reader = await ConnectAsync();
        int readerId = await NextConnectionAsync();

        string status = new('x', 60_000);
        for (int i = 0; i < SharedWindowServer.MostQueuedFrames + 200; i++)
            server.Send(stuckId, new Progress(i % 100, null, status));
        server.Send(readerId, new Progress(42, null, "ok"));

        (await ReadAsync(reader)).Should().Be(new Progress(42, null, "ok"));
        (await NextReceivedAsync(stuckId))
            .Should().Be((stuckId, (ProtocolMessage?)null));
    }

    // --- Misuse ---

    [Fact]
    public async Task SendingToAnEndedOrUnknownConnection_IsIgnored()
    {
        SharedWindowServer server = Start();
        await ConnectAsync();
        int id = await NextConnectionAsync();
        server.End(id);

        Action act = () =>
        {
            server.Send(id, new WindowClosed());
            server.Send(999, new WindowClosed());
            server.End(999);
        };

        act.Should().NotThrow();
    }

    [Fact]
    public async Task Dispose_DoesNotWaitForAClientThatNeverReads()
    {
        SharedWindowServer server = Start();
        await ConnectAsync();
        int id = await NextConnectionAsync();
        for (int i = 0; i < 50; i++)
            server.Send(id, new Progress(1, null, new string('y', 60_000)));

        Func<Task> dispose = () => Task.Run(server.Dispose).WaitAsync(Wait);

        await dispose.Should().NotThrowAsync();
    }
}

/// <summary>What the server's admission check was given, for the tests to look at.</summary>
public sealed record SafePipeHandleCheck(string? Image);

internal sealed class StrongBox<T>(T value)
{
    public T Value { get; } = value;
}
