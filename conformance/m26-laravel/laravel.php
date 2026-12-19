<?php

declare(strict_types=1);

require __DIR__ . '/vendor/autoload.php';

use Illuminate\Pipeline\Pipeline;
use Illuminate\Support\Arr;
use Illuminate\Support\Collection;
use Illuminate\Support\ItemNotFoundException;
use Illuminate\Support\LazyCollection;
use Illuminate\Support\Lottery;
use Illuminate\Support\MultipleItemsFoundException;
use Illuminate\Support\Number;
use Illuminate\Support\Pluralizer;
use Illuminate\Support\Sleep;
use Illuminate\Support\Str;

function captureException(callable $fn): array
{
    try {
        return ['ok' => true, 'value' => $fn()];
    } catch (Throwable $e) {
        return ['ok' => false, 'exception' => $e::class, 'message' => $e->getMessage()];
    }
}

$corpus = [
    'empty' => '',
    'ascii' => 'Hello, World! FooBar_baz-qux 123',
    'sentence' => 'the quick brown fox jumps over the lazy dog',
    'snake_input' => 'foo_bar_baz',
    'camel_input' => 'fooBarBaz',
    'studly_input' => 'FooBarBaz',
    'kebab_input' => 'foo-bar-baz',
    'accented_nfc' => 'Café résumé naïve São Paulo über Straße',
    'accented_nfd' => "Cafe\u{0301} re\u{0301}sume\u{0301} nai\u{0308}ve",
    'cjk' => '日本語テスト 中文测试 한국어 테스트',
    'emoji' => 'Hello 👋🌍🚀 family 👨‍👩‍👧‍👦 flag 🇧🇷 done',
    'whitespace' => "  \t\n\r\v\f\0  hello \u{00A0}\u{2003}\u{3000} world  \t\n",
    'long' => str_repeat('The quick brown fox jumps over the lazy dog. ', 10),
    'html' => '<p>Hello <b>world</b> & <script>alert(1)</script></p>',
    'path' => '/var/www/app/Http/Controllers/PostController.php',
    'numbers_mix' => 'Order #42: $1,234.50 (qty: 3)',
    'punct' => '---hello...world___foo///bar---',
    'headline_mix' => 'EmailNotification_sent-toUser2ID',
    'combining' => "a\u{0300}\u{0301}b\u{0302}c",
    'single_char' => 'é',
    'tabs_only' => "   \t\r\n   ",
];

$out = [];

// 1. Str
$strResults = [];
foreach ($corpus as $name => $s) {
    $strResults[$name] = [
        'slug_dash' => Str::slug($s),
        'slug_under' => Str::slug($s, '_'),
        'snake' => Str::snake($s),
        'snake_dash' => Str::snake($s, '-'),
        'camel' => Str::camel($s),
        'studly' => Str::studly($s),
        'pascal' => Str::pascal($s),
        'kebab' => Str::kebab($s),
        'title' => Str::title($s),
        'apa' => Str::apa($s),
        'headline' => Str::headline($s),
        'ascii' => Str::ascii($s),
        'transliterate' => Str::transliterate($s),
        'lower' => Str::lower($s),
        'upper' => Str::upper($s),
        'ucfirst' => Str::ucfirst($s),
        'lcfirst' => Str::lcfirst($s),
        'ucwords' => Str::ucwords($s),
        'ucsplit' => Str::ucsplit($s),
        'length' => Str::length($s),
        'reverse' => Str::reverse($s),
        'squish' => Str::squish($s),
        'trim' => Str::trim($s),
        'ltrim' => Str::ltrim($s),
        'rtrim' => Str::rtrim($s),
        'limit_10' => Str::limit($s, 10),
        'limit_10_end' => Str::limit($s, 10, '…'),
        'limit_10_words' => Str::limit($s, 10, '...', true),
        'words_3' => Str::words($s, 3),
        'words_3_end' => Str::words($s, 3, '…'),
        'wordCount' => Str::wordCount($s),
        'wordWrap_12' => Str::wordWrap($s, 12, "\n"),
        'mask_2_4' => Str::mask($s, '*', 2, 4),
        'mask_neg' => Str::mask($s, '*', -4, 2),
        'substr_2_5' => Str::substr($s, 2, 5),
        'substr_neg' => Str::substr($s, -5, 3),
        'charAt_0' => Str::charAt($s, 0),
        'charAt_neg' => Str::charAt($s, -1),
        'isAscii' => Str::isAscii($s),
        'deduplicate' => Str::deduplicate($s, ' '),
        'numbers' => Str::numbers($s),
        'initials' => Str::initials($s),
        'take_5' => Str::take($s, 5),
        'take_neg5' => Str::take($s, -5),
        'toBase64' => Str::toBase64($s),
    ];
}
$out['str_corpus'] = $strResults;

