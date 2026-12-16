using System.Buffers;
using System.Buffers.Binary;
using System.IO.Hashing;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using LaraNet.Core.Validation;
using LaraNet.Core.Validation.Internal;
using Microsoft.AspNetCore.Http;

namespace LaraNet.Storage;

internal static class StorageHelpers
{
    private const string AlphanumericChars = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";

    // Laravel's FileHelpers::hashName caches the random stem on the file object; so does this table.
    private static readonly ConditionalWeakTable<object, string> Stems = new();

    /// <summary>A 40-character alphanumeric random stem (Laravel's <c>Str::random(40)</c>), uniformly distributed.</summary>
    public static string RandomStem() => new(RandomNumberGenerator.GetItems<char>(AlphanumericChars, 40));

    /// <summary>
    /// Laravel's <c>hashName($path)</c>: the stem is generated once per file object and reused, the extension is
    /// guessed from the content (none when unknown), and a non-empty path gets one trailing slash.
    /// </summary>
    public static string HashName(object file, string? directory, string? extension)
    {
        var stem = Stems.GetValue(file, static _ => RandomStem());
        var name = string.IsNullOrEmpty(extension) ? stem : stem + "." + extension.TrimStart('.');
        if (string.IsNullOrEmpty(directory))
            return name;
        var prefix = PathNormalizer.Normalize(directory, allowEmpty: true);
        return prefix.Length == 0 ? name : prefix + "/" + name;
    }

    /// <summary>The extension Symfony's <c>guessExtension</c> gives the content's MIME type, or null.</summary>
    public static string? GuessExtension(IFormFile file) => ValidationFile.FromFormFile(file).GuessExtension();

    public static string? GuessExtension(ValidationFile file) => file.GuessExtension();

    public static string? GuessExtension(FileInfo file)
    {
        if (!file.Exists)
            return null;
        Span<byte> head = stackalloc byte[8192];
        var read = 0;
        using (var stream = file.OpenRead())
        {
            while (read < head.Length)
            {
                var n = stream.Read(head[read..]);
                if (n == 0)
                    break;
                read += n;
            }
        }
        return MimeSniffer.Extension(MimeSniffer.Sniff(head[..read], file.Length));
    }

    /// <summary>The algorithms PHP's <c>hash()</c> accepts that Flysystem's checksum passes through, by PHP name.</summary>
    internal static readonly string[] ChecksumAlgorithms =
        ["md5", "sha1", "sha256", "sha384", "sha512", "crc32", "crc32b", "crc32c", "xxh32", "xxh64", "xxh3", "xxh128"];

    /// <summary>Throws ArgumentException for an algorithm name PHP's hash() list (as supported here) does not contain.</summary>
    public static string ValidateChecksumAlgorithm(string? algorithm)
    {
        var algo = (algorithm ?? "md5").ToLowerInvariant();
        return Array.IndexOf(ChecksumAlgorithms, algo) >= 0
            ? algo
            : throw new ArgumentException($"Unsupported checksum algorithm '{algorithm}'. Supported: {string.Join(", ", ChecksumAlgorithms)}.", nameof(algorithm));
    }

    /// <summary>
    /// Hashes a stream the way PHP's <c>hash($algorithm, ...)</c> prints it: <c>crc32</c> is CRC-32/BZIP2 printed
    /// little-endian (PHP's historical byte order), <c>crc32b</c> is the IEEE CRC, <c>crc32c</c> Castagnoli, and the
    /// xxHash family prints the canonical big-endian digest.
    /// </summary>
    public static async Task<string> ComputeChecksumAsync(Stream stream, string? algorithm, CancellationToken ct)
    {
        var algo = ValidateChecksumAlgorithm(algorithm);
        switch (algo)
        {
            case "md5":
            case "sha1":
            case "sha256":
            case "sha384":
            case "sha512":
            {
                using HashAlgorithm hasher = algo switch
                {
                    "md5" => MD5.Create(),
                    "sha1" => SHA1.Create(),
                    "sha256" => SHA256.Create(),
                    "sha384" => SHA384.Create(),
                    _ => SHA512.Create(),
                };
                return Convert.ToHexStringLower(await hasher.ComputeHashAsync(stream, ct).ConfigureAwait(false));
            }
        }

        NonCryptographicHashAlgorithm hash = algo switch
        {
            "crc32" => new Crc32Bzip2(),
            "crc32b" => new Crc32(),
            "crc32c" => new Crc32Castagnoli(),
            "xxh32" => new XxHash32(),
            "xxh64" => new XxHash64(),
            "xxh3" => new XxHash3(),
            _ => new XxHash128(),
        };
        await hash.AppendAsync(stream, ct).ConfigureAwait(false);
        return hash switch
        {
            Crc32 crc => crc.GetCurrentHashAsUInt32().ToString("x8"),
            Crc32Bzip2 bzip => BinaryPrimitives.ReverseEndianness(bzip.Value).ToString("x8"),
            Crc32Castagnoli c => c.Value.ToString("x8"),
            XxHash32 x => x.GetCurrentHashAsUInt32().ToString("x8"),
            XxHash64 x => x.GetCurrentHashAsUInt64().ToString("x16"),
            XxHash3 x => x.GetCurrentHashAsUInt64().ToString("x16"),
            XxHash128 x => x.GetCurrentHashAsUInt128().ToString("x32"),
            _ => throw new InvalidOperationException(),
        };
    }

