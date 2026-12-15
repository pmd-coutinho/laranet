<?php
// M17 conformance: runs Laravel 12's own hashing, signed URL, remember-cookie and Sanctum token code, and prints
// the results as JSON (recorded/laravel.json). When recorded/laranet.json exists (written by the LaraNet test
// LaravelConformanceM17Tests with LARANET_RECORD_M17=1), it also verifies LaraNet's hashes and signed URLs with
// Laravel and records the answers, so the .NET tests check both directions without PHP.
// Run: nix shell nixpkgs#php84 nixpkgs#php84Packages.composer -c ./run-laravel.sh

require __DIR__.'/vendor/autoload.php';

use Illuminate\Config\Repository;
use Illuminate\Container\Container;
use Illuminate\Hashing\HashManager;
use Illuminate\Http\Request;
use Illuminate\Routing\Route;
use Illuminate\Routing\RouteCollection;
use Illuminate\Routing\UrlGenerator;
use Illuminate\Support\Carbon;
use Illuminate\Support\Str;

const APP_KEY = 'base64:4m4rGq0e3C1kM8hxv2a1+v6hL0k9sYdQ3c7lB5n8p2w=';
const PREVIOUS_KEY = 'base64:Zm9yIHJvdGF0aW9uIHRlc3RzIG9ubHkgLSBub3QgYSBzZWNyZXQ=';

function hasher(array $hashing): HashManager
{
    $app = new Container;
    $app->instance('config', new Repository(['hashing' => $hashing]));
    return new HashManager($app);
}

// Laravel 12's config/hashing.php as a new application ships it.
$defaults = [
    'driver' => 'bcrypt',
    'bcrypt' => ['rounds' => 12, 'verify' => true, 'limit' => null],
    'argon' => ['memory' => 65536, 'threads' => 1, 'time' => 4, 'verify' => true],
    'rehash_on_login' => true,
];
$small = ['driver' => 'bcrypt', 'bcrypt' => ['rounds' => 4, 'verify' => true], 'argon' => ['memory' => 1024, 'threads' => 2, 'time' => 2, 'verify' => true]];

$passwords = ['password', '', 'correct horse battery staple', "p\u{e4}ssw\u{f6}rd \u{2713} \u{1F511}", str_repeat('0123456789', 10), "~!@#\$%^&*()_+`-={}|[]\\:\";'<>?,./", 'pa ss'];

$out = ['php' => PHP_VERSION, 'laravel' => \Illuminate\Foundation\Application::VERSION, 'hashes' => []];

// 1. Hashes made by Laravel's Hash.
$configs = [
    ['label' => 'bcrypt default (12)', 'hashing' => $defaults, 'driver' => 'bcrypt', 'passwords' => [0, 2, 3]],
    ['label' => 'bcrypt rounds 4', 'hashing' => $small, 'driver' => 'bcrypt', 'passwords' => [0, 1, 2, 3, 4, 5, 6]],
    ['label' => 'bcrypt rounds 10', 'hashing' => ['driver' => 'bcrypt', 'bcrypt' => ['rounds' => 10]], 'driver' => 'bcrypt', 'passwords' => [0, 3]],
    ['label' => 'argon2id default', 'hashing' => $defaults, 'driver' => 'argon2id', 'passwords' => [0, 3]],
    ['label' => 'argon2id m=1024 t=2 p=2', 'hashing' => $small, 'driver' => 'argon2id', 'passwords' => [0, 1, 2, 3, 4, 5, 6]],
    ['label' => 'argon (argon2i) default', 'hashing' => $defaults, 'driver' => 'argon', 'passwords' => [0]],
    ['label' => 'argon (argon2i) m=1024 t=2 p=2', 'hashing' => $small, 'driver' => 'argon', 'passwords' => [0, 3, 5]],
];
foreach ($configs as $config) {
    $hash = hasher($config['hashing'])->driver($config['driver']);
    foreach ($config['passwords'] as $i) {
        $made = $hash->make($passwords[$i]);
        $out['hashes'][] = [
            'config' => $config['label'],
            'driver' => $config['driver'],
            'password' => $passwords[$i],
            'hash' => $made,
            'info' => $hash->info($made),
        ];
    }
}

