using System.Text;
using System.Text.Json.Nodes;
using LaraNet.Core.Configuration;
using LaraNet.Core.Encryption;
using LaraNet.Core.Pagination;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Encryption;

/// <summary>
/// M24: the encrypter's own rules: keys only from <c>base64:</c> <c>APP_KEY</c>/<c>APP_PREVIOUS_KEYS</c>, the MAC checked
/// (in constant time) before anything is decrypted, one message for every tampered CBC payload (no padding oracle),
/// rotation that tries every key, and serialized payloads that can never build an object.
/// </summary>
public sealed class EncrypterM24Tests
{
    private static readonly string[] Ciphers = ["aes-128-cbc", "aes-256-cbc", "aes-128-gcm", "aes-256-gcm"];

    private static Encrypter New(string cipher) => new(Encrypter.GenerateKey(cipher), cipher);

    private static JsonObject Fields(string payload) => JsonNode.Parse(Convert.FromBase64String(payload))!.AsObject();

    private static string Pack(JsonObject fields) => Convert.ToBase64String(Encoding.UTF8.GetBytes(fields.ToJsonString()));

    [Fact]
    public void Every_cipher_round_trips()
    {
        foreach (var cipher in Ciphers)
        {
            var encrypter = New(cipher);
            Assert.Equal("héllo", encrypter.DecryptString(encrypter.EncryptString("héllo")));
            Assert.Equal("", encrypter.DecryptString(encrypter.EncryptString("")));
            var fields = Fields(encrypter.EncryptString("x"));
            if (cipher.EndsWith("gcm", StringComparison.Ordinal))
            {
                Assert.Equal("", fields["mac"]!.GetValue<string>());
                Assert.Equal(16, Convert.FromBase64String(fields["tag"]!.GetValue<string>()).Length);
                Assert.Equal(12, Convert.FromBase64String(fields["iv"]!.GetValue<string>()).Length);
            }
            else
            {
                Assert.Equal(64, fields["mac"]!.GetValue<string>().Length);
                Assert.Equal("", fields["tag"]!.GetValue<string>());
                Assert.Equal(16, Convert.FromBase64String(fields["iv"]!.GetValue<string>()).Length);
            }
            // A fresh IV every time.
            Assert.NotEqual(encrypter.EncryptString("same"), encrypter.EncryptString("same"));
        }
    }

    [Fact]
    public void Serialize_flag()
    {
        var encrypter = New("aes-256-cbc");
        var array = new PhpArray();
        array.Set("id", 7L);
        array.Set("tags", new object[] { "a", "b" });
        var payload = encrypter.Encrypt(array);
        Assert.Equal("a:2:{s:2:\"id\";i:7;s:4:\"tags\";a:2:{i:0;s:1:\"a\";i:1;s:1:\"b\";}}", Encoding.UTF8.GetString(encrypter.DecryptBytes(payload)));
        var read = Assert.IsType<PhpArray>(encrypter.Decrypt(payload));
        Assert.Equal(7L, read["id"]);
        // encrypt($value, false) and decrypt($payload, false) leave the text alone.
        var raw = encrypter.Encrypt("plain", serialize: false);
        Assert.Equal("plain", encrypter.Decrypt(raw, unserialize: false));
        Assert.Equal("s:5:\"plain\";", encrypter.DecryptString(encrypter.Encrypt("plain")));
    }

