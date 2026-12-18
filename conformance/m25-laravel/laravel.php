<?php

// M25 conformance: records how Laravel 12 answers for the corpora LaraNet's M25 tests diff against: TrimStrings and
// ConvertEmptyStringsToNull (query, form, nested JSON, the except list, Unicode whitespace), TrustProxies, TrustHosts,
// ValidatePostSize, SetCacheHeaders, HandleCors (fruitcake/php-cors), middleware parameter parsing, groups and
// priority sorting, session flash data across requests, Context (and what a queued job's payload carries), and
// Monolog's line format. Writes JSON to standard output. Run it with ./run-laravel.sh; the recording
// (recorded/laravel.json) is committed, so the tests need no PHP.

declare(strict_types=1);

require __DIR__ . '/vendor/autoload.php';

use Fruitcake\Cors\CorsService;
use Illuminate\Foundation\Http\Middleware\ConvertEmptyStringsToNull;
use Illuminate\Foundation\Http\Middleware\TrimStrings;
use Illuminate\Http\Middleware\HandleCors;
use Illuminate\Http\Middleware\SetCacheHeaders;
use Illuminate\Http\Middleware\TrustHosts;
use Illuminate\Http\Middleware\TrustProxies;
use Illuminate\Http\Middleware\ValidatePostSize;
use Illuminate\Http\Request;
use Illuminate\Http\Response;
use Illuminate\Routing\MiddlewareNameResolver;
use Illuminate\Routing\SortedMiddleware;
use Illuminate\Session\ArraySessionHandler;
use Illuminate\Session\Store;
use Illuminate\Support\Facades\Context;
use Illuminate\Support\Facades\Log;
use Illuminate\Support\Str;
use Monolog\Formatter\LineFormatter;
use Monolog\Handler\TestHandler;
use Monolog\Level;
use Monolog\LogRecord;
use Monolog\Processor\PsrLogMessageProcessor;

$app = require __DIR__ . '/bootstrap/app.php';
$app->make(Illuminate\Contracts\Console\Kernel::class)->bootstrap();
config(['app.debug' => false]);

$out = [];

function outcome(callable $run): array
{
    try {
        return ['ok' => true, 'value' => $run()];
    } catch (Throwable $e) {
        $status = method_exists($e, 'getStatusCode') ? $e->getStatusCode() : null;
        return ['ok' => false, 'exception' => (new ReflectionClass($e))->getShortName(), 'message' => $e->getMessage(), 'status' => $status];
    }
}

// ---------------------------------------------------------------------------------------------------------------
// TrimStrings and ConvertEmptyStringsToNull, in Laravel's default order (TrimStrings first).
// ---------------------------------------------------------------------------------------------------------------
$normalize = [];
$nbsp = "\u{00A0}";
$cases = [
    ['name' => 'query plain', 'uri' => '/x?a=%20hi%20&b=&c=%20%20&d=ok', 'method' => 'GET'],
    ['name' => 'query arrays', 'uri' => '/x?tags%5B%5D=%20a&tags%5B%5D=&user%5Bname%5D=%20Ada%20&user%5Bpassword%5D=%20secret%20', 'method' => 'GET'],
    ['name' => 'query passwords', 'uri' => '/x?password=%20p%20&password_confirmation=%20p%20&current_password=%20c%20&other=%20o%20', 'method' => 'GET'],
    ['name' => 'query unicode', 'uri' => '/x?a=' . rawurlencode("\u{3000}full\u{2003}") . '&b=' . rawurlencode("{$nbsp}nbsp{$nbsp}") . '&c=' . rawurlencode("\u{200B}zw\u{FEFF}") . '&d=' . rawurlencode("\u{1D159}x\u{E0020}") . '&e=' . rawurlencode("\0n\0") . '&f=' . rawurlencode("\u{2800}braille\u{3164}"), 'method' => 'GET'],
    ['name' => 'form plain', 'uri' => '/x', 'method' => 'POST', 'type' => 'application/x-www-form-urlencoded', 'body' => 'a=%20hi%20&b=&password=%20keep%20&nested%5Bx%5D=%20y%20&nested%5Bpassword%5D=%20z%20&list%5B%5D=%20&list%5B%5D=%20v'],
    ['name' => 'json nested', 'uri' => '/x', 'method' => 'POST', 'type' => 'application/json', 'body' => json_encode(['a' => ' hi ', 'b' => '', 'n' => 5, 'f' => 1.5, 't' => true, 'z' => null, 'password' => ' p ', 'user' => ['name' => ' Ada ', 'password' => ' p ', 'tags' => [' a ', '', 'b ', ['deep' => '  ']]], 'list' => [' x ', '', '  '], 'empty' => [], 'obj' => new stdClass()])],
    ['name' => 'json unicode', 'uri' => '/x', 'method' => 'POST', 'type' => 'application/json', 'body' => json_encode(['a' => "\u{3000}full\u{2003}", 'b' => "\u{FEFF}bom", 'c' => "\t\n\r\x0B x \x0B", 'é' => ' key ', "k\u{0300}" => ' combining '], JSON_UNESCAPED_UNICODE)],
    ['name' => 'json top-level list', 'uri' => '/x', 'method' => 'POST', 'type' => 'application/json', 'body' => json_encode([' a ', '', ['k' => ' v ']])],
    ['name' => 'json with query', 'uri' => '/x?q=%20s%20', 'method' => 'POST', 'type' => 'application/json', 'body' => json_encode(['a' => ' b '])],
];
foreach ($cases as $case) {
    $request = Request::create($case['uri'], $case['method'], [], [], [], isset($case['type']) ? ['CONTENT_TYPE' => $case['type']] : [], $case['body'] ?? null);
    if (($case['type'] ?? null) === 'application/x-www-form-urlencoded') {
        parse_str($case['body'], $form);
        $request = Request::create($case['uri'], $case['method'], $form, [], [], ['CONTENT_TYPE' => $case['type']], $case['body']);
    }
    $request = (new TrimStrings)->handle($request, fn ($r) => (new ConvertEmptyStringsToNull)->handle($r, fn ($r2) => $r2));
    $normalize[] = $case + [
        'query' => $request->query->all(),
        'request' => $request->isJson() ? null : $request->request->all(),
        'json' => $request->isJson() ? $request->json()->all() : null,
    ];
}