$out['str_slices'] = [
    'after' => [
        Str::after('This is my name', 'This is'),
        Str::after('This is my name', 'missing'),
        Str::after('a.b.c', '.'),
        Str::after('hello', ''),
    ],
    'afterLast' => [
        Str::afterLast('App\\Http\\Controllers\\Controller', '\\'),
        Str::afterLast('hello', '.'),
        Str::afterLast('a.b.c', '.'),
        Str::afterLast('hello', ''),
    ],
    'before' => [
        Str::before('This is my name', 'my name'),
        Str::before('This is my name', 'missing'),
        Str::before('a.b.c', '.'),
        Str::before('hello', ''),
    ],
    'beforeLast' => [
        Str::beforeLast('This is my name', 'is'),
        Str::beforeLast('a.b.c', '.'),
        Str::beforeLast('hello', 'missing'),
        Str::beforeLast('hello', ''),
    ],
    'between' => [
        Str::between('This is my name', 'This', 'name'),
        Str::between('[a] bc [d]', '[', ']'),
        Str::between('hello', '', 'l'),
        Str::between('hello', 'x', 'y'),
    ],
    'betweenFirst' => [
        Str::betweenFirst('[a] bc [d]', '[', ']'),
        Str::betweenFirst('hello', 'x', 'y'),
    ],
    'excerpt' => [
        Str::excerpt('This is my name', 'my', ['radius' => 3]),
        Str::excerpt('This is my name', 'name', ['radius' => 3, 'omission' => '(...)']),
        Str::excerpt('This is my name', 'missing', ['radius' => 3]),
        Str::excerpt('Café résumé naïve', 'résumé', ['radius' => 4]),
    ],
    'chop' => [
        Str::chopStart('https://laravel.com', 'https://'),
        Str::chopStart('https://laravel.com', ['http://', 'https://']),
        Str::chopEnd('app/Models/User.php', '.php'),
        Str::chopEnd('app/Models/User.php', ['.txt', '.php']),
    ],
    'start_finish_wrap' => [
        Str::start('this/string', '/'),
        Str::start('/this/string', '/'),
        Str::finish('this/string', '/'),
        Str::finish('this/string/', '/'),
        Str::wrap('Laravel', '"'),
        Str::wrap('Laravel', '<', '>'),
        Str::unwrap('"Laravel"', '"'),
        Str::unwrap('[Laravel]', '[', ']'),
    ],
    'pad' => [
        Str::padBoth('James', 10, '_'),
        Str::padBoth('James', 10),
        Str::padLeft('James', 10, '-='),
        Str::padRight('James', 10, '-'),
        Str::padBoth('Café', 8, '*'),
    ],
    'replace' => [
        Str::replace('8.x', '12.x', 'Laravel 8.x'),
        Str::replace('laravel', 'LaraNet', 'Laravel 12', false),
        Str::replaceArray('?', ['8:30', '9:00'], 'The event will take place between ? and ?'),
        Str::replaceFirst('the', 'a', 'the quick brown fox jumps over the lazy dog'),
        Str::replaceLast('the', 'a', 'the quick brown fox jumps over the lazy dog'),
        Str::replaceStart('Hello', 'LaraNet', 'Hello World Hello'),
        Str::replaceEnd('Hello', 'LaraNet', 'Hello World Hello'),
        Str::remove('e', 'Peter Piper picked a peck of pickled peppers.'),
        Str::remove('E', 'Peter Piper picked a peck of pickled peppers.', false),
        Str::swap(['Tacos' => 'Burritos', 'great' => 'fantastic'], 'Tacos are great!'),
        Str::substrReplace('1300', ':', 2),
        Str::substrReplace('1300', ':', 2, 0),
        Str::substrCount('If you like ice cream, you will like snow cones.', 'like'),
        Str::substrCount('If you like ice cream, you will like snow cones.', 'like', 10, 20),
        Str::position('Hello, World!', 'World'),
        Str::position('Hello, World!', 'missing'),
        Str::repeat('a', 5),
    ],
    'checks' => [
        'contains' => [
            Str::contains('This is my name', 'my'),
            Str::contains('This is my name', ['my', 'foo']),
            Str::contains('This is my name', 'MY', true),
            Str::containsAll('This is my name', ['my', 'name']),
            Str::doesntContain('This is my name', 'foo'),
        ],
        'startsEnds' => [
            Str::startsWith('This is my name', 'This'),
            Str::startsWith('This is my name', ['Foo', 'This']),
            Str::endsWith('This is my name', 'name'),
            Str::doesntStartWith('This is my name', 'Foo'),
            Str::doesntEndWith('This is my name', 'Foo'),
        ],
        'is' => [
            Str::is('foo/*', 'foo/bar/baz'),
            Str::is('foo/*', 'bar/baz'),
            Str::is(['foo/*', 'bar/*'], 'bar/baz'),
            Str::is('foo/*', 'FOO/bar', true),
            Str::is('foo/*', "foo/\nbar"),
        ],
        'isJson' => [
            Str::isJson('[1,2,3]'),
            Str::isJson('{"a":1}'),
            Str::isJson('not json'),
            Str::isJson(''),
        ],
        'isUuid' => [
            Str::isUuid('a0a2a2d2-0b87-4a18-83f2-2529882be2de'),
            Str::isUuid('not-a-uuid'),
        ],
        'isUlid' => [
            Str::isUlid('01ARZ3NDEKTSV4RRFFQ69G5FAV'),
            Str::isUlid('not-a-ulid'),
        ],
        'isUrl' => [
            Str::isUrl('https://laravel.com'),
            Str::isUrl('ftp://example.com'),
            Str::isUrl('https://laravel.com', ['http', 'https']),
            Str::isUrl('ftp://example.com', ['http', 'https']),
            Str::isUrl('not-a-url'),
        ],
        'parseCallback' => [
            Str::parseCallback('Class@method', 'foo'),
            Str::parseCallback('Class', 'foo'),
            Str::parseCallback('Class'),
        ],
    ],
    'regex' => [
        'isMatch' => [
            Str::isMatch('/foo (.*)/', 'foo bar'),
            Str::isMatch('/foo (.*)/', 'baz'),
        ],
        'match' => [
            Str::match('/bar/', 'foo bar'),
            Str::match('/foo (.*)/', 'foo bar'),
            Str::match('/nope/', 'foo bar'),
        ],
        'matchAll' => [
            Str::matchAll('/bar/', 'bar foo bar')->values()->all(),
            Str::matchAll('/f(\w*)/', 'bar fun bar fly')->values()->all(),
        ],
        'replaceMatches' => [
            Str::replaceMatches('/[^A-Za-z0-9]++/', '', '(+1) 501-555-1000'),
        ],
    ],
    'plural' => [
        'car' => [Str::plural('car'), Str::plural('car', 1), Str::plural('car', 2), Str::singular('cars')],
        'child' => [Str::plural('child'), Str::singular('children')],
        'person' => [Str::plural('person'), Str::singular('people')],
        'Car' => [Str::plural('Car'), Str::plural('CAR'), Str::singular('CARS')],
        'pluralStudly' => [Str::pluralStudly('VerifiedHuman'), Str::pluralStudly('UserFeedback')],
        'pluralPascal' => [Str::pluralPascal('VerifiedHuman')],
    ],
    'markdown' => [
        'basic' => Str::markdown('# Laravel'),
        'bold_code' => Str::markdown('**bold** and `code`'),
        'table' => Str::markdown("| a | b |\n|---|---|\n| 1 | 2 |"),
        'inline' => Str::inlineMarkdown('**Laravel**'),
        'inline_heading' => Str::inlineMarkdown('# Heading'),
        'safe_html_strip' => Str::markdown('<div>hi</div><script>x</script>', ['html_input' => 'strip', 'allow_unsafe_links' => false]),
        'safe_html_escape' => Str::markdown('<div>hi</div>', ['html_input' => 'escape', 'allow_unsafe_links' => false]),
        'safe_unsafe_link' => Str::markdown('[x](javascript:alert(1))', ['html_input' => 'strip', 'allow_unsafe_links' => false]),
        'safe_autolink_js' => Str::markdown('<javascript:alert(1)>', ['html_input' => 'strip', 'allow_unsafe_links' => false]),
        'safe_autolink_js_upper' => Str::markdown('<JAVASCRIPT:alert(1)>', ['html_input' => 'strip', 'allow_unsafe_links' => false]),
        'safe_autolink_vbscript' => Str::markdown('<vbscript:msgbox(1)>', ['html_input' => 'strip', 'allow_unsafe_links' => false]),
        'safe_autolink_data_b64' => Str::markdown('<data:text/html;base64,PHNjcmlwdD5hbGVydCgxKTwvc2NyaXB0Pg==>', ['html_input' => 'strip', 'allow_unsafe_links' => false]),
        'safe_autolink_file' => Str::markdown('<file:///etc/passwd>', ['html_input' => 'strip', 'allow_unsafe_links' => false]),
        'safe_inline_autolink_js' => Str::inlineMarkdown('<javascript:alert(1)>', ['html_input' => 'strip', 'allow_unsafe_links' => false]),
        'safe_ref_js' => Str::markdown("[x][r]\n\n[r]: javascript:alert(1)", ['html_input' => 'strip', 'allow_unsafe_links' => false]),
        'safe_entity_js' => Str::markdown('[x](&#106;avascript:alert(1))', ['html_input' => 'strip', 'allow_unsafe_links' => false]),
        'safe_space_js' => Str::markdown('[x]( javascript:alert(1) )', ['html_input' => 'strip', 'allow_unsafe_links' => false]),
        'safe_image_js' => Str::markdown('![x](javascript:alert(1))', ['html_input' => 'strip', 'allow_unsafe_links' => false]),
        'safe_image_data_png' => Str::markdown('![x](data:image/png;base64,AAAA)', ['html_input' => 'strip', 'allow_unsafe_links' => false]),
        'safe_image_data_svg' => Str::markdown('![x](data:image/svg+xml;base64,AAAA)', ['html_input' => 'strip', 'allow_unsafe_links' => false]),
        'safe_protocol_relative' => Str::markdown('[x](//evil.example/path)', ['html_input' => 'strip', 'allow_unsafe_links' => false]),
    ],
];

