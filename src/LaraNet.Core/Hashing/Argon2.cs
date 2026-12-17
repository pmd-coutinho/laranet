// Ported from the Argon2 reference implementation (P-H-C/phc-winner-argon2), CC0 1.0 or Apache License 2.0;
// Copyright 2015 Daniel Dinu, Dmitry Khovratovich, Jean-Philippe Aumasson and Samuel Neves.
// See THIRD-PARTY-NOTICES.md.
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace LaraNet.Core.Hashing;

/// <summary>The Argon2 variants (RFC 9106). The numbers are the type field of the initial hash.</summary>
public enum Argon2Type
{
    /// <summary>Data-dependent addressing; never used for passwords here, accepted for completeness.</summary>
    Argon2d = 0,

    /// <summary>Data-independent addressing (Laravel's <c>argon</c> driver, <c>PASSWORD_ARGON2I</c>).</summary>
    Argon2i = 1,

    /// <summary>The hybrid (Laravel's <c>argon2id</c> driver, <c>PASSWORD_ARGON2ID</c>).</summary>
    Argon2id = 2,
}

/// <summary>
/// The Argon2 function (RFC 9106), a port of the reference implementation (<c>core.c</c> and <c>ref.c</c>), with
/// lanes computed one after another within each slice (the result does not depend on how lanes are scheduled).
/// Versions 0x13 (19, the current one) and 0x10 (16) are supported. <see cref="Argon2Hasher"/> adds PHP's
/// <c>$argon2id$v=19$m=...,t=...,p=...$salt$hash</c> encoding.
/// </summary>
public static class Argon2
{
    /// <summary>Version 1.3, written <c>v=19</c>.</summary>
    public const int Version13 = 0x13;

    /// <summary>Version 1.0, written <c>v=16</c> or left out of the encoded hash.</summary>
    public const int Version10 = 0x10;

    private const int SyncPoints = 4;
    private const int BlockWords = 128;
    private const int BlockBytes = 1024;

