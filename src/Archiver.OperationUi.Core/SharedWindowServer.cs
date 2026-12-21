using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Threading.Channels;
using Archiver.OperationUi.Protocol;
using Microsoft.Win32.SafeHandles;

namespace Archiver.OperationUi.Core;

/// <summary>
/// T-F642: the shared operation window's end of its named pipe. Each Shell that connects, and passes
/// <c>admit</c> (the program on the other end, <see cref="PipePeer"/>), is a numbered connection with its own reader and
/// its own queue of frames to write, so one Shell that stops reading never holds up another. Callbacks come on pool
/// threads; the host moves them to its UI thread.
/// </summary>
public sealed class SharedWindowServer : IDisposable
{
    /// <summary>Frames waiting for one Shell; a Shell that lets more pile up has stopped reading and is let go.</summary>
    public const int MostQueuedFrames = 256;

    // Rows plus the one refused past the limit, and one more being accepted meanwhile.
    private const int MostInstances = SharedWindowName.MostRows + 2;

    private readonly string _name;
    private readonly Func<SafePipeHandle, bool> _admit;
    private readonly Action<int> _connected;
    private readonly Action<int, ProtocolMessage?> _received;
    private readonly CancellationTokenSource _accepting = new();
    private readonly ConcurrentDictionary<int, Connection> _connections = new();
    private readonly Lock _lock = new();
    private NamedPipeServerStream? _listening;
    private int _lastId;
    private bool _disposed;

    private SharedWindowServer(string name, Func<SafePipeHandle, bool> admit, Action<int> connected, Action<int, ProtocolMessage?> received)
    {
        _name = name;
        _admit = admit;
        _connected = connected;
        _received = received;
    }

    /// <summary>
    /// Creates the pipe's first instance and starts taking Shells. Throws <see cref="UnauthorizedAccessException"/> when
    /// the name already has an instance: another window, or a process squatting the name (the caller's Shell then gets
    /// its own window).
    /// </summary>
    /// <param name="received">A Shell's message, or null once when its connection has ended.</param>
    public static SharedWindowServer Start(string name, Func<SafePipeHandle, bool> admit, Action<int> connected, Action<int, ProtocolMessage?> received)
    {
        var server = new SharedWindowServer(name, admit, connected, received);
        server._listening = server.NewInstance(first: true);
        _ = Task.Run(server.AcceptAsync);
        return server;
    }

    /// <summary>Queues a frame for one Shell; an ended or unknown connection is ignored.</summary>
    public void Send(int id, ProtocolMessage message)
    {
        if (_connections.TryGetValue(id, out Connection? connection))
            connection.Send(message);
    }

    /// <summary>Closes one Shell's connection once what is queued for it is written.</summary>
    public void End(int id)
    {
        if (_connections.TryGetValue(id, out Connection? connection))
            connection.End();
    }

    /// <summary>Takes no more Shells; those connected stay (the window is about to exit, T-F642 decision 6).</summary>
    public void StopAccepting()
    {
        lock (_lock)
        {
            if (_disposed)
                return;
            _accepting.Cancel();
            _listening?.Dispose();
            _listening = null;
        }
    }

    public void Dispose()
    {
        StopAccepting();
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;
        }
        foreach (Connection connection in _connections.Values)
            connection.Abort();
        // Cancelled before: a token of a cancelled source still answers the accept loop on its way out.
        _accepting.Dispose();
    }

    private NamedPipeServerStream NewInstance(bool first) =>
        new(_name, PipeDirection.InOut, MostInstances, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None));

    private async Task AcceptAsync()
    {
        CancellationToken stop = _accepting.Token;
        while (!stop.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe;
            lock (_lock)
                pipe = _listening;
            if (pipe is null)
                return;

            try
            {
                await pipe.WaitForConnectionAsync(stop).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }
            catch (IOException)
            {
                // The Shell went away while connecting; this instance is spent, the next one below takes its place.
            }

            if (!TryListenAgain(stop))
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                return;
            }

            if (!pipe.IsConnected || !_admit(pipe.SafePipeHandle))
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                continue;
            }

            int id = Interlocked.Increment(ref _lastId);
            var connection = new Connection(id, pipe, this);
            _connections[id] = connection;
            _connected(id);
            connection.Open();
        }
    }

    // A new listening instance before the one just connected is looked at, so the next Shell is not kept waiting.
    private bool TryListenAgain(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                NamedPipeServerStream next = NewInstance(first: false);
                lock (_lock)
                {
                    if (stop.IsCancellationRequested)
                    {
                        next.Dispose();
                        return false;
                    }
                    _listening = next;
                }
                return true;
            }
            catch (IOException)
            {
                // Every instance is in use; one frees when a Shell ends.
                try
                {
                    Task.Delay(100, stop).Wait(stop);
                }
                catch (OperationCanceledException)
                {
                    return false;
                }
            }
        }
        return false;
    }

    private sealed class Connection(int id, NamedPipeServerStream pipe, SharedWindowServer server)
    {
        private readonly Channel<ProtocolMessage> _queue = Channel.CreateBounded<ProtocolMessage>(
            new BoundedChannelOptions(MostQueuedFrames) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
        private int _aborted;

        public void Open()
        {
            _ = Task.Run(WriteAllAsync);
            _ = Task.Run(ReadAllAsync);
        }

        public void Send(ProtocolMessage message)
        {
            if (!_queue.Writer.TryWrite(message) && Volatile.Read(ref _aborted) == 0)
                Abort();
        }

        public void End() => _queue.Writer.TryComplete();

        public void Abort()
        {
            if (Interlocked.Exchange(ref _aborted, 1) == 1)
                return;
            _queue.Writer.TryComplete();
            // Closing the handle ends a write blocked on a Shell that does not read, and the read.
            pipe.Dispose();
        }

        private async Task WriteAllAsync()
        {
            try
            {
                await foreach (ProtocolMessage message in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
                {
                    byte[] frame = FrameCodec.Encode(message);
                    await pipe.WriteAsync(frame).ConfigureAwait(false);
                    await pipe.FlushAsync().ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException or ProtocolException)
            {
                // The Shell is gone, stuck or sent off; its reader reports the end.
            }
            // Closing the server's handle keeps what was written readable; the Shell reads it, then the end.
            Abort();
        }

        private async Task ReadAllAsync()
        {
            try
            {
                while (await FrameCodec.ReadAsync(pipe, CancellationToken.None).ConfigureAwait(false) is { } message)
                    server._received(id, message);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException or ProtocolException)
            {
                // Garbage, a broken pipe or our own end: the same as the Shell closing.
            }
            Abort();
            server._connections.TryRemove(id, out _);
            server._received(id, null);
        }
    }
}
