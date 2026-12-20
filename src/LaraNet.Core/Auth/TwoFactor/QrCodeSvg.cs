using System.Globalization;
using System.Text;

namespace LaraNet.Core.Auth.TwoFactor;

/// <summary>
/// Self-contained, reflection-free, Native AOT-safe pure-C# QR Code generator (ISO/IEC 18004,
/// Byte mode, Error Correction Level M, versions 1–10, up to 213 UTF-8 bytes — comfortably holds
/// <c>otpauth://totp/...</c> URIs). Renders a compact inline <c>&lt;svg&gt;</c> using a single
/// compound path with a 4-module quiet zone.
/// </summary>
public static class QrCodeSvg
{
    // Version 1..10 specs for EC Level M: (TotalDataCodewords, EcCodewordsPerBlock, Group1Blocks, Group1DataCw, Group2Blocks, Group2DataCw)
    // Source: ISO/IEC 18004 Table 9.
    private static readonly (int DataCw, int EcPerBlock, int G1Blocks, int G1Data, int G2Blocks, int G2Data)[] SpecsM =
    [
        (0, 0, 0, 0, 0, 0),       // unused index 0
        (16, 10, 1, 16, 0, 0),    // V1 (21x21)
        (28, 16, 1, 28, 0, 0),    // V2 (25x25)
        (44, 26, 1, 44, 0, 0),    // V3 (29x29)
        (64, 18, 2, 32, 0, 0),    // V4 (33x33)
        (86, 24, 2, 43, 0, 0),    // V5 (37x37)
        (108, 16, 4, 27, 0, 0),   // V6 (41x41)
        (124, 18, 4, 31, 0, 0),   // V7 (45x45)
        (154, 22, 2, 38, 2, 39),  // V8 (49x49)
        (182, 22, 3, 36, 2, 37),  // V9 (53x53)
        (216, 26, 4, 43, 1, 44),  // V10 (57x57)
    ];

    // Alignment pattern center coordinates for versions 1..10 (ISO/IEC 18004 Table E.1).
    private static readonly int[][] AlignmentCoords =
    [
        [],
        [],
        [6, 18],
        [6, 22],
        [6, 26],
        [6, 30],
        [6, 34],
        [6, 22, 38],
        [6, 24, 42],
        [6, 26, 46],
        [6, 28, 50],
    ];

    // Precomputed 15-bit format info values for EC Level M (00) and masks 0..7, BCH(15,5) + XOR 0x5412.
    private static readonly int[] FormatBitsM =
    [
        0x5412, 0x5125, 0x5E7C, 0x5B4B, 0x45F9, 0x40CE, 0x4F97, 0x4AA0,
    ];

    // Precomputed 18-bit version info values for versions 7..10 (ISO/IEC 18004 Table D.1).
    private static readonly int[] VersionBits =
    [
        0, 0, 0, 0, 0, 0, 0,
        0x07C94, 0x085BC, 0x09A99, 0x0A4D3,
    ];

    /// <summary>Encodes <paramref name="content"/> as an inline SVG QR code (EC level M, quiet zone 4).</summary>
    public static string Render(string content, int size = 192, int quietZone = 4)
    {
        ArgumentException.ThrowIfNullOrEmpty(content);
        if (quietZone < 0)
            throw new ArgumentOutOfRangeException(nameof(quietZone));
        var matrix = EncodeMatrix(content);
        var count = matrix.GetLength(0);
        var total = count + quietZone * 2;

        var sb = new StringBuilder(count * count * 4);
        sb.Append($"<svg xmlns=\"http://www.w3.org/2000/svg\" version=\"1.1\" width=\"{size.ToString(CultureInfo.InvariantCulture)}\" height=\"{size.ToString(CultureInfo.InvariantCulture)}\" viewBox=\"0 0 {total.ToString(CultureInfo.InvariantCulture)} {total.ToString(CultureInfo.InvariantCulture)}\" shape-rendering=\"crispEdges\">");
        sb.Append($"<rect width=\"100%\" height=\"100%\" fill=\"#ffffff\"/>");
        sb.Append("<path fill=\"#000000\" d=\"");
        for (var y = 0; y < count; y++)
        {
            var runStart = -1;
            for (var x = 0; x <= count; x++)
            {
                var dark = x < count && matrix[y, x];
                if (dark && runStart < 0)
                {
                    runStart = x;
                }
                else if (!dark && runStart >= 0)
                {
                    var len = x - runStart;
                    sb.Append('M')
                      .Append((runStart + quietZone).ToString(CultureInfo.InvariantCulture))
                      .Append(',')
                      .Append((y + quietZone).ToString(CultureInfo.InvariantCulture))
                      .Append('h')
                      .Append(len.ToString(CultureInfo.InvariantCulture))
                      .Append("v1h-")
                      .Append(len.ToString(CultureInfo.InvariantCulture))
                      .Append('z');
                    runStart = -1;
                }
            }
        }
        sb.Append("\"/></svg>");
        return sb.ToString();
    }