$out['stringable'] = [
    'chain' => Str::of('  Hello World  ')->trim()->lower()->replace('world', 'laranet')->title()->value(),
    'basename' => Str::of('/foo/bar/baz.php')->basename()->value(),
    'basename_suffix' => Str::of('/foo/bar/baz.php')->basename('.php')->value(),
    'dirname' => Str::of('/foo/bar/baz.php')->dirname()->value(),
    'dirname_2' => Str::of('/foo/bar/baz.php')->dirname(2)->value(),
    'classBasename' => Str::of('App\\Http\\Controllers\\PostController')->classBasename()->value(),
    'explode' => Str::of('foo bar baz')->explode(' ')->values()->all(),
    'split' => Str::of('one, two, three')->split('/[\s,]+/')->values()->all(),
    'stripTags' => Str::of('<p>Hello <b>World</b></p>')->stripTags()->value(),
    'stripTags_allow' => Str::of('<p>Hello <b>World</b></p>')->stripTags('<b>')->value(),
    'toBoolean' => [
        Str::of('true')->toBoolean(),
        Str::of('1')->toBoolean(),
        Str::of('false')->toBoolean(),
        Str::of('0')->toBoolean(),
        Str::of('yes')->toBoolean(),
    ],
    'toInteger' => Str::of('42')->toInteger(),
    'toFloat' => Str::of('3.14')->toFloat(),
    'hash_sha256' => Str::of('hello')->hash('sha256')->value(),
];

