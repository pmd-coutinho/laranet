using System.Buffers.Binary;
using System.IO.Compression;
using System.IO.Hashing;
using System.Text;
using LaraNet.Storage;
using Microsoft.AspNetCore.Http;

namespace LaraNet.Testing.Fakes;

/// <summary>
/// Laravel's <c>UploadedFile::fake()</c> (<c>Illuminate\Http\Testing\FileFactory</c>): fake uploads that report a
/// size without holding it, and real, decodable images in the format the name asks for.
/// </summary>
public static class UploadedFileFake
{
    /// <summary>
    /// Laravel's <c>create($name, $kilobytes)</c>: an empty file that reports <paramref name="kilobytes"/> KiB as its
    /// size (FileFactory's sizeToReport), so size rules can be tested without allocating the bytes.
    /// </summary>
    public static IFormFile Create(string name, int kilobytes = 0, string? mimeType = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(kilobytes);
        return new ReportedSizeFormFile(name, kilobytes * 1024L, mimeType ?? StorageMimeDetector.DetectFromPath(name));
    }

    public static IFormFile CreateWithContent(string name, string content, string? mimeType = null)
        => CreateWithContent(name, Encoding.UTF8.GetBytes(content), mimeType);

    public static IFormFile CreateWithContent(string name, byte[] content, string? mimeType = null)
        => BuildFormFile(name, content, mimeType ?? StorageMimeDetector.Detect(name, content));

