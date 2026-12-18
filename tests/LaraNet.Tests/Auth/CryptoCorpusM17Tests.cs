using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using LaraNet.Core.Hashing;
using Xunit;

namespace LaraNet.Tests.Auth;

/// <summary>
/// The differential corpus for LaraNet's in-house crypto (M17 review, condition 2): every vector in
/// <c>conformance/m17-laravel/crypto/vectors.json</c>, made by libargon2, PHP's crypt_blowfish and password_hash, and
/// OpenBSD bcrypt (<c>generate.sh</c>), recomputed here with nothing but .NET. Any change to Bcrypt, Argon2 or
/// Blake2b, an optimisation included, must keep all of it passing.
/// </summary>
public sealed class CryptoCorpusM17Tests
{
    private static readonly JsonDocument Corpus = JsonDocument.Parse(File.ReadAllText(
        Path.Combine(HashingM17Tests.ConformanceRoot(), "crypto", "vectors.json")));

    private static JsonElement Section(string name) => Corpus.RootElement.GetProperty(name);

    private static byte[] Bytes(JsonElement value) => Convert.FromBase64String(value.GetString()!);

    // Runs every vector (in parallel: about 3,400 hashes) and reports all mismatches at once.
    private static void AllMatch(string section, Func<JsonElement, string?> mismatch, int expectedCount)
    {
        var rows = Section(section).EnumerateArray().ToList();
        Assert.Equal(expectedCount, rows.Count);
        var failures = new ConcurrentBag<string>();
        Parallel.For(0, rows.Count, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(8, Environment.ProcessorCount) }, i =>
        {
            if (mismatch(rows[i]) is { } failure)
                failures.Add($"{section}[{i}]: {failure}");
        });
        Assert.True(failures.IsEmpty, string.Join(Environment.NewLine, failures.OrderBy(f => f, StringComparer.Ordinal).Take(20)));
    }

    private static string? Argon2Mismatch(JsonElement row)
    {
        var expected = Bytes(row[9]);
        var tag = new byte[expected.Length];
        Argon2.Hash((Argon2Type)row[0].GetInt32(), row[1].GetInt32(), Bytes(row[5]), Bytes(row[6]),
            row[2].GetInt32(), row[3].GetInt32(), row[4].GetInt32(), tag, Bytes(row[7]), Bytes(row[8]));
        return tag.AsSpan().SequenceEqual(expected) ? null
            : $"type {row[0]} v{row[1]} m={row[2]} t={row[3]} p={row[4]} tag {expected.Length} bytes: {Convert.ToHexStringLower(tag)}";
    }

    [Fact]
    public void Argon2_MatchesTheRfc9106Vectors_AndLibargon2_On1200Vectors()
    {
        AllMatch("rfc9106", Argon2Mismatch, 3);
        AllMatch("argon2", Argon2Mismatch, 1200);
        // The corpus spans what it claims: every type, both versions, 1..7 lanes, odd memory sizes, tags to 200 bytes,
        // secrets and associated data.
        var rows = Section("argon2").EnumerateArray().ToList();
        Assert.Equal([0, 1, 2], rows.Select(r => r[0].GetInt32()).Distinct().Order());
        Assert.Equal([0x10, 0x13], rows.Select(r => r[1].GetInt32()).Distinct().Order());
        Assert.Equal(Enumerable.Range(1, 7), rows.Select(r => r[4].GetInt32()).Distinct().Order());
        Assert.Contains(rows, r => r[2].GetInt32() % 2 == 1);
        Assert.Contains(rows, r => Bytes(r[9]).Length == 200);
        Assert.Contains(rows, r => Bytes(r[7]).Length > 0 && Bytes(r[8]).Length > 0);
    }

    // P5: the same vectors through each compression kernel explicitly (Argon2.Hash above runs the machine's own), so
    // the scalar reference, the portable vector logic and this machine's native vector operations all meet libargon2.
    [Theory]
    [InlineData((int)Argon2.Kernel.Scalar)]
    [InlineData((int)Argon2.Kernel.Vector128Portable)]
    [InlineData((int)Argon2.Kernel.Vector128Native)]
    public void Argon2_EveryKernel_MatchesTheRfc9106Vectors_AndLibargon2(int kernel)
    {
        string? Mismatch(JsonElement row)
        {
            var expected = Bytes(row[9]);
            var tag = new byte[expected.Length];
            Argon2.Hash((Argon2.Kernel)kernel, (Argon2Type)row[0].GetInt32(), row[1].GetInt32(), Bytes(row[5]), Bytes(row[6]),
                row[2].GetInt32(), row[3].GetInt32(), row[4].GetInt32(), tag, Bytes(row[7]), Bytes(row[8]));
            return tag.AsSpan().SequenceEqual(expected) ? null
                : $"{(Argon2.Kernel)kernel}: type {row[0]} v{row[1]} m={row[2]} t={row[3]} p={row[4]} tag {expected.Length} bytes";
        }

        AllMatch("rfc9106", Mismatch, 3);
        AllMatch("argon2", Mismatch, 1200);
    }

    private static string? CryptMismatch(byte[] password, string setting, string expected)
    {
        var actual = Bcrypt.Hash(password, setting);
        // PHP answers "*0" (or "*1") for a setting it refuses; LaraNet answers null.
        if (expected.StartsWith('*'))
            return actual is null ? null : $"{setting}: PHP refused, LaraNet made {actual}";
        return actual == expected ? null : $"{setting} ({Convert.ToHexStringLower(password)}): {actual}";
    }

    [Fact]
    public void Bcrypt_MatchesPhpCrypt_ForTwoA_TwoB_TwoY_On1560Vectors()
    {
        AllMatch("crypt", row => CryptMismatch(Bytes(row[0]), row[1].GetString()!, row[2].GetString()!), 1560);
        var rows = Section("crypt").EnumerateArray().ToList();
        Assert.Equal(["2a", "2b", "2y"], rows.Select(r => r[1].GetString()![1..3]).Distinct().Order());
        Assert.Contains(rows, r => Bytes(r[0]).Length > 72);
        Assert.Contains(rows, r => Bytes(r[0]).Contains((byte)0));
        Assert.Contains(rows, r => Bytes(r[0]).Any(b => b >= 0x80));
    }

    // OpenBSD's bcrypt (pyca/bcrypt) has no $2a$ countermeasure: for a few 8-bit passwords crypt_blowfish's $2a$
    // differs from it on purpose. LaraNet follows PHP there and matches OpenBSD everywhere else.
    [Fact]
    public void Bcrypt_MatchesOpenBsd_ForTwoB_AndForTwoAExceptCryptBlowfishsCountermeasure()
    {
        var differing = 0;
        AllMatch("openbsd", row =>
        {
            var password = Bytes(row[0]);
            var salt = row[1].GetString()!;
            var twoB = Bcrypt.Hash(password, "$2b$04$" + salt);
            if (twoB != row[3].GetString())
                return $"$2b$ {Convert.ToHexStringLower(password)}: {twoB}";
            var twoA = Bcrypt.Hash(password, "$2a$04$" + salt);
            if (twoA != row[4].GetString())
                return $"$2a$ (PHP) {Convert.ToHexStringLower(password)}: {twoA}";
            if (twoA != row[2].GetString())
            {
                Interlocked.Increment(ref differing);
                if (!password.Any(b => b >= 0x80))
                    return $"$2a$ differs from OpenBSD for an ASCII password: {Convert.ToHexStringLower(password)}";
            }
            return null;
        }, 400);
        Assert.Equal(Corpus.RootElement.GetProperty("tools").GetProperty("openbsdTwoAThatDifferFromPhp").GetInt32(), differing);
        Assert.True(differing > 0);
    }

    [Fact]
    public void PasswordHash_RoundTrips_VerifyAndInfoMatchPhp_On240Hashes()
    {
        AllMatch("passwordHash", row =>
        {
            var password = Encoding.UTF8.GetString(Bytes(row[2]));
            var hash = row[3].GetString()!;
            if (PasswordHashing.Verify(password, hash) != row[4].GetBoolean())
                return $"verify {hash}";
            if (PasswordHashing.Verify(password + "x", hash) != row[5].GetBoolean())
                return $"verify wrong {hash}";
            var info = PasswordHashing.GetInfo(hash);
            if (info.AlgoName != row[6].GetString())
                return $"algoName {info.AlgoName} for {hash}";
            var phpOptions = row[7].EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetInt32());
            if (phpOptions.Count != info.Options.Count || phpOptions.Any(p => !info.Options.TryGetValue(p.Key, out var v) || v != p.Value))
                return $"options {string.Join(",", info.Options)} for {hash}";
            return null;
        }, 240);
    }
}
