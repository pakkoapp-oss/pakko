using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;

namespace Archiver.Core.Services.Zip.Decryption;

/// <summary>
/// WinZip AE's AES-CTR keystream: a 128-bit little-endian counter starting at 1, keystream from a
/// plain AES-ECB encryptor (the standard NIST SP 800-38A construction; .NET has no named CTR mode).
/// CTR is symmetric, so the same XOR serves decryption (<see cref="WinZipAesCtrStream"/>) and
/// encryption (T-F193, <c>WinZipAesEncryptStream</c>). Generates keystream for many blocks per
/// encryptor call rather than one block at a time.
/// </summary>
internal sealed class AesCtrKeystream : IDisposable
{
    private const int BlockSize = 16;
    private const int MaxBlocksPerBatch = 4096; // 64 KiB of keystream per ECB call

    private readonly Aes _aes;
    private readonly ICryptoTransform _encryptor;
    private UInt128 _counter = 1;
    private readonly byte[] _counterBatch;
    private readonly byte[] _keystream;
    private int _keystreamOffset;

    // T-F504: a batch no larger than the data needs - a small entry built 128 KiB of keystream
    // buffers. More bytes than expected only refill again; the keystream does not depend on it.
    public AesCtrKeystream(byte[] key, long expectedBytes = long.MaxValue)
    {
        int blocksPerBatch = (int)Math.Clamp(expectedBytes / BlockSize + 1, 1, MaxBlocksPerBatch);
        _counterBatch = new byte[BlockSize * blocksPerBatch];
        _keystream = new byte[BlockSize * blocksPerBatch];
        _keystreamOffset = _keystream.Length;
        _aes = Aes.Create();
        _aes.Key = key;
        _aes.Mode = CipherMode.ECB;
        _aes.Padding = PaddingMode.None;
        _encryptor = _aes.CreateEncryptor();
    }

    /// <summary>Writes <paramref name="input"/> XOR keystream into <paramref name="output"/> (may be the same span).</summary>
    public void Apply(ReadOnlySpan<byte> input, Span<byte> output)
    {
        if (output.Length < input.Length)
            throw new ArgumentException("Output is shorter than input.", nameof(output));

        // T-F599: a batch of keystream at a time, XORed in vectors: a byte at a time took about half of
        // the 9 s an encrypted 1.15 GB entry spent in WinZipAesEncryptStream.
        while (!input.IsEmpty)
        {
            if (_keystreamOffset >= _keystream.Length)
                RefillKeystream();
            int count = Math.Min(input.Length, _keystream.Length - _keystreamOffset);
            Xor(input[..count], _keystream.AsSpan(_keystreamOffset, count), output[..count]);
            _keystreamOffset += count;
            input = input[count..];
            output = output[count..];
        }
    }

    // Element by element at the same index, so output may be input itself.
    private static void Xor(ReadOnlySpan<byte> data, ReadOnlySpan<byte> keystream, Span<byte> output)
    {
        int i = 0;
        if (Vector.IsHardwareAccelerated)
        {
            for (; i <= data.Length - Vector<byte>.Count; i += Vector<byte>.Count)
                (new Vector<byte>(data[i..]) ^ new Vector<byte>(keystream[i..])).CopyTo(output[i..]);
        }
        for (; i < data.Length; i++)
            output[i] = (byte)(data[i] ^ keystream[i]);
    }

    private void RefillKeystream()
    {
        // The counter is 128 bits little-endian; UInt128 wraps at 2^128 as the byte-wise carry did.
        for (int block = 0; block < _counterBatch.Length / BlockSize; block++)
            BinaryPrimitives.WriteUInt128LittleEndian(_counterBatch.AsSpan(block * BlockSize, BlockSize), _counter++);
        _encryptor.TransformBlock(_counterBatch, 0, _counterBatch.Length, _keystream, 0);
        _keystreamOffset = 0;
    }

    public void Dispose()
    {
        _encryptor.Dispose();
        _aes.Dispose();
        // T-F244 item 3: buffered keystream is key-derived material too.
        CryptographicOperations.ZeroMemory(_keystream);
        CryptographicOperations.ZeroMemory(_counterBatch);
    }
}
