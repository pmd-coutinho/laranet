using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace LaraNet.Core.Hashing;

/// <summary>
/// Laravel's <c>Hash</c> contract (<c>Illuminate\Contracts\Hashing\Hasher</c>). Inject <see cref="HashManager"/>
/// (or this interface) and call <c>Make</c>, <c>Check</c> and <c>NeedsRehash</c>. Hashing is deliberately slow
/// (about a quarter of a second at the default costs) and runs on the calling thread.
/// </summary>
public interface IHasher
{
    /// <summary><c>Hash::info</c>: PHP's <c>password_get_info</c> for the hash.</summary>
    PasswordInfo Info(string hashedValue);

    /// <summary><c>Hash::make</c>: hashes <paramref name="value"/> with a new random salt.</summary>
    string Make(string value, HashOptions? options = null);

    /// <summary>
    /// <c>Hash::check</c>: false for a null or empty hash; with <c>Verify</c> on (Laravel's configured default) a hash
    /// of another algorithm throws, as Laravel's hashers do.
    /// </summary>
    bool Check(string value, string? hashedValue);

    /// <summary><c>Hash::needsRehash</c>: true when the hash was made with another algorithm or other costs.</summary>
    bool NeedsRehash(string hashedValue, HashOptions? options = null);
}

/// <summary>
/// Per-call cost overrides, Laravel's <c>Hash::make($value, ['rounds' =&gt; 10])</c> or
/// <c>['memory' =&gt; ..., 'time' =&gt; ..., 'threads' =&gt; ...]</c>.
/// </summary>
public sealed record HashOptions
{
    /// <summary>bcrypt <c>rounds</c> (the cost, 4 to 31).</summary>
    public int? Rounds { get; init; }

    /// <summary>Argon2 <c>memory</c> in KiB.</summary>
    public int? Memory { get; init; }

    /// <summary>Argon2 <c>time</c> (iterations).</summary>
    public int? Time { get; init; }

    /// <summary>Argon2 <c>threads</c> (lanes).</summary>
    public int? Threads { get; init; }
}

/// <summary>PHP's <c>password_get_info</c>: <c>algo</c>, <c>algoName</c> and <c>options</c>.</summary>
/// <param name="Algo"><c>"2y"</c>, <c>"argon2i"</c>, <c>"argon2id"</c>, or null when the value is not a known hash.</param>
/// <param name="AlgoName"><c>"bcrypt"</c>, <c>"argon2i"</c>, <c>"argon2id"</c> or <c>"unknown"</c>.</param>
/// <param name="Options"><c>cost</c> for bcrypt; <c>memory_cost</c>, <c>time_cost</c> and <c>threads</c> for Argon2.</param>
public sealed record PasswordInfo(string? Algo, string AlgoName, IReadOnlyDictionary<string, int> Options)
{
    internal static readonly PasswordInfo Unknown = new(null, "unknown", new Dictionary<string, int>());
}

/// <summary>
/// The most work <c>Check</c> will do for a stored hash. PHP accepts any bcrypt cost up to 31 (about a day per check)
/// and Argon2 up to 4 GiB and a billion iterations, all read from the stored hash; one written row could then tie up a
/// thread for hours or allocate gigabytes on every login. A stored hash above a limit is refused before anything is
/// computed: <c>Check</c> returns false and logs a warning. The defaults allow 16 times the work of Laravel's
/// defaults: bcrypt cost 16 (cost 12 + 4 doublings), Argon2 256 MiB (4 × 64 MiB) and 16 iterations (4 × 4), and 16
/// lanes (lanes add no work at a given memory; the cap bounds per-lane bookkeeping). The configured costs always pass,
/// whatever the limits say. <c>Make</c> is not limited by these: it uses the configured costs.
/// </summary>
public sealed record HashLimits
{
    /// <summary>The defaults described above.</summary>
    public static HashLimits Default { get; } = new();

    /// <summary>The highest bcrypt cost <c>Check</c> computes. 16.</summary>
    public int MaxBcryptCost { get; init; } = 16;

    /// <summary>The most Argon2 memory, in KiB, <c>Check</c> allocates. 262144 (256 MiB).</summary>
    public int MaxArgonMemory { get; init; } = 262_144;