// Except patterns (Str::is on the dotted key) and the trimmed set of code points.
TrimStrings::flushState();
$exceptCases = [];
foreach ([['user.*'], ['*.secret'], ['token'], ['a*b']] as $except) {
    $middleware = new class($except) extends TrimStrings {
        public function __construct(array $except)
        {
            $this->except = $except;
        }
    };
    $body = json_encode(['user' => ['name' => ' n ', 'secret' => ' s '], 'token' => ' t ', 'axb' => ' x ', 'other' => ' o ', 'list' => [' l ']]);
    $request = Request::create('/x', 'POST', [], [], [], ['CONTENT_TYPE' => 'application/json'], $body);
    $request = $middleware->handle($request, fn ($r) => $r);
    $exceptCases[] = ['except' => $except, 'body' => $body, 'json' => $request->json()->all()];
}

$trimmed = [];
for ($cp = 0; $cp <= 0x10FFFF; $cp++) {
    if ($cp >= 0xD800 && $cp <= 0xDFFF) {
        continue;
    }
    $c = mb_chr($cp, 'UTF-8');
    if ($c === false) {
        continue;
    }
    if (Str::trim($c . 'a' . $c) === 'a') {
        $trimmed[] = $cp;
    }
}
$out['normalize'] = ['cases' => $normalize, 'except' => $exceptCases, 'trimmed_code_points' => $trimmed];

// ---------------------------------------------------------------------------------------------------------------
// TrustProxies (Laravel's default headers) and the request's view of scheme, host, port and client IPs.
// ---------------------------------------------------------------------------------------------------------------
$proxyCases = [];
$proxyInputs = [
    ['at' => null, 'peer' => '203.0.113.5', 'headers' => []],
    ['at' => null, 'peer' => '203.0.113.5', 'headers' => ['X-Forwarded-For' => '1.2.3.4', 'X-Forwarded-Proto' => 'https', 'X-Forwarded-Host' => 'evil.test', 'X-Forwarded-Port' => '8443']],
    ['at' => ['10.0.0.1'], 'peer' => '203.0.113.5', 'headers' => ['X-Forwarded-For' => '1.2.3.4', 'X-Forwarded-Proto' => 'https', 'X-Forwarded-Host' => 'evil.test']],
    ['at' => ['10.0.0.1'], 'peer' => '10.0.0.1', 'headers' => ['X-Forwarded-For' => '1.2.3.4', 'X-Forwarded-Proto' => 'https', 'X-Forwarded-Host' => 'app.test']],
    ['at' => ['10.0.0.0/8'], 'peer' => '10.1.2.3', 'headers' => ['X-Forwarded-For' => '9.9.9.9, 1.2.3.4, 10.0.0.7', 'X-Forwarded-Proto' => 'https']],
    ['at' => ['10.0.0.0/8'], 'peer' => '10.1.2.3', 'headers' => ['X-Forwarded-For' => '10.0.0.8, 10.0.0.7']],
    ['at' => ['10.0.0.0/8'], 'peer' => '10.1.2.3', 'headers' => ['X-Forwarded-For' => 'garbage, 1.2.3.4']],
    ['at' => '*', 'peer' => '198.51.100.7', 'headers' => ['X-Forwarded-For' => '1.2.3.4', 'X-Forwarded-Proto' => 'https', 'X-Forwarded-Host' => 'app.test:9000']],
    ['at' => '**', 'peer' => '198.51.100.7', 'headers' => ['X-Forwarded-For' => '1.2.3.4', 'X-Forwarded-Port' => '444']],
    ['at' => ['10.0.0.1'], 'peer' => '10.0.0.1', 'headers' => ['X-Forwarded-Host' => 'app.test', 'X-Forwarded-Port' => '8080']],
    ['at' => ['10.0.0.1'], 'peer' => '10.0.0.1', 'headers' => ['X-Forwarded-Proto' => 'http']],
    ['at' => ['10.0.0.1'], 'peer' => '10.0.0.1', 'headers' => ['X-Forwarded-Proto' => 'on']],
    ['at' => ['10.0.0.1'], 'peer' => '10.0.0.1', 'headers' => ['X-Forwarded-Proto' => 'https', 'X-Forwarded-Port' => '443', 'X-Forwarded-Host' => 'app.test']],
    ['at' => ['2001:db8::/32'], 'peer' => '2001:db8::1', 'headers' => ['X-Forwarded-For' => '2001:db8::2, 2a00:1450::1']],
    ['at' => ['10.0.0.1'], 'peer' => '10.0.0.1', 'headers' => ['X-Forwarded-For' => '1.2.3.4:5678']],
    ['at' => ['10.0.0.1'], 'peer' => '10.0.0.1', 'headers' => ['X-Forwarded-For' => '[2a00:1450::1]:443']],
    ['at' => ['10.0.0.1'], 'peer' => '10.0.0.1', 'headers' => ['X-Forwarded-Host' => 'bad host!']],
    // LaraNet reads the rightmost value of a multi-valued X-Forwarded-Proto, -Host or -Port; Symfony the leftmost.
    ['at' => ['10.0.0.1'], 'peer' => '10.0.0.1', 'headers' => ['X-Forwarded-Proto' => 'https, http']],
    ['at' => ['10.0.0.1'], 'peer' => '10.0.0.1', 'headers' => ['X-Forwarded-Proto' => 'http, https']],
    ['at' => ['10.0.0.1'], 'peer' => '10.0.0.1', 'headers' => ['X-Forwarded-Host' => 'evil.test, app.test']],
];
foreach ($proxyInputs as $input) {
    TrustProxies::flushState();
    Request::setTrustedProxies([], Request::HEADER_X_FORWARDED_FOR);
    if ($input['at'] !== null) {
        TrustProxies::at($input['at']);
    }
    $server = ['REMOTE_ADDR' => $input['peer'], 'HTTP_HOST' => 'origin.test'];
    foreach ($input['headers'] as $name => $value) {
        $server['HTTP_' . strtoupper(str_replace('-', '_', $name))] = $value;
    }
    $request = Request::create('http://origin.test/path?x=1', 'GET', [], [], [], $server);
    $request = (new TrustProxies)->handle($request, fn ($r) => $r);
    $proxyCases[] = $input + [
        'ip' => outcome(fn () => $request->ip()),
        'ips' => outcome(fn () => $request->ips()),
        'secure' => outcome(fn () => $request->isSecure()),
        'scheme' => outcome(fn () => $request->getScheme()),
        'host' => outcome(fn () => $request->getHost()),
        'port' => outcome(fn () => $request->getPort()),
        'http_host' => outcome(fn () => $request->getHttpHost()),
        'scheme_and_http_host' => outcome(fn () => $request->getSchemeAndHttpHost()),
    ];
}
TrustProxies::flushState();
Request::setTrustedProxies([], Request::HEADER_X_FORWARDED_FOR);
$out['trust_proxies'] = $proxyCases;

