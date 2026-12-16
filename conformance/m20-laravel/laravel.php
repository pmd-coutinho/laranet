<?php

declare(strict_types=1);

require __DIR__ . '/vendor/autoload.php';

use Carbon\Carbon;
use Illuminate\Config\Repository;
use Illuminate\Container\Container;
use Illuminate\Filesystem\FilesystemManager;
use Illuminate\Http\Testing\FileFactory;
use Illuminate\Routing\RouteCollection;
use Illuminate\Routing\UrlGenerator;
use Illuminate\Http\Request;
use Symfony\Component\HttpFoundation\HeaderUtils;

$app = new Container();
Container::setInstance($app);

$tmpRoot = sys_get_temp_dir() . '/laranet-m20-conf-' . bin2hex(random_bytes(6));
mkdir($tmpRoot . '/local', 0777, true);
mkdir($tmpRoot . '/public', 0777, true);

$appKey = 'base64:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=';
$appUrl = 'https://example.com';

$config = new Repository([
    'app' => [
        'key' => $appKey,
        'url' => $appUrl,
    ],
    'filesystems' => [
        'default' => 'local',
        'disks' => [
            'local' => [
                'driver' => 'local',
                'root' => $tmpRoot . '/local',
                'serve' => true,
                'throw' => true,
            ],
            'public' => [
                'driver' => 'local',
                'root' => $tmpRoot . '/public',
                'url' => $appUrl . '/storage',
                'visibility' => 'public',
                'throw' => true,
            ],
        ],
    ],
]);
$app->instance('config', $config);

$routes = new RouteCollection();
$route = new \Illuminate\Routing\Route(['GET'], 'storage/{path}', fn () => '');
$route->name('storage.local');
$route->where('path', '.*');
$routes->add($route);
$routes->refreshNameLookups();

$request = Request::create($appUrl);
$urlGen = new UrlGenerator($routes, $request);
$urlGen->setKeyResolver(fn () => $appKey);
$app->instance('url', $urlGen);

$manager = new FilesystemManager($app);
$local = $manager->disk('local');
$public = $manager->disk('public');

// 1. Generated unique names (hashName)
$factory = new FileFactory();
$hashSamples = [];
$pngBytes = base64_decode('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==');
$cases = [
    ['name' => 'avatar.png', 'content' => $pngBytes, 'path' => null],
    ['name' => 'avatar.png', 'content' => $pngBytes, 'path' => 'avatars'],
    ['name' => 'avatar.png', 'content' => $pngBytes, 'path' => 'avatars/'],
    ['name' => 'notes.txt', 'content' => "hello world\n", 'path' => null],
    ['name' => 'data.json', 'content' => '{"a":1}', 'path' => 'exports'],
    ['name' => 'noext', 'content' => "\x00\x01\x02\x03", 'path' => null],
];
foreach ($cases as $c) {
    $file = $factory->createWithContent($c['name'], $c['content']);
    $hashed = $file->hashName($c['path']);
    $base = basename($hashed);
    $dot = strrpos($base, '.');
    $stem = $dot === false ? $base : substr($base, 0, $dot);
    $ext = $dot === false ? '' : substr($base, $dot + 1);
    $hashSamples[] = [
        'inputName' => $c['name'],
        'path' => $c['path'],
        'sample' => $hashed,
        'stemLength' => strlen($stem),
        'stemIsAlnum' => ctype_alnum($stem),
        'extension' => $ext,
        'prefix' => $c['path'] ? rtrim($c['path'], '/') . '/' : '',
    ];
}

// 2. Content-Disposition encoding
$dispositionNames = [
    'report.pdf',
    'my report 2026.pdf',
    'file"quote.txt',
    'relatório.pdf',
    'café & résumé.txt',
    '日本語.txt',
    'semi;colon.csv',
    '100% done.txt',
];
$dispositions = [];
$local->put('sample.txt', 'hello');
foreach ($dispositionNames as $name) {
    $inlineResp = $local->response('sample.txt', $name, [], 'inline');
    $attachResp = $local->download('sample.txt', $name);
    $dispositions[] = [
        'name' => $name,
        'inline' => $inlineResp->headers->get('Content-Disposition'),
        'attachment' => $attachResp->headers->get('Content-Disposition'),
    ];
}