// 2. Arr
$nested = [
    'products' => [
        'desk' => ['price' => 100, 'meta' => ['color' => 'oak']],
        'chair' => ['price' => 50, 'meta' => ['color' => null]],
    ],
    'items' => [
        ['id' => 1, 'name' => 'a'],
        ['id' => 2, 'name' => 'b'],
    ],
    'a.b' => 'literal-dot',
    'a' => ['b' => 'nested-dot'],
    'empty' => [],
    'nullVal' => null,
];
$dotted = Arr::dot($nested);
$undotted = Arr::undot(['products.desk.price' => 100, 'products.chair.price' => 50, 'a.0' => 'x', 'a.1' => 'y', 'n' => null]);
$out['arr'] = [
    'get_nested' => Arr::get($nested, 'products.desk.price'),
    'get_missing_default' => Arr::get($nested, 'products.missing.price', 'fallback'),
    'get_null_vs_missing' => [
        'nullVal_with_default' => Arr::get($nested, 'nullVal', 'fallback'),
        'missing_with_default' => Arr::get($nested, 'missing', 'fallback'),
        'exists_nullVal' => Arr::exists($nested, 'nullVal'),
        'exists_missing' => Arr::exists($nested, 'missing'),
        'has_nullVal' => Arr::has($nested, 'nullVal'),
        'has_missing' => Arr::has($nested, 'missing'),
    ],
    'get_numeric_segment' => Arr::get($nested, 'items.1.name'),
    'get_literal_dot_wins' => Arr::get($nested, 'a.b'),
    'has_all' => Arr::hasAll($nested, ['products.desk.price', 'nullVal']),
    'has_any' => Arr::hasAny($nested, ['nope', 'products.desk.price']),
    'dot' => $dotted,
    'undot' => $undotted,
    'roundtrip_empty' => Arr::undot(Arr::dot(['empty' => [], 'sub' => ['x' => 1, 'y' => null]])),
    'only' => Arr::only(['name' => 'Desk', 'price' => 100, 'orders' => 10], ['name', 'price']),
    'except' => Arr::except(['name' => 'Desk', 'price' => 100, 'orders' => 10], ['price']),
    'onlyValues' => Arr::onlyValues(['a' => 1, 'b' => 2, 'c' => 3], [1, 3]),
    'exceptValues' => Arr::exceptValues(['a' => 1, 'b' => 2, 'c' => 3], [2]),
    'collapse' => Arr::collapse([[1, 2], [3, 4], [5]]),
    'flatten_inf' => Arr::flatten(['a' => [1, [2, [3]]], 'b' => 4]),
    'flatten_1' => Arr::flatten(['a' => [1, [2, [3]]], 'b' => 4], 1),
    'divide' => Arr::divide(['name' => 'Desk', 'price' => 100]),
    'crossJoin' => Arr::crossJoin([1, 2], ['a', 'b']),
    'isAssoc' => [Arr::isAssoc(['a' => 1]), Arr::isAssoc([1, 2, 3]), Arr::isAssoc([])],
    'isList' => [Arr::isList([1, 2, 3]), Arr::isList(['a' => 1]), Arr::isList([1 => 'a', 0 => 'b']), Arr::isList([])],
    'join' => [Arr::join(['Tailwind', 'Alpine', 'Laravel'], ', '), Arr::join(['Tailwind', 'Alpine', 'Laravel'], ', ', ', and ')],
    'pluck' => Arr::pluck($nested['items'], 'name'),
    'pluck_keyed' => Arr::pluck($nested['items'], 'name', 'id'),
    'prependKeysWith' => Arr::prependKeysWith(['name' => 'Desk', 'price' => 100], 'product.'),
    'query' => Arr::query(['name' => 'Taylor', 'order' => ['column' => 'created_at', 'direction' => 'desc']]),
    'toCssClasses' => Arr::toCssClasses(['p-4', 'font-bold' => true, 'bg-red' => false]),
    'toCssStyles' => Arr::toCssStyles(['background-color: blue', 'color: white' => true, 'font-bold' => false]),
    'wrap' => [Arr::wrap('str'), Arr::wrap(null), Arr::wrap([1, 2])],
    'sole' => [
        'ok' => captureException(fn () => Arr::sole([10])),
        'empty' => captureException(fn () => Arr::sole([])),
        'multi' => captureException(fn () => Arr::sole([1, 2])),
    ],
    'whereNotNull' => Arr::whereNotNull(['a' => 1, 'b' => null, 'c' => 0, 'd' => '']),
    'select' => Arr::select([['id' => 1, 'name' => 'a', 'secret' => 'x'], ['id' => 2, 'name' => 'b', 'secret' => 'y']], ['id', 'name']),
];

