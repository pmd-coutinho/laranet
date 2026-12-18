using Xunit;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LaraNet.Core.Encryption;

namespace LaraNet.Tests.Encryption;

/// <summary>
/// M24: <c>Crypt</c> against Laravel 12's <c>Encrypter</c>, both ways. PHP's payloads (recorded) are decrypted here; the
/// payloads LaraNet makes are regenerated here byte for byte (fixed IVs) and must be the ones PHP decrypted when the
/// recording was made, with every verdict a success. When <c>LARANET_PHP</c> names a PHP binary and the recorder's
/// vendor directory is installed, a live round trip runs too.
/// </summary>
public sealed class CryptConformanceM24Tests
{
    private static readonly string[] Ciphers = ["aes-128-cbc", "aes-256-cbc", "aes-128-gcm", "aes-256-gcm"];

    private static JsonNode Crypt => M24Recording.Section("crypt");

    private static JsonNode Entry(string cipher) => Crypt["ciphers"]![cipher]!;

    private static Encrypter Current(string cipher) => new(Encrypter.ParseKey(Entry(cipher)["key"]!.GetValue<string>()), cipher);

    private static byte[] Previous(string cipher) => Encrypter.ParseKey(Entry(cipher)["previous"]!.GetValue<string>());

    private static byte[] B64(JsonNode? node) => Convert.FromBase64String(node!.GetValue<string>());

    [Fact]
    public void Laravel_string_payloads_decrypt_in_laranet()
    {
        foreach (var cipher in Ciphers)
        {
            var encrypter = Current(cipher);
            foreach (var item in Entry(cipher)["strings"]!.AsArray())
                Assert.Equal(B64(item!["plaintext"]), encrypter.DecryptBytes(item["payload"]!.GetValue<string>()));
        }
    }

    [Fact]
    public void Laravel_serialized_payloads_decrypt_and_unserialize()
    {
        foreach (var cipher in Ciphers)
        {
            var encrypter = Current(cipher);
            foreach (var item in Entry(cipher)["values"]!.AsArray())
            {
                var payload = item!["payload"]!.GetValue<string>();
                var serialized = B64(item["serialized"]);
                Assert.Equal(serialized, encrypter.DecryptBytes(payload));
                // decrypt() unserializes; serializing the value again gives PHP's bytes.
                Assert.Equal(Encoding.UTF8.GetString(serialized), Encoding.UTF8.GetString(PhpSerializer.Serialize(encrypter.Decrypt(payload))));
            }
        }
    }

    [Fact]
    public void Payloads_of_previous_keys_decrypt_after_rotation()
    {
        foreach (var cipher in Ciphers)
        {
            var rotated = Current(cipher).PreviousKeys([Previous(cipher)]);
            var withoutPrevious = Current(cipher);
            foreach (var item in Entry(cipher)["previous_payloads"]!.AsArray())
            {
                var payload = item!["payload"]!.GetValue<string>();
                Assert.Equal(B64(item["plaintext"]), rotated.DecryptBytes(payload));
                var error = Assert.Throws<DecryptException>(() => withoutPrevious.DecryptBytes(payload));
                Assert.Equal(cipher.EndsWith("gcm", StringComparison.Ordinal) ? "Could not decrypt the data." : "The MAC is invalid.", error.Message);
            }
        }
        Assert.Equal("rotated", Crypt["rotation_reads_previous"]!.GetValue<string>());
    }

    [Fact]
    public void Tampered_payloads_fail_with_laravels_messages()
    {
        foreach (var cipher in Ciphers)
        {
            var encrypter = Current(cipher);
            foreach (var item in Entry(cipher)["tampered"]!.AsArray())
            {
                var name = cipher + " " + item!["case"]!.GetValue<string>();
                var payload = item["payload"]!.GetValue<string>();
                var expectedError = item["error"]?.GetValue<string>();
                if (expectedError is null)
                {
                    Assert.True(B64(item["result"]).AsSpan().SequenceEqual(encrypter.DecryptBytes(payload)), name);
                    continue;
                }
                var error = Assert.Throws<DecryptException>(() => encrypter.DecryptBytes(payload));
                Assert.True(expectedError == error.Message, $"{name}: expected \"{expectedError}\", got \"{error.Message}\"");
            }
        }
    }

