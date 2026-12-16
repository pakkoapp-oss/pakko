using System.Collections.Concurrent;
using System.Security.Cryptography;
using Archiver.Core.IO;
using Microsoft.Win32.SafeHandles;

namespace Archiver.Core.Recovery;

/// <summary>What PAR2 records about a file: its MD5, the MD5 of its first 16 KiB, and each slice's
/// checksum. A slice that starts at or past the end of a shorter file has none.</summary>
internal sealed record Par2FileHashes(byte[] FileMd5, byte[] Md5First16k, Par2SliceChecksum?[] Slices);

/// <summary>
/// One sequential read of a file, hashed the way PAR 2.0 defines it (T-F275): the file MD5 and the
/// 16 KiB MD5 over the raw bytes, each slice's MD5 and CRC-32 over the slice zero-padded to the
/// slice size. The slices cover the first <c>declaredLength</c> bytes — the length the set
/// records, which a damaged file may exceed or fall short of.
/// </summary>
/// <remarks>T-F607: one thread alone ran at about 100 MB/s, the sum of two MD5s (240 MB/s each) and a
/// CRC-32 (740 MB/s). The read goes on the calling thread and each of the three on a thread of its
/// own over the same buffers, in file order, so the pass runs at the slowest one or the disk.
/// Memory is <see cref="Window"/> buffers whatever the file or slice size.</remarks>
internal static class Par2FileHasher
{
    private const int BufferLength = 1 << 20;

    /// <summary>Buffers allocated for one pass; the reader waits for one to come back.</summary>
    internal const int Window = 8;


    internal static Par2FileHashes Hash(SafeFileHandle file, long declaredLength, long sliceSize, Action<long>? progress, CancellationToken cancellationToken)
    {
        long actualLength = RandomAccess.GetLength(file);
        long sliceCount = SliceCount(declaredLength, sliceSize);
        var md5Sink = new SliceMd5Sink(sliceCount);
        var crcSink = new SliceCrcSink(sliceCount);
        using var fileSink = new FileMd5Sink();

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var free = new BlockingCollection<byte[]>(Window);
        for (int i = 0; i < Window; i++)
            free.Add(new byte[BufferLength], CancellationToken.None);
        BlockingCollection<Block>[] queues = [[], [], []];

        Task[] workers =
        [
            Consume(queues[0], free, stop, block => fileSink.Add(block)),
            Consume(queues[1], free, stop, block => md5Sink.Add(block, declaredLength, sliceSize)),
            Consume(queues[2], free, stop, block => crcSink.Add(block, declaredLength, sliceSize)),
        ];
        bool readAll = false;
        try
        {
            long position = 0;
            while (position < actualLength)
            {
                stop.Token.ThrowIfCancellationRequested();
                byte[] buffer = free.Take(stop.Token);
                int read = RandomAccess.Read(file, buffer, position);
                if (read <= 0)
                {
                    free.Add(buffer, CancellationToken.None);
                    break;
                }
                var block = new Block(buffer, position, read, queues.Length);
                foreach (BlockingCollection<Block> queue in queues)
                    queue.Add(block, stop.Token);
                position += read;
                progress?.Invoke(read);
            }
            readAll = true;
        }
        finally
        {
            if (!readAll)
                stop.Cancel();
            foreach (BlockingCollection<Block> queue in queues)
                queue.CompleteAdding();
            WaitForWorkers(workers, readAll);
            foreach (BlockingCollection<Block> queue in queues)
                queue.Dispose();
        }

        md5Sink.Pad(sliceSize);
        crcSink.Pad(sliceSize);
        var slices = new Par2SliceChecksum?[sliceCount];
        for (long i = 0; i < sliceCount; i++)
        {
            if (md5Sink.Md5[i] is UInt128 md5 && crcSink.Crc[i] is uint crc)
                slices[i] = new Par2SliceChecksum(md5, crc);
        }
        return new Par2FileHashes(fileSink.FileMd5(), fileSink.First16kMd5(), slices);
    }