// 3. Collection & LazyCollection
$items = [
    'first' => ['name' => 'b', 'group' => 'x', 'score' => 20, 'meta' => ['k' => 'm1']],
    'second' => ['name' => 'a', 'group' => 'y', 'score' => 20, 'meta' => ['k' => 'm2']],
    'third' => ['name' => 'c', 'group' => 'x', 'score' => 10, 'meta' => ['k' => 'm1']],
    'fourth' => ['name' => 'a', 'group' => 'y', 'score' => 30, 'meta' => ['k' => 'm2']],
];
$col = collect($items);
$lazy = LazyCollection::make(function () use ($items) {
    foreach ($items as $k => $v) {
        yield $k => $v;
    }
});

$out['collections'] = [
    'filter_keeps_keys' => collect([10 => 'a', 20 => 'b', 30 => 'c'])->filter(fn ($v, $k) => $k !== 20)->all(),
    'values_reindexes' => collect([10 => 'a', 30 => 'c'])->values()->all(),
    'reject_keeps_keys' => collect(['a' => 1, 'b' => 2, 'c' => 3])->reject(fn ($v) => $v === 2)->all(),
    'sole_empty' => captureException(fn () => collect([])->sole()),
    'sole_multi' => captureException(fn () => collect([1, 2])->sole()),
    'sole_one' => captureException(fn () => collect([42])->sole()),
    'firstOrFail_empty' => captureException(fn () => collect([])->firstOrFail()),
    'chunk_preserves_keys' => collect(['a' => 1, 'b' => 2, 'c' => 3, 'd' => 4, 'e' => 5])->chunk(2)->map(fn ($c) => $c->all())->values()->all(),
    'chunkWhile' => collect(['a', 'a', 'b', 'b', 'b', 'a'])->chunkWhile(fn ($v, $k, $chunk) => $v === $chunk->last())->map(fn ($c) => $c->all())->values()->all(),
    'sliding' => collect([1, 2, 3, 4, 5])->sliding(3, 1)->map(fn ($c) => $c->values()->all())->values()->all(),
    'split' => collect([1, 2, 3, 4, 5])->split(3)->map(fn ($c) => $c->values()->all())->values()->all(),
    'splitIn' => collect([1, 2, 3, 4, 5, 6, 7])->splitIn(3)->map(fn ($c) => $c->values()->all())->values()->all(),
    'partition_keeps_keys' => collect(['a' => 1, 'b' => 2, 'c' => 3, 'd' => 4])->partition(fn ($v) => $v % 2 === 0)->map(fn ($c) => $c->all())->all(),
    'groupBy_nested' => $col->groupBy('meta.k', true)->map(fn ($g) => $g->keys()->all())->all(),
    'groupBy_multi' => $col->groupBy(['group', 'meta.k'], true)->map(fn ($g) => $g->map(fn ($h) => $h->keys()->all())->all())->all(),
    'sortBy_multi_stable' => $col->sortBy([['score', 'asc'], ['name', 'asc']])->keys()->all(),
    'unique_loose' => collect([1, '1', 2, '2', 2])->unique()->all(),
    'unique_strict' => collect([1, '1', 2, '2', 2])->uniqueStrict()->all(),
    'duplicates_strict' => collect([1, '1', 2, '2', 2])->duplicatesStrict()->all(),
    'countBy' => collect(['alice@gmail.com', 'bob@yahoo.com', 'carlos@gmail.com'])->countBy(fn ($e) => substr(strrchr($e, '@'), 1))->all(),
    'stats' => [
        'sum' => collect([1, 2, 3, 4])->sum(),
        'avg' => collect([1, 2, 3, 4])->avg(),
        'median_even' => collect([10, 10, 20, 40])->median(),
        'median_odd' => collect([10, 10, 20])->median(),
        'mode' => collect([10, 10, 20, 40])->mode(),
        'percentage' => collect([1, 1, 2, 2, 2])->percentage(fn ($v) => $v === 1),
    ],
    'diff_intersect' => [
        'diff' => collect([1, 2, 3, 4, 5])->diff([2, 4, 6])->all(),
        'diffKeys' => collect(['a' => 1, 'b' => 2, 'c' => 3])->diffKeys(['b' => 9])->all(),
        'intersect' => collect([1, 2, 3, 4, 5])->intersect([2, 4, 6])->all(),
        'intersectByKeys' => collect(['a' => 1, 'b' => 2, 'c' => 3])->intersectByKeys(['b' => 9, 'd' => 4])->all(),
        'union' => collect([1 => 'a', 2 => 'b'])->union([2 => 'B', 3 => 'c'])->all(),
    ],
    'combine_zip' => [
        'combine' => collect(['name', 'age'])->combine(['George', 29])->all(),
        'zip' => collect(['Chair', 'Desk'])->zip([100, 200])->map(fn ($c) => $c->all())->all(),
        'pipe' => collect([1, 2, 3])->pipe(fn ($c) => $c->sum()),
    ],
    'splice' => (function () {
        $c1 = collect([1, 2, 3, 4, 5]);
        $r1 = $c1->splice(2)->all();
        $c2 = collect([1, 2, 3, 4, 5]);
        $r2 = $c2->splice(1, 2, [9, 10])->all();
        $c3 = collect(['a' => 1, 'b' => 2, 'c' => 3]);
        $r3 = $c3->splice(1, 1)->all();
        return [
            'tail_removed' => $r1,
            'tail_left' => $c1->all(),
            'replace_removed' => $r2,
            'replace_left' => $c2->all(),
            'assoc_removed' => $r3,
            'assoc_left' => $c3->all(),
        ];
    })(),
    'lazy_matches_eager' => [
        'filter_keys' => $lazy->filter(fn ($v, $k) => $v['group'] === 'x')->keys()->all(),
        'chunk' => $lazy->chunk(2)->map(fn ($c) => $c->keys()->all())->values()->all(),
        'take' => LazyCollection::range(1, 100)->filter(fn ($n) => $n % 2 === 0)->take(5)->values()->all(),
    ],
];