    /// <summary>The most Argon2 iterations <c>Check</c> runs. 16.</summary>
    public int MaxArgonTime { get; init; } = 16;

    /// <summary>The most Argon2 lanes <c>Check</c> accepts. 16.</summary>
    public int MaxArgonThreads { get; init; } = 16;

    /// <summary>These limits, raised where needed so the configured costs always pass.</summary>
    public HashLimits AtLeast(HashingOptions options) => this with
    {
        MaxBcryptCost = Math.Max(MaxBcryptCost, options.BcryptRounds),
        MaxArgonMemory = Math.Max(MaxArgonMemory, options.ArgonMemory),
        MaxArgonTime = Math.Max(MaxArgonTime, options.ArgonTime),
        MaxArgonThreads = Math.Max(MaxArgonThreads, options.ArgonThreads),
    };
}

/// <summary>Laravel's <c>config/hashing.php</c>, with the values a new Laravel 12 application ships.</summary>
public sealed class HashingOptions
{
    /// <summary><c>driver</c>: <c>bcrypt</c> (default), <c>argon</c> (Argon2i) or <c>argon2id</c>.</summary>
    public string Driver { get; set; } = "bcrypt";

    /// <summary><c>bcrypt.rounds</c>. 12, as in Laravel's config and PHP 8.4.</summary>
    public int BcryptRounds { get; set; } = Bcrypt.DefaultCost;

    /// <summary><c>bcrypt.limit</c>: refuse to hash values longer than this many bytes. Null (no limit) by default.</summary>
    public int? BcryptLimit { get; set; }

    /// <summary><c>argon.memory</c> in KiB. 65536, Laravel's config value.</summary>
    public int ArgonMemory { get; set; } = 65536;

    /// <summary><c>argon.time</c>. 4, Laravel's config value.</summary>
    public int ArgonTime { get; set; } = 4;

    /// <summary><c>argon.threads</c>. 1, Laravel's config value.</summary>
    public int ArgonThreads { get; set; } = 1;

    /// <summary>
    /// <c>bcrypt.verify</c> and <c>argon.verify</c> (<c>HASH_VERIFY</c>, true in Laravel's config): <c>Check</c> throws
    /// when the stored hash uses another algorithm instead of comparing against it.
    /// </summary>
    public bool Verify { get; set; } = true;

    /// <summary><c>rehash_on_login</c>: the session guard rehashes a password whose hash <c>NeedsRehash</c> after a successful login.</summary>
    public bool RehashOnLogin { get; set; } = true;

    /// <summary>The most work <c>Check</c> does for a stored hash (LaraNet only; see <see cref="HashLimits"/>).</summary>
    public HashLimits Limits { get; set; } = HashLimits.Default;
}

/// <summary>Laravel's <c>BcryptHasher</c>: <c>$2y$</c> hashes through <see cref="Bcrypt"/>.</summary>
public sealed class BcryptHasher(int rounds = Bcrypt.DefaultCost, bool verifyAlgorithm = false, int? limit = null, HashLimits? limits = null, ILogger? logger = null) : IHasher
{
    private readonly HashLimits _limits = (limits ?? HashLimits.Default) with { MaxBcryptCost = Math.Max((limits ?? HashLimits.Default).MaxBcryptCost, rounds) };

    public PasswordInfo Info(string hashedValue) => PasswordHashing.GetInfo(hashedValue);

    public string Make(string value, HashOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(value);
        var byteCount = Encoding.UTF8.GetByteCount(value);
        if (limit is { } max && byteCount > max)
            throw new ArgumentException($"Value is too long to hash. Value must be less than {max} bytes.", nameof(value));
        // PHP 8.4's password_hash: "Bcrypt password must not contain null character" (Laravel reports it as
        // "Bcrypt hashing not supported.").
        if (value.Contains('\0'))
            throw new ArgumentException("Bcrypt password must not contain null character.", nameof(value));
        return Bcrypt.HashPassword(value, options?.Rounds ?? rounds);
    }