// 2. password_get_info and needsRehash, as Laravel's default hasher (bcrypt 12) and argon2id (defaults) answer.
$bcrypt = hasher($defaults);
$argon2id = hasher($defaults)->driver('argon2id');
$probes = array_merge(array_column($out['hashes'], 'hash'), [
    'plain text', '', '$2a$04$Z8Gxo/KsxMRISDRYw/eks.ltS1.gNwG3UwtDkO1saHE5RfvdyXNse',
    '$2b$04$Z8Gxo/KsxMRISDRYw/eks.ltS1.gNwG3UwtDkO1saHE5RfvdyXNse',
    '$argon2id$m=65536,t=4,p=1$c29tZXNhbHRzb21lc2FsdA$5ZYxGUkTOdm9Ki4hNHv0mjhnnsyUUj7Ys6qyQsODy10',
    '$argon2id$v=16$m=65536,t=4,p=1$c29tZXNhbHRzb21lc2FsdA$5ZYxGUkTOdm9Ki4hNHv0mjhnnsyUUj7Ys6qyQsODy10',
]);
$out['probes'] = [];
foreach (array_unique($probes) as $probe) {
    $out['probes'][] = [
        'value' => $probe,
        'info' => password_get_info($probe),
        'isHashed' => $bcrypt->isHashed($probe),
        'bcryptNeedsRehash' => $bcrypt->needsRehash($probe),
        'bcryptNeedsRehashRounds4' => $bcrypt->needsRehash($probe, ['rounds' => 4]),
        'argon2idNeedsRehash' => $argon2id->needsRehash($probe),
        'argon2idNeedsRehashSmall' => $argon2id->needsRehash($probe, ['memory' => 1024, 'time' => 2, 'threads' => 2]),
        'bcryptVerifyConfiguration' => $bcrypt->verifyConfiguration($probe),
    ];
}

// 3. Edge cases of password_verify / Hash::check.
$abc = password_hash('abc', PASSWORD_BCRYPT, ['cost' => 4]);
$long = password_hash(str_repeat('x', 80), PASSWORD_BCRYPT, ['cost' => 4]);
$check = function (string $value, string $hash) use ($bcrypt) {
    try {
        return $bcrypt->check($value, $hash) ? 'true' : 'false';
    } catch (\Throwable $e) {
        return get_class($e).': '.$e->getMessage();
    }
};
$makeError = function (string $value) use ($bcrypt) {
    try {
        $bcrypt->make($value);
        return 'ok';
    } catch (\Throwable $e) {
        return get_class($e).': '.$e->getMessage();
    }
};
$argonHash = array_values(array_filter($out['hashes'], fn ($h) => $h['driver'] === 'argon2id' && $h['password'] === 'password'))[0]['hash'];
$noncanonical = substr($abc, 0, 28).chr(ord($abc[28]) ^ 1).substr($abc, 29);
$out['edges'] = [
    ['case' => 'NUL ends the bcrypt key', 'value' => "abc\0zzz", 'hash' => $abc, 'password_verify' => password_verify("abc\0zzz", $abc), 'check' => $check("abc\0zzz", $abc)],
    ['case' => 'bytes after 72 are ignored', 'value' => str_repeat('x', 72).'y', 'hash' => $long, 'password_verify' => password_verify(str_repeat('x', 72).'y', $long), 'check' => $check(str_repeat('x', 72).'y', $long)],
    ['case' => '$2a$ verifies but is not bcrypt to password_get_info', 'value' => 'abc', 'hash' => '$2a$'.substr($abc, 4), 'password_verify' => password_verify('abc', '$2a$'.substr($abc, 4)), 'check' => $check('abc', '$2a$'.substr($abc, 4))],
    ['case' => 'non-canonical last salt character', 'value' => 'abc', 'hash' => $noncanonical, 'password_verify' => password_verify('abc', $noncanonical), 'check' => $check('abc', $noncanonical)],
    ['case' => 'argon2id hash under the bcrypt hasher', 'value' => 'password', 'hash' => $argonHash, 'password_verify' => password_verify('password', $argonHash), 'check' => $check('password', $argonHash)],
    ['case' => 'plain text under the bcrypt hasher', 'value' => 'abc', 'hash' => 'abc', 'password_verify' => password_verify('abc', 'abc'), 'check' => $check('abc', 'abc')],
    ['case' => 'empty hash', 'value' => 'abc', 'hash' => '', 'password_verify' => password_verify('abc', ''), 'check' => $check('abc', '')],
];
$out['makeErrors'] = ['nul' => $makeError("a\0b")];

