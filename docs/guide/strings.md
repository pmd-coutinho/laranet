# Strings

`LaraNet.Core.Support.Str` and `Stringable` (`Str.Of(...)`) port Laravel 12's string helpers to .NET with code-point Unicode semantics (`Mb`), generated `voku/portable-ascii` transliteration tables (`AsciiTables.g.cs`) and generated `doctrine/inflector` English noun rules (`InflectorTables.g.cs`). See the [helpers parity table](../parity/helpers.md) for every method.

## Fluent strings

```csharp
using LaraNet.Core.Support;

string title = Str.Of("  hello_world  ")
    .Trim()
    .Headline()
    .Replace("World", "LaraNet")
    .Value; // "Hello LaraNet"
```

Common operations like `Trim`, `Ltrim`, `Rtrim`, `Lower`, `Upper`, `Title`, `Slug`, `Snake`, `Studly`, `Ascii`, `Limit`, `Squish`, `Replace`, `ChopStart`, `ChopEnd`, `Start` and `Finish` return the original `string` reference with zero allocations when no change is needed.

## Case, slugs, and inflection

- `Str.Slug`, `Str.Snake`, `Str.Camel`, `Str.Studly`, `Str.Pascal`, `Str.Kebab`, `Str.Title`, `Str.Apa`, `Str.Headline`, `Str.Ascii`, `Str.Transliterate`.
- `Str.Plural`, `Str.PluralStudly`, `Str.PluralPascal`, `Str.Singular` share `Pluralizer` (English noun inflection from `doctrine/inflector`). Note that M14's localization pluralizer (`MessageSelector`) selects translated message forms (`one|many`), which is a separate concern.

## Random strings, passwords, UUIDs and ULIDs

All generators use `RandomNumberGenerator` (CSPRNG):

- `Str.Random(length)`: exact 62-character ASCII alphanumeric alphabet.
- `Str.Password(length)`: cryptographically random password with letters, digits and symbols.
- `Str.Uuid()`: random UUID v4.
- `Str.OrderedUuid()`: Laravel 12's timestamp-first COMB UUID (48-bit 10-µs units + version 4, matching ramsey/uuid `CombGenerator`).
- `Str.Uuid7()`: monotonically increasing RFC 9562 time-ordered UUID v7 (12-bit `rand_a` counter within each millisecond).
- `Str.Ulid(time?)`: 26-character Crockford Base32 ULID, monotonic within the same millisecond and honouring explicit past timestamps.

In tests, `CreateUuidsUsing`, `CreateUlidsUsing`, `CreateRandomStringsUsing`, their `*Sequence` variants, `FreezeUuids` and `FreezeUlids` are scoped with `AsyncLocal` so parallel tests never interfere.

## Markdown (safe by default)

`Str.Markdown` and `Str.InlineMarkdown` use Markdig 1.6.0 (AOT-clean, same parser as M18 mail).

> **Security difference from Laravel:** LaraNet defaults to `HtmlInputMode.Strip` and `AllowUnsafeLinks = false` (`javascript:`, `vbscript:`, `file:`, and `data:` except `data:image/png|gif|jpeg|webp` on images are dropped — `<a>...</a>` with no `href`, matching league/commonmark safe mode, across inline, reference, and `<scheme:...>` autolinks including case, whitespace, HTML entity, and percent-encoded schemes). Laravel's defaults allow raw HTML and unsafe links. To opt in for trusted author-written Markdown only, pass `MarkdownOptions.Laravel`.

## Regular expressions

`Str.IsMatch`, `Str.Match`, `Str.MatchAll` and `Str.ReplaceMatches` accept PHP-style delimited patterns (`/pattern/flags`). Patterns are compiled with `RegexOptions.NonBacktracking` when supported, or fall back to the backtracking engine with a 100 ms timeout so catastrophic backtracking (ReDoS) cannot hang the server (note: a timed-out match fails open, returning `false` / `""`, matching PHP's `preg_match` hitting `pcre.backtrack_limit`). `Str.Is` uses linear-time glob matching.