    private static Task Consume(BlockingCollection<Block> queue, BlockingCollection<byte[]> free, CancellationTokenSource stop, Action<Block> take) =>
        Task.Factory.StartNew(() =>
        {
            try
            {
                foreach (Block block in queue.GetConsumingEnumerable(stop.Token))
                {
                    take(block);
                    if (block.Release())
                        free.Add(block.Buffer, CancellationToken.None);
                }
            }
            catch
            {
                stop.Cancel();
                throw;
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    // A worker's own failure is the cause wherever it lands: the reader then saw only the cancel it
    // sent. Otherwise, after a failed read, the reader's exception says why; the workers saw the cancel.
    private static void WaitForWorkers(Task[] workers, bool readAll)
    {
        try
        {
            Task.WaitAll(workers);
        }
        catch (AggregateException e)
        {
            Exception? failed = e.InnerExceptions.FirstOrDefault(inner => inner is not OperationCanceledException);
            if (failed is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failed);
            if (readAll)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(e.InnerExceptions[0]);
            /* the reader's exception, already in flight, says why */
        }
    }

    private sealed class Block(byte[] buffer, long position, int length, int users)
    {
        private int _users = users;

        public byte[] Buffer { get; } = buffer;
        public long Position { get; } = position;
        public ReadOnlySpan<byte> Data => Buffer.AsSpan(0, length);

        /// <summary>True for the last user, who returns the buffer.</summary>
        public bool Release() => Interlocked.Decrement(ref _users) == 0;
    }

    private sealed class FileMd5Sink : IDisposable
    {
        private readonly IncrementalHash _file = Par2Md5.Create();
        private readonly IncrementalHash _first = Par2Md5.Create();

        public void Add(Block block)
        {
            ReadOnlySpan<byte> data = block.Data;
            _file.AppendData(data);
            if (block.Position < Par2Packets.First16kLength)
                _first.AppendData(data[..(int)Math.Min(data.Length, Par2Packets.First16kLength - block.Position)]);
        }

        public byte[] FileMd5() => _file.GetHashAndReset();

        public byte[] First16kMd5() => _first.GetHashAndReset();

        public void Dispose()
        {
            _file.Dispose();
            _first.Dispose();
        }
    }

    /// <summary>Walks blocks in file order across slice boundaries; the bytes past
    /// <c>declaredLength</c> belong to no slice.</summary>
    private abstract class SliceSink
    {
        private long _slice;
        private long _filled;

        public void Add(Block block, long declaredLength, long sliceSize)
        {
            ReadOnlySpan<byte> data = block.Data;
            long end = Math.Min(block.Position + data.Length, declaredLength);
            int offset = 0;
            while (block.Position + offset < end)
            {
                int take = (int)Math.Min(end - block.Position - offset, sliceSize - _filled);
                Append(data.Slice(offset, take));
                _filled += take;
                offset += take;
                if (_filled >= sliceSize)
                {
                    Finish(_slice++);
                    _filled = 0;
                }
            }
        }

        public void Pad(long sliceSize)
        {
            if (_filled <= 0)
                return;
            byte[] zeros = new byte[(int)Math.Min(sliceSize - _filled, BufferLength)];
            for (long left = sliceSize - _filled; left > 0; left -= Math.Min(left, zeros.Length))
                Append(zeros.AsSpan(0, (int)Math.Min(left, zeros.Length)));
            Finish(_slice);
            _filled = 0;
        }

        protected abstract void Append(ReadOnlySpan<byte> part);

        protected abstract void Finish(long slice);
    }

    private sealed class SliceMd5Sink(long sliceCount) : SliceSink
    {
        private readonly IncrementalHash _hash = Par2Md5.Create();

        public UInt128?[] Md5 { get; } = new UInt128?[sliceCount];

        protected override void Append(ReadOnlySpan<byte> part) => _hash.AppendData(part);

        protected override void Finish(long slice) =>
            Md5[slice] = System.Buffers.Binary.BinaryPrimitives.ReadUInt128LittleEndian(_hash.GetHashAndReset());
    }

    private sealed class SliceCrcSink(long sliceCount) : SliceSink
    {
        private Crc32.Accumulator _crc = new();

        public uint?[] Crc { get; } = new uint?[sliceCount];

        protected override void Append(ReadOnlySpan<byte> part) => _crc.Update(part);

        protected override void Finish(long slice)
        {
            Crc[slice] = _crc.Finish();
            _crc = new Crc32.Accumulator();
        }
    }

    /// <summary>ceil(length / sliceSize), without the overflow of length + sliceSize - 1.</summary>
    internal static long SliceCount(long length, long sliceSize) =>
        length / sliceSize + (length % sliceSize == 0 ? 0 : 1);
}
