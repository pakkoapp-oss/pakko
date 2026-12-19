using System.Buffers;
using System.Runtime.InteropServices;

namespace Archiver.Core.IO;

/// <summary>
/// T-F630: a large buffer whose owner frees it, not the garbage collector. A creation's chunk buffers
/// as arrays outlived it in the large object heap until some later collection, so a second creation in
/// the same window took its memory on top of the first one's (1,436 MB where one is held to 1 GB).
/// Every use after <see cref="IDisposable.Dispose"/> throws <see cref="ObjectDisposedException"/>; the
/// owner disposes only once nothing reads or writes the memory. There is no finalizer (CA2015: a span
/// does not keep the buffer alive), so an owner must dispose. The bytes are not cleared when made.
/// </summary>
internal sealed unsafe class NativeBuffer : MemoryManager<byte> // NOSONAR: S6640 - the one owner of native memory; without a pointer nothing can free it
{
    private readonly int _length;
    private void* _pointer;

    internal NativeBuffer(int length)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(length, 1);
        _pointer = NativeMemory.Alloc((nuint)length);
        _length = length;
    }

    public override Span<byte> GetSpan()
    {
        ObjectDisposedException.ThrowIf(_pointer is null, this);
        return new Span<byte>(_pointer, _length);
    }

    public override MemoryHandle Pin(int elementIndex = 0)
    {
        ObjectDisposedException.ThrowIf(_pointer is null, this);
        ArgumentOutOfRangeException.ThrowIfNegative(elementIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(elementIndex, _length);
        // SAFETY: elementIndex is within the allocation; native memory never moves, so there is nothing to
        // unpin.
        return new MemoryHandle((byte*)_pointer + elementIndex, default, this);
    }

    /// <summary>A stream that writes into <paramref name="memory"/>, part of a <see cref="NativeBuffer"/>, and never
    /// grows past it. The buffer must outlive the stream.</summary>
    internal static UnmanagedMemoryStream OpenWrite(Memory<byte> memory)
    {
        if (!MemoryMarshal.TryGetMemoryManager<byte, NativeBuffer>(memory, out NativeBuffer? owner, out int start, out int length))
            throw new ArgumentException("The memory is not a NativeBuffer's.", nameof(memory));
        ObjectDisposedException.ThrowIf(owner._pointer is null, owner);
        // SAFETY: start and length are a slice of the owner's own memory, checked when it was sliced.
        return new UnmanagedMemoryStream((byte*)owner._pointer + start, length, length, FileAccess.Write);
    }

    public override void Unpin() { /* native memory never moves */ }

    protected override void Dispose(bool disposing)
    {
        NativeMemory.Free(_pointer);
        _pointer = null;
    }
}