    public bool Check(string value, string? hashedValue)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (string.IsNullOrEmpty(hashedValue))
            return false;
        if (verifyAlgorithm && Info(hashedValue).AlgoName != "bcrypt")
            throw new InvalidOperationException("This password does not use the Bcrypt algorithm.");
        return PasswordHashing.Verify(value, hashedValue, _limits, logger);
    }

    public bool NeedsRehash(string hashedValue, HashOptions? options = null)
        => !Bcrypt.TryReadCost(hashedValue ?? string.Empty, out var cost) || cost != (options?.Rounds ?? rounds);

    /// <summary><c>verifyConfiguration</c>: a bcrypt hash whose cost is not above the configured rounds.</summary>
    public bool VerifyConfiguration(string value)
        => Bcrypt.TryReadCost(value, out var cost) && cost <= rounds;
}

/// <summary>Laravel's <c>ArgonHasher</c> (Argon2i) and, with <see cref="Argon2Type.Argon2id"/>, its <c>Argon2IdHasher</c>.</summary>
public sealed class Argon2Hasher(
    Argon2Type type = Argon2Type.Argon2id,
    int memory = 65536,
    int time = 4,
    int threads = 1,
    bool verifyAlgorithm = false,
    HashLimits? limits = null,
    ILogger? logger = null) : IHasher
{
    private readonly HashLimits _limits = (limits ?? HashLimits.Default) with
    {
        MaxArgonMemory = Math.Max((limits ?? HashLimits.Default).MaxArgonMemory, memory),
        MaxArgonTime = Math.Max((limits ?? HashLimits.Default).MaxArgonTime, time),
        MaxArgonThreads = Math.Max((limits ?? HashLimits.Default).MaxArgonThreads, threads),
    };

    private string AlgoName => type == Argon2Type.Argon2id ? "argon2id" : "argon2i";

    public PasswordInfo Info(string hashedValue) => PasswordHashing.GetInfo(hashedValue);

    public string Make(string value, HashOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(value);
        return PhpArgon2.Make(type, value, options?.Memory ?? memory, options?.Time ?? time, options?.Threads ?? threads);
    }

    public bool Check(string value, string? hashedValue)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (string.IsNullOrEmpty(hashedValue))
            return false;
        if (verifyAlgorithm && Info(hashedValue).AlgoName != AlgoName)
            throw new InvalidOperationException(type == Argon2Type.Argon2id
                ? "This password does not use the Argon2id algorithm."
                : "This password does not use the Argon2i algorithm.");
        return PasswordHashing.Verify(value, hashedValue, _limits, logger);
    }

    public bool NeedsRehash(string hashedValue, HashOptions? options = null)
    {
        if (hashedValue is null || !hashedValue.StartsWith("$" + AlgoName + "$", StringComparison.Ordinal))
            return true;
        // PHP 8.4's password_needs_rehash: all four of v, m, t and p must parse, then only the costs are compared
        // (a v=16 hash with the configured costs does not need rehashing).
        if (!PhpArgon2.TryReadAllParameters(hashedValue, out var m, out var t, out var p))
            return true;
        return m != (options?.Memory ?? memory) || t != (options?.Time ?? time) || p != (options?.Threads ?? threads);
    }

    /// <summary><c>verifyConfiguration</c>: an Argon2 hash of this type whose costs are not above the configured ones.</summary>
    public bool VerifyConfiguration(string value)
    {
        var info = Info(value);
        return info.AlgoName == AlgoName
               && info.Options.TryGetValue("memory_cost", out var m) && m <= memory
               && info.Options.TryGetValue("time_cost", out var t) && t <= time
               && info.Options.TryGetValue("threads", out var p) && p <= threads;
    }
}

/// <summary>
/// Laravel's <c>HashManager</c>: the configured default driver, and the others by name
/// (<c>Hash::driver('argon2id')</c>). Registered by <c>services.AddHashing()</c>.
/// </summary>
public sealed class HashManager : IHasher
{
    private readonly HashingOptions _options;
    private readonly Dictionary<string, IHasher> _drivers;