    /// <summary>
    /// Computes an Argon2 tag. <paramref name="memoryKiB"/> is the memory cost in KiB (1 KiB blocks),
    /// <paramref name="iterations"/> the time cost, <paramref name="lanes"/> the parallelism.
    /// </summary>
    public static void Hash(
        Argon2Type type,
        int version,
        ReadOnlySpan<byte> password,
        ReadOnlySpan<byte> salt,
        int memoryKiB,
        int iterations,
        int lanes,
        Span<byte> output,
        ReadOnlySpan<byte> secret = default,
        ReadOnlySpan<byte> associatedData = default)
    {
        if (version is not (Version10 or Version13))
            throw new ArgumentOutOfRangeException(nameof(version), version, "Argon2 version must be 16 or 19.");
        if (lanes is < 1 or > 0xFFFFFF)
            throw new ArgumentOutOfRangeException(nameof(lanes));
        if (iterations < 1)
            throw new ArgumentOutOfRangeException(nameof(iterations));
        if (output.Length < 4)
            throw new ArgumentOutOfRangeException(nameof(output), "Argon2 needs a tag of at least 4 bytes.");
        if (salt.Length < 8)
            throw new ArgumentOutOfRangeException(nameof(salt), "Argon2 needs a salt of at least 8 bytes.");
        if (memoryKiB < 8 * lanes)
            throw new ArgumentOutOfRangeException(nameof(memoryKiB), "Argon2 needs at least 8 KiB of memory per lane.");

        // The reference rounds the block count down to a multiple of 4 * lanes.
        var segmentLength = memoryKiB / (lanes * SyncPoints);
        var blockCount = segmentLength * lanes * SyncPoints;
        var laneLength = segmentLength * SyncPoints;
        if ((long)blockCount * BlockWords > Array.MaxLength)
            throw new ArgumentOutOfRangeException(nameof(memoryKiB), "Argon2 memory cost is too large.");

        Span<byte> h0 = stackalloc byte[72];
        var initial = Blake2b.Create(64);
        initial.UpdateLE32((uint)lanes);
        initial.UpdateLE32((uint)output.Length);
        initial.UpdateLE32((uint)memoryKiB);
        initial.UpdateLE32((uint)iterations);
        initial.UpdateLE32((uint)version);
        initial.UpdateLE32((uint)type);
        initial.UpdateLE32((uint)password.Length);
        initial.Update(password);
        initial.UpdateLE32((uint)salt.Length);
        initial.Update(salt);
        initial.UpdateLE32((uint)secret.Length);
        initial.Update(secret);
        initial.UpdateLE32((uint)associatedData.Length);
        initial.Update(associatedData);
        initial.Finish(h0[..64]);

        var memory = BlockPool.Rent(blockCount * BlockWords);
        Span<byte> blockBytes = stackalloc byte[BlockBytes];
        try
        {
            for (var lane = 0; lane < lanes; lane++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(h0[68..], (uint)lane);
                for (var column = 0; column < 2; column++)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(h0[64..], (uint)column);
                    VariableHash(h0, blockBytes);
                    var block = memory.AsSpan((lane * laneLength + column) * BlockWords, BlockWords);
                    for (var i = 0; i < BlockWords; i++)
                        block[i] = BinaryPrimitives.ReadUInt64LittleEndian(blockBytes[(8 * i)..]);
                }
            }

            var instance = new Instance(memory, type, version, lanes, laneLength, segmentLength, blockCount, iterations);
            for (var pass = 0; pass < iterations; pass++)
            {
                for (var slice = 0; slice < SyncPoints; slice++)
                {
                    for (var lane = 0; lane < lanes; lane++)
                        FillSegment(instance, pass, lane, slice);
                }
            }

            Span<ulong> final = stackalloc ulong[BlockWords];
            memory.AsSpan((laneLength - 1) * BlockWords, BlockWords).CopyTo(final);
            for (var lane = 1; lane < lanes; lane++)
                Xor(final, memory.AsSpan((lane * laneLength + laneLength - 1) * BlockWords, BlockWords));
            for (var i = 0; i < BlockWords; i++)
                BinaryPrimitives.WriteUInt64LittleEndian(blockBytes[(8 * i)..], final[i]);
            VariableHash(blockBytes, output);
            final.Clear();
        }
        finally
        {
            // The blocks are derived from the password: cleared before the array is kept for the next hash.
            Array.Clear(memory);
            BlockPool.Return(memory);
            blockBytes.Clear();
            h0.Clear();
        }
    }

    /// <summary>
    /// P4: the memory blocks of the last hashes, kept for the next one instead of a new large-object array per call
    /// (64 MiB at Laravel's argon2 defaults). At most <see cref="Retained"/> arrays are kept, only cleared ones, and
    /// at most <see cref="MaxRetainedBytes"/> in all: a larger memory cost gets a new array per call, as before. Like
    /// the shared <see cref="System.Buffers.ArrayPool{T}"/>, it lets them go after a full garbage collection when
    /// they have not been used for <see cref="IdleTrimMilliseconds"/> or the machine is short of memory. The
    /// algorithm never reads a block it has not written, so a reused array needs no initialization.
    /// </summary>
    internal static class BlockPool
    {
        internal const int Retained = 2;
        internal const long IdleTrimMilliseconds = 60_000;

        /// <summary>Two blocks at Laravel's default memory cost (64 MiB each).</summary>
        internal const long MaxRetainedBytes = 128L * 1024 * 1024;

        private static readonly ulong[]?[] Slots = new ulong[Retained][];
        private static readonly Lock Gate = new();
        private static long s_lastUse;
        private static int s_trimmerStarted;

        internal static ulong[] Rent(int length)
        {
            lock (Gate)
            {
                s_lastUse = Environment.TickCount64;
                for (var i = 0; i < Slots.Length; i++)
                {
                    if (Slots[i] is { } block && block.Length == length)
                    {
                        Slots[i] = null;
                        return block;
                    }
                }
            }
            return GC.AllocateUninitializedArray<ulong>(length);
        }

        /// <summary>
        /// Keeps <paramref name="block"/>, which the caller has cleared, when a slot is free and the kept blocks stay
        /// within <see cref="MaxRetainedBytes"/>.
        /// </summary>
        internal static void Return(ulong[] block)
        {
            var bytes = block.LongLength * sizeof(ulong);
            if (bytes > MaxRetainedBytes)
                return;
            if (Interlocked.Exchange(ref s_trimmerStarted, 1) == 0)
                _ = new Trimmer();
            lock (Gate)
            {
                s_lastUse = Environment.TickCount64;
                var free = -1;
                long kept = 0;
                for (var i = 0; i < Slots.Length; i++)
                {
                    if (Slots[i] is { } held)
                        kept += held.LongLength * sizeof(ulong);
                    else if (free < 0)
                        free = i;
                }
                if (free < 0 || kept + bytes > MaxRetainedBytes)
                {
                    // No room: the newest size wins, so a changed memory cost stops keeping blocks of the old one.
                    for (var i = 0; i < Slots.Length; i++)
                    {
                        if (Slots[i] is { } held && held.Length != block.Length)
                        {
                            kept -= held.LongLength * sizeof(ulong);
                            Slots[i] = null;
                            if (free < 0)
                                free = i;
                        }
                    }
                }
                if (free >= 0 && kept + bytes <= MaxRetainedBytes)
                    Slots[free] = block;
            }
        }

        /// <summary>Lets the kept blocks go: idle for a minute, or memory is short.</summary>
        internal static void Trim(bool force = false)
        {
            var info = GC.GetGCMemoryInfo();
            var pressure = info.HighMemoryLoadThresholdBytes > 0 && info.MemoryLoadBytes >= info.HighMemoryLoadThresholdBytes * 9 / 10;
            lock (Gate)
            {
                if (force || pressure || Environment.TickCount64 - s_lastUse >= IdleTrimMilliseconds)
                    Array.Clear(Slots);
            }
        }

        /// <summary>For tests: the bytes kept now.</summary>
        internal static long RetainedBytes
        {
            get
            {
                lock (Gate)
                    return Slots.Sum(static slot => slot is null ? 0L : slot.LongLength * sizeof(ulong));
            }
        }

        /// <summary>For tests: how many blocks are kept now.</summary>
        internal static int RetainedCount
        {
            get
            {
                lock (Gate)
                    return Slots.Count(static slot => slot is not null);
            }
        }

        /// <summary>For tests: true when every kept block is all zeros.</summary>
        internal static bool RetainedBlocksAreClear()
        {
            lock (Gate)
            {
                foreach (var block in Slots)
                {
                    if (block is not null && block.AsSpan().ContainsAnyExcept(0UL))
                        return false;
                }
                return true;
            }
        }

        // The runtime's Gen2GcCallback pattern: an unreachable object whose finalizer runs after a collection and
        // registers itself again, so Trim runs once per full collection for the rest of the process.
        private sealed class Trimmer
        {
            ~Trimmer()
            {
                if (Environment.HasShutdownStarted)
                    return;
                Trim();
                GC.ReRegisterForFinalize(this);
            }
        }
    }

    private sealed class Instance(ulong[] memory, Argon2Type type, int version, int lanes, int laneLength, int segmentLength, int blockCount, int passes)
    {
        public readonly ulong[] Memory = memory;
        public readonly Argon2Type Type = type;
        public readonly int Version = version;
        public readonly int Lanes = lanes;
        public readonly int LaneLength = laneLength;
        public readonly int SegmentLength = segmentLength;
        public readonly int BlockCount = blockCount;
        public readonly int Passes = passes;
    }

    // ---------------------------------------------------------------------------------------------------------------
    // SECOND REVIEW REQUIRED FOR ANY CHANGE BELOW (FillSegment, IndexAlpha, the address generation and FillBlock).
    // This is in-house crypto: a mistake in the reference-block indexing still produces a plausible, stable tag (and
    // round trips with itself), so only a comparison with the reference implementation catches it. Any change here,
    // an optimisation included (vectorising FillBlock, reordering lanes for parallelism, caching addresses, changing
    // integer widths), needs a second reviewer and must keep CryptoCorpusM17Tests passing: the 1,200 libargon2
    // vectors and the RFC 9106 vectors in conformance/m17-laravel/crypto/vectors.json (every type, both versions,
    // 1..7 lanes, odd memory sizes, tags to 200 bytes). Regenerate the corpus with generate.sh only to add cases,
    // never to make a change pass. Recorded in docs/decisions/2026-12-15-m17-auth.md (in-house crypto conditions).
    // ---------------------------------------------------------------------------------------------------------------
    private static void FillSegment(Instance instance, int pass, int lane, int slice)
    {
        var dataIndependent = instance.Type == Argon2Type.Argon2i
                              || (instance.Type == Argon2Type.Argon2id && pass == 0 && slice < SyncPoints / 2);
        Span<ulong> address = stackalloc ulong[BlockWords];
        Span<ulong> input = stackalloc ulong[BlockWords];
        Span<ulong> zero = stackalloc ulong[BlockWords];
        Span<ulong> scratch = stackalloc ulong[2 * BlockWords];
        if (dataIndependent)
        {
            input[0] = (ulong)pass;
            input[1] = (ulong)lane;
            input[2] = (ulong)slice;
            input[3] = (ulong)instance.BlockCount;
            input[4] = (ulong)instance.Passes;
            input[5] = (ulong)instance.Type;
        }

        var start = 0;
        if (pass == 0 && slice == 0)
        {
            start = 2;
            if (dataIndependent)
                NextAddresses(address, input, zero, scratch);
        }

        var current = lane * instance.LaneLength + slice * instance.SegmentLength + start;
        var previous = current % instance.LaneLength == 0 ? current + instance.LaneLength - 1 : current - 1;
        var memory = instance.Memory;
        for (var i = start; i < instance.SegmentLength; i++, current++, previous++)
        {
            if (current % instance.LaneLength == 1)
                previous = current - 1;

            ulong pseudoRandom;
            if (dataIndependent)
            {
                if (i % BlockWords == 0)
                    NextAddresses(address, input, zero, scratch);
                pseudoRandom = address[i % BlockWords];
            }
            else
            {
                pseudoRandom = memory[previous * BlockWords];
            }

            var referenceLane = (int)((pseudoRandom >> 32) % (ulong)instance.Lanes);
            if (pass == 0 && slice == 0)
                referenceLane = lane;
            var referenceIndex = IndexAlpha(instance, pass, slice, i, (uint)pseudoRandom, referenceLane == lane);

            var withXor = instance.Version != Version10 && pass != 0;
            FillBlock(
                memory.AsSpan(previous * BlockWords, BlockWords),
                memory.AsSpan((instance.LaneLength * referenceLane + referenceIndex) * BlockWords, BlockWords),
                memory.AsSpan(current * BlockWords, BlockWords),
                withXor,
                scratch);
        }
        address.Clear();
        scratch.Clear();
    }

    private static int IndexAlpha(Instance instance, int pass, int slice, int index, uint pseudoRandom, bool sameLane)
    {
        uint referenceAreaSize;
        if (pass == 0)
        {
            if (slice == 0)
                referenceAreaSize = (uint)(index - 1);
            else if (sameLane)
                referenceAreaSize = (uint)(slice * instance.SegmentLength + index - 1);
            else
                referenceAreaSize = (uint)(slice * instance.SegmentLength + (index == 0 ? -1 : 0));
        }
        else if (sameLane)
        {
            referenceAreaSize = (uint)(instance.LaneLength - instance.SegmentLength + index - 1);
        }
        else
        {
            referenceAreaSize = (uint)(instance.LaneLength - instance.SegmentLength + (index == 0 ? -1 : 0));
        }

        ulong relative = pseudoRandom;
        relative = relative * relative >> 32;
        relative = referenceAreaSize - 1 - (referenceAreaSize * relative >> 32);

        uint startPosition = 0;
        if (pass != 0)
            startPosition = slice == SyncPoints - 1 ? 0 : (uint)((slice + 1) * instance.SegmentLength);
        return (int)((startPosition + relative) % (ulong)instance.LaneLength);
    }

    private static void NextAddresses(Span<ulong> address, Span<ulong> input, ReadOnlySpan<ulong> zero, Span<ulong> scratch)
    {
        input[6]++;
        FillBlock(zero, input, address, withXor: false, scratch);
        FillBlock(zero, address, address, withXor: false, scratch);
    }

    // ref.c's fill_block: R = ref ^ prev; Z = P(R) over the rows then the columns; next = Z ^ R (^ next).
    private static void FillBlock(ReadOnlySpan<ulong> previous, ReadOnlySpan<ulong> reference, Span<ulong> next, bool withXor, Span<ulong> scratch)
    {
        var r = scratch[..BlockWords];
        var tmp = scratch[BlockWords..];
        for (var i = 0; i < BlockWords; i++)
            r[i] = reference[i] ^ previous[i];
        r.CopyTo(tmp);
        if (withXor)
            Xor(tmp, next);

        for (var i = 0; i < 8; i++)
        {
            var o = 16 * i;
            Round(r, o, o + 1, o + 2, o + 3, o + 4, o + 5, o + 6, o + 7, o + 8, o + 9, o + 10, o + 11, o + 12, o + 13, o + 14, o + 15);
        }
        for (var i = 0; i < 8; i++)
        {
            var o = 2 * i;
            Round(r, o, o + 1, o + 16, o + 17, o + 32, o + 33, o + 48, o + 49, o + 64, o + 65, o + 80, o + 81, o + 96, o + 97, o + 112, o + 113);
        }

        for (var i = 0; i < BlockWords; i++)
            next[i] = tmp[i] ^ r[i];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Round(Span<ulong> v, int v0, int v1, int v2, int v3, int v4, int v5, int v6, int v7,
        int v8, int v9, int v10, int v11, int v12, int v13, int v14, int v15)
    {
        G(ref v[v0], ref v[v4], ref v[v8], ref v[v12]);
        G(ref v[v1], ref v[v5], ref v[v9], ref v[v13]);
        G(ref v[v2], ref v[v6], ref v[v10], ref v[v14]);
        G(ref v[v3], ref v[v7], ref v[v11], ref v[v15]);
        G(ref v[v0], ref v[v5], ref v[v10], ref v[v15]);
        G(ref v[v1], ref v[v6], ref v[v11], ref v[v12]);
        G(ref v[v2], ref v[v7], ref v[v8], ref v[v13]);
        G(ref v[v3], ref v[v4], ref v[v9], ref v[v14]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void G(ref ulong a, ref ulong b, ref ulong c, ref ulong d)
    {
        a = BlaMka(a, b);
        d = BitOperations.RotateRight(d ^ a, 32);
        c = BlaMka(c, d);
        b = BitOperations.RotateRight(b ^ c, 24);
        a = BlaMka(a, b);
        d = BitOperations.RotateRight(d ^ a, 16);
        c = BlaMka(c, d);
        b = BitOperations.RotateRight(b ^ c, 63);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong BlaMka(ulong x, ulong y) => x + y + 2 * (ulong)(uint)x * (uint)y;

    private static void Xor(Span<ulong> destination, ReadOnlySpan<ulong> source)
    {
        for (var i = 0; i < destination.Length; i++)
            destination[i] ^= source[i];
    }

    // H' (RFC 9106 section 3.3): BLAKE2b of LE32(length) || input, chained in 32-byte steps past 64 bytes.
    private static void VariableHash(ReadOnlySpan<byte> input, Span<byte> output)
    {
        if (output.Length <= 64)
        {
            var single = Blake2b.Create(output.Length);
            single.UpdateLE32((uint)output.Length);
            single.Update(input);
            single.Finish(output);
            return;
        }

        Span<byte> v = stackalloc byte[64];
        var first = Blake2b.Create(64);
        first.UpdateLE32((uint)output.Length);
        first.Update(input);
        first.Finish(v);
        var written = 0;
        v[..32].CopyTo(output);
        written += 32;
        Span<byte> next = stackalloc byte[64];
        while (output.Length - written > 64)
        {
            Blake2b.Hash(v, next);
            next.CopyTo(v);
            v[..32].CopyTo(output[written..]);
            written += 32;
        }
        var last = output.Length - written;
        Blake2b.Hash(v, next[..last]);
        next[..last].CopyTo(output[written..]);
        CryptographicOperations.ZeroMemory(v);
        CryptographicOperations.ZeroMemory(next);
    }
}