// 4. bcrypt over raw bytes (8-bit characters), $2a$ / $2b$ / $2y$: crypt() itself.
$out['crypt'] = [];
foreach (["\xa3", "\xff\xa3345", "1\xa3345", "\xa3ab", "\xd1\x91", "\xd0\xc1\xd2\xcf\xcc\xd8", str_repeat("\xaa", 72), str_repeat("\x55\xaa\xff", 24)] as $bytes) {
    foreach (['2a', '2b', '2y'] as $variant) {
        $setting = '$'.$variant.'$05$/OK.fbVrR/bpIqNJ5ianF.';
        $out['crypt'][] = ['passwordBase64' => base64_encode($bytes), 'setting' => $setting, 'hash' => crypt($bytes, $setting)];
    }
}

// 5. Signed URLs (Illuminate\Routing\UrlGenerator), with the app key and a previous key.
$routes = new RouteCollection;
$routes->add((new Route(['GET'], 'unsubscribe/{user}', ['uses' => fn () => null]))->name('unsubscribe'));
$routes->add((new Route(['GET'], 'download', ['uses' => fn () => null]))->name('download'));
$routes->add((new Route(['GET'], 'posts/{post}/comments/{comment}', ['uses' => fn () => null]))->name('comments.show'));
$routes->refreshNameLookups();
$urls = new UrlGenerator($routes, Request::create('http://localhost:8000/'));
$urls->setKeyResolver(fn () => [APP_KEY, PREVIOUS_KEY]);
$previous = (new UrlGenerator($routes, Request::create('http://localhost:8000/')))->setKeyResolver(fn () => [PREVIOUS_KEY]);
$expiry = Carbon::createFromTimestamp(4102444800); // 2100-01-01
$out['signed'] = [];
$signedCases = [
    ['route' => 'unsubscribe', 'parameters' => ['user' => 1], 'expires' => null, 'absolute' => true],
    ['route' => 'unsubscribe', 'parameters' => ['user' => 42], 'expires' => 4102444800, 'absolute' => true],
    ['route' => 'download', 'parameters' => ['file' => 'report final.pdf', 'b' => 'two', 'a' => 'one'], 'expires' => null, 'absolute' => true],
    ['route' => 'download', 'parameters' => ['file' => 'x'], 'expires' => 4102444800, 'absolute' => false],
    ['route' => 'comments.show', 'parameters' => ['post' => 'hello-world', 'comment' => 7, 'page' => 2], 'expires' => null, 'absolute' => true],
    ['route' => 'unsubscribe', 'parameters' => ['user' => 5], 'expires' => 1000000000, 'absolute' => true],
];
foreach ($signedCases as $case) {
    $url = $case['expires'] === null
        ? $urls->signedRoute($case['route'], $case['parameters'], null, $case['absolute'])
        : $urls->temporarySignedRoute($case['route'], Carbon::createFromTimestamp($case['expires']), $case['parameters'], $case['absolute']);
    $request = Request::create($case['absolute'] ? $url : 'http://localhost:8000'.$url);
    $out['signed'][] = $case + ['url' => $url, 'valid' => $urls->hasValidSignature($request, $case['absolute'])];
}
// The review's edge cases (m3, n2): '/' and Laravel's other $dontEncode characters in a route parameter, integer
// keys (positional parameters, emitted without a key after the keyed ones), PHP 8 ksort of mixed keys, empty and
// null values. Parameters are [key, value] pairs so JSON keeps their order and PHP turns "5" into the integer key 5.
$out['signedEdge'] = [];
$edgeCases = [
    ['route' => 'unsubscribe', 'pairs' => [['user', 'a/b']], 'expires' => null, 'absolute' => true],
    ['route' => 'unsubscribe', 'pairs' => [['user', 'x@y.z:1;2,3=4+5!6*7|8&9~(a)[b]$\'c\' é']], 'expires' => null, 'absolute' => true],
    ['route' => 'unsubscribe', 'pairs' => [['user', 'trail/']], 'expires' => null, 'absolute' => true],
    ['route' => 'unsubscribe', 'pairs' => [['user', 'a/b']], 'expires' => 4102444800, 'absolute' => false],
    ['route' => 'comments.show', 'pairs' => [['post', '50%?#x'], ['comment', 'a b/c'], ['q', 'a/b?c#d%e']], 'expires' => null, 'absolute' => true],
    ['route' => 'download', 'pairs' => [['0', 'zero'], ['file', 'f'], ['5', 'five'], ['10', 'ten'], ['a', '1']], 'expires' => null, 'absolute' => true],
    ['route' => 'download', 'pairs' => [['1.5', 'a'], ['2', 'b'], ['x', 'c'], ['01', 'd'], ['10', 't'], ['1e1', 'f'], [' 7', 'g'], ['B', 'h'], ['b', 'i']], 'expires' => 4102444800, 'absolute' => true],
    ['route' => 'download', 'pairs' => [['q', ''], ['n', null], ['3', null], ['4', 'a b/c'], ['k', 'v']], 'expires' => null, 'absolute' => true],
    ['route' => 'download', 'pairs' => [['7', 'only']], 'expires' => null, 'absolute' => false],
    // Numeric-string keys with no integer key: Laravel appends the unkeyed values only when an integer key exists.
    ['route' => 'download', 'pairs' => [['01', 'v']], 'expires' => null, 'absolute' => true],
    ['route' => 'download', 'pairs' => [['1.5', 'v'], ['a', 'b']], 'expires' => null, 'absolute' => true],
    ['route' => 'download', 'pairs' => [[' 1', 'v']], 'expires' => 4102444800, 'absolute' => false],
];
foreach ($edgeCases as $case) {
    $parameters = [];
    foreach ($case['pairs'] as [$k, $v]) {
        $parameters[$k] = $v;
    }
    $url = $case['expires'] === null
        ? $urls->signedRoute($case['route'], $parameters, null, $case['absolute'])
        : $urls->temporarySignedRoute($case['route'], Carbon::createFromTimestamp($case['expires']), $parameters, $case['absolute']);
    $request = Request::create($case['absolute'] ? $url : 'http://localhost:8000'.$url);
    $out['signedEdge'][] = $case + ['url' => $url, 'valid' => $urls->hasValidSignature($request, $case['absolute'])];
}
// Keys PHP 8's ksort cannot order consistently: 9 < 10 as integers, but "10" < "5x" < "9" as strings, a cycle, so
// Laravel's URL depends on zend_sort's algorithm and on the argument order. LaraNet refuses such keys.
$out['signedAmbiguousOrder'] = [];
foreach ([[['9', 'a'], ['10', 'b'], ['5x', 'c']], [['5x', 'c'], ['10', 'b'], ['9', 'a']]] as $pairs) {
    $ambiguous = [];
    foreach ($pairs as [$k, $v]) {
        $ambiguous[$k] = $v;
    }
    $out['signedAmbiguousOrder'][] = ['route' => 'download', 'pairs' => $pairs, 'url' => $urls->signedRoute('download', $ambiguous)];
}

