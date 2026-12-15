using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;

namespace LaraNet.Core.Broadcasting;

/// <summary>
/// NaCl <c>crypto_secretbox</c> (XSalsa20-Poly1305), the cipher of Pusher's end-to-end encrypted channels
/// (pusher-php-server's <c>PusherCrypto</c> uses libsodium's <c>sodium_crypto_secretbox</c>; pusher-js opens it with
/// tweetnacl). .NET has no XSalsa20 or standalone Poly1305, so both are implemented here; the test checks the output
/// against libsodium. Output: the 16-byte tag, then the ciphertext.
/// </summary>
public static class SecretBox
{
    public const int KeySize = 32;
    public const int NonceSize = 24;
    public const int TagSize = 16;

    private static readonly BigInteger P1305 = (BigInteger.One << 130) - 5;
    private static readonly BigInteger ClampMask = new(Convert.FromHexString("ffffff0ffcffff0ffcffff0ffcffff0f").Concat(new byte[] { 0 }).ToArray());

    /// <summary>Encrypts and authenticates <paramref name="message"/>.</summary>
    public static byte[] Seal(ReadOnlySpan<byte> message, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> key)
    {
        if (nonce.Length != NonceSize)
            throw new ArgumentException("The nonce must be 24 bytes.", nameof(nonce));
        if (key.Length != KeySize)
            throw new ArgumentException("The key must be 32 bytes.", nameof(key));

        Span<byte> subkey = stackalloc byte[32];
        HSalsa20(subkey, key, nonce[..16]);
        var stream = new byte[32 + message.Length];
        Salsa20Stream(stream, subkey, nonce[16..]);

        var output = new byte[TagSize + message.Length];
        var cipher = output.AsSpan(TagSize);
        for (var i = 0; i < message.Length; i++)
            cipher[i] = (byte)(message[i] ^ stream[32 + i]);
        Poly1305(output.AsSpan(0, TagSize), cipher, stream.AsSpan(0, 32));
        CryptographicOperations.ZeroMemory(stream);
        CryptographicOperations.ZeroMemory(subkey);
        return output;
    }

    /// <summary>Opens a sealed box; null when the tag does not verify.</summary>
    public static byte[]? Open(ReadOnlySpan<byte> box, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> key)
    {
        if (box.Length < TagSize || nonce.Length != NonceSize || key.Length != KeySize)
            return null;
        Span<byte> subkey = stackalloc byte[32];
        HSalsa20(subkey, key, nonce[..16]);
        var cipher = box[TagSize..];
        var stream = new byte[32 + cipher.Length];
        Salsa20Stream(stream, subkey, nonce[16..]);
        Span<byte> tag = stackalloc byte[TagSize];
        Poly1305(tag, cipher, stream.AsSpan(0, 32));
        if (!CryptographicOperations.FixedTimeEquals(tag, box[..TagSize]))
            return null;
        var message = new byte[cipher.Length];
        for (var i = 0; i < cipher.Length; i++)
            message[i] = (byte)(cipher[i] ^ stream[32 + i]);
        return message;
    }

    private static uint Rotl(uint value, int bits) => (value << bits) | (value >> (32 - bits));

    private static void DoubleRounds(Span<uint> x)
    {
        for (var i = 0; i < 10; i++)
        {
            x[4] ^= Rotl(x[0] + x[12], 7); x[8] ^= Rotl(x[4] + x[0], 9); x[12] ^= Rotl(x[8] + x[4], 13); x[0] ^= Rotl(x[12] + x[8], 18);
            x[9] ^= Rotl(x[5] + x[1], 7); x[13] ^= Rotl(x[9] + x[5], 9); x[1] ^= Rotl(x[13] + x[9], 13); x[5] ^= Rotl(x[1] + x[13], 18);
            x[14] ^= Rotl(x[10] + x[6], 7); x[2] ^= Rotl(x[14] + x[10], 9); x[6] ^= Rotl(x[2] + x[14], 13); x[10] ^= Rotl(x[6] + x[2], 18);
            x[3] ^= Rotl(x[15] + x[11], 7); x[7] ^= Rotl(x[3] + x[15], 9); x[11] ^= Rotl(x[7] + x[3], 13); x[15] ^= Rotl(x[11] + x[7], 18);
            x[1] ^= Rotl(x[0] + x[3], 7); x[2] ^= Rotl(x[1] + x[0], 9); x[3] ^= Rotl(x[2] + x[1], 13); x[0] ^= Rotl(x[3] + x[2], 18);
            x[6] ^= Rotl(x[5] + x[4], 7); x[7] ^= Rotl(x[6] + x[5], 9); x[4] ^= Rotl(x[7] + x[6], 13); x[5] ^= Rotl(x[4] + x[7], 18);
            x[11] ^= Rotl(x[10] + x[9], 7); x[8] ^= Rotl(x[11] + x[10], 9); x[9] ^= Rotl(x[8] + x[11], 13); x[10] ^= Rotl(x[9] + x[8], 18);
            x[12] ^= Rotl(x[15] + x[14], 7); x[13] ^= Rotl(x[12] + x[15], 9); x[14] ^= Rotl(x[13] + x[12], 13); x[15] ^= Rotl(x[14] + x[13], 18);
        }
    }

