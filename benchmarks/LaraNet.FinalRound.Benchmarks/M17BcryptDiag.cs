using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using LaraNet.Core.Hashing;

namespace LaraNet.FinalRound.Benchmarks;

/// <summary>
/// Diagnostic microbenchmark isolating why LaraNet's managed bcrypt cost 12 is ~1.24-1.25x PHP 8.4's C
/// crypt_blowfish on Linux x64 (~165 ms vs ~133 ms). Compares LaraNet's Bcrypt.Hash against:
///   (a) identical rolled uint[] Blowfish loop (reproducing Bcrypt.cs),
///   (b) rolled loop using ref uint / Unsafe.Add (eliminates 4 S-box + 2 P-array bounds checks per round),
///   (c) unrolled 16-round loop using ref uint / Unsafe.Add (matching crypt_blowfish's BF_ENCRYPT macro).
/// </summary>
public static class M17BcryptDiag
{
    private const int Cost = 12;
    private const int Rounds = 16;

    public static int Run()
    {
        var password = Encoding.UTF8.GetBytes("correct horse battery staple");
        var setting = "$2y$12$4AH80uLDTldQUUHyQF8mGul";
        var fullSetting = Bcrypt.Hash(password, setting + "0000000000000000000000000000000")!;

        Console.WriteLine($"# M17 bcrypt cost 12 factor-isolation diagnostic | {DateTimeOffset.UtcNow:O}");
        Console.WriteLine($"# Reference hash prefix: {fullSetting[..30]}");

        Time("1. LaraNet Bcrypt.Hash (current)", () =>
        {
            var h = Bcrypt.Hash(password, fullSetting)!;
            return (uint)h[59];
        });

        Time("2. Rolled uint[] loop (bounds-checked, reproduces Bcrypt.cs)", RunRolledArray);
        Time("3. Rolled ref uint / Unsafe.Add (no bounds checks)", RunRolledUnsafe);
        Time("4. Unrolled 16 rounds + ref uint / Unsafe.Add (BF_ENCRYPT style)", RunUnrolledUnsafe);
        Time("5. Unrolled 16 rounds + stackalloc + ref uint (BF_ENCRYPT + stack)", RunUnrolledStack);
        Time("6. Single-base ctx + byte casts + early P-XOR (crypt_blowfish schedule)", RunCryptBlowfishSchedule);

        return 0;
    }

    private static void Time(string label, Func<uint> action)
    {
        // 2 warmup + 10 measured iterations
        uint sink = 0;
        for (var i = 0; i < 2; i++) sink ^= action();
        var times = new double[10];
        for (var i = 0; i < times.Length; i++)
        {
            var sw = Stopwatch.StartNew();
            sink ^= action();
            sw.Stop();
            times[i] = sw.Elapsed.TotalMilliseconds;
        }
        Array.Sort(times);
        var median = (times[4] + times[5]) / 2.0;
        Console.WriteLine($"| {label} | median {median:F2} ms (min {times[0]:F2}, max {times[^1]:F2}) | sink={sink:X8} |");
    }

    private static void InitState(Span<uint> p, Span<uint> s, Span<uint> expanded, Span<uint> salt)
    {
        for (var i = 0; i < p.Length; i++) { p[i] = (uint)(0x243F6A88u + i * 0x9E3779B9u); expanded[i] = (uint)(0x636F7272u ^ (i * 0x10001u)); }
        for (var i = 0; i < s.Length; i++) s[i] = (uint)(0xD1310BA6u + i * 0x85EBCA6Bu);
        salt[0] = 0x11223344u; salt[1] = 0x55667788u; salt[2] = 0x99AABBCCu; salt[3] = 0xDDEEFF00u;
    }

    private static uint RunRolledArray()
    {
        var p = new uint[Rounds + 2];
        var s = new uint[4 * 256];
        Span<uint> expanded = stackalloc uint[Rounds + 2];
        Span<uint> salt = stackalloc uint[4];
        InitState(p, s, expanded, salt);

        var count = 1L << Cost;
        do
        {
            for (var i = 0; i < Rounds + 2; i++) p[i] ^= expanded[i];
            ExpandRolledArray(p, s);
            for (var i = 0; i < Rounds; i += 4) { p[i] ^= salt[0]; p[i + 1] ^= salt[1]; p[i + 2] ^= salt[2]; p[i + 3] ^= salt[3]; }
            p[16] ^= salt[0]; p[17] ^= salt[1];
            ExpandRolledArray(p, s);
        } while (--count != 0);
        return p[0] ^ s[0];
    }