// ---------------------------------------------------------------------------------------------------------------
// TrustHosts (production environment; app.url https://example.com).
// ---------------------------------------------------------------------------------------------------------------
$app['env'] = 'production';
config(['app.url' => 'https://example.com']);
$hostCases = [];
foreach ([
    [null, true, ['example.com', 'www.example.com', 'a.b.example.com', 'EXAMPLE.COM', 'example.com.evil.test', 'evilexample.com', 'other.test']],
    [null, false, ['example.com', 'www.example.com']],
    [['^api\.test$'], true, ['api.test', 'example.com', 'x.api.test']],
    [['example\.org'], false, ['example.org', 'example.org.evil.test', 'sub.example.org']],
] as [$at, $subdomains, $hosts]) {
    foreach ($hosts as $host) {
        TrustHosts::flushState();
        Request::setTrustedHosts([]);
        if ($at !== null || ! $subdomains) {
            TrustHosts::at($at ?? [], $subdomains);
        }
        $request = Request::create("http://{$host}/", 'GET');
        $middleware = new TrustHosts($app);
        $result = outcome(function () use ($middleware, $request) {
            $middleware->handle($request, fn ($r) => $r);
            return $request->getHost();
        });
        $hostCases[] = ['at' => $at, 'subdomains' => $subdomains, 'host' => $host, 'patterns' => $middleware->hosts(), 'result' => $result];
    }
}
TrustHosts::flushState();
Request::setTrustedHosts([]);
$app['env'] = 'testing';
$out['trust_hosts'] = $hostCases;

// ---------------------------------------------------------------------------------------------------------------
// ValidatePostSize (run-laravel.sh starts PHP with post_max_size=8M).
// ---------------------------------------------------------------------------------------------------------------
$postCases = [];
foreach ([null, '0', '8388608', '8388609', '100000000'] as $length) {
    $server = $length === null ? [] : ['CONTENT_LENGTH' => $length];
    $request = Request::create('/x', 'POST', [], [], [], $server);
    $postCases[] = ['content_length' => $length, 'result' => outcome(function () use ($request) {
        (new ValidatePostSize)->handle($request, fn ($r) => $r);
        return 'passed';
    })];
}
$out['post_size'] = ['post_max_size' => ini_get('post_max_size'), 'cases' => $postCases];

// ---------------------------------------------------------------------------------------------------------------
// SetCacheHeaders.
// ---------------------------------------------------------------------------------------------------------------
function headersOf(Symfony\Component\HttpFoundation\Response $response): array
{
    $headers = [];
    foreach ($response->headers->allPreserveCaseWithoutCookies() as $name => $values) {
        if (strtolower($name) === 'date') {
            continue;
        }
        $headers[strtolower($name)] = implode(', ', $values);
    }
    ksort($headers);
    return $headers;
}

$cacheCases = [];
$cacheInputs = [
    ['options' => 'max_age=120;public', 'method' => 'GET', 'content' => 'hello'],
    ['options' => 'max_age=120', 'method' => 'GET', 'content' => 'hello'],
    ['options' => 'etag', 'method' => 'GET', 'content' => 'hello'],
    ['options' => 'etag;max_age=60', 'method' => 'GET', 'content' => 'hello', 'request' => ['If-None-Match' => '"b5e9c1ad071b3e7fc779cfaa5e523818"']],
    ['options' => 'etag', 'method' => 'GET', 'content' => 'hello', 'request' => ['If-None-Match' => '*']],
    ['options' => 'etag', 'method' => 'GET', 'content' => 'hello', 'request' => ['If-None-Match' => 'W/"x", "y"']],
    ['options' => 'etag', 'method' => 'GET', 'content' => 'hello', 'response' => ['ETag' => '"custom"'], 'request' => ['If-None-Match' => 'W/"custom"']],
    ['options' => 'etag', 'method' => 'POST', 'content' => 'hello'],
    ['options' => 'etag', 'method' => 'HEAD', 'content' => 'hello'],
    ['options' => 'etag', 'method' => 'GET', 'content' => 'missing', 'status' => 404],
    ['options' => 'etag', 'method' => 'GET', 'content' => ''],
    ['options' => 's_maxage=30', 'method' => 'GET', 'content' => 'x'],
    ['options' => 'no_cache;no_store;must_revalidate', 'method' => 'GET', 'content' => 'x'],
    ['options' => 'private;max_age=5;immutable', 'method' => 'GET', 'content' => 'x'],
    ['options' => 'stale_while_revalidate=10;stale_if_error=20;max_age=1', 'method' => 'GET', 'content' => 'x'],
    ['options' => 'no_transform;proxy_revalidate', 'method' => 'GET', 'content' => 'x'],
    ['options' => 'last_modified=1700000000', 'method' => 'GET', 'content' => 'x'],
    ['options' => 'last_modified=1700000000', 'method' => 'GET', 'content' => 'x', 'request' => ['If-Modified-Since' => 'Tue, 14 Nov 2023 22:13:20 GMT']],
    ['options' => 'last_modified=1700000000', 'method' => 'GET', 'content' => 'x', 'request' => ['If-Modified-Since' => 'Tue, 14 Nov 2023 22:13:19 GMT']],
    ['options' => 'etag', 'method' => 'GET', 'content' => 'hello', 'response' => ['Content-Type' => 'text/html', 'Content-Language' => 'en', 'Allow' => 'GET', 'X-Keep' => 'yes'], 'request' => ['If-None-Match' => '"b5e9c1ad071b3e7fc779cfaa5e523818"']],
    ['options' => 'max_age=60', 'method' => 'GET', 'content' => 'x', 'response' => ['Cache-Control' => 'no-cache']],
    ['options' => 'bogus=1', 'method' => 'GET', 'content' => 'x'],
    ['options' => '', 'method' => 'GET', 'content' => 'x'],
];
foreach ($cacheInputs as $input) {
    $server = [];
    foreach ($input['request'] ?? [] as $name => $value) {
        $server['HTTP_' . strtoupper(str_replace('-', '_', $name))] = $value;
    }
    $request = Request::create('/x', $input['method'], [], [], [], $server);
    $result = outcome(function () use ($request, $input) {
        $response = (new SetCacheHeaders)->handle($request, function () use ($input) {
            $response = new Response($input['content'], $input['status'] ?? 200);
            foreach ($input['response'] ?? [] as $name => $value) {
                $response->headers->set($name, $value);
            }
            return $response;
        }, $input['options']);
        return ['status' => $response->getStatusCode(), 'headers' => headersOf($response), 'content' => $response->getContent()];
    });
    $cacheCases[] = $input + ['result' => $result];
}
$out['cache_headers'] = ['etag_of_hello' => hash('xxh128', 'hello'), 'cases' => $cacheCases];

