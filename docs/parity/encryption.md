# M24 · Encryption: parity with Laravel 12

This table maps Laravel 12's encryption (`Illuminate\Encryption\Encrypter`, `EncryptionServiceProvider`, the `Crypt`
facade, the `encrypted` Eloquent casts, `MissingAppKeyException`) to LaraNet. The reference is `laravel/framework`
v12.77.0 on PHP 8.4 ([`conformance/m24-laravel`](../../conformance/m24-laravel)) and the
[encryption documentation](https://laravel.com/docs/12.x/encryption). The decision record is
[2026-12-18-m24-http-gates-crypt-errors.md](../decisions/2026-12-18-m24-http-gates-crypt-errors.md); the guide is
[Encryption](../guide/encryption.md).

Status words: **Same**, **Different**, **Extension** and **Left out**, as in the [storage table](storage.md). Test names
are `Class.Method` in `tests/LaraNet.Tests/Encryption/`. The code is `LaraNet.Core.Encryption`, beside `AppKey`; the
EF Core converters are in `LaraNet.Data` (`LaraNet.Data.Encryption`).

## The payload

`base64(json({"iv", "value", "mac", "tag"}))`, as Laravel writes it: `iv` is the base64 IV (16 bytes for CBC, 12 for
GCM), `value` the base64 ciphertext as `openssl_encrypt` returns it, `mac` the hex HMAC-SHA256 of `iv . value` keyed
with the raw key (empty for GCM), and `tag` the base64 GCM tag (empty for CBC); slashes are not escaped. Payloads
decrypt both ways: `CryptConformanceM24Tests.Laravel_string_payloads_decrypt_in_laranet` decrypts what PHP encrypted;
`CryptConformanceM24Tests.LaraNet_payloads_are_the_ones_laravel_decrypted` checks that the payloads LaraNet's code
produces (fixed IVs) are, byte for byte, the ones in `recorded/laranet.json`, and
`CryptConformanceM24Tests.Laravel_decrypts_every_laranet_payload` that PHP decrypted all 128 of them to the same values
when the recording was made (`run-laravel.sh` reads that file). With `LARANET_PHP` set,
`CryptConformanceM24Tests.Live_round_trip_with_php_when_available` also runs PHP live. The `value` is base64-decoded leniently, as
`openssl_decrypt` does (a GCM value with a stray character still decrypts in PHP, and here); the MAC or the GCM tag still
covers every decoded byte.

| Laravel | LaraNet | Status | Notes and test |
|---|---|---|---|
| `Crypt::encryptString`, `decryptString` | `Encrypter.EncryptString`, `DecryptString` (inject `Encrypter`) | Same | `CryptConformanceM24Tests.Laravel_string_payloads_decrypt_in_laranet`, `EncrypterM24Tests.Every_cipher_round_trips` |
| `Crypt::encrypt($value)`, `decrypt($payload)` with `serialize` | `Encrypt(value)`, `Decrypt(payload)` with PHP's `serialize` format, for the safe subset below | Different | `PhpSerializeM24Tests` and `CryptConformanceM24Tests.Laravel_serialized_payloads_decrypt_and_unserialize` |
| `encrypt($value, false)`, `decrypt($payload, false)` | `Encrypt(string, serialize: false)`, `Decrypt(payload, unserialize: false)` | Same | `EncrypterM24Tests.Serialize_flag` |
| Binary strings | `EncryptBytes`, `DecryptBytes` | Extension | A PHP string is bytes; a .NET `string` is text, so `DecryptString` refuses bytes that are not UTF-8. `EncrypterM24Tests.Binary_values_use_the_byte_methods` |
| Ciphers `aes-128-cbc`, `aes-256-cbc`, `aes-128-gcm`, `aes-256-gcm` (case-insensitive) | The same four | Same | `CryptConformanceM24Tests.Laravel_string_payloads_decrypt_in_laranet` covers all four |
| `new Encrypter($key, $cipher)`: `Unsupported cipher or incorrect key length. Supported ciphers are: ...` | The same message (`ArgumentException`) | Same | `CryptConformanceM24Tests.Supported_ciphers_and_key_lengths_match_laravel` |
| `Encrypter::supported`, `generateKey`, `appearsEncrypted`, `getKey`, `getAllKeys`, `getPreviousKeys`, `previousKeys` | `Supported`, `GenerateKey`, `AppearsEncrypted`, `GetKey`, `GetAllKeys`, `GetPreviousKeys`, `PreviousKeys` | Same | `EncrypterM24Tests.Appears_encrypted`, `EncrypterM24Tests.Keys_are_copied` |
| `DecryptException` messages: `The payload is invalid.`, `The MAC is invalid.`, `Could not decrypt the data.`, `Unable to use tag because the cipher algorithm does not support AEAD.` | The same exception name and messages | Same | Tampered MACs, IVs, values and tags, a missing or extra tag, bad lengths, bad base64 and JSON: `CryptConformanceM24Tests.Tampered_payloads_fail_with_laravels_messages`, `EncrypterM24Tests.Tags_are_checked_for_the_cipher`, `EncrypterM24Tests.Malformed_payloads_are_invalid` |
| `EncryptException` | The same | Same | |

## Keys and rotation

| Laravel | LaraNet | Status | Notes and test |
|---|---|---|---|
| `APP_KEY` with `base64:`, `app.cipher` | `services.AddEncryption()` reads `app.key`, `app.previous_keys` and `app.cipher` (M22), else `APP_KEY`, `APP_PREVIOUS_KEYS` | Same | `EncrypterM24Tests.Keys_come_from_app_key` |
| A key without `base64:` is used as raw bytes | Refused at startup: `APP_KEY must start with "base64:"` | Different | Stricter: `key:generate` always writes `base64:`, and a raw key is a typed string with less entropy. `EncrypterM24Tests.Raw_keys_are_refused` |
| `MissingAppKeyException` when the encrypter is first used | M17's startup check (`AppKeyStartup`): the application fails to build outside local, development and testing | Different | Checked once at startup (M17's `ReviewFindingsM17Tests.m5_AnEphemeralAppKey_FailsStartupInProduction_AndWarnsInDevelopment`); a key that is not `base64:`, or of the wrong length for the cipher, fails the build too: `EncrypterM24Tests.Unusable_keys_fail_at_startup` |
| `APP_PREVIOUS_KEYS`: the MAC is computed with every key, then the first key whose MAC matches decrypts | The same; the comparison is constant-time and every key's MAC is always computed, so the time does not depend on which key matched | Same | `CryptConformanceM24Tests.Payloads_of_previous_keys_decrypt_after_rotation`, `EncrypterM24Tests.Rotation_computes_every_mac` |
| GCM: each key is tried until one decrypts | Every key is tried, and the first that decrypts wins | Same answers | `CryptConformanceM24Tests.Payloads_of_previous_keys_decrypt_after_rotation` |

