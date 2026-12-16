using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using LaraNet.Core.Hashing;
using Xunit;

namespace LaraNet.Tests.Auth;

/// <summary>
/// M17 hashing: bcrypt and Argon2 in PHP's formats. Laravel's side was recorded by
/// <c>conformance/m17-laravel/laravel.php</c> (Laravel 12.77, PHP 8.4) into <c>recorded/laravel.json</c>.
/// </summary>
public sealed class HashingM17Tests
{
    internal static readonly JsonDocument Laravel = JsonDocument.Parse(File.ReadAllText(Path.Combine(ConformanceRoot(), "recorded", "laravel.json")));

    internal static string ConformanceRoot([CallerFilePath] string path = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, "..", "..", "..", "conformance", "m17-laravel"));

    public static TheoryData<string, string, string> LaravelHashes()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var entry in Laravel.RootElement.GetProperty("hashes").EnumerateArray())
            data.Add(entry.GetProperty("config").GetString()!, entry.GetProperty("password").GetString()!, entry.GetProperty("hash").GetString()!);
        return data;
    }

    [Theory]
    [MemberData(nameof(LaravelHashes))]
    public void EveryHashLaravelMadeVerifiesAndAWrongPasswordDoesNot(string config, string password, string hash)
    {
        Assert.True(PasswordHashing.Verify(password, hash), $"{config}: {hash}");
        // bcrypt ignores bytes after the 72nd, as PHP does (BcryptBeyond72BytesIsIgnored covers it).
        if (!hash.StartsWith("$2", StringComparison.Ordinal) || Encoding.UTF8.GetByteCount(password) < 72)
        {
            Assert.False(PasswordHashing.Verify(password + "x", hash), config);
            Assert.False(PasswordHashing.Verify(password.ToUpperInvariant() == password ? password + " " : password.ToUpperInvariant(), hash), config);
        }
    }

    [Fact]
    public void InfoMatchesPasswordGetInfoForEveryLaravelHash()
    {
        foreach (var entry in Laravel.RootElement.GetProperty("hashes").EnumerateArray())
        {
            var info = PasswordHashing.GetInfo(entry.GetProperty("hash").GetString());
            var expected = entry.GetProperty("info");
            Assert.Equal(expected.GetProperty("algo").GetString(), info.Algo);
            Assert.Equal(expected.GetProperty("algoName").GetString(), info.AlgoName);
            foreach (var option in expected.GetProperty("options").EnumerateObject())
                Assert.Equal(option.Value.GetInt32(), info.Options[option.Name]);
            Assert.Equal(expected.GetProperty("options").EnumerateObject().Count(), info.Options.Count);
        }
    }

    [Fact]
    public void InfoIsHashedNeedsRehashAndVerifyConfigurationMatchLaravelForEveryProbe()
    {
        var bcrypt = new HashManager(new HashingOptions());
        var argon2id = bcrypt.Driver("argon2id");
        var small = new HashOptions { Memory = 1024, Time = 2, Threads = 2 };
        var count = 0;
        foreach (var probe in Laravel.RootElement.GetProperty("probes").EnumerateArray())
        {
            var value = probe.GetProperty("value").GetString()!;
            var info = bcrypt.Info(value);
            var expected = probe.GetProperty("info");
            Assert.Equal(expected.GetProperty("algo").ValueKind == JsonValueKind.Null ? null : expected.GetProperty("algo").GetString(), info.Algo);
            Assert.Equal(expected.GetProperty("algoName").GetString(), info.AlgoName);
            Assert.Equal(probe.GetProperty("isHashed").GetBoolean(), bcrypt.IsHashed(value));
            Assert.True(probe.GetProperty("bcryptNeedsRehash").GetBoolean() == bcrypt.NeedsRehash(value), value);
            Assert.True(probe.GetProperty("bcryptNeedsRehashRounds4").GetBoolean() == bcrypt.NeedsRehash(value, new HashOptions { Rounds = 4 }), value);
            Assert.True(probe.GetProperty("argon2idNeedsRehash").GetBoolean() == argon2id.NeedsRehash(value), value);
            Assert.True(probe.GetProperty("argon2idNeedsRehashSmall").GetBoolean() == argon2id.NeedsRehash(value, small), value);
            Assert.True(probe.GetProperty("bcryptVerifyConfiguration").GetBoolean() == bcrypt.VerifyConfiguration(value), value);
            count++;
        }
        Assert.True(count > 30);
    }

    [Fact]
    public void EdgeCasesMatchPasswordVerifyAndLaravelsCheck()
    {
        var hasher = new HashManager(new HashingOptions());
        foreach (var edge in Laravel.RootElement.GetProperty("edges").EnumerateArray())
        {
            var name = edge.GetProperty("case").GetString();
            var value = edge.GetProperty("value").GetString()!;
            var hash = edge.GetProperty("hash").GetString()!;
            Assert.True(edge.GetProperty("password_verify").GetBoolean() == PasswordHashing.Verify(value, hash), name);
            var check = edge.GetProperty("check").GetString()!;
            if (check.StartsWith("RuntimeException: ", StringComparison.Ordinal))
            {
                var error = Assert.Throws<InvalidOperationException>(() => hasher.Check(value, hash));
                Assert.Equal(check["RuntimeException: ".Length..], error.Message);
            }
            else
            {
                Assert.True(bool.Parse(check) == hasher.Check(value, hash), name);
            }
        }
    }

    [Fact]
    public void MakeRefusesANulCharacterAsPhpDoes()
    {
        Assert.Equal("RuntimeException: Bcrypt hashing not supported.", Laravel.RootElement.GetProperty("makeErrors").GetProperty("nul").GetString());
        Assert.Throws<ArgumentException>(() => new HashManager().Make("a\0b"));
    }

    [Fact]
    public void CryptOverRawBytesMatchesPhpForEveryBcryptVariant()
    {
        var count = 0;
        foreach (var entry in Laravel.RootElement.GetProperty("crypt").EnumerateArray())
        {
            var password = Convert.FromBase64String(entry.GetProperty("passwordBase64").GetString()!);
            var setting = entry.GetProperty("setting").GetString()!;
            Assert.Equal(entry.GetProperty("hash").GetString(), Bcrypt.Hash(password, setting));
            count++;
        }
        Assert.Equal(24, count);
    }

    [Fact]
    public void LaraNetHashesHaveExactlyPhpsShapeAndDefaults()
    {
        var hasher = new HashManager();
        var bcrypt = hasher.Make("password");
        Assert.Matches(@"^\$2y\$12\$[./A-Za-z0-9]{53}$", bcrypt);
        Assert.True(hasher.Check("password", bcrypt));
        Assert.False(hasher.NeedsRehash(bcrypt));
        Assert.True(hasher.NeedsRehash(bcrypt, new HashOptions { Rounds = 13 }));

        var argon = hasher.Driver("argon2id").Make("password");
        Assert.Matches(@"^\$argon2id\$v=19\$m=65536,t=4,p=1\$[A-Za-z0-9+/]{22}\$[A-Za-z0-9+/]{43}$", argon);
        Assert.True(hasher.Driver("argon2id").Check("password", argon));
        Assert.False(hasher.Driver("argon2id").NeedsRehash(argon));
        // Laravel's default driver is bcrypt: an Argon2 hash needs rehashing, and Check refuses it (verify on).
        Assert.True(hasher.NeedsRehash(argon));
        Assert.Throws<InvalidOperationException>(() => hasher.Check("password", argon));
        Assert.True(new HashManager(new HashingOptions { Verify = false }).Check("password", argon));

        var argon2i = hasher.Driver("argon").Make("pw", new HashOptions { Memory = 1024, Time = 2, Threads = 2 });
        Assert.StartsWith("$argon2i$v=19$m=1024,t=2,p=2$", argon2i);
        Assert.True(PasswordHashing.Verify("pw", argon2i));
    }

    [Fact]
    public void TheCostDefaultsAreNeverBelowLaravels()
    {
        var options = new HashingOptions();
        Assert.Equal("bcrypt", options.Driver);
        Assert.Equal(12, options.BcryptRounds);
        Assert.Equal(65536, options.ArgonMemory);
        Assert.Equal(4, options.ArgonTime);
        Assert.Equal(1, options.ArgonThreads);
        Assert.True(options.Verify);
        Assert.True(options.RehashOnLogin);
    }

    [Fact]
    public void BcryptLimitRefusesLongValuesWithLaravelsMessage()
    {
        var hasher = new HashManager(new HashingOptions { BcryptLimit = 8, BcryptRounds = 4 });
        var error = Assert.Throws<ArgumentException>(() => hasher.Make("123456789"));
        Assert.StartsWith("Value is too long to hash. Value must be less than 8 bytes.", error.Message);
        Assert.StartsWith("$2y$04$", hasher.Make("12345678"));
    }

    // RFC 9106 section 5: test vectors with a secret and associated data (m = 32 KiB, t = 3, p = 4, 32-byte tag).
    [Theory]
    [InlineData(Argon2Type.Argon2d, "512b391b6f1162975371d30919734294f868e3be3984f3c1a13a4db9fabe4acb")]
    [InlineData(Argon2Type.Argon2i, "c814d9d1dc7f37aa13f0d77f2494bda1c8de6b016dd388d29952a4c4672b6ce8")]
    [InlineData(Argon2Type.Argon2id, "0d640df58d78766c08c037a34a8b53c9d01ef0452d75b65eb52520e96b01e659")]
    public void Argon2MatchesTheRfc9106Vectors(Argon2Type type, string expected)
    {
        var password = Enumerable.Repeat((byte)0x01, 32).ToArray();
        var salt = Enumerable.Repeat((byte)0x02, 16).ToArray();
        var secret = Enumerable.Repeat((byte)0x03, 8).ToArray();
        var ad = Enumerable.Repeat((byte)0x04, 12).ToArray();
        var tag = new byte[32];
        Argon2.Hash(type, Argon2.Version13, password, salt, 32, 3, 4, tag, secret, ad);
        Assert.Equal(expected, Convert.ToHexStringLower(tag));
    }

    [Fact]
    public void Blake2bMatchesTheRfc7693Vector()
    {
        var output = new byte[64];
        Blake2b.Hash("abc"u8, output);
        Assert.Equal(
            "ba80a53f981c4d0d6a2797b69f12f6e94c212f14685ac4b74b12bb6fdbffa2d17d87c5392aab792dc252d5de4533cc9518d38aa8dbf1925ab92386edd4009923",
            Convert.ToHexStringLower(output));
    }

    [Theory]
    [InlineData(1028, 64, "d2eded04cd4003e68077415b19a5b0cdae2d618f24733dbd0a1ec1b395c9ec531bd3b22cf51dec89618f3853b6be2a846ac5497f25d7ed0c5de8897da72c0f74")]
    [InlineData(200, 32, "63c3d97a9f8894d5e043a707b0fee7f7ec4c049a23bbf1079df20b4165f9e22d")]
    [InlineData(0, 64, "786a02f742015903c6c6fd852552d272912f4740e15847618a86e217f71f5419d25e1031afee585313896444934eb04b903a685b1448b755d56f701afe9be2ce")]
    [InlineData(-128, 64, "865939e120e6805438478841afb739ae4250cf372653078a065cdcfffca4caf798e6d462b65d658fc165782640eded70963449ae1500fb0f24981d7727e22c41")]
    public void Blake2bMatchesPythonsHashlibAcrossBlockBoundaries(int length, int outLength, string expected)
    {
        // Expected values from Python's hashlib.blake2b. -128 means 128 zero bytes; otherwise bytes 0, 1, 2, ... (mod 256),
        // and 1028 is four rounds of 0..255 followed by "abcd".
        var input = length == -128 ? new byte[128] : Enumerable.Range(0, length).Select(i => (byte)i).ToArray();
        if (length == 1028)
            "abcd"u8.CopyTo(input.AsSpan(1024));
        var output = new byte[outLength];
        Blake2b.Hash(input, output);
        Assert.Equal(expected, Convert.ToHexStringLower(output));
    }

    [Fact]
    public void ACorruptedOrForeignHashNeverVerifies()
    {
        var hash = Laravel.RootElement.GetProperty("hashes")[3].GetProperty("hash").GetString()!;  // bcrypt rounds 4, "password"
        Assert.True(PasswordHashing.Verify("password", hash));
        for (var i = 7; i < hash.Length; i++)
        {
            var c = hash[i] == 'a' ? 'b' : 'a';
            var tampered = hash[..i] + c + hash[(i + 1)..];
            Assert.False(PasswordHashing.Verify("password", tampered), tampered);
        }
        Assert.False(PasswordHashing.Verify("password", "$2x$04$" + hash[7..]));
        Assert.False(PasswordHashing.Verify("password", "$2y$03$" + hash[7..]));
        Assert.False(PasswordHashing.Verify("password", hash[..^1]));
        Assert.False(PasswordHashing.Verify("password", "password"));
        Assert.False(PasswordHashing.Verify("password", "$argon2id$v=19$m=65536,t=4,p=1$$"));
        Assert.False(PasswordHashing.Verify("password", "$argon2id$v=19$m=4,t=1,p=1$c29tZXNhbHQ$aGFzaGhhc2g"));
    }

    [Fact]
    public void Utf8PasswordsHashAsPhpsByteStrings()
    {
        var hasher = new BcryptHasher(4);
        var hash = hasher.Make("pässwörd ✓ 🔑");
        Assert.True(Bcrypt.Hash(Encoding.UTF8.GetBytes("pässwörd ✓ 🔑"), hash) == hash);
    }
}