// ---------------------------------------------------------------------------------------------------------------
// HandleCors over fruitcake/php-cors.
// ---------------------------------------------------------------------------------------------------------------
$defaultCors = require __DIR__ . '/vendor/laravel/framework/config/cors.php';
$corsConfigs = [
    'default' => $defaultCors,
    'single' => array_merge($defaultCors, ['allowed_origins' => ['https://app.test']]),
    'list_credentials' => array_merge($defaultCors, ['allowed_origins' => ['https://app.test', 'https://admin.test'], 'supports_credentials' => true, 'exposed_headers' => ['X-Total', 'X-Page'], 'max_age' => 600]),
    'patterns' => array_merge($defaultCors, ['allowed_origins' => ['https://*.app.test'], 'allowed_origins_patterns' => ['#^https://[a-z]+\.example\.org$#'], 'allowed_methods' => ['GET', 'post'], 'allowed_headers' => ['X-Custom', 'Content-Type']]),
    'no_max_age' => array_merge($defaultCors, ['max_age' => null]),
    'all_paths' => array_merge($defaultCors, ['paths' => ['*']]),
    'by_host' => array_merge($defaultCors, ['paths' => ['api.test' => ['*'], 'v1/*']]),
];
$corsRequests = [
    ['method' => 'GET', 'uri' => 'http://localhost/api/users', 'headers' => ['Origin' => 'https://app.test']],
    ['method' => 'GET', 'uri' => 'http://localhost/api/users', 'headers' => []],
    ['method' => 'GET', 'uri' => 'http://localhost/web/page', 'headers' => ['Origin' => 'https://app.test']],
    ['method' => 'GET', 'uri' => 'http://localhost/api/users', 'headers' => ['Origin' => 'https://evil.test']],
    ['method' => 'GET', 'uri' => 'http://localhost/api/users', 'headers' => ['Origin' => 'https://admin.test']],
    ['method' => 'GET', 'uri' => 'http://localhost/api/users', 'headers' => ['Origin' => 'https://x.app.test']],
    ['method' => 'GET', 'uri' => 'http://localhost/api/users', 'headers' => ['Origin' => 'https://abc.example.org']],
    ['method' => 'GET', 'uri' => 'http://localhost/api/users', 'headers' => ['Origin' => 'https://abc.example.org.evil.test']],
    ['method' => 'OPTIONS', 'uri' => 'http://localhost/api/users', 'headers' => ['Origin' => 'https://app.test', 'Access-Control-Request-Method' => 'post', 'Access-Control-Request-Headers' => 'X-Custom, Content-Type']],
    ['method' => 'OPTIONS', 'uri' => 'http://localhost/api/users', 'headers' => ['Origin' => 'https://evil.test', 'Access-Control-Request-Method' => 'DELETE']],
    ['method' => 'OPTIONS', 'uri' => 'http://localhost/api/users', 'headers' => ['Origin' => 'https://app.test']],
    ['method' => 'OPTIONS', 'uri' => 'http://localhost/sanctum/csrf-cookie', 'headers' => ['Origin' => 'https://app.test', 'Access-Control-Request-Method' => 'GET']],
    ['method' => 'GET', 'uri' => 'http://api.test/anything', 'headers' => ['Origin' => 'https://app.test']],
    ['method' => 'GET', 'uri' => 'http://localhost/v1/things', 'headers' => ['Origin' => 'https://app.test']],
    ['method' => 'GET', 'uri' => 'http://localhost/', 'headers' => ['Origin' => 'https://app.test']],
];
$corsCases = [];
foreach ($corsConfigs as $configName => $corsConfig) {
    foreach ($corsRequests as $input) {
        config(['cors' => $corsConfig]);
        $server = [];
        foreach ($input['headers'] as $name => $value) {
            $server['HTTP_' . strtoupper(str_replace('-', '_', $name))] = $value;
        }
        $request = Request::create($input['uri'], $input['method'], [], [], [], $server);
        $reached = false;
        $middleware = new HandleCors($app, new CorsService());
        $response = $middleware->handle($request, function () use (&$reached) {
            $reached = true;
            return new Response('handled', 200, ['Vary' => 'Accept-Encoding']);
        });
        $corsCases[] = ['config' => $configName, 'request' => $input, 'reached' => $reached, 'status' => $response->getStatusCode(), 'headers' => headersOf($response)];
    }
}
$out['cors'] = ['configs' => $corsConfigs, 'cases' => $corsCases];

// ---------------------------------------------------------------------------------------------------------------
// Middleware names, groups and priority.
// ---------------------------------------------------------------------------------------------------------------
$map = ['throttle' => 'ThrottleRequests', 'can' => 'Authorize', 'auth' => 'Authenticate', 'signed' => 'ValidateSignature', 'custom' => 'Custom'];
$groups = ['web' => ['EncryptCookies', 'StartSession', 'auth'], 'nested' => ['web', 'throttle:10,1'], 'api' => []];
$names = ['throttle:60,1', 'can:update,post', 'auth', 'auth:api,web', 'signed:relative', 'custom:', 'custom:a:b,c', 'custom:,', 'web', 'nested', 'api', 'Fully\\Qualified:1'];
$resolved = [];
foreach ($names as $name) {
    $resolved[] = ['name' => $name, 'resolved' => (array) MiddlewareNameResolver::resolve($name, $map, $groups)];
}
$priority = ['P1', 'P2', 'P3', 'P4'];
$sortCases = [];
foreach ([
    ['X', 'P3', 'Y', 'P1', 'Z'],
    ['P4', 'P3', 'P2', 'P1'],
    ['P2:a,b', 'X', 'P1', 'P2:c'],
    ['X', 'Y'],
    ['P1', 'X', 'P2'],
    ['P3', 'X', 'P1', 'Y', 'P2', 'P1'],
] as $list) {
    $sortCases[] = ['priority' => $priority, 'middleware' => $list, 'sorted' => (new SortedMiddleware($priority, $list))->all()];
}
$router = $app['router'];
$unique = (new ReflectionMethod($router, 'uniqueMiddleware'))->invoke(null, ['A', 'B', 'A', 'C:1', 'C:1', 'C:2']);
$out['middleware'] = ['map' => $map, 'groups' => $groups, 'resolved' => $resolved, 'sort' => $sortCases, 'unique' => array_values($unique),
    'default_aliases' => array_map(fn ($c) => class_basename($c), (new \Illuminate\Foundation\Configuration\Middleware)->getMiddlewareAliases()),
    'default_groups' => array_map(fn ($g) => array_map(fn ($c) => class_basename($c), $g), (new \Illuminate\Foundation\Configuration\Middleware)->getMiddlewareGroups()),
    'default_priority' => array_map(fn ($c) => class_basename($c), $app->make(\Illuminate\Contracts\Http\Kernel::class)->getMiddlewarePriority()),
    'default_global' => array_map(fn ($c) => class_basename($c), (new \Illuminate\Foundation\Configuration\Middleware)->getGlobalMiddleware()),
];

