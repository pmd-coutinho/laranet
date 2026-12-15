using System.Buffers.Binary;
using System.Numerics;

namespace LaraNet.Core.Hashing;

/// <summary>
/// BLAKE2b (RFC 7693) without a key, for Argon2's initial hash and its variable-length hash H'. Unkeyed and
/// sequential: <see cref="Update"/> any number of times, then <see cref="Finish"/> once.
/// </summary>
internal struct Blake2b
{
    private static readonly ulong[] IV =
    [
        0x6A09E667F3BCC908, 0xBB67AE8584CAA73B, 0x3C6EF372FE94F82B, 0xA54FF53A5F1D36F1,
        0x510E527FADE682D1, 0x9B05688C2B3E6C1F, 0x1F83D9ABFB41BD6B, 0x5BE0CD19137E2179,
    ];

    private static readonly byte[] Sigma =
    [
        0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15,
        14, 10, 4, 8, 9, 15, 13, 6, 1, 12, 0, 2, 11, 7, 5, 3,
        11, 8, 12, 0, 5, 2, 15, 13, 10, 14, 3, 6, 7, 1, 9, 4,
        7, 9, 3, 1, 13, 12, 11, 14, 2, 6, 5, 10, 4, 0, 15, 8,
        9, 0, 5, 7, 2, 4, 10, 15, 14, 1, 11, 12, 6, 8, 3, 13,
        2, 12, 6, 10, 0, 11, 8, 3, 4, 13, 7, 5, 15, 14, 1, 9,
        12, 5, 1, 15, 14, 13, 4, 10, 0, 7, 6, 3, 9, 2, 8, 11,
        13, 11, 7, 14, 12, 1, 3, 9, 5, 0, 15, 4, 8, 6, 2, 10,
        6, 15, 14, 9, 11, 3, 0, 8, 12, 2, 13, 7, 1, 4, 10, 5,
        10, 2, 8, 4, 7, 6, 1, 5, 15, 11, 9, 14, 3, 12, 13, 0,
    ];

    private ulong[] _h;
    private byte[] _buffer;
    private int _buffered;
    private ulong _counter;
    private int _outLength;

    public static Blake2b Create(int outLength)
    {
        if (outLength is < 1 or > 64)
            throw new ArgumentOutOfRangeException(nameof(outLength));
        var state = new Blake2b { _h = new ulong[8], _buffer = new byte[128], _outLength = outLength };
        IV.CopyTo(state._h, 0);
        state._h[0] ^= 0x01010000UL ^ (uint)outLength;
        return state;
    }

    public void Update(ReadOnlySpan<byte> data)
    {
        while (data.Length > 0)
        {
            // Keep the last block buffered: it must be compressed with the final flag.
            if (_buffered == 128)
            {
                _counter += 128;
                Compress(_buffer, last: false);
                _buffered = 0;
            }
            var take = Math.Min(128 - _buffered, data.Length);
            data[..take].CopyTo(_buffer.AsSpan(_buffered));
            _buffered += take;
            data = data[take..];
        }
    }

    public void UpdateLE32(uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        Update(bytes);
    }

    public void Finish(Span<byte> output)
    {
        _counter += (ulong)_buffered;
        _buffer.AsSpan(_buffered).Clear();
        Compress(_buffer, last: true);
        Span<byte> full = stackalloc byte[64];
        for (var i = 0; i < 8; i++)
            BinaryPrimitives.WriteUInt64LittleEndian(full[(8 * i)..], _h[i]);
        full[.._outLength].CopyTo(output);
        full.Clear();
        Array.Clear(_h);
        Array.Clear(_buffer);
    }

    public static void Hash(ReadOnlySpan<byte> data, Span<byte> output)
    {
        var state = Create(output.Length);
        state.Update(data);
        state.Finish(output);
    }

    private void Compress(byte[] block, bool last)
    {
        Span<ulong> m = stackalloc ulong[16];
        Span<ulong> v = stackalloc ulong[16];
        for (var i = 0; i < 16; i++)
            m[i] = BinaryPrimitives.ReadUInt64LittleEndian(block.AsSpan(8 * i));
        for (var i = 0; i < 8; i++)
        {
            v[i] = _h[i];
            v[i + 8] = IV[i];
        }
        v[12] ^= _counter;
        if (last)
            v[14] = ~v[14];

        for (var round = 0; round < 12; round++)
        {
            var s = (round % 10) * 16;
            G(v, 0, 4, 8, 12, m[Sigma[s]], m[Sigma[s + 1]]);
            G(v, 1, 5, 9, 13, m[Sigma[s + 2]], m[Sigma[s + 3]]);
            G(v, 2, 6, 10, 14, m[Sigma[s + 4]], m[Sigma[s + 5]]);
            G(v, 3, 7, 11, 15, m[Sigma[s + 6]], m[Sigma[s + 7]]);
            G(v, 0, 5, 10, 15, m[Sigma[s + 8]], m[Sigma[s + 9]]);
            G(v, 1, 6, 11, 12, m[Sigma[s + 10]], m[Sigma[s + 11]]);
            G(v, 2, 7, 8, 13, m[Sigma[s + 12]], m[Sigma[s + 13]]);
            G(v, 3, 4, 9, 14, m[Sigma[s + 14]], m[Sigma[s + 15]]);
        }
        for (var i = 0; i < 8; i++)
            _h[i] ^= v[i] ^ v[i + 8];
        m.Clear();
        v.Clear();
    }

    private static void G(Span<ulong> v, int a, int b, int c, int d, ulong x, ulong y)
    {
        v[a] = v[a] + v[b] + x;
        v[d] = BitOperations.RotateRight(v[d] ^ v[a], 32);
        v[c] = v[c] + v[d];
        v[b] = BitOperations.RotateRight(v[b] ^ v[c], 24);
        v[a] = v[a] + v[b] + y;
        v[d] = BitOperations.RotateRight(v[d] ^ v[a], 16);
        v[c] = v[c] + v[d];
        v[b] = BitOperations.RotateRight(v[b] ^ v[c], 63);
    }
}
