# Encryption

`LaraNet.Core.Encryption.Encrypter` is Laravel's encrypter. It writes the same payload format, a base64 JSON object with
`iv`, `value`, `mac` and `tag`, so Laravel and LaraNet decrypt each other's values with the same `APP_KEY`. The
[parity table](../parity/encryption.md) maps Laravel's API to LaraNet's; the
[M24 decision](../decisions/2026-12-18-m24-http-gates-crypt-errors.md) explains the differences.

## Configuration

```csharp
services.AddEncryption(); // app.key, app.previous_keys and app.cipher, else APP_KEY and APP_PREVIOUS_KEYS
```

- **Keys:** keys are read only in Laravel's `base64:` form. A raw key, an unknown cipher or a key of the wrong length
  fails at startup, not at the first request.
- **Ciphers:** `AES-256-CBC` (the default), `AES-128-CBC`, `AES-256-GCM` and `AES-128-GCM`.
- **Missing key:** without `APP_KEY`, a local, development or testing environment gets a random key per process. Any
  other environment refuses to start.
- **Rotation:** put the old keys, comma-separated, in `APP_PREVIOUS_KEYS`, and set the new one as `APP_KEY`. New values
  use the new key, and values written with any of the keys still decrypt.

## Use

Inject `Encrypter`:

```csharp
var token = encrypter.EncryptString("secret");     // Crypt::encryptString
var plain = encrypter.DecryptString(token);        // Crypt::decryptString

var payload = encrypter.Encrypt(value);            // Crypt::encrypt: PHP serialize() of the value
var back = encrypter.Decrypt(payload);             // Crypt::decrypt
```

A payload that fails to decrypt throws `DecryptException` with Laravel's message (`The MAC is invalid.`,
`The payload is invalid.`, `Could not decrypt the data.`). `Encrypter.AppearsEncrypted(value)` tells whether a string
looks like a payload. `EncryptBytes` and `DecryptBytes` work on raw bytes.

### Serialized values

`Encrypt` and `Decrypt` serialize the value as PHP's `serialize()` does, so Laravel's `Crypt::encrypt(['a' => 1])`
decrypts as a `PhpArray`. The safe subset is:

- `null`, booleans, integers, floats and strings;
- arrays (`PhpArray`) of those.

Objects, enums, references, custom serialization and escaped strings (`O:`, `o:`, `C:`, `E:`, `r:`, `R:`, `S:`) are refused, so a payload can never build a
type. To encrypt an object, encrypt its JSON with `EncryptString`.

## Encrypted Eloquent-style columns

`LaraNet.Data.Encryption` matches Laravel's `encrypted` casts on EF Core properties:

```csharp
protected override void OnModelCreating(ModelBuilder model)
{
    model.Entity<User>().Property(u => u.TwoFactorSecret).IsEncrypted(encrypter);                      // 'encrypted'
    model.Entity<User>().Property(u => u.Options).IsEncryptedJson(encrypter, AppJson.Default.Options); // 'encrypted:array'
}
```

The column holds `Crypt::encryptString($value)`, or the encrypted JSON of the value. Rows Laravel wrote are read, and
Laravel reads rows LaraNet wrote. Encrypted columns must be text, and they cannot be searched or indexed by value.

Each payload has a random IV, so `Where(u => u.TwoFactorSecret == code)` would compare the column with a fresh
encryption of `code` and match nothing; Laravel's casts behave the same way. With `AddLaraNetInterceptors()` (or
`options.AddEncryptedColumnGuard()` alone), such a query throws `InvalidOperationException` when it is compiled: an
encrypted property in `Where`, `OrderBy`/`ThenBy`, `GroupBy`, a join key, the predicate of `Any`, `Count`, `First` and
the like, `Min`/`Max` or `DistinctBy`. It follows projections, so `Select(u => u.TwoFactorSecret).Contains(code)`,
`.Distinct()`, `.Max()`, `.OrderBy(x => x)`, `.Union(...)` and a filter on `new { u.TwoFactorSecret }` throw too.
Reading the value, `== null` checks and `Concat` still work. The guard does not see raw SQL. To look rows up by a secret, keep a separate column with a
keyed hash of the value.

## Security

The MAC (CBC) or tag (GCM) is checked in constant time before anything is decrypted, so there is no padding oracle. Every
key's MAC is computed during rotation, so the time taken does not reveal which key matched. A payload with an unknown
cipher, a bad IV length, or a missing or extra tag is refused before decryption.
