using System.Security.AccessControl;
using Archiver.Core.IO;
using Archiver.Core.Services;
using Archiver.Core.Services.Sandbox;
using Archiver.Core.Tests.Helpers;
using FluentAssertions;

namespace Archiver.Core.Tests.Services.Sandbox;

/// <summary>
/// T-F656: the decompressed tar a first pass keeps for the second. It is read only when whole, never grows past
/// its limit, gives way on a slow or full disk, and every such case is a copy dropped, not an error.
/// </summary>
public sealed class FirstPassCopyTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("pakko-copy-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    // --- Happy path ---

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData((1 << 20) - 1)]
    [InlineData(1 << 20)]
    [InlineData((3 << 20) + 17)]
    public void Open_AWholeCopy_GivesTheSameBytes_AsOftenAsAsked(int length)
    {
        byte[] data = Bytes(length);
        using FirstPassCopy copy = FirstPassCopy.TryCreate(_folder, 1 << 30)!;
        for (int at = 0; at < length; at += 70_001)
            copy.Add(data.AsSpan(at, Math.Min(70_001, length - at)));

        copy.Whole(length);

        ReadAll(copy).Should().Equal(data);
        ReadAll(copy).Should().Equal(data);
    }

    [Fact]
    public void Open_TheStreamSeeks_SoAReaderMaySkipData()
    {
        byte[] data = Bytes(300_000);
        using FirstPassCopy copy = Whole(new MemoryStream(), data);

        using Stream stream = copy.Open()!;
        stream.Seek(200_000, SeekOrigin.Begin);

        stream.ReadByte().Should().Be(data[200_000]);
        stream.Length.Should().Be(data.Length);
    }

    // --- Security & boundary ---

    [Fact]
    public void TheFile_IsOpenToNobodyElse_AndGoesWithTheCopy()
    {
        FirstPassCopy copy = FirstPassCopy.TryCreate(_folder, 1 << 20)!;
        string file = Directory.GetFiles(_folder, "*", SearchOption.AllDirectories).Should().ContainSingle().Subject;

        Action open = () => File.Open(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete).Dispose();
        open.Should().Throw<IOException>();
        copy.Dispose();

        Directory.GetFileSystemEntries(_folder).Should().BeEmpty();
    }

    // T-F659: a hard link needs no share mode, so the folder must let no other account in.
    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void TheFolder_TakesNoPermissionsFromTheOneAbove()
    {
        using FirstPassCopy copy = FirstPassCopy.TryCreate(_folder, 1 << 20)!;
        string root = Directory.GetDirectories(_folder).Should().ContainSingle().Subject;

        new DirectoryInfo(root).GetAccessControl().AreAccessRulesProtected.Should().BeTrue();
    }

    [Theory]
    [InlineData(100_000, 1_000_000, 100_000)] // the most the archive may decompress to
    [InlineData(1_000_000, 1_000_000, 500_000)] // half the free space
    [InlineData(100, 0, 0)] // free space not known
    [InlineData(0, 1_000_000, 0)]
    public void LimitFor_IsTheSmallerBound(long bound, long free, long expected) =>
        FirstPassCopy.LimitFor(bound, free).Should().Be(expected);

    [Theory]
    [InlineData(1000, true)]
    [InlineData(1001, false)]
    public void Add_KeepsUpToTheLimit_AndDropsPastIt(int length, bool kept)
    {
        using var copy = new FirstPassCopy(new MemoryStream(), 1000, TimeProvider.System);

        copy.Add(new byte[600]);
        copy.Add(new byte[length - 600]);
        copy.Whole(length);

        copy.IsKept.Should().Be(kept);
        (copy.Open() is not null).Should().Be(kept);
    }

    // --- Misuse ---

    [Fact]
    public void Open_BeforeTheStreamWasWhole_GivesNothing_AndDropsIt()
    {
        using var copy = new FirstPassCopy(new MemoryStream(), 1000, TimeProvider.System);
        copy.Add(new byte[10]);

        copy.Open().Should().BeNull();
        copy.IsKept.Should().BeFalse("a part of a stream never becomes a whole one later");
    }

    [Fact]
    public void Whole_OfAnotherLength_DropsIt()
    {
        using var copy = new FirstPassCopy(new MemoryStream(), 1000, TimeProvider.System);
        copy.Add(new byte[10]);

        copy.Whole(11);

        copy.Open().Should().BeNull();
    }

    [Fact]
    public void AfterItWasDropped_EveryCallIsHarmless()
    {
        using var copy = new FirstPassCopy(new MemoryStream(), 1000, TimeProvider.System);

        copy.Drop();
        copy.Add(new byte[10]);
        copy.Whole(10);
        copy.LeaveRoomFor(5, 1, 0);
        copy.Drop();

        copy.Open().Should().BeNull();
    }

    // --- The disk's pace ---

    // The copy is read back too, so it loses to a second decompression once writing takes over half of the time.
    [Theory]
    [InlineData(10, 0, false)]
    [InlineData(95, 5, false)]
    [InlineData(51, 49, false)]
    [InlineData(50, 50, true)]
    [InlineData(0, 100, true)]
    public void ASlowDisk_IsLeft_AfterOneWindow(int writing, int waiting, bool kept)
    {
        var clock = new HandClock();
        using var copy = new FirstPassCopy(new SlowFile(clock, () => writing), long.MaxValue, clock);

        Feed(copy, clock, FirstPassCopy.PaceWindowBytes, waiting);

        copy.IsKept.Should().Be(kept);
    }

    [Fact]
    public void ADiskThatSlowsDownLater_IsLeftThen()
    {
        var clock = new HandClock();
        int writing = 1;
        using var copy = new FirstPassCopy(new SlowFile(clock, () => writing), long.MaxValue, clock);

        Feed(copy, clock, FirstPassCopy.PaceWindowBytes * 5, waiting: 10);
        copy.IsKept.Should().BeTrue("the write cache still takes it");
        writing = 1000;
        Feed(copy, clock, FirstPassCopy.PaceWindowBytes, waiting: 10);

        copy.IsKept.Should().BeFalse();
    }

    // --- Error path ---

    [Fact]
    public void AWriteThatFails_DropsTheCopy_WithoutAnError()
    {
        using var copy = new FirstPassCopy(new FailingFile(onWrite: true), long.MaxValue, TimeProvider.System);

        copy.Add(new byte[3 << 20]);
        copy.Whole(3 << 20);

        copy.Open().Should().BeNull();
    }

    [Fact]
    public void TheLastPieceThatFails_DropsTheCopyToo()
    {
        using var copy = new FirstPassCopy(new FailingFile(onWrite: true), long.MaxValue, TimeProvider.System);

        copy.Add(new byte[10]);
        copy.Whole(10);

        copy.Open().Should().BeNull();
    }

    [Fact]
    public void AReadThatFails_IsItsOwnError_NotTheArchives()
    {
        using FirstPassCopy copy = Whole(new FailingFile(onWrite: false), new byte[10]);

        Action read = () => copy.Open()!.ReadByte();

        read.Should().Throw<CoreTextIOException>().WithInnerException<IOException>();
    }

    // The tar reader asks for the length before every entry: a disk that went away must not make a good
    // archive "damaged" there either.
    [Fact]
    public void TheLength_IsKnown_WithoutAskingTheDisk()
    {
        var file = new FailingFile(onWrite: false);
        using FirstPassCopy copy = Whole(file, new byte[10]);
        using Stream stream = copy.Open()!;

        file.Gone = true;

        stream.Length.Should().Be(10);
        stream.Position.Should().Be(0);
        stream.Seek(4, SeekOrigin.Current).Should().Be(4);
    }

    // The codec checked these bytes in the first pass only: what the disk gives back is checked again.
    [Theory]
    [InlineData(0)]
    [InlineData((1 << 20) - 1)]
    [InlineData(1 << 20)]
    [InlineData((2 << 20) + 5)]
    public void AByteTheDiskChanged_IsAnError_NotContent(int at)
    {
        var file = new MemoryStream();
        using FirstPassCopy copy = Whole(file, Bytes((2 << 20) + 6));
        file.GetBuffer()[at] ^= 1;

        Action read = () => ReadAll(copy);

        read.Should().Throw<CoreTextIOException>();
    }

    [Fact]
    public void AFileThatGotShorter_IsAnError_NotAnEnd()
    {
        var file = new MemoryStream();
        using FirstPassCopy copy = Whole(file, Bytes(1000));
        file.SetLength(999);

        Action read = () => ReadAll(copy);

        read.Should().Throw<CoreTextIOException>();
    }

    [Theory]
    [InlineData(100, 0, 100, true)]
    [InlineData(100, 0, 99, false)]
    [InlineData(100, 2, 100 + 2 * FirstPassCopy.ClusterAllowance, true)]
    [InlineData(100, 2, 99 + 2 * FirstPassCopy.ClusterAllowance, false)] // small files take whole clusters
    [InlineData(long.MaxValue, int.MaxValue, long.MaxValue, false)]
    public void LeaveRoomFor_DropsTheCopy_WhenTheFilesDoNotFitBesideIt(long bytes, int files, long free, bool kept)
    {
        using FirstPassCopy copy = Whole(new MemoryStream(), new byte[10]);

        copy.LeaveRoomFor(bytes, files, free);

        copy.IsKept.Should().Be(kept);
    }

    [Fact]
    public void TryCreate_WhereNoFolderExists_IsNull() =>
        FirstPassCopy.TryCreate(@"\\?\Volume{00000000-0000-0000-0000-000000000000}\x", 1000).Should().BeNull();

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void TryCreate_WhereNothingMayBeWritten_IsNull_AndLeavesNothing()
    {
        using var locked = new NoCreateFolder(_folder, FileSystemRights.CreateDirectories | FileSystemRights.CreateFiles);

        ArchiveEntrySecurity.GetAvailableFreeSpace(_folder).Should().BePositive("so it is the file that cannot be made");
        FirstPassCopy.TryCreate(_folder, 1 << 20).Should().BeNull();
        Directory.GetFileSystemEntries(_folder).Should().BeEmpty();
    }

    // --- Harness ---

    private static byte[] Bytes(int length)
    {
        byte[] data = new byte[length];
        new Random(656).NextBytes(data);
        return data;
    }

    private static FirstPassCopy Whole(Stream file, byte[] data)
    {
        var copy = new FirstPassCopy(file, long.MaxValue, TimeProvider.System);
        copy.Add(data);
        copy.Whole(data.Length);
        return copy;
    }

    private static byte[] ReadAll(FirstPassCopy copy)
    {
        using Stream stream = copy.Open()!;
        var all = new MemoryStream();
        stream.CopyTo(all);
        return all.ToArray();
    }

    // A piece of 1 MiB at a time, each after waiting for the pipe.
    private static void Feed(FirstPassCopy copy, HandClock clock, long bytes, int waiting)
    {
        byte[] piece = new byte[1 << 20];
        for (long fed = 0; fed < bytes; fed += piece.Length)
        {
            clock.Advance(waiting);
            copy.Add(piece);
        }
    }

    private sealed class HandClock : TimeProvider
    {
        private long _now;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => _now;
        public void Advance(int milliseconds) => _now += milliseconds;
    }

    private class SinkFile : Stream
    {
        private long _length;
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => true;
        public override long Length => _length;
        public override long Position { get; set; }
        public override void Flush() { /* nothing is buffered */ }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => _length += count;
    }

    private sealed class SlowFile(HandClock clock, Func<int> milliseconds) : SinkFile
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            clock.Advance(milliseconds());
            base.Write(buffer, offset, count);
        }
    }

    private sealed class FailingFile(bool onWrite) : SinkFile
    {
        public bool Gone { get; set; }
        public override long Length => Gone ? throw new IOException("the device is not connected") : base.Length;

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (onWrite)
                throw new IOException("disk full", unchecked((int)0x80070070));
            base.Write(buffer, offset, count);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("bad sector", unchecked((int)0x80070017));
    }
}