    /// <summary>Encodes <paramref name="content"/> into a square boolean module matrix (<see langword="true"/> = dark).</summary>
    public static bool[,] EncodeMatrix(string content)
    {
        var data = Encoding.UTF8.GetBytes(content);
        var needsUtf8Eci = ContainsNonAscii(data);
        var version = ChooseVersion(data.Length, needsUtf8Eci);
        var spec = SpecsM[version];
        var size = 17 + version * 4;

        var dataCodewords = BuildDataCodewords(data, version, spec.DataCw, needsUtf8Eci);
        var finalCodewords = InterleaveWithEc(dataCodewords, spec);

        // Build base matrix with function patterns.
        var isFunction = new bool[size, size];
        var baseModules = new bool[size, size];
        PlaceFunctionPatterns(baseModules, isFunction, version, size);
        PlaceCodewords(baseModules, isFunction, finalCodewords, size);

        // Choose mask with lowest penalty score (ISO/IEC 18004 §7.8.3).
        bool[,]? best = null;
        var bestScore = int.MaxValue;
        for (var mask = 0; mask < 8; mask++)
        {
            var candidate = (bool[,])baseModules.Clone();
            ApplyMask(candidate, isFunction, mask, size);
            PlaceFormatInfo(candidate, mask, size);
            var score = ComputePenalty(candidate, size);
            if (score < bestScore)
            {
                bestScore = score;
                best = candidate;
            }
        }
        return best!;
    }

    private static bool ContainsNonAscii(byte[] data)
    {
        foreach (var b in data)
        {
            if (b >= 0x80)
                return true;
        }
        return false;
    }

    private static int ChooseVersion(int byteLength, bool needsUtf8Eci)
    {
        var eciBits = needsUtf8Eci ? 12 : 0; // ECI mode (4 bits) + UTF-8 assignment 26 (8 bits)
        for (var v = 1; v <= 10; v++)
        {
            // Optional ECI header + Byte mode indicator (4 bits) + char count (8 bits for V1-9, 16 bits for V10).
            var countBits = v <= 9 ? 8 : 16;
            var totalBits = eciBits + 4 + countBits + byteLength * 8;
            if (totalBits <= SpecsM[v].DataCw * 8)
                return v;
        }
        var maxBytes = needsUtf8Eci ? 212 : 213;
        throw new ArgumentException($"QR content too long ({byteLength} bytes). Maximum supported length is {maxBytes} bytes (Version 10-M).", nameof(byteLength));
    }

    private static byte[] BuildDataCodewords(byte[] data, int version, int totalDataCw, bool needsUtf8Eci)
    {
        var bits = new List<bool>(totalDataCw * 8);
        if (needsUtf8Eci)
        {
            AppendBits(bits, 0b0111, 4); // ECI mode indicator
            AppendBits(bits, 26, 8);     // ECI assignment 26 = UTF-8 (ISO/IEC 18004)
        }
        AppendBits(bits, 0b0100, 4); // Byte mode indicator
        AppendBits(bits, data.Length, version <= 9 ? 8 : 16);
        foreach (var b in data)
            AppendBits(bits, b, 8);

        // Terminator (up to 4 zero bits)
        var maxBits = totalDataCw * 8;
        var terminator = Math.Min(4, maxBits - bits.Count);
        AppendBits(bits, 0, terminator);

        // Pad to byte boundary
        while (bits.Count % 8 != 0)
            bits.Add(false);

        var result = new byte[totalDataCw];
        var cwIndex = 0;
        for (var i = 0; i < bits.Count; i += 8)
        {
            byte val = 0;
            for (var j = 0; j < 8; j++)
                val = (byte)((val << 1) | (bits[i + j] ? 1 : 0));
            result[cwIndex++] = val;
        }

        // Pad bytes alternating 0xEC, 0x11
        var pad = true;
        while (cwIndex < totalDataCw)
        {
            result[cwIndex++] = pad ? (byte)0xEC : (byte)0x11;
            pad = !pad;
        }
        return result;
    }

    private static void AppendBits(List<bool> bits, int value, int count)
    {
        for (var i = count - 1; i >= 0; i--)
            bits.Add(((value >> i) & 1) != 0);
    }