    // "expand 32-byte k"
    private const uint Sigma0 = 0x61707865, Sigma1 = 0x3320646e, Sigma2 = 0x79622d32, Sigma3 = 0x6b206574;

    private static void Setup(Span<uint> state, ReadOnlySpan<byte> key, ReadOnlySpan<byte> input16)
    {
        state[0] = Sigma0;
        state[5] = Sigma1;
        state[10] = Sigma2;
        state[15] = Sigma3;
        for (var i = 0; i < 4; i++)
        {
            state[1 + i] = BinaryPrimitives.ReadUInt32LittleEndian(key[(i * 4)..]);
            state[11 + i] = BinaryPrimitives.ReadUInt32LittleEndian(key[(16 + i * 4)..]);
            state[6 + i] = BinaryPrimitives.ReadUInt32LittleEndian(input16[(i * 4)..]);
        }
    }

    private static void HSalsa20(Span<byte> output, ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce16)
    {
        Span<uint> x = stackalloc uint[16];
        Setup(x, key, nonce16);
        DoubleRounds(x);
        ReadOnlySpan<int> picks = [0, 5, 10, 15, 6, 7, 8, 9];
        for (var i = 0; i < 8; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(output[(i * 4)..], x[picks[i]]);
    }

    private static void Salsa20Stream(Span<byte> output, ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce8)
    {
        Span<byte> input = stackalloc byte[16];
        nonce8.CopyTo(input);
        Span<uint> state = stackalloc uint[16];
        Span<uint> x = stackalloc uint[16];
        Span<byte> block = stackalloc byte[64];
        ulong counter = 0;
        for (var offset = 0; offset < output.Length; offset += 64)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(input[8..], counter++);
            Setup(state, key, input);
            state.CopyTo(x);
            DoubleRounds(x);
            for (var i = 0; i < 16; i++)
                BinaryPrimitives.WriteUInt32LittleEndian(block[(i * 4)..], x[i] + state[i]);
            var take = Math.Min(64, output.Length - offset);
            block[..take].CopyTo(output[offset..]);
        }
    }

    private static void Poly1305(Span<byte> tag, ReadOnlySpan<byte> message, ReadOnlySpan<byte> key)
    {
        var r = new BigInteger(key[..16], isUnsigned: true, isBigEndian: false) & ClampMask;
        var s = new BigInteger(key[16..32], isUnsigned: true, isBigEndian: false);
        var accumulator = BigInteger.Zero;
        Span<byte> chunk = stackalloc byte[17];
        for (var offset = 0; offset < message.Length; offset += 16)
        {
            var take = Math.Min(16, message.Length - offset);
            chunk.Clear();
            message.Slice(offset, take).CopyTo(chunk);
            chunk[take] = 1;
            var n = new BigInteger(chunk[..(take + 1)], isUnsigned: true, isBigEndian: false);
            accumulator = (accumulator + n) * r % P1305;
        }
        accumulator = (accumulator + s) & ((BigInteger.One << 128) - 1);
        Span<byte> bytes = stackalloc byte[17];
        accumulator.TryWriteBytes(bytes, out var written, isUnsigned: true, isBigEndian: false);
        bytes[..16].CopyTo(tag);
        if (written < 16)
            tag[written..].Clear();
    }
}