// n2: an empty query segment ("&&") is part of the signed string; Laravel keeps it when checking.
$base = $urls->signedRoute('download', ['a' => '1', 'b' => '2']);
$withEmpty = str_replace('a=1&b=2', 'a=1&&b=2', $base);
$out['emptySegment'] = [
    'url' => $withEmpty,
    'valid' => $urls->hasValidSignature(Request::create($withEmpty)),
    'signedOverEmpty' => ($u = 'http://localhost:8000/download?a=1&&b=2').'&signature='.hash_hmac('sha256', $u, APP_KEY),
];
$out['emptySegment']['signedOverEmptyValid'] = $urls->hasValidSignature(Request::create($out['emptySegment']['signedOverEmpty']));

// A URL signed with the previous key still verifies (app.previous_keys).
$oldUrl = $previous->signedRoute('unsubscribe', ['user' => 9]);
$out['signedWithPreviousKey'] = ['url' => $oldUrl, 'valid' => $urls->hasValidSignature(Request::create($oldUrl))];

// 6. Remember-me cookie hash (SessionGuard::hashPasswordForCookie) with the app key.
$out['passwordHashForCookie'] = [];
foreach (array_slice(array_column($out['hashes'], 'hash'), 0, 3) as $hash) {
    $out['passwordHashForCookie'][] = ['passwordHash' => $hash, 'mac' => hash_hmac('sha256', $hash, APP_KEY)];
}
$out['passwordHashForCookieWithoutKey'] = hash_hmac('sha256', '$2y$04$abc', 'base-key-for-password-hash-mac');