// ---------------------------------------------------------------------------------------------------------------
// Session flash data across requests (array handler, one store per request, as each request builds its own).
// ---------------------------------------------------------------------------------------------------------------
function sessionScenario(array $requests): array
{
    $handler = new ArraySessionHandler(120);
    $id = str_repeat('a', 40);
    $steps = [];
    foreach ($requests as $ops) {
        $store = new Store('laravel_session', $handler);
        $store->setId($id);
        $store->start();
        $loaded = visible($store);
        foreach ($ops as $op) {
            [$method, $args] = [$op[0], array_slice($op, 1)];
            $store->{$method}(...$args);
        }
        $during = visible($store);
        $store->save();
        $steps[] = ['ops' => $ops, 'loaded' => $loaded, 'during' => $during];
    }
    return $steps;
}

function visible(Store $store): array
{
    $all = $store->all();
    $flash = $all['_flash'] ?? ['old' => [], 'new' => []];
    unset($all['_flash'], $all['_token']);
    ksort($all);
    return ['values' => $all, 'new' => array_values($flash['new'] ?? []), 'old' => array_values($flash['old'] ?? [])];
}

$out['session'] = [
    'flash' => sessionScenario([[['flash', 'status', 'saved']], [], []]),
    'now' => sessionScenario([[['now', 'notice', 'now only']], []]),
    'reflash' => sessionScenario([[['flash', 'a', '1'], ['flash', 'b', '2']], [['reflash']], [], []]),
    'keep' => sessionScenario([[['flash', 'a', '1'], ['flash', 'b', '2']], [['keep', ['a']]], [], []]),
    'keep_none' => sessionScenario([[['flash', 'a', '1']], [['keep']], []]),
    'flash_twice' => sessionScenario([[['flash', 'a', '1']], [['flash', 'a', '2']], [], []]),
    'now_after_flash' => sessionScenario([[['flash', 'a', '1'], ['now', 'a', '2']], []]),
    'values' => sessionScenario([[['put', 'n', 5], ['put', 'list', [1, 'two', true]], ['put', 'map', ['k' => 'v', 'x' => null]], ['push', 'stack', 'a'], ['push', 'stack', 'b'], ['increment', 'count'], ['increment', 'count', 5], ['decrement', 'count', 2], ['flash', 'obj', ['a' => 1.5]]], [['forget', 'n']], []]),
    'pull' => sessionScenario([[['put', 'p', 'v']], [['pull', 'p']], []]),
];

// ---------------------------------------------------------------------------------------------------------------
// Context, its log records and its job payload.
// ---------------------------------------------------------------------------------------------------------------
$context = [];
Context::flush();
Context::add('trace', 'abc');
Context::add(['user' => 7, 'role' => 'admin']);
Context::addHidden('secret', 's3cr3t');
Context::addIf('trace', 'ignored');
Context::push('breadcrumbs', 'first', 'second');
Context::push('breadcrumbs', 'third');
$popped = Context::pop('breadcrumbs');
Context::increment('hits');
Context::increment('hits', 4);
Context::decrement('hits');
Context::when(true, fn ($c) => $c->add('when_true', 1), fn ($c) => $c->add('when_false', 1));
Context::when(false, fn ($c) => $c->add('when_true2', 1), fn ($c) => $c->add('when_false2', 1));
$remembered = Context::remember('remembered', fn () => 'first');
$rememberedAgain = Context::remember('remembered', fn () => 'second');
$context['state'] = [
    'all' => Context::all(),
    'hidden' => Context::allHidden(),
    'popped' => $popped,
    'remembered' => [$remembered, $rememberedAgain],
    'stack_contains' => [Context::stackContains('breadcrumbs', 'first'), Context::stackContains('breadcrumbs', 'third')],
    'push_error' => outcome(fn () => Context::push('trace', 'x')),
    'pop_error' => outcome(fn () => Context::pop('missing')),
];
$scoped = Context::scope(fn () => Context::all(), ['scoped' => 'yes'], ['hidden_scoped' => 'h']);
$context['scope'] = ['inside' => $scoped, 'after' => Context::all()];

// What a queued job's payload carries.
$queue = new \Illuminate\Queue\SyncQueue();
$queue->setContainer($app);
$createPayload = Closure::bind(fn ($job) => $this->createPayload($job, 'default'), $queue, $queue);
$payload = json_decode($createPayload(new \Illuminate\Queue\CallQueuedClosure(new \Laravel\SerializableClosure\SerializableClosure(fn () => null))), true);
$carried = $payload['illuminate:log:context'] ?? null;
$context['payload'] = [
    'key_present' => $carried !== null,
    'data' => $carried === null ? null : array_map('unserialize', $carried['data']),
    'hidden' => $carried === null ? null : array_map('unserialize', $carried['hidden']),
];
Context::flush();
Context::hydrate($carried);
$context['hydrated'] = ['all' => Context::all(), 'hidden' => Context::allHidden()];
Context::flush();
$emptyPayload = json_decode($createPayload(new \Illuminate\Queue\CallQueuedClosure(new \Laravel\SerializableClosure\SerializableClosure(fn () => null))), true);
$context['empty_payload_has_key'] = array_key_exists('illuminate:log:context', $emptyPayload);