    public HashManager(HashingOptions? options = null, ILogger<HashManager>? logger = null)
    {
        _options = options ?? new HashingOptions();
        var limits = _options.Limits.AtLeast(_options);
        _drivers = new Dictionary<string, IHasher>(StringComparer.Ordinal)
        {
            ["bcrypt"] = new BcryptHasher(_options.BcryptRounds, _options.Verify, _options.BcryptLimit, limits, logger),
            ["argon"] = new Argon2Hasher(Argon2Type.Argon2i, _options.ArgonMemory, _options.ArgonTime, _options.ArgonThreads, _options.Verify, limits, logger),
            ["argon2id"] = new Argon2Hasher(Argon2Type.Argon2id, _options.ArgonMemory, _options.ArgonTime, _options.ArgonThreads, _options.Verify, limits, logger),
        };
        if (!_drivers.ContainsKey(_options.Driver))
            throw new InvalidOperationException($"Hashing driver [{_options.Driver}] not supported. Use bcrypt, argon or argon2id.");
    }

    /// <summary>The options this manager was built with.</summary>
    public HashingOptions Options => _options;

    /// <summary><c>Hash::driver($name)</c>; the default driver when <paramref name="name"/> is null.</summary>
    public IHasher Driver(string? name = null)
        => _drivers.TryGetValue(name ?? _options.Driver, out var driver)
            ? driver
            : throw new InvalidOperationException($"Hashing driver [{name}] not supported. Use bcrypt, argon or argon2id.");

    public PasswordInfo Info(string hashedValue) => Driver().Info(hashedValue);

    public string Make(string value, HashOptions? options = null) => Driver().Make(value, options);

    public bool Check(string value, string? hashedValue) => Driver().Check(value, hashedValue);

    public bool NeedsRehash(string hashedValue, HashOptions? options = null) => Driver().NeedsRehash(hashedValue, options);

    /// <summary><c>Hash::isHashed</c>: true when <c>password_get_info</c> recognises the value.</summary>
    public bool IsHashed(string value) => Driver().Info(value).Algo is not null;

    /// <summary><c>Hash::verifyConfiguration</c>: the hash uses the default driver with costs not above its configuration.</summary>
    public bool VerifyConfiguration(string value) => Driver() switch
    {
        BcryptHasher bcrypt => bcrypt.VerifyConfiguration(value),
        Argon2Hasher argon => argon.VerifyConfiguration(value),
        _ => true
    };
}

/// <summary>PHP's <c>password_verify</c> and <c>password_get_info</c> over every format LaraNet reads.</summary>
public static class PasswordHashing
{
    /// <summary>
    /// <c>password_verify</c>: bcrypt (<c>$2a$</c>, <c>$2b$</c>, <c>$2y$</c>) and Argon2 (<c>$argon2i$</c>,
    /// <c>$argon2id$</c>), compared in fixed time. False for anything else, and for a hash above
    /// <see cref="HashLimits.Default"/>.
    /// </summary>
    public static bool Verify(string password, string hash) => Verify(password, hash, HashLimits.Default, null);

    /// <summary>
    /// <c>password_verify</c> that refuses, without computing anything, a stored hash whose costs exceed
    /// <paramref name="limits"/>, and logs it to <paramref name="logger"/>.
    /// </summary>
    public static bool Verify(string password, string hash, HashLimits limits, ILogger? logger)
    {
        ArgumentNullException.ThrowIfNull(password);
        ArgumentNullException.ThrowIfNull(limits);
        if (string.IsNullOrEmpty(hash))
            return false;
        if (hash.StartsWith("$2", StringComparison.Ordinal))
        {
            if (Bcrypt.TryReadSettingCost(hash, out var cost) && cost > limits.MaxBcryptCost)
                return OverLimit(logger, $"bcrypt cost {cost} is above the limit of {limits.MaxBcryptCost}");
            return Bcrypt.Verify(password, hash);
        }
        if (hash.StartsWith("$argon2", StringComparison.Ordinal))
            return PhpArgon2.Verify(password, hash, limits, logger);
        return false;
    }

    internal static bool OverLimit(ILogger? logger, string reason)
    {
        if (logger is not null && logger.IsEnabled(LogLevel.Warning))
            logger.LogWarning("Refused to check a stored password hash: {Reason} (HashingOptions.Limits). The login fails.", reason);
        return false;
    }