    /// <summary>CRC-32/BZIP2 (polynomial 0x04C11DB7, not reflected), PHP's <c>crc32</c> hash.</summary>
    private sealed class Crc32Bzip2 : NonCryptographicHashAlgorithm
    {
        private static readonly uint[] Table = BuildTable();
        private uint _crc = 0xFFFFFFFF;

        public Crc32Bzip2() : base(4) { }

        public uint Value => ~_crc;

        private static uint[] BuildTable()
        {
            var table = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                var c = i << 24;
                for (var k = 0; k < 8; k++)
                    c = (c & 0x80000000) != 0 ? (c << 1) ^ 0x04C11DB7 : c << 1;
                table[i] = c;
            }
            return table;
        }

        public override void Append(ReadOnlySpan<byte> source)
        {
            foreach (var b in source)
                _crc = (_crc << 8) ^ Table[(byte)((_crc >> 24) ^ b)];
        }

        public override void Reset() => _crc = 0xFFFFFFFF;

        protected override void GetCurrentHashCore(Span<byte> destination) => BinaryPrimitives.WriteUInt32BigEndian(destination, Value);
    }

    /// <summary>CRC-32C (Castagnoli, reflected polynomial 0x82F63B78), PHP's <c>crc32c</c> hash.</summary>
    private sealed class Crc32Castagnoli : NonCryptographicHashAlgorithm
    {
        private static readonly uint[] Table = BuildTable();
        private uint _crc = 0xFFFFFFFF;

        public Crc32Castagnoli() : base(4) { }

        public uint Value => ~_crc;

        private static uint[] BuildTable()
        {
            var table = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                var c = i;
                for (var k = 0; k < 8; k++)
                    c = (c & 1) != 0 ? (c >> 1) ^ 0x82F63B78 : c >> 1;
                table[i] = c;
            }
            return table;
        }

        public override void Append(ReadOnlySpan<byte> source)
        {
            foreach (var b in source)
                _crc = (_crc >> 8) ^ Table[(byte)(_crc ^ b)];
        }

        public override void Reset() => _crc = 0xFFFFFFFF;

        protected override void GetCurrentHashCore(Span<byte> destination) => BinaryPrimitives.WriteUInt32BigEndian(destination, Value);
    }

    public static T? DeserializeJson<T>(byte[]? bytes, JsonTypeInfo<T> typeInfo)
    {
        if (bytes is null || bytes.Length == 0)
            return default;
        try
        {
            return JsonSerializer.Deserialize(bytes, typeInfo);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    public static JsonDocument? ParseJson(byte[]? bytes)
    {
        if (bytes is null || bytes.Length == 0)
            return null;
        try
        {
            return JsonDocument.Parse(bytes);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static async Task CopyStreamAsync(Stream source, Stream destination, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            int read;
            while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Flysystem rewinds a seekable resource before writing it (<c>Filesystem::rewindStream</c>); non-seekable
    /// streams are written from where they are.
    /// </summary>
    public static void Rewind(Stream stream)
    {
        if (stream.CanSeek && stream.Position != 0)
            stream.Position = 0;
    }

    /// <summary>Merges write options, with <paramref name="visibility"/> forced (Laravel's storePublicly).</summary>
    public static StorageWriteOptions WithVisibility(StorageWriteOptions? options, StorageVisibility visibility) => new()
    {
        Visibility = visibility,
        DirectoryVisibility = options?.DirectoryVisibility,
        ContentType = options?.ContentType,
        Headers = options?.Headers,
    };
}