// Log records: context and extra.
$handler = new TestHandler();
config(['logging.channels.recorder' => ['driver' => 'monolog', 'handler' => TestHandler::class, 'name' => 'production']]);
$logger = Log::channel('recorder');
$logger->getLogger()->setHandlers([$handler]);
Context::add('request_id', 'r-1');
Context::addHidden('token', 'never-logged');
$logger->info('Hello {name}', ['name' => 'Ada']);
$logger->withContext(['channel_ctx' => 1]);
$logger->warning('Second', ['call' => true]);
$records = array_map(fn (LogRecord $r) => ['level' => $r->level->getName(), 'message' => $r->message, 'context' => $r->context, 'extra' => $r->extra], $handler->getRecords());
$context['log_records'] = $records;
Context::flush();
$out['context'] = $context;

// ---------------------------------------------------------------------------------------------------------------
// Monolog's line format as Laravel configures it, and placeholder replacement.
// ---------------------------------------------------------------------------------------------------------------
$formatter = new LineFormatter(null, 'Y-m-d H:i:s', true, true, true);
$formatter->includeStacktraces();
$when = new DateTimeImmutable('2026-12-18 10:11:12', new DateTimeZone('UTC'));
$lines = [];
foreach ([
    ['production', Level::Info, 'Plain', [], []],
    ['local', Level::Error, 'With context', ['user' => 7, 'path' => '/a/b', 'name' => 'Ünï', 'f' => 1.0, 'g' => 2.5, 'n' => null, 't' => true, 'list' => [1, 2], 'map' => ['k' => 'v']], []],
    ['production', Level::Debug, 'Extra only', [], ['request_id' => 'r-1']],
    ['production', Level::Notice, "Two\nlines", ['a' => 'b'], ['c' => 'd']],
    ['testing', Level::Emergency, 'Levels', [], []],
    ['testing', Level::Alert, 'Levels', [], []],
    ['testing', Level::Critical, 'Levels', [], []],
    ['testing', Level::Warning, 'Levels', [], []],
] as [$channel, $level, $message, $ctx, $extra]) {
    $lines[] = ['channel' => $channel, 'level' => $level->getName(), 'message' => $message, 'context' => $ctx, 'extra' => $extra,
        'line' => $formatter->format(new LogRecord($when, $channel, $level, $message, $ctx, $extra))];
}
$processor = new PsrLogMessageProcessor(null, false);
$placeholders = [];
foreach ([
    ['Hello {name}', ['name' => 'Ada']],
    ['{a} and {b} and {missing}', ['a' => 1, 'b' => 2.5]],
    ['{t}{f}{n}', ['t' => true, 'f' => false, 'n' => null]],
    ['{list}', ['list' => [1, 'x']]],
    ['{map}', ['map' => ['k' => 'v']]],
    ['no braces', ['x' => 1]],
    ['{nested{x}}', ['x' => 'y']],
] as [$message, $ctx]) {
    $placeholders[] = ['message' => $message, 'context' => $ctx,
        'result' => $processor(new LogRecord($when, 'c', Level::Info, $message, $ctx))->message];
}
$out['log_format'] = ['lines' => $lines, 'placeholders' => $placeholders];

// ---------------------------------------------------------------------------------------------------------------
// TrimStrings' except list on nested keys: Laravel compares the dotted key, so user.password is trimmed.
// ---------------------------------------------------------------------------------------------------------------
$nestedRequest = Request::create('/x', 'POST', [], [], [], ['CONTENT_TYPE' => 'application/json'],
    json_encode(['password' => ' top ', 'user' => ['password' => ' nested ', 'name' => ' n '], 'password_confirmation' => ' c ']));
$nestedRequest = (new TrimStrings)->handle($nestedRequest, fn ($r) => $r);
$out['nested_password'] = $nestedRequest->json()->all();

// ---------------------------------------------------------------------------------------------------------------
// HandleCors on error responses, through the HTTP kernel: Laravel's routing pipeline renders an exception inside
// each stage, so HandleCors decorates a 500, an abort(404), a 422 and ValidatePostSize's 413 as it does a 200.
// ---------------------------------------------------------------------------------------------------------------
// A fresh application with Laravel's default global middleware (withMiddleware), as a skeleton app has. It replaces
// the facades' application, so this section runs last.
$httpApp = Illuminate\Foundation\Application::configure(basePath: __DIR__)
    ->withRouting(using: function () {
        Illuminate\Support\Facades\Route::get('/api/ok', fn () => 'ok');
        Illuminate\Support\Facades\Route::get('/api/boom', fn () => throw new RuntimeException('boom'));
        Illuminate\Support\Facades\Route::get('/api/missing', fn () => abort(404));
        Illuminate\Support\Facades\Route::post('/api/invalid', fn () => request()->validate(['name' => 'required']));
        Illuminate\Support\Facades\Route::post('/api/upload', fn () => 'stored');
        Illuminate\Support\Facades\Route::get('/teams/{team}/docs/{doc}', fn () => 'edited')->middleware('can:edit,team,doc');
        Illuminate\Support\Facades\Route::get('/drafts/{id}', fn () => 'viewed')->middleware("can:view,'draft'");
        Illuminate\Support\Facades\Route::get('/posts/{post}', fn () => 'updated')->middleware('can:update,psot');
        Illuminate\Support\Facades\Route::get('/teams/{team}', fn () => 'shown')->middleware('can:show,team');
        Illuminate\Support\Facades\Route::get('/cls/create', fn () => 'form')->middleware('can:create,App\\Models\\Post');
        Illuminate\Support\Facades\Route::get('/cls/any', fn () => 'index')->middleware('can:viewAny,App\\Models\\Post');
        Illuminate\Support\Facades\Route::get('/cls/lower', fn () => 'form')->middleware('can:create,app\\models\\post');
        Illuminate\Support\Facades\Route::get('/cls/lead', fn () => 'form')->middleware('can:create,\\App\\Models\\Post');
        Illuminate\Support\Facades\Route::get('/cls/unknown', fn () => 'form')->middleware('can:create,App\\Models\\Nope');
        Illuminate\Support\Facades\Route::get('/cls/quoted', fn () => 'form')->middleware("can:create,'App\\Models\\Post'");
        Illuminate\Support\Facades\Route::get('/lit/same', fn () => 'ok')->middleware("can:literal,'draft'");
        Illuminate\Support\Facades\Route::get('/lit/mixed1', fn () => 'ok')->middleware("can:literal,'draft\"");
        Illuminate\Support\Facades\Route::get('/lit/mixed2', fn () => 'ok')->middleware("can:literal,\"draft'");
        Illuminate\Support\Facades\Route::get('/lit/open', fn () => 'ok')->middleware("can:literal,'draft");
        Illuminate\Support\Facades\Route::get('/lit/close', fn () => 'ok')->middleware("can:literal,draft'");
        Illuminate\Support\Facades\Route::get('/lit/spaced', fn () => 'ok')->middleware("can:literal, 'draft' ");
    })
    ->withMiddleware(function ($middleware) {
    })
    ->withExceptions(function ($exceptions) {
    })
    ->create();