## Security

| Property | How | Test |
|---|---|---|
| The MAC is checked before any decryption, in constant time | `CryptographicOperations.FixedTimeEquals` over the hex MAC; no key whose MAC failed is ever used to decrypt | `EncrypterM24Tests.Mac_is_checked_before_decrypting` |
| No padding oracle | A CBC payload is decrypted only after its MAC verified, and a padding failure after that is the same `Could not decrypt the data.` | `EncrypterM24Tests.No_padding_oracle` |
| Unknown ciphers, bad key and IV lengths, a missing or extra tag | Refused with Laravel's messages | `CryptConformanceM24Tests.Tampered_payloads_fail_with_laravels_messages`, `EncrypterM24Tests.Tags_are_checked_for_the_cipher` |
| `unserialize` of an attacker's payload (Laravel's CVE-2018-15133 class of bug) | Never reached for a payload that fails the MAC; and even with a valid MAC, only the subset below is read | `PhpSerializeM24Tests.Objects_references_and_custom_serialization_are_refused`, `EncrypterM24Tests.Serialized_objects_are_never_built` |

## The PHP `serialize` subset

`Encrypt` writes and `Decrypt` reads exactly these PHP values, mapped to .NET as shown:

| PHP | Serialized | .NET |
|---|---|---|
| `null` | `N;` | `null` |
| `bool` | `b:0;`, `b:1;` | `bool` |
| `int` (64-bit) | `i:42;` | `long` (an `int` is written as `long`) |
| `float`, `INF`, `-INF`, `NAN` | `d:0.1;` (PHP's shortest round-trip digits, `serialize_precision` -1) | `double` (a `float` or `decimal` is written as `double`) |
| `string` (UTF-8) | `s:5:"hello";`, the length in bytes | `string` |
| `array` with `int` and `string` keys, nested | `a:2:{i:0;s:1:"a";s:1:"k";i:1;}` | `PhpArray` (M23's ordered map); a list or dictionary is written as one |

Everything else is refused with a `DecryptException` (`The payload contains a serialized value LaraNet does not read`):
objects (`O:`), custom serialization (`C:`), enums (`E:`), references (`r:`, `R:`), the old `S:` escaped string,
nesting deeper than 64 levels, a declared length that does not match, trailing bytes, input over 16 MiB and more
than 1,000,000 array entries in all (PHP has no such caps; its `memory_limit` ends one request). Arrays index their keys
past 16 entries, so reading many keys is linear (`ReviewFixesM24DataTests.Unserializing_many_keys_is_linear`,
`ReviewFixesM24DataTests.Unserialize_caps_the_entries_and_the_input`). Writing a .NET object other
than those above throws `ArgumentException`. `PhpSerializeM24Tests` checks floats (`Floats_are_written_as_php_writes_them`), round trips
(`Php_values_round_trip_byte_for_byte`) and refusals against strings PHP's own `serialize` produced. PHP reads a value
followed by junk (`i:1;junk`); LaraNet refuses trailing bytes (stricter,
`PhpSerializeM24Tests.Malformed_input_is_refused_where_php_refuses_it`).

## Eloquent casts and cookies

| Laravel | LaraNet | Status | Notes and test |
|---|---|---|---|
| `encrypted` cast (`encryptString`) | `property.IsEncrypted(encrypter)`, an EF Core `EncryptedStringConverter` | Same | Readable by a Laravel app with the same key. `EncryptedConverterM24Tests.Encrypted_string_round_trips_through_ef`, `EncryptedConverterM24Tests.Rows_laravel_wrote_are_read` (recorded Laravel payloads, current and previous key), `EncryptedConverterM24Tests.A_tampered_column_does_not_read` |
| `encrypted:array`, `encrypted:object`, `encrypted:collection`, `AsEncryptedArrayObject` (JSON, then `encryptString`) | `property.IsEncryptedJson(encrypter, jsonTypeInfo)`, `EncryptedJsonConverter<T>` | Same | `EncryptedConverterM24Tests.Encrypted_json_round_trips_through_ef` |
| `where('secret', $value)`, `orderBy('secret')` on an encrypted column: the query runs and matches nothing (each payload has a random IV) | `EncryptedQueryGuard` throws `InvalidOperationException` when a query is compiled with an encrypted property in `Where`, `OrderBy`/`ThenBy`, `GroupBy`, a join key, a predicate of `Any`/`All`/`Count`/`First`/`Single`/`Last`, `Min`/`Max` or `DistinctBy`; after a projection of the value (`Select(r => r.Secret)`, `new { r.Secret }`, a DTO) the same, plus `Contains`, `Distinct`, `Min`, `Max`, `Union`, `Intersect`, `Except` and `SequenceEqual` on it; a null check, reading a projection and `Concat` still work | Different | Stricter: a silent empty result or a ciphertext order becomes an error. `AddLaraNetInterceptors` adds the guard, or `options.AddEncryptedColumnGuard()` alone. It does not see raw SQL. `ReviewFixesM24DataTests.Filtering_sorting_or_grouping_on_an_encrypted_column_throws`, `ReviewFixesM24DataTests.Operators_on_a_projected_encrypted_value_throw`, `ReviewFixesM24DataTests.Reading_a_projected_encrypted_value_still_works`, `ReviewFixesM24DataTests.Reading_and_null_checks_on_an_encrypted_column_still_work`, `ReviewFixesM24DataTests.Without_the_guard_the_query_quietly_matches_nothing` |
| `Model::encryptUsing($encrypter)` | Pass another `Encrypter` to the converter | Same | |
| Cookies and the session encrypted with `APP_KEY` (`EncryptCookies`) | Unchanged: ASP.NET Core Data Protection (M9) | Different | Existing cookies and sessions keep working, nothing is weakened; a LaraNet cookie still cannot be read by a Laravel app. A decision, not a code change: M9's cookie tests still cover it. |
