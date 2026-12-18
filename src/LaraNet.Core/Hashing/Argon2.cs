// Ported from the Argon2 reference implementation (P-H-C/phc-winner-argon2), CC0 1.0 or Apache License 2.0;
// Copyright 2015 Daniel Dinu, Dmitry Khovratovich, Jean-Philippe Aumasson and Samuel Neves.
// See THIRD-PARTY-NOTICES.md.
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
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
        => Hash(Kernel.Auto, type, version, password, salt, memoryKiB, iterations, lanes, output, secret, associatedData);

    /// <summary>
    /// P5: how the compression function runs. <see cref="Auto"/> takes the fastest one the machine accelerates; the
    /// others are for the tests, which hold every kernel to the scalar one (the reference port, kept as the oracle).
    /// </summary>
    internal enum Kernel
    {
        /// <summary><see cref="Vector128Native"/> where 128-bit vectors are accelerated, otherwise <see cref="Scalar"/>.</summary>
        Auto,

        /// <summary>The reference implementation's <c>ref.c</c>, one 64-bit word at a time.</summary>
        Scalar,

        /// <summary>Two words at a time with the portable <see cref="Vector128"/> API only: the logic of every vector kernel, testable on any machine.</summary>
        Vector128Portable,

        /// <summary>Two words at a time, with the multiply and the lane shift from AdvSimd (arm64) or SSE2 (x64); the portable API elsewhere.</summary>
        Vector128Native,
    }

    /// <summary>
    /// The kernel <see cref="Kernel.Auto"/> runs on this machine: the vector one where 128-bit vectors are
    /// accelerated and it gives RFC 9106's Argon2id test vector on first use (a known-answer test, ~0.1 ms, once per
    /// process), otherwise the scalar one. A hash made here must verify on any other machine, so a kernel that does
    /// not reproduce the reference is never used.
    /// </summary>
    internal static Kernel AutoKernel
    {
        get
        {
            var chosen = Volatile.Read(ref s_autoKernel);
            if (chosen == 0)
                Volatile.Write(ref s_autoKernel, chosen = (int)ChooseKernel() + 1); // two threads may both test: same answer
            return (Kernel)(chosen - 1);
        }
    }

    private static int s_autoKernel; // 0 until chosen, then the kernel + 1

    private static Kernel ChooseKernel() => ChooseKernel(Vector128.IsHardwareAccelerated, RunKnownAnswer);

    /// <summary>Writes a 32-byte tag for the known-answer test.</summary>
    internal delegate void KnownAnswerRun(Span<byte> tag);

    /// <summary>
    /// The vector kernel only when <paramref name="accelerated"/> and <paramref name="run"/> gives RFC 9106's
    /// Argon2id tag. A wrong tag or an exception (a kernel the machine cannot run) means the scalar kernel: the
    /// choice must never fail a hash or let a wrong one through.
    /// </summary>
    internal static Kernel ChooseKernel(bool accelerated, KnownAnswerRun run)
    {
        if (!accelerated)
            return Kernel.Scalar;
        Span<byte> tag = stackalloc byte[32];
        try
        {
            run(tag);
        }
#pragma warning disable CA1031 // any failure of the candidate kernel means the reference one
        catch (Exception)
#pragma warning restore CA1031
        {
            return Kernel.Scalar;
        }
        return tag.SequenceEqual(Rfc9106Argon2idTag) ? Kernel.Vector128Native : Kernel.Scalar;
    }

    /// <summary>RFC 9106 section 5.3 with the native vector kernel: Argon2id, m=32, t=3, p=4, with secret and associated data.</summary>
    internal static void RunKnownAnswer(Span<byte> tag)
    {
        Span<byte> password = stackalloc byte[32];
        Span<byte> salt = stackalloc byte[16];
        Span<byte> secret = stackalloc byte[8];
        Span<byte> data = stackalloc byte[12];
        password.Fill(1);
        salt.Fill(2);
        secret.Fill(3);
        data.Fill(4);
        Hash(Kernel.Vector128Native, Argon2Type.Argon2id, Version13, password, salt, 32, 3, 4, tag, secret, data);
    }

    private static ReadOnlySpan<byte> Rfc9106Argon2idTag =>
    [
        0x0d, 0x64, 0x0d, 0xf5, 0x8d, 0x78, 0x76, 0x6c, 0x08, 0xc0, 0x37, 0xa3, 0x4a, 0x8b, 0x53, 0xc9,
        0xd0, 0x1e, 0xf0, 0x45, 0x2d, 0x75, 0xb6, 0x5e, 0xb5, 0x25, 0x20, 0xe9, 0x6b, 0x01, 0xe6, 0x59,
    ];

    /// <summary>For tests: one compression with <paramref name="kernel"/> (never <see cref="Kernel.Auto"/>).</summary>
    internal static void FillBlock(Kernel kernel, ReadOnlySpan<ulong> previous, ReadOnlySpan<ulong> reference, Span<ulong> next, bool withXor)
    {
        Span<ulong> scratch = stackalloc ulong[2 * BlockWords];
        switch (kernel)
        {
            case Kernel.Vector128Native when AdvSimd.IsSupported:
                VectorBlock<NeonOps>.FillBlock(previous, reference, next, withXor, scratch);
                break;
            case Kernel.Vector128Native when Sse2.IsSupported:
                VectorBlock<Sse2Ops>.FillBlock(previous, reference, next, withXor, scratch);
                break;
            case Kernel.Vector128Native or Kernel.Vector128Portable:
                VectorBlock<PortableOps>.FillBlock(previous, reference, next, withXor, scratch);
                break;
            case Kernel.Scalar:
                ScalarBlock.FillBlock(previous, reference, next, withXor, scratch);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kernel));
        }
    }

    /// <summary>For tests: which operations <see cref="Kernel.Vector128Native"/> uses here.</summary>
    internal static string NativeOps => AdvSimd.IsSupported ? "AdvSimd" : Sse2.IsSupported ? "Sse2" : "Portable";

    internal static void Hash(
        Kernel kernel,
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
        if (kernel == Kernel.Auto)
            kernel = AutoKernel;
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
            switch (kernel)
            {
                case Kernel.Vector128Native when AdvSimd.IsSupported:
                    FillMemory<VectorBlock<NeonOps>>(instance);
                    break;
                case Kernel.Vector128Native when Sse2.IsSupported:
                    FillMemory<VectorBlock<Sse2Ops>>(instance);
                    break;
                case Kernel.Vector128Native or Kernel.Vector128Portable:
                    FillMemory<VectorBlock<PortableOps>>(instance);
                    break;
                default:
                    FillMemory<ScalarBlock>(instance);
                    break;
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
    // SECOND REVIEW REQUIRED FOR ANY CHANGE BELOW (FillSegment, IndexAlpha, the address generation, FillBlock and
    // the vector kernel).
    // This is in-house crypto: a mistake in the reference-block indexing still produces a plausible, stable tag (and
    // round trips with itself), so only a comparison with the reference implementation catches it. Any change here,
    // an optimisation included (reordering lanes for parallelism, caching addresses, changing integer widths, a new
    // kernel), needs a second reviewer and must keep CryptoCorpusM17Tests passing with every kernel: the 1,200
    // libargon2 vectors and the RFC 9106 vectors in conformance/m17-laravel/crypto/vectors.json (every type, both
    // versions, 1..7 lanes, odd memory sizes, tags to 200 bytes). The scalar FillBlock is the reference port and the
    // oracle of P5AuthTests' differential tests: keep it as it is. Regenerate the corpus with generate.sh only to
    // add cases, never to make a change pass. Recorded in docs/decisions/2026-12-15-m17-auth.md (in-house crypto
    // conditions; P5 for the vector kernel).
    // ---------------------------------------------------------------------------------------------------------------
    private static void FillMemory<TBlock>(Instance instance) where TBlock : struct, IBlockFunction
    {
        for (var pass = 0; pass < instance.Passes; pass++)
        {
            for (var slice = 0; slice < SyncPoints; slice++)
            {
                for (var lane = 0; lane < instance.Lanes; lane++)
                    FillSegment<TBlock>(instance, pass, lane, slice);
            }
        }
    }

    private static void FillSegment<TBlock>(Instance instance, int pass, int lane, int slice) where TBlock : struct, IBlockFunction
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
                NextAddresses<TBlock>(address, input, zero, scratch);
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
                    NextAddresses<TBlock>(address, input, zero, scratch);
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
            TBlock.FillBlock(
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

    private static void NextAddresses<TBlock>(Span<ulong> address, Span<ulong> input, ReadOnlySpan<ulong> zero, Span<ulong> scratch)
        where TBlock : struct, IBlockFunction
    {
        input[6]++;
        TBlock.FillBlock(zero, input, address, withXor: false, scratch);
        TBlock.FillBlock(zero, address, address, withXor: false, scratch);
    }

    /// <summary>The compression function G of RFC 9106 section 3.5 (<c>fill_block</c>), one implementation per kernel.</summary>
    private interface IBlockFunction
    {
        /// <summary>
        /// <paramref name="next"/> = G(<paramref name="previous"/>, <paramref name="reference"/>), XORed into the old
        /// <paramref name="next"/> when <paramref name="withXor"/>. <paramref name="next"/> may be
        /// <paramref name="reference"/> (address generation): both inputs are read before it is written.
        /// <paramref name="scratch"/> holds two blocks.
        /// </summary>
        static abstract void FillBlock(ReadOnlySpan<ulong> previous, ReadOnlySpan<ulong> reference, Span<ulong> next, bool withXor, Span<ulong> scratch);
    }

    private struct ScalarBlock : IBlockFunction
    {
        public static void FillBlock(ReadOnlySpan<ulong> previous, ReadOnlySpan<ulong> reference, Span<ulong> next, bool withXor, Span<ulong> scratch)
            => Argon2.FillBlock(previous, reference, next, withXor, scratch);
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

    // ---------------------------------------------------------------------------------------------------------------
    // P5: the vector kernel, libargon2's opt.c and blamka-round-opt.h (SSE2) for 128-bit vectors. A block is 64
    // vectors of two words; vector q holds words 2q and 2q + 1. The row rounds take vectors 8i..8i+7, the column
    // rounds vectors i, i+8, ..., i+56 (words 2i, 2i+1, 2i+16, 2i+17, ..., as the scalar Round's indices). Within a
    // round, (a0, a1) are words 0-3 of the scalar round, (b0, b1) words 4-7, (c0, c1) 8-11 and (d0, d1) 12-15, so the
    // column step is G on both lanes of (a0, b0, c0, d0) and of (a1, b1, c1, d1). The diagonal step needs b shifted
    // by one word, c by two (the two vectors swap) and d by three, then shifted back. CryptoCorpusM17Tests and
    // Argon2KernelTests hold every kernel to the scalar one and to libargon2.
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>What differs between machines: the 32 x 32 -&gt; 64-bit multiply of BlaMka and the shift across two vectors.</summary>
    private interface IVectorOps
    {
        /// <summary>Each lane: <c>(ulong)(uint)x * (uint)y</c>.</summary>
        static abstract Vector128<ulong> MultiplyLow(Vector128<ulong> x, Vector128<ulong> y);

        /// <summary><c>(a[1], b[0])</c>: <c>_mm_alignr_epi8(b, a, 8)</c>, NEON's <c>vextq_u64(a, b, 1)</c>.</summary>
        static abstract Vector128<ulong> Shift(Vector128<ulong> a, Vector128<ulong> b);
    }

    /// <summary>The portable <see cref="Vector128"/> API alone: what the other two do, in operations every platform has.</summary>
    private struct PortableOps : IVectorOps
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector128<ulong> MultiplyLow(Vector128<ulong> x, Vector128<ulong> y)
        {
            var low = Vector128.Create(0xFFFF_FFFFUL);
            return (x & low) * (y & low);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector128<ulong> Shift(Vector128<ulong> a, Vector128<ulong> b)
        {
            // Swap the words of each, then take lane 0 from a and lane 1 from b.
            var swap = Vector128.Create(1UL, 0UL);
            return Vector128.ConditionalSelect(Vector128.Create(ulong.MaxValue, 0UL), Vector128.Shuffle(a, swap), Vector128.Shuffle(b, swap));
        }
    }

    /// <summary>arm64: <c>xtn</c> + <c>umull</c> for the multiply, <c>ext</c> for the shift.</summary>
    private struct NeonOps : IVectorOps
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector128<ulong> MultiplyLow(Vector128<ulong> x, Vector128<ulong> y)
            => AdvSimd.MultiplyWideningLower(AdvSimd.ExtractNarrowingLower(x), AdvSimd.ExtractNarrowingLower(y));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector128<ulong> Shift(Vector128<ulong> a, Vector128<ulong> b) => AdvSimd.ExtractVector128(a, b, 1);
    }

    /// <summary>x64: <c>pmuludq</c> for the multiply, <c>shufpd</c> for the shift.</summary>
    private struct Sse2Ops : IVectorOps
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector128<ulong> MultiplyLow(Vector128<ulong> x, Vector128<ulong> y) => Sse2.Multiply(x.AsUInt32(), y.AsUInt32());

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector128<ulong> Shift(Vector128<ulong> a, Vector128<ulong> b) => Sse2.Shuffle(a.AsDouble(), b.AsDouble(), 0b01).AsUInt64();
    }

    private struct VectorBlock<TOps> : IBlockFunction where TOps : struct, IVectorOps
    {
        public static void FillBlock(ReadOnlySpan<ulong> previous, ReadOnlySpan<ulong> reference, Span<ulong> next, bool withXor, Span<ulong> scratch)
        {
            // The spans are whole blocks (BlockWords words) and scratch two of them: checked once here, not per load.
            if (previous.Length < BlockWords || reference.Length < BlockWords || next.Length < BlockWords || scratch.Length < 2 * BlockWords)
                throw new ArgumentException("Argon2 blocks are 128 words.");
            ref var p = ref MemoryMarshal.GetReference(previous);
            ref var q = ref MemoryMarshal.GetReference(reference);
            ref var n = ref MemoryMarshal.GetReference(next);
            ref var r = ref MemoryMarshal.GetReference(scratch);
            ref var t = ref Unsafe.Add(ref r, BlockWords);

            // R = reference ^ previous; the result is Z ^ R (^ next): keep R ^ next now, as next may be reference.
            for (nuint i = 0; i < BlockWords; i += 2)
            {
                var x = Vector128.LoadUnsafe(ref q, i) ^ Vector128.LoadUnsafe(ref p, i);
                x.StoreUnsafe(ref r, i);
                if (withXor)
                    x ^= Vector128.LoadUnsafe(ref n, i);
                x.StoreUnsafe(ref t, i);
            }

            for (nuint i = 0; i < 8; i++)
                Round(ref Unsafe.Add(ref r, 16 * i), 2);
            for (nuint i = 0; i < 8; i++)
                Round(ref Unsafe.Add(ref r, 2 * i), 16);

            for (nuint i = 0; i < BlockWords; i += 2)
                (Vector128.LoadUnsafe(ref t, i) ^ Vector128.LoadUnsafe(ref r, i)).StoreUnsafe(ref n, i);
        }

        // One BLAKE2b round over the eight vectors at v, v + step, ..., v + 7 * step (in words).
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Round(ref ulong v, nuint step)
        {
            var a0 = Vector128.LoadUnsafe(ref v, 0);
            var a1 = Vector128.LoadUnsafe(ref v, step);
            var b0 = Vector128.LoadUnsafe(ref v, 2 * step);
            var b1 = Vector128.LoadUnsafe(ref v, 3 * step);
            var c0 = Vector128.LoadUnsafe(ref v, 4 * step);
            var c1 = Vector128.LoadUnsafe(ref v, 5 * step);
            var d0 = Vector128.LoadUnsafe(ref v, 6 * step);
            var d1 = Vector128.LoadUnsafe(ref v, 7 * step);

            // Columns: (0, 4, 8, 12) (1, 5, 9, 13) | (2, 6, 10, 14) (3, 7, 11, 15).
            G(ref a0, ref b0, ref c0, ref d0);
            G(ref a1, ref b1, ref c1, ref d1);

            // Diagonals: (0, 5, 10, 15) (1, 6, 11, 12) | (2, 7, 8, 13) (3, 4, 9, 14).
            var e0 = TOps.Shift(b0, b1); // (5, 6)
            var e1 = TOps.Shift(b1, b0); // (7, 4)
            var f0 = TOps.Shift(d1, d0); // (15, 12)
            var f1 = TOps.Shift(d0, d1); // (13, 14)
            G(ref a0, ref e0, ref c1, ref f0);
            G(ref a1, ref e1, ref c0, ref f1);
            b0 = TOps.Shift(e1, e0); // (4, 5)
            b1 = TOps.Shift(e0, e1); // (6, 7)
            d0 = TOps.Shift(f0, f1); // (12, 13)
            d1 = TOps.Shift(f1, f0); // (14, 15)

            a0.StoreUnsafe(ref v, 0);
            a1.StoreUnsafe(ref v, step);
            b0.StoreUnsafe(ref v, 2 * step);
            b1.StoreUnsafe(ref v, 3 * step);
            c0.StoreUnsafe(ref v, 4 * step);
            c1.StoreUnsafe(ref v, 5 * step);
            d0.StoreUnsafe(ref v, 6 * step);
            d1.StoreUnsafe(ref v, 7 * step);
        }

        // The scalar G on both lanes.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void G(ref Vector128<ulong> a, ref Vector128<ulong> b, ref Vector128<ulong> c, ref Vector128<ulong> d)
        {
            a = BlaMka(a, b);
            d = RotateRight32(d ^ a);
            c = BlaMka(c, d);
            b = RotateRight(b ^ c, 24);
            a = BlaMka(a, b);
            d = RotateRight(d ^ a, 16);
            c = BlaMka(c, d);
            b = RotateRight(b ^ c, 63);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<ulong> BlaMka(Vector128<ulong> x, Vector128<ulong> y)
        {
            var product = TOps.MultiplyLow(x, y);
            return x + y + product + product;
        }

        // A rotation by 32 swaps the halves of each word.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<ulong> RotateRight32(Vector128<ulong> x)
            => Vector128.Shuffle(x.AsUInt32(), Vector128.Create(1u, 0u, 3u, 2u)).AsUInt64();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<ulong> RotateRight(Vector128<ulong> x, [System.Diagnostics.CodeAnalysis.ConstantExpected] int bits)
        {
            if (bits == 24)
                return Vector128.Shuffle(x.AsByte(), Vector128.Create((byte)3, 4, 5, 6, 7, 0, 1, 2, 11, 12, 13, 14, 15, 8, 9, 10)).AsUInt64();
            if (bits == 16)
                return Vector128.Shuffle(x.AsByte(), Vector128.Create((byte)2, 3, 4, 5, 6, 7, 0, 1, 10, 11, 12, 13, 14, 15, 8, 9)).AsUInt64();
            return Vector128.ShiftRightLogical(x, bits) | Vector128.ShiftLeft(x, 64 - bits);
        }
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