$httpKernel = $httpApp->make(Illuminate\Contracts\Http\Kernel::class);
$httpKernel->bootstrap();
$httpApp['config']->set('app.debug', false);
$corsErrorConfigs = [
    'default' => $defaultCors,
    'credentials' => array_merge($defaultCors, ['allowed_origins' => ['https://spa.test'], 'supports_credentials' => true]),
];
$corsErrorRequests = [
    ['method' => 'GET', 'uri' => '/api/ok', 'origin' => 'https://spa.test'],
    ['method' => 'GET', 'uri' => '/api/boom', 'origin' => 'https://spa.test'],
    ['method' => 'GET', 'uri' => '/api/missing', 'origin' => 'https://spa.test'],
    ['method' => 'GET', 'uri' => '/api/nowhere', 'origin' => 'https://spa.test'],
    ['method' => 'POST', 'uri' => '/api/invalid', 'origin' => 'https://spa.test'],
    ['method' => 'POST', 'uri' => '/api/upload', 'origin' => 'https://spa.test', 'content_length' => '9000000'],
    ['method' => 'GET', 'uri' => '/api/boom', 'origin' => 'https://evil.test'],
];
$corsErrorCases = [];
foreach ($corsErrorConfigs as $configName => $corsConfig) {
    foreach ($corsErrorRequests as $input) {
        $httpApp['config']->set('cors', $corsConfig);
        $server = ['HTTP_ORIGIN' => $input['origin'], 'HTTP_ACCEPT' => 'application/json'];
        if (isset($input['content_length'])) {
            $server['CONTENT_LENGTH'] = $input['content_length'];
        }
        $request = Request::create('http://localhost' . $input['uri'], $input['method'], [], [], [], $server);
        $response = $httpKernel->handle($request);
        $cors = array_filter(headersOf($response), fn ($name) => str_starts_with($name, 'access-control-') || $name === 'vary', ARRAY_FILTER_USE_KEY);
        $corsErrorCases[] = ['config' => $configName, 'request' => $input, 'status' => $response->getStatusCode(), 'headers' => $cors];
        $httpKernel->terminate($request, $response);
    }
}
$out['cors_errors'] = ['configs' => $corsErrorConfigs, 'cases' => $corsErrorCases];

// ---------------------------------------------------------------------------------------------------------------
// can:ability,a,b (Authorize::getGateArguments): every parameter is an argument, an unbound route parameter is its
// string, a quoted parameter is the literal, and a name the route does not have is null.
// ---------------------------------------------------------------------------------------------------------------
$gateCalls = [];
$gate = $httpApp->make(Illuminate\Contracts\Auth\Access\Gate::class);
$gate->define('edit', function ($user, $team, $doc) use (&$gateCalls) {
    $gateCalls[] = [$team, $doc];
    return $team === 't1' && $doc === 'ok';
});
$gate->define('view', function ($user, $what) use (&$gateCalls) {
    $gateCalls[] = [$what];
    return $what === 'draft';
});
$gate->define('update', function ($user, $what = 'omitted') use (&$gateCalls) {
    $gateCalls[] = [$what];
    return true;
});
$gate->define('show', function ($user, $team) use (&$gateCalls) {
    $gateCalls[] = [$team];
    return $team === 't1';
});
$canCases = [];
foreach (['/teams/t1/docs/ok', '/teams/t2/docs/ok', '/teams/t1/docs/no', '/drafts/7', '/posts/1', '/teams/t1', '/teams/t9'] as $path) {
    $gateCalls = [];
    $httpApp['auth']->guard()->setUser(new Illuminate\Auth\GenericUser(['id' => 1]));
    $request = Request::create('http://localhost' . $path, 'GET', [], [], [], ['HTTP_ACCEPT' => 'application/json']);
    $response = $httpKernel->handle($request);
    $canCases[] = ['path' => $path, 'status' => $response->getStatusCode(), 'arguments' => $gateCalls];
    $httpKernel->terminate($request, $response);
}
$out['can'] = $canCases;

// can:ability,Namespace\Type (Authorize::getModel's class name): the gate decides the ability for the class, through
// the policy registered for it, which is called without the class (callPolicyMethod drops a string first argument). A
// class with no policy is a plain gate check of an ability nobody defined: denied. Quotes need not match.
eval('namespace App\\Models; class Post {} class PostPolicy {
    public static array $calls = [];
    public function create($user) { self::$calls[] = ["create", func_num_args()]; return $user->id === 1; }
    public function viewAny($user) { self::$calls[] = ["viewAny", func_num_args()]; return $user->id === 1; }
}');
$gate->policy('App\\Models\\Post', 'App\\Models\\PostPolicy');
$gate->define('literal', function ($user, $what) use (&$gateCalls) {
    $gateCalls[] = [$what];
    return true;
});
$classCases = [];
foreach (['/cls/create', '/cls/any', '/cls/lower', '/cls/lead', '/cls/unknown', '/cls/quoted', '/lit/same', '/lit/mixed1', '/lit/mixed2', '/lit/open', '/lit/close', '/lit/spaced'] as $path) {
    foreach ([1, 2] as $userId) {
        $gateCalls = [];
        App\Models\PostPolicy::$calls = [];
        $httpApp['auth']->guard()->setUser(new Illuminate\Auth\GenericUser(['id' => $userId]));
        $request = Request::create('http://localhost' . $path, 'GET', [], [], [], ['HTTP_ACCEPT' => 'application/json']);
        $response = $httpKernel->handle($request);
        $classCases[] = ['path' => $path, 'user' => $userId, 'status' => $response->getStatusCode(), 'arguments' => $gateCalls, 'policy_calls' => App\Models\PostPolicy::$calls];
        $httpKernel->terminate($request, $response);
    }
}
$out['can_class'] = $classCases;