    [Fact]
    public void Supported_ciphers_and_key_lengths_match_laravel()
    {
        foreach (var item in Crypt["supported"]!.AsArray())
        {
            var cipher = item!["cipher"]!.GetValue<string>();
            var length = item["length"]!.GetValue<int>();
            Assert.True(item["supported"]!.GetValue<bool>() == Encrypter.Supported(new byte[length], cipher), $"{cipher} with {length} bytes");
        }
        var error = Assert.Throws<ArgumentException>(() => new Encrypter(new byte[10], "aes-256-cbc"));
        Assert.StartsWith(Crypt["unsupported_message"]!.GetValue<string>(), error.Message, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ LaraNet -> PHP

    /// <summary>The payloads LaraNet makes for the recorder: the same keys, plaintexts and values, with IVs from a hash.</summary>
    internal static string LaraNetPayloads()
    {
        var root = new JsonObject();
        var ciphers = new JsonObject();
        foreach (var cipher in Ciphers)
        {
            var entry = Entry(cipher);
            var current = Current(cipher);
            var previous = new Encrypter(Previous(cipher), cipher);
            var strings = new JsonArray();
            var values = new JsonArray();
            var previousPayloads = new JsonArray();
            var index = 0;
            foreach (var item in entry["strings"]!.AsArray())
            {
                var plaintext = B64(item!["plaintext"]);
                strings.Add(new JsonObject { ["plaintext"] = item["plaintext"]!.GetValue<string>(), ["payload"] = current.EncryptWithIv(plaintext, Iv(cipher, "string", index)) });
                previousPayloads.Add(new JsonObject { ["plaintext"] = item["plaintext"]!.GetValue<string>(), ["payload"] = previous.EncryptWithIv(plaintext, Iv(cipher, "previous", index)) });
                index++;
            }
            index = 0;
            foreach (var item in entry["values"]!.AsArray())
            {
                // LaraNet's own serializer writes the value it read from PHP's bytes.
                var serialized = PhpSerializer.Serialize(PhpSerializer.Unserialize(B64(item!["serialized"])));
                values.Add(new JsonObject { ["serialized"] = Convert.ToBase64String(serialized), ["payload"] = current.EncryptWithIv(serialized, Iv(cipher, "value", index)) });
                index++;
            }
            ciphers[cipher] = new JsonObject
            {
                ["key"] = entry["key"]!.GetValue<string>(),
                ["previous"] = entry["previous"]!.GetValue<string>(),
                ["strings"] = strings,
                ["values"] = values,
                ["previous_payloads"] = previousPayloads,
            };
        }
        root["ciphers"] = ciphers;
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }).ReplaceLineEndings("\n") + "\n";
    }

    private static byte[] Iv(string cipher, string kind, int index)
        => SHA256.HashData(Encoding.UTF8.GetBytes($"{cipher}/{kind}/{index}"))[..(cipher.EndsWith("gcm", StringComparison.Ordinal) ? 12 : 16)];

    [Fact]
    public void LaraNet_payloads_are_the_ones_laravel_decrypted()
    {
        var path = Path.Combine(M24Recording.Root(), "recorded", "laranet.json");
        var generated = LaraNetPayloads();
        if (Environment.GetEnvironmentVariable("LARANET_M24_RECORD") == "1")
            File.WriteAllText(path, generated);
        // Byte for byte: LaraNet's encryption and serializer are deterministic given the IV.
        Assert.Equal(File.ReadAllText(path), generated);
        var sha = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
        Assert.Equal(sha, Crypt["laranet_verdicts"]!["source_sha256"]!.GetValue<string>());
    }

    [Fact]
    public void Laravel_decrypts_every_laranet_payload()
    {
        var verdicts = Crypt["laranet_verdicts"]!["verdicts"]!.AsArray();
        // 4 ciphers, 6 strings, 6 previous-key strings, 20 values.
        Assert.Equal(4 * (6 + 6 + 20), verdicts.Count);
        foreach (var verdict in verdicts)
            Assert.True(verdict!["ok"]!.GetValue<bool>(), verdict.ToJsonString());
    }

    [Fact]
    public void Live_round_trip_with_php_when_available()
    {
        var php = Environment.GetEnvironmentVariable("LARANET_PHP");
        var root = M24Recording.Root();
        if (string.IsNullOrEmpty(php) || !Directory.Exists(Path.Combine(root, "vendor")))
            return; // The recorded verdicts above cover the run without PHP.

        var script = Path.Combine(Path.GetTempPath(), $"laranet-m24-crypt-{Guid.NewGuid():N}.php");
        File.WriteAllText(script, """
            <?php
            require getenv('M24_ROOT') . '/vendor/autoload.php';
            $in = json_decode(stream_get_contents(STDIN), true);
            $out = [];
            foreach ($in as $item) {
                $e = new Illuminate\Encryption\Encrypter(base64_decode(substr($item['key'], 7)), $item['cipher']);
                $out[] = ['decrypted' => base64_encode($e->decryptString($item['payload'])), 'php_payload' => $e->encryptString(base64_decode($item['plaintext']))];
            }
            echo json_encode($out);
            """);
        try
        {
            var input = new JsonArray();
            var plaintexts = new List<byte[]>();
            foreach (var cipher in Ciphers)
            {
                var key = Encrypter.GenerateKey(cipher);
                var encrypter = new Encrypter(key, cipher);
                var plaintext = RandomNumberGenerator.GetBytes(37);
                plaintexts.Add(plaintext);
                input.Add(new JsonObject
                {
                    ["cipher"] = cipher,
                    ["key"] = "base64:" + Convert.ToBase64String(key),
                    ["plaintext"] = Convert.ToBase64String(plaintext),
                    ["payload"] = encrypter.EncryptBytes(plaintext),
                });
            }
            var start = new ProcessStartInfo(php, script) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            start.Environment["M24_ROOT"] = root;
            using var process = Process.Start(start)!;
            process.StandardInput.Write(input.ToJsonString());
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEnd();
            Assert.True(process.WaitForExit(60_000));
            Assert.True(process.ExitCode == 0, process.StandardError.ReadToEnd());
            var results = JsonNode.Parse(output)!.AsArray();
            for (var i = 0; i < Ciphers.Length; i++)
            {
                Assert.Equal(plaintexts[i], B64(results[i]!["decrypted"]));
                var encrypter = new Encrypter(Encrypter.ParseKey(input[i]!["key"]!.GetValue<string>()), Ciphers[i]);
                Assert.Equal(plaintexts[i], encrypter.DecryptBytes(results[i]!["php_payload"]!.GetValue<string>()));
            }
        }
        finally
        {
            File.Delete(script);
        }
    }
}