    private static byte[] InterleaveWithEc(byte[] dataCw, (int DataCw, int EcPerBlock, int G1Blocks, int G1Data, int G2Blocks, int G2Data) spec)
    {
        var totalBlocks = spec.G1Blocks + spec.G2Blocks;
        var dataBlocks = new byte[totalBlocks][];
        var ecBlocks = new byte[totalBlocks][];
        var gen = RsComputeDivisor(spec.EcPerBlock);

        var offset = 0;
        for (var b = 0; b < totalBlocks; b++)
        {
            var len = b < spec.G1Blocks ? spec.G1Data : spec.G2Data;
            var block = new byte[len];
            Array.Copy(dataCw, offset, block, 0, len);
            offset += len;
            dataBlocks[b] = block;
            ecBlocks[b] = RsComputeRemainder(block, gen);
        }

        var output = new List<byte>(spec.DataCw + totalBlocks * spec.EcPerBlock);
        var maxDataLen = Math.Max(spec.G1Data, spec.G2Data);
        for (var i = 0; i < maxDataLen; i++)
        {
            for (var b = 0; b < totalBlocks; b++)
            {
                if (i < dataBlocks[b].Length)
                    output.Add(dataBlocks[b][i]);
            }
        }
        for (var i = 0; i < spec.EcPerBlock; i++)
        {
            for (var b = 0; b < totalBlocks; b++)
                output.Add(ecBlocks[b][i]);
        }
        return output.ToArray();
    }

    private static void PlaceFunctionPatterns(bool[,] modules, bool[,] isFunc, int version, int size)
    {
        // Timing patterns
        for (var i = 0; i < size; i++)
        {
            SetFunc(modules, isFunc, 6, i, i % 2 == 0);
            SetFunc(modules, isFunc, i, 6, i % 2 == 0);
        }

        // Finder patterns + separators
        DrawFinder(modules, isFunc, 3, 3, size);
        DrawFinder(modules, isFunc, size - 4, 3, size);
        DrawFinder(modules, isFunc, 3, size - 4, size);

        // Alignment patterns
        var coords = AlignmentCoords[version];
        foreach (var cy in coords)
        {
            foreach (var cx in coords)
            {
                if ((cx == 6 && cy == 6) || (cx == 6 && cy == coords[^1]) || (cx == coords[^1] && cy == 6))
                    continue;
                for (var dy = -2; dy <= 2; dy++)
                {
                    for (var dx = -2; dx <= 2; dx++)
                        SetFunc(modules, isFunc, cx + dx, cy + dy, Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1);
                }
            }
        }

        // Reserve format info strips (dummy values overwritten per mask)
        for (var i = 0; i <= 5; i++)
        {
            SetFunc(modules, isFunc, 8, i, false);
            SetFunc(modules, isFunc, i, 8, false);
        }
        SetFunc(modules, isFunc, 8, 7, false);
        SetFunc(modules, isFunc, 8, 8, false);
        SetFunc(modules, isFunc, 7, 8, false);
        for (var i = 0; i < 8; i++)
        {
            SetFunc(modules, isFunc, size - 1 - i, 8, false);
            SetFunc(modules, isFunc, 8, size - 1 - i, false);
        }

        // Dark module
        SetFunc(modules, isFunc, 8, size - 8, true);

        // Version info (versions >= 7)
        if (version >= 7)
        {
            var vBits = VersionBits[version];
            for (var i = 0; i < 18; i++)
            {
                var bit = ((vBits >> i) & 1) != 0;
                var a = size - 11 + i % 3;
                var b = i / 3;
                SetFunc(modules, isFunc, a, b, bit);
                SetFunc(modules, isFunc, b, a, bit);
            }
        }
    }

    private static void DrawFinder(bool[,] modules, bool[,] isFunc, int cx, int cy, int size)
    {
        for (var dy = -4; dy <= 4; dy++)
        {
            for (var dx = -4; dx <= 4; dx++)
            {
                var x = cx + dx;
                var y = cy + dy;
                if (x < 0 || x >= size || y < 0 || y >= size)
                    continue;
                var dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                SetFunc(modules, isFunc, x, y, dist != 2 && dist != 4);
            }
        }
    }

    private static void SetFunc(bool[,] modules, bool[,] isFunc, int x, int y, bool dark)
    {
        modules[y, x] = dark;
        isFunc[y, x] = true;
    }

