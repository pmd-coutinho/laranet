using System.Security.Cryptography;

namespace LaraNet.Core.Support;

public static partial class Str
{
    private const string Alphanumeric = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";

    // Laravel's factories are static; here they are per async flow (an AsyncLocal), so a test that fakes them cannot
    // change what a request on another thread generates, and nothing set in one request leaks into the next.
    private static readonly AsyncLocal<Func<int, string>?> RandomFactory = new();
    private static readonly AsyncLocal<Func<Guid>?> UuidFactory = new();
    private static readonly AsyncLocal<Func<Ulid>?> UlidFactory = new();

    /// <summary>
    /// <c>Str::random</c>: <paramref name="length"/> characters from <c>A-Za-z0-9</c> (the alphabet of Laravel's
    /// Base64-without-<c>+/=</c> output), each chosen uniformly from the operating system's secure random generator.
    /// </summary>
    public static string Random(int length = 16)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        return RandomFactory.Value?.Invoke(length) ?? RandomNumberGenerator.GetString(Alphanumeric, length);
    }

    /// <summary><c>Str::createRandomStringsUsing</c>: replaces <see cref="Random"/> for this async flow; null restores it.</summary>
    public static void CreateRandomStringsUsing(Func<int, string>? factory) => RandomFactory.Value = factory;

    /// <summary><c>Str::createRandomStringsUsingSequence</c>: the strings in turn, then <paramref name="whenMissing"/> (or real random strings).</summary>
    public static void CreateRandomStringsUsingSequence(IReadOnlyList<string> sequence, Func<int, string>? whenMissing = null)
    {
        var next = 0;
        whenMissing ??= length => RandomNumberGenerator.GetString(Alphanumeric, length);
        CreateRandomStringsUsing(length => next < sequence.Count ? sequence[next++] : whenMissing(length));
    }

    /// <summary><c>Str::createRandomStringsNormally</c>.</summary>
    public static void CreateRandomStringsNormally() => RandomFactory.Value = null;

    /// <summary>
    /// <c>Str::password</c>: at least one character from each enabled set (letters, digits, symbols, space), the rest from
    /// all of them, shuffled. Unlike Laravel (<c>shuffle</c>, a seedable generator) every pick and the shuffle use the
    /// secure random generator.
    /// </summary>
    public static string Password(int length = 32, bool letters = true, bool numbers = true, bool symbols = true, bool spaces = false)
    {
        var sets = new List<char[]>();
        if (letters)
            sets.Add("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ".ToCharArray());
        if (numbers)
            sets.Add("0123456789".ToCharArray());
        if (symbols)
            sets.Add("~!#$%^&*()-_.,<>?/\\{}[]|:;".ToCharArray());
        if (spaces)
            sets.Add([' ']);
        if (sets.Count == 0)
            return string.Empty;
        var password = new List<char>(Math.Max(length, sets.Count));
        foreach (var set in sets)
            password.Add(set[RandomNumberGenerator.GetInt32(set.Length)]);
        var all = sets.SelectMany(s => s).ToArray();
        for (var remaining = length - password.Count; remaining > 0; remaining--)
            password.Add(all[RandomNumberGenerator.GetInt32(all.Length)]);
        RandomNumberGenerator.Shuffle(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(password));
        return new string([.. password]);
    }

    private static readonly Lock Uuid7Gate = new();
    private static long s_lastUuid7Ms = -1;
    private static int s_lastUuid7Seq;

    /// <summary><c>Str::uuid</c>: a random (version 4) UUID from the secure random generator.</summary>
    public static Guid Uuid() => UuidFactory.Value?.Invoke() ?? Guid.NewGuid();

    /// <summary>
    /// <c>Str::uuid7</c>: a monotonically increasing time-ordered (version 7) UUID (RFC 9562 method 1/3, matching
    /// Laravel / ramsey/uuid). Within one millisecond the 12-bit <c>rand_a</c> counter increments so consecutive values
    /// always sort in creation order; an explicit <paramref name="time"/> stamps that exact millisecond.
    /// </summary>
    public static Guid Uuid7(DateTimeOffset? time = null)
    {
        if (UuidFactory.Value is { } factory)
            return factory();

        Span<byte> bytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(bytes[6..]);

        long ms;
        int seq;
        if (time is { } explicitTime)
        {
            ms = explicitTime.ToUnixTimeMilliseconds();
            seq = ((bytes[6] & 0x0F) << 8) | bytes[7];
        }
        else
        {
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            lock (Uuid7Gate)
            {
                if (nowMs < s_lastUuid7Ms)
                    nowMs = s_lastUuid7Ms;
                if (nowMs == s_lastUuid7Ms)
                {
                    s_lastUuid7Seq++;
                    if (s_lastUuid7Seq > 0x0FFF)
                    {
                        nowMs++;
                        s_lastUuid7Seq = 0;
                    }
                }
                else
                {
                    // Start with the high bit of the 12-bit counter cleared (0..2047) so we have headroom within the ms.
                    s_lastUuid7Seq = ((bytes[6] & 0x07) << 8) | bytes[7];
                }
                s_lastUuid7Ms = nowMs;
                ms = nowMs;
                seq = s_lastUuid7Seq;
            }
        }

        var ums = (ulong)ms;
        bytes[0] = (byte)(ums >> 40);
        bytes[1] = (byte)(ums >> 32);
        bytes[2] = (byte)(ums >> 24);
        bytes[3] = (byte)(ums >> 16);
        bytes[4] = (byte)(ums >> 8);
        bytes[5] = (byte)ums;
        bytes[6] = (byte)(0x70 | ((seq >> 8) & 0x0F));
        bytes[7] = (byte)(seq & 0xFF);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes, bigEndian: true);
    }

    /// <summary>
    /// <c>Str::orderedUuid</c>: Laravel's timestamp-first "COMB" UUID (ramsey/uuid's <c>CombGenerator</c>): 48 bits of
    /// 10-microsecond units since Unix epoch, then 74 random bits with the version 4 and variant bits set, so values
    /// sort identically alongside Laravel's <c>Str::orderedUuid()</c>.
    /// </summary>
    public static Guid OrderedUuid()
    {
        if (UuidFactory.Value is { } factory)
            return factory();
        Span<byte> bytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(bytes[6..]);
        // 1 tick = 100 ns = 0.1 us -> 100 ticks = 10 us, matching ramsey/uuid CombGenerator::timestamp().
        var tenMicros = (ulong)((DateTimeOffset.UtcNow.UtcTicks - DateTimeOffset.UnixEpoch.Ticks) / 100);
        for (var i = 0; i < 6; i++)
            bytes[i] = (byte)(tenMicros >> (40 - 8 * i));
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x40);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes, bigEndian: true);
    }

    /// <summary><c>Str::createUuidsUsing</c>.</summary>
    public static void CreateUuidsUsing(Func<Guid>? factory) => UuidFactory.Value = factory;

    /// <summary><c>Str::createUuidsUsingSequence</c>.</summary>
    public static void CreateUuidsUsingSequence(IReadOnlyList<Guid> sequence, Func<Guid>? whenMissing = null)
    {
        var next = 0;
        whenMissing ??= Guid.NewGuid;
        CreateUuidsUsing(() => next < sequence.Count ? sequence[next++] : whenMissing());
    }

    /// <summary><c>Str::freezeUuids</c>: every UUID is the same one (until the callback returns, when given).</summary>
    public static Guid FreezeUuids(Action<Guid>? callback = null)
    {
        var uuid = Uuid();
        CreateUuidsUsing(() => uuid);
        if (callback is not null)
        {
            try
            {
                callback(uuid);
            }
            finally
            {
                CreateUuidsNormally();
            }
        }
        return uuid;
    }

    /// <summary><c>Str::createUuidsNormally</c>.</summary>
    public static void CreateUuidsNormally() => UuidFactory.Value = null;

    /// <summary><c>Str::ulid</c>.</summary>
    public static Ulid Ulid(DateTimeOffset? time = null)
        => UlidFactory.Value?.Invoke() ?? (time is null ? Support.Ulid.NewUlid() : Support.Ulid.NewUlid(time.Value));

    /// <summary><c>Str::createUlidsUsing</c>.</summary>
    public static void CreateUlidsUsing(Func<Ulid>? factory) => UlidFactory.Value = factory;

    /// <summary><c>Str::createUlidsUsingSequence</c>.</summary>
    public static void CreateUlidsUsingSequence(IReadOnlyList<Ulid> sequence, Func<Ulid>? whenMissing = null)
    {
        var next = 0;
        whenMissing ??= Support.Ulid.NewUlid;
        CreateUlidsUsing(() => next < sequence.Count ? sequence[next++] : whenMissing());
    }

    /// <summary><c>Str::freezeUlids</c>.</summary>
    public static Ulid FreezeUlids(Action<Ulid>? callback = null)
    {
        var ulid = Ulid();
        CreateUlidsUsing(() => ulid);
        if (callback is not null)
        {
            try
            {
                callback(ulid);
            }
            finally
            {
                CreateUlidsNormally();
            }
        }
        return ulid;
    }

    /// <summary><c>Str::createUlidsNormally</c>.</summary>
    public static void CreateUlidsNormally() => UlidFactory.Value = null;

    /// <summary><c>Str::markdown</c>: renders CommonMark safely by default (strips raw HTML, refuses unsafe links). Pass <see cref="MarkdownOptions.Laravel"/> to opt in to Laravel's defaults.</summary>
    public static string Markdown(string markdown, MarkdownOptions? options = null) => Support.Markdown.ToHtml(markdown, options);

    /// <summary><c>Str::inlineMarkdown</c>: renders inline CommonMark safely by default.</summary>
    public static string InlineMarkdown(string markdown, MarkdownOptions? options = null) => Support.Markdown.ToInlineHtml(markdown, options);

    /// <summary><c>Str::isUrl</c>: validates URL format against Laravel's protocol list (or <paramref name="protocols"/>).</summary>
    public static bool IsUrl(string? value, IEnumerable<string>? protocols = null) => StrUrl.IsUrl(value, protocols);
}