// 4. Number
$locales = ['en', 'en_US', 'pt', 'pt_BR', 'es', 'fr', 'de', 'it', 'nl'];
$numberResults = [];
foreach ($locales as $loc) {
    $numberResults[$loc] = Number::withLocale($loc, fn () => [
        'format_1000' => Number::format(1000),
        'format_dec' => Number::format(1234.5678, precision: 2),
        'format_max' => Number::format(1234.5, maxPrecision: 2),
        'format_neg_zero' => Number::format(-0.4, precision: 0),
        'percentage' => Number::percentage(12.5, precision: 1),
        'currency_usd' => Number::currency(1234.5, 'USD'),
        'currency_eur' => Number::currency(1234.5, 'EUR'),
        'currency_jpy' => Number::currency(1234, 'JPY'),
        'fileSize_1024' => Number::fileSize(1024, precision: 1),
        'forHumans_1000' => Number::forHumans(1000),
        'forHumans_1234567' => Number::forHumans(1234567, precision: 2),
        'abbreviate_1000' => Number::abbreviate(1000),
        'abbreviate_1234567' => Number::abbreviate(1234567, precision: 2),
        'ordinal_1' => Number::ordinal(1),
        'ordinal_2' => Number::ordinal(2),
        'ordinal_3' => Number::ordinal(3),
        'ordinal_11' => Number::ordinal(11),
        'spell_42' => Number::spell(42),
        'spell_after' => Number::spell(10, after: 10),
        'spellOrdinal_1' => Number::spellOrdinal(1),
    ]);
}
$out['number'] = [
    'locales' => $numberResults,
    'clamp' => [
        Number::clamp(105, min: 10, max: 100),
        Number::clamp(5, min: 10, max: 100),
        Number::clamp(50, min: 10, max: 100),
    ],
    'pairs' => [
        Number::pairs(25, 10),
        Number::pairs(25, 10, offset: 0),
    ],
    'trim' => [
        Number::trim(12.0),
        Number::trim(12.340),
        Number::trim(12.345),
    ],
];