    private static void ExpandRolledArray(uint[] p, uint[] s)
    {
        uint l = 0, r = 0;
        for (var i = 0; i < Rounds + 2; i += 2) { EncryptRolledArray(p, s, ref l, ref r); p[i] = l; p[i + 1] = r; }
        for (var i = 0; i < s.Length; i += 2) { EncryptRolledArray(p, s, ref l, ref r); s[i] = l; s[i + 1] = r; }
    }

    private static void EncryptRolledArray(uint[] p, uint[] s, ref uint left, ref uint right)
    {
        var l = left ^ p[0];
        var r = right;
        for (var i = 1; i <= Rounds; i += 2)
        {
            r ^= (((s[l >> 24] + s[256 + ((l >> 16) & 0xFF)]) ^ s[512 + ((l >> 8) & 0xFF)]) + s[768 + (l & 0xFF)]) ^ p[i];
            l ^= (((s[r >> 24] + s[256 + ((r >> 16) & 0xFF)]) ^ s[512 + ((r >> 8) & 0xFF)]) + s[768 + (r & 0xFF)]) ^ p[i + 1];
        }
        left = r ^ p[Rounds + 1];
        right = l;
    }

    private static uint RunRolledUnsafe()
    {
        var p = new uint[Rounds + 2];
        var s = new uint[4 * 256];
        Span<uint> expanded = stackalloc uint[Rounds + 2];
        Span<uint> salt = stackalloc uint[4];
        InitState(p, s, expanded, salt);

        ref var pr = ref MemoryMarshal.GetArrayDataReference(p);
        ref var sr = ref MemoryMarshal.GetArrayDataReference(s);
        var count = 1L << Cost;
        do
        {
            for (var i = 0; i < Rounds + 2; i++) Unsafe.Add(ref pr, i) ^= expanded[i];
            ExpandRolledUnsafe(ref pr, ref sr);
            for (var i = 0; i < Rounds; i += 4)
            {
                Unsafe.Add(ref pr, i) ^= salt[0];
                Unsafe.Add(ref pr, i + 1) ^= salt[1];
                Unsafe.Add(ref pr, i + 2) ^= salt[2];
                Unsafe.Add(ref pr, i + 3) ^= salt[3];
            }
            Unsafe.Add(ref pr, 16) ^= salt[0]; Unsafe.Add(ref pr, 17) ^= salt[1];
            ExpandRolledUnsafe(ref pr, ref sr);
        } while (--count != 0);
        return p[0] ^ s[0];
    }