// 3. MIME detection
$mimeFiles = [
    ['path' => 'mime/hello.txt', 'bytes' => "Hello, world!\n"],
    ['path' => 'mime/data.json', 'bytes' => '{"hello":"world"}'],
    ['path' => 'mime/pixel.png', 'bytes' => $pngBytes],
    ['path' => 'mime/doc.pdf', 'bytes' => "%PDF-1.4\n1 0 obj\n<<>>\nendobj\n"],
    ['path' => 'mime/page.html', 'bytes' => "<!DOCTYPE html><html><body>hi</body></html>"],
    ['path' => 'mime/vector.svg', 'bytes' => '<svg xmlns="http://www.w3.org/2000/svg"></svg>'],
    ['path' => 'mime/styles.css', 'bytes' => "body { color: red; }\n"],
    ['path' => 'mime/app.js', 'bytes' => "console.log('hi');\n"],
    ['path' => 'mime/table.csv', 'bytes' => "a,b,c\n1,2,3\n"],
    ['path' => 'mime/raw.bin', 'bytes' => "\x00\x01\x02\x03\xFF\xFE"],
];
$mimes = [];
foreach ($mimeFiles as $mf) {
    $local->put($mf['path'], $mf['bytes']);
    $mimes[] = [
        'path' => $mf['path'],
        'mimeType' => $local->mimeType($mf['path']),
    ];
}

// 4. Url & TemporaryUrl shapes
$urlPaths = [
    'cover.png',
    'posts/hello-world.png',
    'posts/my file.png',
    'posts/relatório.pdf',
    '/leading/slash.txt',
];
$publicUrls = [];
foreach ($urlPaths as $p) {
    $publicUrls[] = [
        'path' => $p,
        'url' => $public->url($p),
    ];
}

$fixedExpiry = Carbon::createFromTimestampUTC(1800000000);
$tempUrls = [];
foreach (['secret.pdf', 'nested/dir/file.txt', 'docs/my report.pdf'] as $p) {
    $tempUrls[] = [
        'path' => $p,
        'expires' => $fixedExpiry->getTimestamp(),
        'url' => $local->temporaryUrl($p, $fixedExpiry),
    ];
}

// 5. Checksums & prepend/append
$local->put('check.txt', 'hello world');
$checksums = [
    'content' => 'hello world',
    'md5' => $local->checksum('check.txt', ['checksum_algo' => 'md5']),
    'sha1' => $local->checksum('check.txt', ['checksum_algo' => 'sha1']),
    'sha256' => $local->checksum('check.txt', ['checksum_algo' => 'sha256']),
];

$local->put('lines.txt', 'middle');
$local->prepend('lines.txt', 'first');
$local->append('lines.txt', 'last');
$prependAppend = $local->get('lines.txt');

// Cleanup
$it = new RecursiveIteratorIterator(
    new RecursiveDirectoryIterator($tmpRoot, RecursiveDirectoryIterator::SKIP_DOTS),
    RecursiveIteratorIterator::CHILD_FIRST
);
foreach ($it as $item) {
    $item->isDir() ? rmdir($item->getRealPath()) : unlink($item->getRealPath());
}
rmdir($tmpRoot);

$out = [
    'laravel' => \Composer\InstalledVersions::getPrettyVersion('laravel/framework'),
    'php' => PHP_VERSION,
    'appKey' => $appKey,
    'appUrl' => $appUrl,
    'hashNames' => $hashSamples,
    'contentDispositions' => $dispositions,
    'mimeTypes' => $mimes,
    'publicUrls' => $publicUrls,
    'temporaryUrls' => $tempUrls,
    'checksums' => $checksums,
    'prependAppend' => $prependAppend,
];

echo json_encode($out, JSON_PRETTY_PRINT | JSON_UNESCAPED_SLASHES | JSON_UNESCAPED_UNICODE) . "\n";