    /// <summary><c>password_get_info</c>.</summary>
    public static PasswordInfo GetInfo(string? hash)
    {
        if (string.IsNullOrEmpty(hash))
            return PasswordInfo.Unknown;
        if (Bcrypt.TryReadCost(hash, out var cost))
            return new PasswordInfo("2y", "bcrypt", new Dictionary<string, int> { ["cost"] = cost });
        foreach (var algo in (ReadOnlySpan<string>)["argon2id", "argon2i"])
        {
            if (!hash.StartsWith("$" + algo + "$", StringComparison.Ordinal))
                continue;
            var (_, m, t, p) = PhpArgon2.ReadParameters(hash);
            return new PasswordInfo(algo, algo, new Dictionary<string, int> { ["memory_cost"] = m, ["time_cost"] = t, ["threads"] = p });
        }
        return PasswordInfo.Unknown;
    }
}

/// <summary>PHP's encoding of Argon2 hashes (<c>libargon2</c>'s <c>encode_string</c> and <c>decode_string</c>).</summary>
internal static class PhpArgon2
{
    private const int SaltLength = 16;
    private const int TagLength = 32;

    public static string Make(Argon2Type type, string password, int memory, int time, int threads)
    {
        if (memory < 8 * threads)
            throw new ArgumentOutOfRangeException(nameof(memory), "Memory cost is outside of allowed memory range.");
        if (time < 1)
            throw new ArgumentOutOfRangeException(nameof(time), "Time cost is outside of allowed time range.");
        if (threads < 1)
            throw new ArgumentOutOfRangeException(nameof(threads), "Invalid number of threads.");
        Span<byte> salt = stackalloc byte[SaltLength];
        RandomNumberGenerator.Fill(salt);
        Span<byte> tag = stackalloc byte[TagLength];
        var bytes = Encoding.UTF8.GetBytes(password);
        try
        {
            Argon2.Hash(type, Argon2.Version13, bytes, salt, memory, time, threads, tag);
            return string.Create(CultureInfo.InvariantCulture,
                $"${Name(type)}$v=19$m={memory},t={time},p={threads}${Encode(salt)}${Encode(tag)}");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            tag.Clear();
        }
    }

    public static bool Verify(string password, string hash, HashLimits limits, ILogger? logger)
    {
        if (!TryDecode(hash, out var type, out var version, out var m, out var t, out var p, out var salt, out var expected))
            return false;
        if (m > limits.MaxArgonMemory || t > limits.MaxArgonTime || p > limits.MaxArgonThreads)
            return PasswordHashing.OverLimit(logger, string.Create(CultureInfo.InvariantCulture,
                $"Argon2 m={m}, t={t}, p={p} is above the limits m={limits.MaxArgonMemory}, t={limits.MaxArgonTime}, p={limits.MaxArgonThreads}"));
        var actual = new byte[expected.Length];
        var bytes = Encoding.UTF8.GetBytes(password);
        try
        {
            Argon2.Hash(type, version, bytes, salt, m, t, p, actual);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            CryptographicOperations.ZeroMemory(actual);
        }
    }

    /// <summary>
    /// PHP's <c>sscanf("v=%d$m=%d,t=%d,p=%d")</c> after the algorithm: the values it reads, with PHP's defaults
    /// (19, 65536, 4, 1) for any it could not.
    /// </summary>
    public static (int Version, int Memory, int Time, int Threads) ReadParameters(string hash)
    {
        int version = Argon2.Version13, memory = 65536, time = 4, threads = 1;
        var second = hash.IndexOf('$', 1);
        if (second < 0)
            return (version, memory, time, threads);
        var rest = hash.AsSpan(second + 1);
        // sscanf keeps what it read before the first mismatch; the rest keep PHP's defaults.
        if (Expect(ref rest, "v=") && ReadInt(ref rest, out var v))
        {
            version = v;
            if (Expect(ref rest, "$m=") && ReadInt(ref rest, out var m))
            {
                memory = m;
                if (Expect(ref rest, ",t=") && ReadInt(ref rest, out var t))
                {
                    time = t;
                    if (Expect(ref rest, ",p=") && ReadInt(ref rest, out var p))
                        threads = p;
                }
            }
        }
        return (version, memory, time, threads);
    }

    public static bool TryReadAllParameters(string hash, out int memory, out int time, out int threads)
    {
        memory = time = threads = 0;
        var second = hash.IndexOf('$', 1);
        if (second < 0)
            return false;
        var rest = hash.AsSpan(second + 1);
        return Expect(ref rest, "v=") && ReadInt(ref rest, out _) && Expect(ref rest, "$m=") && ReadInt(ref rest, out memory)
               && Expect(ref rest, ",t=") && ReadInt(ref rest, out time) && Expect(ref rest, ",p=") && ReadInt(ref rest, out threads);
    }