    private static void ExpandRolledUnsafe(ref uint p, ref uint s)
    {
        uint l = 0, r = 0;
        for (var i = 0; i < Rounds + 2; i += 2) { EncryptRolledUnsafe(ref p, ref s, ref l, ref r); Unsafe.Add(ref p, i) = l; Unsafe.Add(ref p, i + 1) = r; }
        for (var i = 0; i < 1024; i += 2) { EncryptRolledUnsafe(ref p, ref s, ref l, ref r); Unsafe.Add(ref s, i) = l; Unsafe.Add(ref s, i + 1) = r; }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint FUnsafe(ref uint s, uint x)
        => ((Unsafe.Add(ref s, (nint)(x >> 24))
             + Unsafe.Add(ref s, (nint)(256 + ((x >> 16) & 0xFF))))
            ^ Unsafe.Add(ref s, (nint)(512 + ((x >> 8) & 0xFF))))
           + Unsafe.Add(ref s, (nint)(768 + (x & 0xFF)));

    private static void EncryptRolledUnsafe(ref uint p, ref uint s, ref uint left, ref uint right)
    {
        var l = left ^ p;
        var r = right;
        for (var i = 1; i <= Rounds; i += 2)
        {
            r ^= FUnsafe(ref s, l) ^ Unsafe.Add(ref p, i);
            l ^= FUnsafe(ref s, r) ^ Unsafe.Add(ref p, i + 1);
        }
        left = r ^ Unsafe.Add(ref p, Rounds + 1);
        right = l;
    }

    private static uint RunUnrolledUnsafe()
    {
        var p = new uint[Rounds + 2];
        var s = new uint[4 * 256];
        Span<uint> expanded = stackalloc uint[Rounds + 2];
        Span<uint> salt = stackalloc uint[4];
        InitState(p, s, expanded, salt);

        ref var pr = ref MemoryMarshal.GetArrayDataReference(p);
        ref var sr = ref MemoryMarshal.GetArrayDataReference(s);
        var count = 1L << Cost;
        do
        {
            for (var i = 0; i < Rounds + 2; i++) Unsafe.Add(ref pr, i) ^= expanded[i];
            ExpandUnrolledUnsafe(ref pr, ref sr);
            for (var i = 0; i < Rounds; i += 4)
            {
                Unsafe.Add(ref pr, i) ^= salt[0];
                Unsafe.Add(ref pr, i + 1) ^= salt[1];
                Unsafe.Add(ref pr, i + 2) ^= salt[2];
                Unsafe.Add(ref pr, i + 3) ^= salt[3];
            }
            Unsafe.Add(ref pr, 16) ^= salt[0]; Unsafe.Add(ref pr, 17) ^= salt[1];
            ExpandUnrolledUnsafe(ref pr, ref sr);
        } while (--count != 0);
        return p[0] ^ s[0];
    }

    private static uint RunUnrolledStack()
    {
        Span<uint> p = stackalloc uint[Rounds + 2];
        Span<uint> s = stackalloc uint[4 * 256];
        Span<uint> expanded = stackalloc uint[Rounds + 2];
        Span<uint> salt = stackalloc uint[4];
        InitState(p, s, expanded, salt);

        ref var pr = ref MemoryMarshal.GetReference(p);
        ref var sr = ref MemoryMarshal.GetReference(s);
        var count = 1L << Cost;
        do
        {
            for (var i = 0; i < Rounds + 2; i++) Unsafe.Add(ref pr, i) ^= expanded[i];
            ExpandUnrolledUnsafe(ref pr, ref sr);
            for (var i = 0; i < Rounds; i += 4)
            {
                Unsafe.Add(ref pr, i) ^= salt[0];
                Unsafe.Add(ref pr, i + 1) ^= salt[1];
                Unsafe.Add(ref pr, i + 2) ^= salt[2];
                Unsafe.Add(ref pr, i + 3) ^= salt[3];
            }
            Unsafe.Add(ref pr, 16) ^= salt[0]; Unsafe.Add(ref pr, 17) ^= salt[1];
            ExpandUnrolledUnsafe(ref pr, ref sr);
        } while (--count != 0);
        return p[0] ^ s[0];
    }

    private static void ExpandUnrolledUnsafe(ref uint p, ref uint s)
    {
        uint l = 0, r = 0;
        for (var i = 0; i < Rounds + 2; i += 2) { EncryptUnrolledUnsafe(ref p, ref s, ref l, ref r); Unsafe.Add(ref p, i) = l; Unsafe.Add(ref p, i + 1) = r; }
        for (var i = 0; i < 1024; i += 2) { EncryptUnrolledUnsafe(ref p, ref s, ref l, ref r); Unsafe.Add(ref s, i) = l; Unsafe.Add(ref s, i + 1) = r; }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EncryptUnrolledUnsafe(ref uint p, ref uint s, ref uint left, ref uint right)
    {
        ref var s1 = ref Unsafe.Add(ref s, 256);
        ref var s2 = ref Unsafe.Add(ref s, 512);
        ref var s3 = ref Unsafe.Add(ref s, 768);
        var l = left ^ p;
        var r = right;
        r ^= (((Unsafe.Add(ref s, (nint)(l >> 24)) + Unsafe.Add(ref s1, (nint)((l >> 16) & 0xFF))) ^ Unsafe.Add(ref s2, (nint)((l >> 8) & 0xFF))) + Unsafe.Add(ref s3, (nint)(l & 0xFF))) ^ Unsafe.Add(ref p, 1);
        l ^= (((Unsafe.Add(ref s, (nint)(r >> 24)) + Unsafe.Add(ref s1, (nint)((r >> 16) & 0xFF))) ^ Unsafe.Add(ref s2, (nint)((r >> 8) & 0xFF))) + Unsafe.Add(ref s3, (nint)(r & 0xFF))) ^ Unsafe.Add(ref p, 2);
        r ^= (((Unsafe.Add(ref s, (nint)(l >> 24)) + Unsafe.Add(ref s1, (nint)((l >> 16) & 0xFF))) ^ Unsafe.Add(ref s2, (nint)((l >> 8) & 0xFF))) + Unsafe.Add(ref s3, (nint)(l & 0xFF))) ^ Unsafe.Add(ref p, 3);
        l ^= (((Unsafe.Add(ref s, (nint)(r >> 24)) + Unsafe.Add(ref s1, (nint)((r >> 16) & 0xFF))) ^ Unsafe.Add(ref s2, (nint)((r >> 8) & 0xFF))) + Unsafe.Add(ref s3, (nint)(r & 0xFF))) ^ Unsafe.Add(ref p, 4);
        r ^= (((Unsafe.Add(ref s, (nint)(l >> 24)) + Unsafe.Add(ref s1, (nint)((l >> 16) & 0xFF))) ^ Unsafe.Add(ref s2, (nint)((l >> 8) & 0xFF))) + Unsafe.Add(ref s3, (nint)(l & 0xFF))) ^ Unsafe.Add(ref p, 5);
        l ^= (((Unsafe.Add(ref s, (nint)(r >> 24)) + Unsafe.Add(ref s1, (nint)((r >> 16) & 0xFF))) ^ Unsafe.Add(ref s2, (nint)((r >> 8) & 0xFF))) + Unsafe.Add(ref s3, (nint)(r & 0xFF))) ^ Unsafe.Add(ref p, 6);
        r ^= (((Unsafe.Add(ref s, (nint)(l >> 24)) + Unsafe.Add(ref s1, (nint)((l >> 16) & 0xFF))) ^ Unsafe.Add(ref s2, (nint)((l >> 8) & 0xFF))) + Unsafe.Add(ref s3, (nint)(l & 0xFF))) ^ Unsafe.Add(ref p, 7);
        l ^= (((Unsafe.Add(ref s, (nint)(r >> 24)) + Unsafe.Add(ref s1, (nint)((r >> 16) & 0xFF))) ^ Unsafe.Add(ref s2, (nint)((r >> 8) & 0xFF))) + Unsafe.Add(ref s3, (nint)(r & 0xFF))) ^ Unsafe.Add(ref p, 8);
        r ^= (((Unsafe.Add(ref s, (nint)(l >> 24)) + Unsafe.Add(ref s1, (nint)((l >> 16) & 0xFF))) ^ Unsafe.Add(ref s2, (nint)((l >> 8) & 0xFF))) + Unsafe.Add(ref s3, (nint)(l & 0xFF))) ^ Unsafe.Add(ref p, 9);
        l ^= (((Unsafe.Add(ref s, (nint)(r >> 24)) + Unsafe.Add(ref s1, (nint)((r >> 16) & 0xFF))) ^ Unsafe.Add(ref s2, (nint)((r >> 8) & 0xFF))) + Unsafe.Add(ref s3, (nint)(r & 0xFF))) ^ Unsafe.Add(ref p, 10);
        r ^= (((Unsafe.Add(ref s, (nint)(l >> 24)) + Unsafe.Add(ref s1, (nint)((l >> 16) & 0xFF))) ^ Unsafe.Add(ref s2, (nint)((l >> 8) & 0xFF))) + Unsafe.Add(ref s3, (nint)(l & 0xFF))) ^ Unsafe.Add(ref p, 11);
        l ^= (((Unsafe.Add(ref s, (nint)(r >> 24)) + Unsafe.Add(ref s1, (nint)((r >> 16) & 0xFF))) ^ Unsafe.Add(ref s2, (nint)((r >> 8) & 0xFF))) + Unsafe.Add(ref s3, (nint)(r & 0xFF))) ^ Unsafe.Add(ref p, 12);
        r ^= (((Unsafe.Add(ref s, (nint)(l >> 24)) + Unsafe.Add(ref s1, (nint)((l >> 16) & 0xFF))) ^ Unsafe.Add(ref s2, (nint)((l >> 8) & 0xFF))) + Unsafe.Add(ref s3, (nint)(l & 0xFF))) ^ Unsafe.Add(ref p, 13);
        l ^= (((Unsafe.Add(ref s, (nint)(r >> 24)) + Unsafe.Add(ref s1, (nint)((r >> 16) & 0xFF))) ^ Unsafe.Add(ref s2, (nint)((r >> 8) & 0xFF))) + Unsafe.Add(ref s3, (nint)(r & 0xFF))) ^ Unsafe.Add(ref p, 14);
        r ^= (((Unsafe.Add(ref s, (nint)(l >> 24)) + Unsafe.Add(ref s1, (nint)((l >> 16) & 0xFF))) ^ Unsafe.Add(ref s2, (nint)((l >> 8) & 0xFF))) + Unsafe.Add(ref s3, (nint)(l & 0xFF))) ^ Unsafe.Add(ref p, 15);
        l ^= (((Unsafe.Add(ref s, (nint)(r >> 24)) + Unsafe.Add(ref s1, (nint)((r >> 16) & 0xFF))) ^ Unsafe.Add(ref s2, (nint)((r >> 8) & 0xFF))) + Unsafe.Add(ref s3, (nint)(r & 0xFF))) ^ Unsafe.Add(ref p, 16);
        left = r ^ Unsafe.Add(ref p, 17);
        right = l;
    }

    private static uint RunCryptBlowfishSchedule()
    {
        // Single contiguous buffer: [0..1023] = S (4x256), [1024..1041] = P (18) — single base register like BF_ctx
        Span<uint> ctx = stackalloc uint[1024 + 18];
        Span<uint> expanded = stackalloc uint[Rounds + 2];
        Span<uint> salt = stackalloc uint[4];
        InitState(ctx[1024..], ctx[..1024], expanded, salt);

        ref var b = ref MemoryMarshal.GetReference(ctx);
        var count = 1L << Cost;
        do
        {
            for (var i = 0; i < Rounds + 2; i++) Unsafe.Add(ref b, 1024 + i) ^= expanded[i];
            ExpandSingleBase(ref b);
            for (var i = 0; i < Rounds; i += 4)
            {
                Unsafe.Add(ref b, 1024 + i) ^= salt[0];
                Unsafe.Add(ref b, 1024 + i + 1) ^= salt[1];
                Unsafe.Add(ref b, 1024 + i + 2) ^= salt[2];
                Unsafe.Add(ref b, 1024 + i + 3) ^= salt[3];
            }
            Unsafe.Add(ref b, 1024 + 16) ^= salt[0];
            Unsafe.Add(ref b, 1024 + 17) ^= salt[1];
            ExpandSingleBase(ref b);
        } while (--count != 0);
        return ctx[1024] ^ ctx[0];
    }

    private static void ExpandSingleBase(ref uint b)
    {
        uint l = 0, r = 0;
        for (var i = 1024; i < 1024 + 18; i += 2) { EncryptSingleBase(ref b, ref l, ref r); Unsafe.Add(ref b, i) = l; Unsafe.Add(ref b, i + 1) = r; }
        for (var i = 0; i < 1024; i += 2) { EncryptSingleBase(ref b, ref l, ref r); Unsafe.Add(ref b, i) = l; Unsafe.Add(ref b, i + 1) = r; }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Round(ref uint b, uint x, ref uint target, int pIdx)
    {
        // Overlap target ^= P[pIdx] with S-box loads, matching crypt_blowfish BF_ROUND
        uint t1 = Unsafe.Add(ref b, (nint)(x >> 24));
        uint t2 = Unsafe.Add(ref b, 256 + (nint)(byte)(x >> 16));
        uint t3 = Unsafe.Add(ref b, 512 + (nint)(byte)(x >> 8));
        uint t4 = Unsafe.Add(ref b, 768 + (nint)(byte)x);
        target ^= Unsafe.Add(ref b, pIdx);
        target ^= ((t1 + t2) ^ t3) + t4;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EncryptSingleBase(ref uint b, ref uint left, ref uint right)
    {
        var l = left ^ Unsafe.Add(ref b, 1024);
        var r = right;
        Round(ref b, l, ref r, 1025); Round(ref b, r, ref l, 1026);
        Round(ref b, l, ref r, 1027); Round(ref b, r, ref l, 1028);
        Round(ref b, l, ref r, 1029); Round(ref b, r, ref l, 1030);
        Round(ref b, l, ref r, 1031); Round(ref b, r, ref l, 1032);
        Round(ref b, l, ref r, 1033); Round(ref b, r, ref l, 1034);
        Round(ref b, l, ref r, 1035); Round(ref b, r, ref l, 1036);
        Round(ref b, l, ref r, 1037); Round(ref b, r, ref l, 1038);
        Round(ref b, l, ref r, 1039); Round(ref b, r, ref l, 1040);
        left = r ^ Unsafe.Add(ref b, 1041);
        right = l;
    }
}