// ---------------------------------------------------------------------------------------------------------------
// X-Forwarded-Prefix (round 3): the request's base URL and root from a trusted proxy's prefix, and what the prefix does
// to generated and signed URLs. Symfony prepends the first trusted value as it is (no path validation).
// ---------------------------------------------------------------------------------------------------------------
$prefixCases = [];
$prefixInputs = [
    ['name' => 'trusted prefix', 'peer' => '10.0.0.1', 'prefix' => '/app'],
    ['name' => 'trusted prefix, trailing slash', 'peer' => '10.0.0.1', 'prefix' => '/app/'],
    ['name' => 'trusted nested prefix', 'peer' => '10.0.0.1', 'prefix' => '/a/b'],
    ['name' => 'first value only', 'peer' => '10.0.0.1', 'prefix' => '/app, /other'],
    ['name' => 'untrusted peer', 'peer' => '203.0.113.5', 'prefix' => '/app'],
    ['name' => 'no header', 'peer' => '10.0.0.1', 'prefix' => null],
    ['name' => 'slash only', 'peer' => '10.0.0.1', 'prefix' => '/'],
    ['name' => 'protocol-relative prefix', 'peer' => '10.0.0.1', 'prefix' => '//evil.test'],
    ['name' => 'dot segments', 'peer' => '10.0.0.1', 'prefix' => '/a/../b'],
    ['name' => 'encoded dot segments', 'peer' => '10.0.0.1', 'prefix' => '/%2e%2e/x'],
    ['name' => 'no leading slash', 'peer' => '10.0.0.1', 'prefix' => 'app'],
    ['name' => 'query in prefix', 'peer' => '10.0.0.1', 'prefix' => '/a?x=1'],
    ['name' => 'backslash in prefix', 'peer' => '10.0.0.1', 'prefix' => '/a\\b'],
    ['name' => 'single quote', 'peer' => '10.0.0.1', 'prefix' => "/a'b"],
    ['name' => 'parentheses', 'peer' => '10.0.0.1', 'prefix' => '/a(b)'],
    ['name' => 'event handler', 'peer' => '10.0.0.1', 'prefix' => "/x'onmouseover=alert(1)"],
    ['name' => 'double trailing slash', 'peer' => '10.0.0.1', 'prefix' => '/app//'],
    ['name' => 'valid then protocol-relative', 'peer' => '10.0.0.1', 'prefix' => '/a,//evil.test'],
    ['name' => 'valid then query', 'peer' => '10.0.0.1', 'prefix' => '/a, /b?c'],
    ['name' => 'valid then quote', 'peer' => '10.0.0.1', 'prefix' => "/a, /b'c"],
    ['name' => 'two valid values', 'peer' => '10.0.0.1', 'prefix' => '/a, /b'],
    ['name' => 'second value without slash', 'peer' => '10.0.0.1', 'prefix' => '/a,b'],
    ['name' => 'empty first value', 'peer' => '10.0.0.1', 'prefix' => ',/b'],
];
$signedRoutes = new Illuminate\Routing\RouteCollection;
$signedRoutes->add((new Illuminate\Routing\Route('GET', '/signed/{id}', fn () => 'ok'))->name('signed.show'));
$signedRoutes->add((new Illuminate\Routing\Route('GET', '/posts/{id}', fn () => 'ok'))->name('posts.show'));
$prefixRequest = function (string $uri, array $input): Request {
    TrustProxies::flushState();
    Request::setTrustedProxies([], Request::HEADER_X_FORWARDED_FOR);
    TrustProxies::at(['10.0.0.1']);
    $server = ['REMOTE_ADDR' => $input['peer'], 'HTTP_HOST' => 'origin.test'];
    if ($input['prefix'] !== null) {
        $server['HTTP_X_FORWARDED_PREFIX'] = $input['prefix'];
    }
    return (new TrustProxies)->handle(Request::create($uri, 'GET', [], [], [], $server), fn ($r) => $r);
};
foreach ($prefixInputs as $input) {
    $request = $prefixRequest('http://origin.test/posts/1?x=1', $input);
    $url = new Illuminate\Routing\UrlGenerator($signedRoutes, $request);
    $url->setKeyResolver(fn () => 'm25-key');
    $signed = outcome(fn () => $url->signedRoute('signed.show', ['id' => 1]));
    $follow = null;
    $followWithout = null;
    if ($signed['ok']) {
        $query = parse_url($signed['value'], PHP_URL_QUERY);
        $path = '/signed/1?' . $query;
        // The follow-up is what reaches the application: the proxy has taken the prefix off the path.
        $followRequest = $prefixRequest('http://origin.test' . $path, $input);
        $follow = outcome(fn () => (new Illuminate\Routing\UrlGenerator($signedRoutes, $followRequest))->hasValidSignature($followRequest) ?: false);
        $follow['ok'] && $follow['value'] === null && $follow['value'] = false;
        $without = $input;
        $without['prefix'] = null;
        $withoutRequest = $prefixRequest('http://origin.test' . $path, $without);
        $verifier = new Illuminate\Routing\UrlGenerator($signedRoutes, $withoutRequest);
        $verifier->setKeyResolver(fn () => 'm25-key');
        $followWithout = outcome(fn () => $verifier->hasValidSignature($withoutRequest));
        $verifierSame = new Illuminate\Routing\UrlGenerator($signedRoutes, $followRequest);
        $verifierSame->setKeyResolver(fn () => 'm25-key');
        $follow = outcome(fn () => $verifierSame->hasValidSignature($followRequest));
    }
    $prefixCases[] = $input + [
        'base_url' => outcome(fn () => $request->getBaseUrl()),
        'root' => outcome(fn () => $request->root()),
        'url' => outcome(fn () => $request->url()),
        'route' => outcome(fn () => $url->route('posts.show', ['id' => 1])),
        'route_relative' => outcome(fn () => $url->route('posts.show', ['id' => 1], false)),
        'to' => outcome(fn () => $url->to('/x/y')),
        'signed' => $signed,
        'signed_follows_with_prefix' => $follow,
        'signed_follows_without_prefix' => $followWithout,
    ];
}
TrustProxies::flushState();
Request::setTrustedProxies([], Request::HEADER_X_FORWARDED_FOR);
$out['forwarded_prefix'] = $prefixCases;

echo json_encode($out, JSON_PRETTY_PRINT | JSON_UNESCAPED_SLASHES | JSON_UNESCAPED_UNICODE | JSON_PRESERVE_ZERO_FRACTION), "\n";