    private static bool TryDecode(string hash, out Argon2Type type, out int version, out int memory, out int time, out int threads, out byte[] salt, out byte[] tag)
    {
        type = default;
        version = Argon2.Version10;
        memory = time = threads = 0;
        salt = tag = [];
        var s = hash.AsSpan();
        if (Expect(ref s, "$argon2id$"))
            type = Argon2Type.Argon2id;
        else if (Expect(ref s, "$argon2i$"))
            type = Argon2Type.Argon2i;
        else if (Expect(ref s, "$argon2d$"))
            type = Argon2Type.Argon2d;
        else
            return false;
        if (Expect(ref s, "v="))
        {
            if (!ReadInt(ref s, out version) || !Expect(ref s, "$"))
                return false;
        }
        if (!Expect(ref s, "m=") || !ReadInt(ref s, out memory) || !Expect(ref s, ",t=") || !ReadInt(ref s, out time)
            || !Expect(ref s, ",p=") || !ReadInt(ref s, out threads) || !Expect(ref s, "$"))
            return false;
        var dollar = s.IndexOf('$');
        if (dollar < 0 || !TryDecodeBase64(s[..dollar], out salt) || !TryDecodeBase64(s[(dollar + 1)..], out tag))
            return false;
        return version is Argon2.Version10 or Argon2.Version13 && threads >= 1 && time >= 1 && memory >= 8 * threads
               && salt.Length >= 8 && tag.Length >= 4 && memory <= 4 * 1024 * 1024;
    }

    private static bool Expect(ref ReadOnlySpan<char> s, string prefix)
    {
        if (!s.StartsWith(prefix, StringComparison.Ordinal))
            return false;
        s = s[prefix.Length..];
        return true;
    }

    private static bool ReadInt(ref ReadOnlySpan<char> s, out int value)
    {
        var digits = 0;
        while (digits < s.Length && char.IsAsciiDigit(s[digits]))
            digits++;
        value = 0;
        if (digits == 0 || digits > 9)
            return false;
        value = int.Parse(s[..digits], NumberStyles.None, CultureInfo.InvariantCulture);
        s = s[digits..];
        return true;
    }

    private static string Name(Argon2Type type) => type switch
    {
        Argon2Type.Argon2id => "argon2id",
        Argon2Type.Argon2i => "argon2i",
        _ => "argon2d"
    };

    private static string Encode(ReadOnlySpan<byte> bytes) => Convert.ToBase64String(bytes).TrimEnd('=');

    private static bool TryDecodeBase64(ReadOnlySpan<char> text, out byte[] bytes)
    {
        bytes = [];
        if (text.Length == 0 || text.Length % 4 == 1 || text.Contains('='))
            return false;
        var padded = new char[(text.Length + 3) / 4 * 4];
        text.CopyTo(padded);
        padded.AsSpan(text.Length).Fill('=');
        var buffer = new byte[padded.Length / 4 * 3];
        if (!Convert.TryFromBase64Chars(padded, buffer, out var written))
            return false;
        bytes = buffer[..written];
        // Canonical encoding only: unused low bits of the last character must be zero.
        return Encode(bytes).AsSpan().SequenceEqual(text);
    }
}

public static class HashingServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="HashManager"/> as <see cref="IHasher"/> with Laravel's <c>config/hashing.php</c> defaults
    /// (bcrypt, 12 rounds; Argon2 64 MiB, 4 iterations, 1 thread; verify on), changed by <paramref name="configure"/>.
    /// </summary>
    public static IServiceCollection AddHashing(this IServiceCollection services, Action<HashingOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var options = new HashingOptions();
        configure?.Invoke(options);
        services.TryAddSingleton(options);
        services.TryAddSingleton(static sp => new HashManager(sp.GetRequiredService<HashingOptions>(), sp.GetService<ILogger<HashManager>>()));
        services.TryAddSingleton<IHasher>(static sp => sp.GetRequiredService<HashManager>());
        return services;
    }
}