    private static void PlaceCodewords(bool[,] modules, bool[,] isFunc, byte[] data, int size)
    {
        var bitIndex = 0;
        var totalBits = data.Length * 8;
        for (var right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6)
                right = 5;
            for (var vert = 0; vert < size; vert++)
            {
                for (var j = 0; j < 2; j++)
                {
                    var x = right - j;
                    var upward = ((right + 1) & 2) == 0;
                    var y = upward ? size - 1 - vert : vert;
                    if (!isFunc[y, x] && bitIndex < totalBits)
                    {
                        modules[y, x] = ((data[bitIndex >> 3] >> (7 - (bitIndex & 7))) & 1) != 0;
                        bitIndex++;
                    }
                }
            }
        }
    }

    private static void ApplyMask(bool[,] modules, bool[,] isFunc, int mask, int size)
    {
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                if (isFunc[y, x])
                    continue;
                var invert = mask switch
                {
                    0 => (x + y) % 2 == 0,
                    1 => y % 2 == 0,
                    2 => x % 3 == 0,
                    3 => (x + y) % 3 == 0,
                    4 => (x / 3 + y / 2) % 2 == 0,
                    5 => (x * y) % 2 + (x * y) % 3 == 0,
                    6 => ((x * y) % 2 + (x * y) % 3) % 2 == 0,
                    7 => ((x + y) % 2 + (x * y) % 3) % 2 == 0,
                    _ => false,
                };
                if (invert)
                    modules[y, x] = !modules[y, x];
            }
        }
    }

    private static void PlaceFormatInfo(bool[,] modules, int mask, int size)
    {
        var bits = FormatBitsM[mask];

        // First copy (around top-left finder)
        for (var i = 0; i <= 5; i++)
            modules[i, 8] = GetBit(bits, i);
        modules[7, 8] = GetBit(bits, 6);
        modules[8, 8] = GetBit(bits, 7);
        modules[8, 7] = GetBit(bits, 8);
        for (var i = 9; i < 15; i++)
            modules[8, 14 - i] = GetBit(bits, i);

        // Second copy (top-right and bottom-left)
        for (var i = 0; i < 8; i++)
            modules[8, size - 1 - i] = GetBit(bits, i);
        for (var i = 8; i < 15; i++)
            modules[size - 15 + i, 8] = GetBit(bits, i);
        modules[size - 8, 8] = true;
    }

    private static bool GetBit(int value, int index) => ((value >> index) & 1) != 0;

    private static int ComputePenalty(bool[,] m, int size)
    {
        var penalty = 0;

        // N1: adjacent same-color modules in row/col
        for (var y = 0; y < size; y++)
        {
            var run = 1;
            for (var x = 1; x < size; x++)
            {
                if (m[y, x] == m[y, x - 1])
                {
                    run++;
                    if (run == 5) penalty += 3;
                    else if (run > 5) penalty += 1;
                }
                else
                {
                    run = 1;
                }
            }
        }
        for (var x = 0; x < size; x++)
        {
            var run = 1;
            for (var y = 1; y < size; y++)
            {
                if (m[y, x] == m[y - 1, x])
                {
                    run++;
                    if (run == 5) penalty += 3;
                    else if (run > 5) penalty += 1;
                }
                else
                {
                    run = 1;
                }
            }
        }

        // N2: 2x2 blocks of same color
        for (var y = 0; y < size - 1; y++)
        {
            for (var x = 0; x < size - 1; x++)
            {
                var c = m[y, x];
                if (c == m[y, x + 1] && c == m[y + 1, x] && c == m[y + 1, x + 1])
                    penalty += 3;
            }
        }

        // N4: dark module ratio deviation from 50%
        var dark = 0;
        for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
                if (m[y, x]) dark++;
        var total = size * size;
        var k = Math.Abs(dark * 20 - total * 10) / total;
        penalty += k * 10;

        return penalty;
    }

    // Reed-Solomon over GF(256) with primitive polynomial 0x11D.
    private static byte[] RsComputeDivisor(int degree)
    {
        var result = new byte[degree];
        result[degree - 1] = 1;
        byte root = 1;
        for (var i = 0; i < degree; i++)
        {
            for (var j = 0; j < degree; j++)
            {
                result[j] = RsMultiply(result[j], root);
                if (j + 1 < degree)
                    result[j] ^= result[j + 1];
            }
            root = RsMultiply(root, 0x02);
        }
        return result;
    }

    private static byte[] RsComputeRemainder(byte[] data, byte[] divisor)
    {
        var result = new byte[divisor.Length];
        foreach (var b in data)
        {
            var factor = (byte)(b ^ result[0]);
            Array.Copy(result, 1, result, 0, result.Length - 1);
            result[^1] = 0;
            for (var i = 0; i < divisor.Length; i++)
                result[i] ^= RsMultiply(divisor[i], factor);
        }
        return result;
    }

    private static byte RsMultiply(byte x, byte y)
    {
        var z = 0;
        for (var i = 7; i >= 0; i--)
        {
            z = (z << 1) ^ ((z >> 7) * 0x11D);
            z ^= ((y >> i) & 1) * x;
        }
        return (byte)z;
    }
}