    /// <summary>
    /// Laravel's <c>image($name, $width, $height)</c>: a decodable image of exactly that size, encoded as the
    /// extension says (jpg/jpeg, png, gif, bmp, webp, wbmp; anything else is JPEG, as in FileFactory).
    /// </summary>
    public static IFormFile Image(string name, int width = 10, int height = 10)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        var (bytes, mime) = System.IO.Path.GetExtension(name).ToLowerInvariant() switch
        {
            ".png" => (FakeImages.Png(width, height), "image/png"),
            ".gif" => (FakeImages.Gif(width, height), "image/gif"),
            ".bmp" => (FakeImages.Bmp(width, height), "image/bmp"),
            ".webp" => (FakeImages.WebP(width, height), "image/webp"),
            ".wbmp" => (FakeImages.Wbmp(width, height), "image/vnd.wap.wbmp"),
            _ => (FakeImages.Jpeg(width, height), "image/jpeg"),
        };
        return BuildFormFile(name, bytes, mime);
    }

    /// <summary>Converts an <see cref="IFormFile"/> into a <see cref="TestFile"/> for multipart test requests.</summary>
    public static TestFile ToTestFile(this IFormFile file, string? fieldName = null)
    {
        using var ms = new MemoryStream();
        file.CopyTo(ms);
        return new TestFile(fieldName ?? file.Name, file.FileName, ms.ToArray(), file.ContentType);
    }

    private static IFormFile BuildFormFile(string fileName, byte[] content, string contentType)
    {
        var stream = new MemoryStream(content, writable: false);
        return new FormFile(stream, 0, content.LongLength, "file", fileName)
        {
            Headers = new HeaderDictionary(),
            ContentType = contentType,
        };
    }

    /// <summary>An upload whose reported length is not backed by bytes (FileFactory's sizeToReport).</summary>
    private sealed class ReportedSizeFormFile(string fileName, long length, string contentType) : IFormFile
    {
        public string ContentType { get; } = contentType;
        public string ContentDisposition => $"form-data; name=\"file\"; filename=\"{FileName}\"";
        public IHeaderDictionary Headers { get; } = new HeaderDictionary();
        public long Length { get; } = length;
        public string Name => "file";
        public string FileName { get; } = fileName;
        public Stream OpenReadStream() => new MemoryStream([], writable: false);
        public void CopyTo(Stream target)
        {
        }
        public Task CopyToAsync(Stream target, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}

/// <summary>Minimal, decodable encoders for the fake image formats (solid black, or mid-grey for JPEG); each was decoded with ImageMagick and dwebp.</summary>
internal static class FakeImages
{
    public static byte[] Png(int width, int height)
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 2; // RGB
        WriteChunk(ms, "IHDR"u8, ihdr);
        using var idat = new MemoryStream();
        using (var zlib = new ZLibStream(idat, CompressionLevel.Fastest, leaveOpen: true))
        {
            var row = new byte[1 + width * 3];
            for (var y = 0; y < height; y++)
                zlib.Write(row);
        }
        WriteChunk(ms, "IDAT"u8, idat.ToArray());
        WriteChunk(ms, "IEND"u8, []);
        return ms.ToArray();
    }

    private static void WriteChunk(Stream output, ReadOnlySpan<byte> type, byte[] data)
    {
        Span<byte> buffer = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(buffer, data.Length);
        output.Write(buffer);
        output.Write(type);
        output.Write(data);
        var crc = new Crc32();
        crc.Append(type);
        crc.Append(data);
        BinaryPrimitives.WriteUInt32BigEndian(buffer, crc.GetCurrentHashAsUInt32());
        output.Write(buffer);
    }

    /// <summary>
    /// A baseline greyscale JPEG: one quantization table, one-symbol DC and AC Huffman tables, and per 8×8 block a DC
    /// difference of 0 and an end-of-block, two bits per block.
    /// </summary>
    public static byte[] Jpeg(int width, int height)
    {
        using var ms = new MemoryStream();
        ms.Write([0xFF, 0xD8]);                                   // SOI
        ms.Write([0xFF, 0xDB, 0x00, 0x43, 0x00]);                 // DQT, table 0
        for (var i = 0; i < 64; i++)
            ms.WriteByte(1);
        ms.Write([0xFF, 0xC0, 0x00, 0x0B, 0x08,                   // SOF0, 8-bit
            (byte)(height >> 8), (byte)height, (byte)(width >> 8), (byte)width,
            0x01, 0x01, 0x11, 0x00]);                             // 1 component, 1×1 sampling, table 0
        ms.Write([0xFF, 0xC4, 0x00, 0x14, 0x00, 0x01]);           // DHT DC 0: one code of length 1
        ms.Write(new byte[15]);
        ms.WriteByte(0x00);                                       // symbol: category 0
        ms.Write([0xFF, 0xC4, 0x00, 0x14, 0x10, 0x01]);           // DHT AC 0: one code of length 1
        ms.Write(new byte[15]);
        ms.WriteByte(0x00);                                       // symbol: EOB
        ms.Write([0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00]); // SOS
        var blocks = (long)((width + 7) / 8) * ((height + 7) / 8);
        var bits = blocks * 2;                                    // "0" (DC) + "0" (EOB), all zero bits
        var bytes = bits / 8;
        for (long i = 0; i < bytes; i++)
            ms.WriteByte(0x00);
        var rest = (int)(bits % 8);
        if (rest > 0)
            ms.WriteByte((byte)(0xFF >> rest));                   // pad with 1-bits
        ms.Write([0xFF, 0xD9]);                                   // EOI
        return ms.ToArray();
    }

    /// <summary>A GIF89a with a two-colour palette; LZW codes are kept at 3 bits by clearing every two pixels.</summary>
    public static byte[] Gif(int width, int height)
    {
        using var ms = new MemoryStream();
        ms.Write("GIF89a"u8);
        void Short(int value)
        {
            ms.WriteByte((byte)value);
            ms.WriteByte((byte)(value >> 8));
        }
        Short(width);
        Short(height);
        ms.Write([0x80, 0x00, 0x00]);                            // global table of 2 colours
        ms.Write([0x00, 0x00, 0x00, 0xFF, 0xFF, 0xFF]);
        ms.WriteByte(0x2C);                                      // image descriptor
        Short(0);
        Short(0);
        Short(width);
        Short(height);
        ms.WriteByte(0x00);
        ms.WriteByte(0x02);                                      // LZW minimum code size

        var data = new List<byte>();
        int acc = 0, count = 0;
        void Code(int code)
        {
            acc |= code << count;
            count += 3;
            while (count >= 8)
            {
                data.Add((byte)acc);
                acc >>= 8;
                count -= 8;
            }
        }
        var pixels = (long)width * height;
        for (long p = 0; p < pixels; p++)
        {
            if (p % 2 == 0)
                Code(4);                                         // clear
            Code(0);
        }
        Code(5);                                                 // end of information
        if (count > 0)
            data.Add((byte)acc);
        for (var i = 0; i < data.Count; i += 255)
        {
            var n = Math.Min(255, data.Count - i);
            ms.WriteByte((byte)n);
            ms.Write(data.GetRange(i, n).ToArray());
        }
        ms.WriteByte(0x00);                                      // block terminator
        ms.WriteByte(0x3B);                                      // trailer
        return ms.ToArray();
    }

    /// <summary>A 24-bit bottom-up BMP with 4-byte row padding.</summary>
    public static byte[] Bmp(int width, int height)
    {
        var stride = (width * 3 + 3) & ~3;
        var pixelBytes = stride * height;
        var bytes = new byte[54 + pixelBytes];
        "BM"u8.CopyTo(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(2), bytes.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(10), 54);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(14), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(18), width);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(22), height);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(26), 1);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(28), 24);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(34), pixelBytes);
        return bytes;
    }

    /// <summary>
    /// A lossless WebP (VP8L) whose five prefix codes each have a single symbol, so every pixel takes zero bits:
    /// opaque black.
    /// </summary>
    public static byte[] WebP(int width, int height)
    {
        if (width > 16384 || height > 16384)
            throw new ArgumentOutOfRangeException(nameof(width), "WebP images are at most 16384 pixels per side.");
        var bits = new List<bool>();
        void Bits(uint value, int count)
        {
            for (var i = 0; i < count; i++)
                bits.Add(((value >> i) & 1) != 0);
        }
        Bits((uint)(width - 1), 14);
        Bits((uint)(height - 1), 14);
        Bits(0, 1);    // alpha hint
        Bits(0, 3);    // version
        Bits(0, 1);    // no transform
        Bits(0, 1);    // no colour cache
        Bits(0, 1);    // no meta prefix codes
        for (var code = 0; code < 5; code++)
        {
            Bits(1, 1); // simple code
            Bits(0, 1); // one symbol
            if (code == 3)
            {
                Bits(1, 1);     // 8-bit symbol
                Bits(255, 8);   // alpha 255
            }
            else
            {
                Bits(0, 1);     // 1-bit symbol
                Bits(0, 1);     // symbol 0
            }
        }
        var payload = new byte[1 + (bits.Count + 7) / 8];
        payload[0] = 0x2F;
        for (var i = 0; i < bits.Count; i++)
        {
            if (bits[i])
                payload[1 + i / 8] |= (byte)(1 << (i % 8));
        }
        var padded = payload.Length + (payload.Length & 1);
        var file = new byte[20 + padded];
        "RIFF"u8.CopyTo(file);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(4), file.Length - 8);
        "WEBP"u8.CopyTo(file.AsSpan(8));
        "VP8L"u8.CopyTo(file.AsSpan(12));
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(16), payload.Length);
        payload.CopyTo(file.AsSpan(20));
        return file;
    }

    /// <summary>A WBMP (type 0): multi-byte width and height, then one bit per pixel, rows padded to bytes.</summary>
    public static byte[] Wbmp(int width, int height)
    {
        using var ms = new MemoryStream();
        ms.Write([0x00, 0x00]);
        foreach (var value in new[] { width, height })
        {
            var groups = new List<byte>();
            var v = value;
            do
            {
                groups.Insert(0, (byte)(v & 0x7F));
                v >>= 7;
            } while (v > 0);
            for (var i = 0; i < groups.Count - 1; i++)
                groups[i] |= 0x80;
            ms.Write(groups.ToArray());
        }
        ms.Write(new byte[(width + 7) / 8 * height]);
        return ms.ToArray();
    }
}
