using System.Buffers.Binary;
using System.Security.Cryptography;
using Archiver.Core.IO;
using Archiver.Core.Recovery;
using Archiver.Core.Tests.Helpers;
using FluentAssertions;
using Microsoft.Win32.SafeHandles;

namespace Archiver.Core.Tests.Recovery;

// T-F607: Hash reads once and hashes on three threads; what it returns must equal the serial
// definition below, at every boundary between slices, read buffers and the declared length.
public sealed class Par2FileHasherTests : IDisposable
{
    private const int Mib = 1 << 20;
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    public static TheoryData<long, long, long> Shapes => new()
    {
        // file length, declared length, slice size
        { 0, 0, 4096 },
        { 1, 1, 4 },
        { 16 * 1024 - 1, 16 * 1024 - 1, 512 },
        { 300_001, 300_001, 4096 },
        { 3 * Mib, 3 * Mib, Mib },
        { 3 * Mib + 7, 3 * Mib + 7, Mib },
        { 5 * Mib + 3, 5 * Mib + 3, 3 * Mib },
        { 20 * Mib + 11, 20 * Mib + 11, 8 },
        { 2 * Mib + 100, 2 * Mib + 100, 40 * Mib },
        { 4 * Mib, 6 * Mib + 5, Mib },
        { 6 * Mib + 5, 4 * Mib - 3, Mib },
        { 9 * Mib + 1, 2 * Mib, 700_000 },
    };

    [Theory, MemberData(nameof(Shapes))]
    public void Hash_EqualsTheSerialDefinition(long fileLength, long declaredLength, long sliceSize)
    {
        string path = WriteFile(fileLength);
        using SafeFileHandle file = File.OpenHandle(path);
        long reported = 0;

        Par2FileHashes hashes = Par2FileHasher.Hash(file, declaredLength, sliceSize, b => reported += b, CancellationToken.None);
        Par2FileHashes expected = Serial(file, declaredLength, sliceSize);

        hashes.FileMd5.Should().Equal(expected.FileMd5);
        hashes.Md5First16k.Should().Equal(expected.Md5First16k);
        hashes.Slices.Should().Equal(expected.Slices);
        reported.Should().Be(fileLength);
    }

    [Fact]
    public void Hash_Cancelled_ThrowsOperationCanceled_NotAggregate()
    {
        string path = WriteFile(64 * Mib);
        using SafeFileHandle file = File.OpenHandle(path);
        using var cts = new CancellationTokenSource();
        long reported = 0;

        Action hash = () => Par2FileHasher.Hash(file, 64 * Mib, Mib, b =>
        {
            reported += b;
            if (reported >= 4 * Mib)
                cts.Cancel();
        }, cts.Token);

        hash.Should().Throw<OperationCanceledException>();
        reported.Should().BeLessThan(64 * Mib);
    }

    [Fact]
    public void Hash_ReadFails_ThrowsTheReadsOwnException()
    {
        string path = WriteFile(4 * Mib);
        using SafeFileHandle file = File.OpenHandle(path, FileMode.Open, FileAccess.Write);

        Action hash = () => Par2FileHasher.Hash(file, 4 * Mib, Mib, null, CancellationToken.None);

        hash.Should().Throw<Exception>().Which.Should().NotBeOfType<AggregateException>();
    }

    private string WriteFile(long length)
    {
        string path = Path.Combine(_temp.Path, Path.GetRandomFileName());
        byte[] data = new byte[length];
        new Random((int)(length % int.MaxValue)).NextBytes(data);
        File.WriteAllBytes(path, data);
        return path;
    }

    // The definition as Pakko computed it before T-F607, one thread, one pass.
    private static Par2FileHashes Serial(SafeFileHandle file, long declaredLength, long sliceSize)
    {
        long actualLength = RandomAccess.GetLength(file);
        var slices = new Par2SliceChecksum?[Par2FileHasher.SliceCount(declaredLength, sliceSize)];
        using var fileHash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        using var firstHash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        using var sliceHash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        var crc = new Crc32.Accumulator();
        byte[] buffer = new byte[Mib];
        int slice = 0;
        long sliceFilled = 0;
        long position = 0;
        while (position < actualLength)
        {
            int read = RandomAccess.Read(file, buffer, position);
            if (read <= 0)
                break;
            ReadOnlySpan<byte> chunk = buffer.AsSpan(0, read);
            fileHash.AppendData(chunk);
            if (position < Par2Packets.First16kLength)
                firstHash.AppendData(chunk[..(int)Math.Min(read, Par2Packets.First16kLength - position)]);
            long sliceDataEnd = Math.Min(position + read, declaredLength);
            int offset = 0;
            while (position + offset < sliceDataEnd)
            {
                int take = (int)Math.Min(sliceDataEnd - position - offset, sliceSize - sliceFilled);
                sliceHash.AppendData(chunk.Slice(offset, take));
                crc.Update(chunk.Slice(offset, take));
                sliceFilled += take;
                offset += take;
                if (sliceFilled >= sliceSize)
                {
                    slices[slice++] = new Par2SliceChecksum(BinaryPrimitives.ReadUInt128LittleEndian(sliceHash.GetHashAndReset()), crc.Finish());
                    crc = new Crc32.Accumulator();
                    sliceFilled = 0;
                }
            }
            position += read;
        }
        if (sliceFilled > 0)
        {
            byte[] zeros = new byte[sliceSize - sliceFilled];
            sliceHash.AppendData(zeros);
            crc.Update(zeros);
            slices[slice] = new Par2SliceChecksum(BinaryPrimitives.ReadUInt128LittleEndian(sliceHash.GetHashAndReset()), crc.Finish());
        }
        return new Par2FileHashes(fileHash.GetHashAndReset(), firstHash.GetHashAndReset(), slices);
    }
}