// 5. Lottery
Lottery::forceResultWithSequence([true, false, true, false]);
$out['lottery'] = [
    'seq' => [
        Lottery::odds(1, 2)->winner(fn () => 'win')->loser(fn () => 'lose')->choose(),
        Lottery::odds(1, 2)->winner(fn () => 'win')->loser(fn () => 'lose')->choose(),
        Lottery::odds(1, 2)->winner(fn () => 'win')->loser(fn () => 'lose')->choose(),
        Lottery::odds(1, 2)->winner(fn () => 'win')->loser(fn () => 'lose')->choose(),
    ],
    'alwaysWin' => (function () {
        Lottery::alwaysWin();
        $r = Lottery::odds(1, 1000)->winner(fn () => 'W')->loser(fn () => 'L')->choose();
        Lottery::determineResultsNormally();
        return $r;
    })(),
    'alwaysLose' => (function () {
        Lottery::alwaysLose();
        $r = Lottery::odds(1, 1)->winner(fn () => 'W')->loser(fn () => 'L')->choose();
        Lottery::determineResultsNormally();
        return $r;
    })(),
];
Lottery::determineResultsNormally();

// 6. Pipeline
$events = [];
$pipeResult = (new Pipeline())
    ->send(10)
    ->through([
        function ($passable, $next) use (&$events) {
            $events[] = "before1:$passable";
            $res = $next($passable + 5);
            $events[] = "after1:$res";
            return $res;
        },
        function ($passable, $next) use (&$events) {
            $events[] = "before2:$passable";
            $res = $next($passable * 2);
            $events[] = "after2:$res";
            return $res;
        },
    ])
    ->finally(function ($passable) use (&$events) {
        $events[] = "finally:$passable";
    })
    ->then(function ($passable) use (&$events) {
        $events[] = "dest:$passable";
        return $passable + 1;
    });
$out['pipeline'] = ['result' => $pipeResult, 'events' => $events];

// 7. Sleep (faked)
Sleep::fake();
$slept = [];
Sleep::whenFakingSleep(function ($duration) use (&$slept) {
    $slept[] = (int) round($duration->totalMicroseconds);
});
Sleep::for(2)->seconds()->and(500)->milliseconds();
Sleep::for(1)->minute();
Sleep::for(3)->milliseconds()->and(250)->microseconds();
Sleep::fake(false);
$out['sleep'] = ['slept_microseconds' => $slept];

echo json_encode($out, JSON_PRETTY_PRINT | JSON_UNESCAPED_UNICODE | JSON_UNESCAPED_SLASHES) . "\n";