    [Fact]
    public void Binary_values_use_the_byte_methods()
    {
        var encrypter = New("aes-128-gcm");
        byte[] binary = [0xff, 0x00, 0xfe, 0x80];
        var payload = encrypter.EncryptBytes(binary);
        Assert.Equal(binary, encrypter.DecryptBytes(payload));
        var error = Assert.Throws<DecryptException>(() => encrypter.DecryptString(payload));
        Assert.Contains("DecryptBytes", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Raw_keys_are_refused()
    {
        // Laravel also takes a raw 32-character APP_KEY; LaraNet only takes key:generate's base64: form.
        Assert.Throws<ArgumentException>(() => Encrypter.ParseKey("abcdefghijklmnopqrstuvwxyz012345"));
        Assert.Throws<ArgumentException>(() => Encrypter.ParseKey("base64:not base64!"));
        Assert.Throws<ArgumentException>(() => Encrypter.FromAppKey("base64:" + Convert.ToBase64String(new byte[32]), ["raw-previous-key-of-32-characters"]));
        // A key of the wrong length for the cipher.
        var error = Assert.Throws<ArgumentException>(() => Encrypter.FromAppKey("base64:" + Convert.ToBase64String(new byte[16])));
        Assert.StartsWith("Unsupported cipher or incorrect key length.", error.Message, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => new Encrypter(new byte[32], "aes-256-cfb"));
        Assert.Throws<ArgumentException>(() => New("aes-256-cbc").PreviousKeys([new byte[16]]));
    }

    [Fact]
    public void Keys_come_from_app_key()
    {
        var old = Encrypter.GenerateKey("aes-256-cbc");
        var current = Encrypter.GenerateKey("aes-256-cbc");
        var services = new ServiceCollection()
            .AddAppKey("base64:" + Convert.ToBase64String(current), "base64:" + Convert.ToBase64String(old))
            .AddEncryption()
            .BuildServiceProvider();
        var encrypter = services.GetRequiredService<Encrypter>();
        Assert.Equal("AES-256-CBC", encrypter.Cipher);
        Assert.Equal(current, encrypter.GetKey());
        Assert.Equal(old, Assert.Single(encrypter.GetPreviousKeys()));
        Assert.Equal("old", encrypter.DecryptString(new Encrypter(old, "aes-256-cbc").EncryptString("old")));
        Assert.Equal("new", new Encrypter(current, "aes-256-cbc").DecryptString(encrypter.EncryptString("new")));
    }

    [Fact]
    public void Unusable_keys_fail_at_startup()
    {
        var raw = new ServiceCollection().AddAppKey("not-a-base64-key").AddEncryption().BuildServiceProvider();
        Assert.Throws<InvalidOperationException>(() => EncryptionStartup.Validate(raw));
        var shortKey = new ServiceCollection().AddAppKey("base64:" + Convert.ToBase64String(new byte[16])).AddEncryption().BuildServiceProvider();
        Assert.Throws<InvalidOperationException>(() => EncryptionStartup.Validate(shortKey));
        var gcm = new ServiceCollection().AddAppKey("base64:" + Convert.ToBase64String(new byte[16])).AddEncryption("aes-128-gcm").BuildServiceProvider();
        EncryptionStartup.Validate(gcm);
    }

    [Fact]
    public void Mac_is_checked_before_decrypting()
    {
        var encrypter = New("aes-256-cbc");
        var fields = Fields(encrypter.EncryptString("secret value of two blocks!!"));
        // A value that is not even valid ciphertext: with a wrong MAC the answer is the MAC, never a decryption error.
        fields["value"] = Convert.ToBase64String(new byte[5]);
        Assert.Equal("The MAC is invalid.", Assert.Throws<DecryptException>(() => encrypter.DecryptBytes(Pack(fields))).Message);
        // A MAC of a different length, an empty MAC and a MAC in upper case all fail the same way.
        foreach (var mac in new[] { "", "00", fields["mac"]!.GetValue<string>().ToUpperInvariant() })
        {
            var copy = Fields(encrypter.EncryptString("x"));
            copy["mac"] = mac;
            Assert.Equal("The MAC is invalid.", Assert.Throws<DecryptException>(() => encrypter.DecryptBytes(Pack(copy))).Message);
        }
    }

    [Fact]
    public void No_padding_oracle()
    {
        // Flipping any bit of the ciphertext or IV (the classic padding-oracle probe) always gives the same answer.
        var encrypter = New("aes-128-cbc");
        var payload = encrypter.EncryptString("0123456789abcdef0123");
        var fields = Fields(payload);
        var value = Convert.FromBase64String(fields["value"]!.GetValue<string>());
        var iv = Convert.FromBase64String(fields["iv"]!.GetValue<string>());
        var messages = new HashSet<string>();
        for (var i = 0; i < value.Length; i++)
        {
            for (var bit = 0; bit < 8; bit++)
            {
                var tampered = (byte[])value.Clone();
                tampered[i] ^= (byte)(1 << bit);
                var copy = Fields(payload);
                copy["value"] = Convert.ToBase64String(tampered);
                messages.Add(Assert.Throws<DecryptException>(() => encrypter.DecryptBytes(Pack(copy))).Message);
            }
        }
        for (var i = 0; i < iv.Length; i++)
        {
            var tampered = (byte[])iv.Clone();
            tampered[i] ^= 1;
            var copy = Fields(payload);
            copy["iv"] = Convert.ToBase64String(tampered);
            messages.Add(Assert.Throws<DecryptException>(() => encrypter.DecryptBytes(Pack(copy))).Message);
        }
        Assert.Equal(["The MAC is invalid."], messages);
    }

    [Fact]
    public void Rotation_computes_every_mac()
    {
        foreach (var cipher in Ciphers)
        {
            var oldest = New(cipher);
            var older = New(cipher);
            var current = New(cipher).PreviousKeys([older.GetKey(), oldest.GetKey()]);
            Assert.Equal("a", current.DecryptString(oldest.EncryptString("a")));
            Assert.Equal("b", current.DecryptString(older.EncryptString("b")));
            Assert.Equal("c", current.DecryptString(current.EncryptString("c")));
            // New payloads use the current key only.
            Assert.Throws<DecryptException>(() => older.DecryptString(current.EncryptString("d")));
            // A key that is not in the list never decrypts.
            Assert.Throws<DecryptException>(() => current.DecryptString(New(cipher).EncryptString("e")));
        }
    }

    [Fact]
    public void Tags_are_checked_for_the_cipher()
    {
        var cbc = New("aes-256-cbc");
        var fields = Fields(cbc.EncryptString("x"));
        fields["tag"] = Convert.ToBase64String(new byte[16]);
        Assert.Equal("Unable to use tag because the cipher algorithm does not support AEAD.", Assert.Throws<DecryptException>(() => cbc.DecryptBytes(Pack(fields))).Message);

        var gcm = New("aes-256-gcm");
        foreach (var tag in new JsonNode?[] { null, "", Convert.ToBase64String(new byte[15]), Convert.ToBase64String(new byte[17]) })
        {
            var copy = Fields(gcm.EncryptString("x"));
            if (tag is null)
                copy.Remove("tag");
            else
                copy["tag"] = tag;
            Assert.Equal("Could not decrypt the data.", Assert.Throws<DecryptException>(() => gcm.DecryptBytes(Pack(copy))).Message);
        }
    }

    [Fact]
    public void Malformed_payloads_are_invalid()
    {
        var encrypter = New("aes-256-cbc");
        var good = Fields(encrypter.EncryptString("x"));
        foreach (var bad in new[]
                 {
                     "", "not base64 at all", Convert.ToBase64String("[]"u8), Convert.ToBase64String("{}"u8),
                     Convert.ToBase64String("{\"iv\":1,\"value\":\"\",\"mac\":\"\"}"u8),
                     Pack(new JsonObject { ["iv"] = Convert.ToBase64String(new byte[8]), ["value"] = good["value"]!.GetValue<string>(), ["mac"] = good["mac"]!.GetValue<string>() }),
                 })
            Assert.Equal("The payload is invalid.", Assert.Throws<DecryptException>(() => encrypter.DecryptBytes(bad)).Message);
    }

    [Fact]
    public void Serialized_objects_are_never_built()
    {
        // A payload with a valid MAC (made with the key) holding a PHP object still decrypts to an error, never an object.
        var encrypter = New("aes-256-cbc");
        var payload = encrypter.EncryptBytes("O:40:\"Illuminate\\Broadcasting\\PendingBroadcast\":0:{}"u8);
        Assert.Throws<DecryptException>(() => encrypter.Decrypt(payload));
        Assert.Equal("O:40:\"Illuminate\\Broadcasting\\PendingBroadcast\":0:{}", encrypter.Decrypt(payload, unserialize: false));
    }

    [Fact]
    public void Appears_encrypted()
    {
        var encrypter = New("aes-128-gcm");
        Assert.True(Encrypter.AppearsEncrypted(encrypter.EncryptString("x")));
        Assert.False(Encrypter.AppearsEncrypted("plain text"));
        Assert.False(Encrypter.AppearsEncrypted(null));
        Assert.False(Encrypter.AppearsEncrypted(Convert.ToBase64String("{\"iv\":\"a\",\"value\":\"b\",\"mac\":null}"u8)));
        Assert.True(Encrypter.AppearsEncrypted(Convert.ToBase64String("{\"iv\":\"a\",\"value\":\"b\",\"mac\":\"\"}"u8)));
    }

    [Fact]
    public void Keys_are_copied()
    {
        var key = Encrypter.GenerateKey("aes-256-cbc");
        var encrypter = new Encrypter(key, "aes-256-cbc");
        var payload = encrypter.EncryptString("x");
        key[0] ^= 0xff;
        encrypter.GetKey()[1] ^= 0xff;
        Assert.Equal("x", encrypter.DecryptString(payload));
    }
}