// 7. Sanctum token strings: crc32b checksum and the stored SHA-256.
$out['sanctum'] = [];
foreach (['abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMN', str_repeat('0', 40), 'Zz9Yy8Xx7Ww6Vv5Uu4Tt3Ss2Rr1Qq0PpOoNnMmL'] as $entropy) {
    $out['sanctum'][] = ['entropy' => $entropy, 'crc32b' => hash('crc32b', $entropy), 'sha256' => hash('sha256', $entropy.hash('crc32b', $entropy))];
}

// 8. The reverse direction: LaraNet's hashes and signed URLs, checked by Laravel.
$laranetFile = __DIR__.'/recorded/laranet.json';
if (is_file($laranetFile)) {
    $laranet = json_decode(file_get_contents($laranetFile), true, flags: JSON_THROW_ON_ERROR);
    $out['laranet'] = ['hashes' => [], 'signed' => []];
    foreach ($laranet['hashes'] as $entry) {
        $driver = hasher($defaults)->driver($entry['driver']);
        $out['laranet']['hashes'][] = [
            'hash' => $entry['hash'],
            'password_verify' => password_verify($entry['password'], $entry['hash']),
            'check' => $driver->check($entry['password'], $entry['hash']),
            'wrongPasswordRejected' => ! password_verify($entry['password'].'!', $entry['hash']),
            'info' => password_get_info($entry['hash']),
        ];
    }
    foreach ($laranet['signed'] as $entry) {
        $request = Request::create($entry['absolute'] ? $entry['url'] : 'http://localhost:8000'.$entry['url']);
        $out['laranet']['signed'][] = ['url' => $entry['url'], 'valid' => $urls->hasValidSignature($request, $entry['absolute'])];
    }
    foreach ($laranet['passwordHashForCookie'] ?? [] as $entry) {
        $out['laranet']['passwordHashForCookie'][] = ['passwordHash' => $entry['passwordHash'], 'matches' => hash_equals(hash_hmac('sha256', $entry['passwordHash'], APP_KEY), $entry['mac'])];
    }
}

echo json_encode($out, JSON_PRETTY_PRINT | JSON_UNESCAPED_SLASHES | JSON_UNESCAPED_UNICODE | JSON_THROW_ON_ERROR), "\n";
