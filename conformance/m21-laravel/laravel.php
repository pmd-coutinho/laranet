<?php

declare(strict_types=1);

require __DIR__ . '/vendor/autoload.php';

use Illuminate\Container\Container;
use Illuminate\Events\Dispatcher;
use Illuminate\Http\Request;
use Illuminate\Http\Resources\Json\JsonResource;
use Illuminate\Http\Resources\Json\ResourceCollection;
use Illuminate\Http\StreamedEvent;
use Illuminate\Http\Response as HttpResponse;
use Illuminate\Routing\CallableDispatcher;
use Illuminate\Routing\ControllerDispatcher;
use Illuminate\Routing\Contracts\CallableDispatcher as CallableDispatcherContract;
use Illuminate\Routing\Contracts\ControllerDispatcher as ControllerDispatcherContract;
use Illuminate\Routing\Router;
use Illuminate\Routing\ResponseFactory;
use Illuminate\Contracts\View\Factory as ViewFactory;
use Illuminate\Routing\Redirector;
use Symfony\Component\HttpKernel\Exception\MethodNotAllowedHttpException;
use Symfony\Component\HttpKernel\Exception\NotFoundHttpException;

$container = new Container();
Container::setInstance($container);
$container->singleton(CallableDispatcherContract::class, fn ($app) => new CallableDispatcher($app));
$container->singleton(ControllerDispatcherContract::class, fn ($app) => new ControllerDispatcher($app));

$viewFactory = new class implements ViewFactory {
    public function exists($view) { return false; }
    public function file($path, $data = [], $mergeData = []) { throw new RuntimeException(); }
    public function make($view, $data = [], $mergeData = []) { throw new RuntimeException(); }
    public function share($key, $value = null) {}
    public function composer($views, $callback) { return []; }
    public function creator($views, $callback) { return []; }
    public function addNamespace($namespace, $hints) { return $this; }
    public function replaceNamespace($namespace, $hints) { return $this; }
};
$defaultRouter = makeRouter($container);
$defaultRedirector = new Redirector(new \Illuminate\Routing\UrlGenerator($defaultRouter->getRoutes(), Request::create('/', 'GET')));
$responseFactory = new ResponseFactory($viewFactory, $defaultRedirector);
$container->instance(\Illuminate\Contracts\Routing\ResponseFactory::class, $responseFactory);

function makeRouter(Container $container): Router
{
    return new Router(new Dispatcher($container), $container);
}

function dispatchRouter(Router $router, Container $container, string $method, string $uri): array
{
    $request = Request::create($uri, $method);
    $container->instance(Request::class, $request);
    try {
        $response = $router->dispatch($request);
        $allow = $response->headers->get('Allow');
        $location = $response->headers->get('Location');
        return [
            'status' => $response->getStatusCode(),
            'allow' => $allow,
            'location' => $location,
            'body' => $response->getContent(),
        ];
    } catch (MethodNotAllowedHttpException $e) {
        $headers = $e->getHeaders();
        return [
            'status' => $e->getStatusCode(),
            'allow' => $headers['Allow'] ?? null,
            'location' => null,
            'body' => $method === 'HEAD' ? '' : json_encode(['message' => $e->getMessage()], JSON_THROW_ON_ERROR),
        ];
    } catch (NotFoundHttpException $e) {
        return [
            'status' => 404,
            'allow' => null,
            'location' => null,
            'body' => null,
        ];
    }
}

$output = [
    'laravel' => \Composer\InstalledVersions::getPrettyVersion('laravel/framework'),
    'php' => PHP_VERSION,
];

// =========================================================================
// 1. Method handling: HEAD, 405 with Allow, OPTIONS
// =========================================================================
$r1 = makeRouter($container);
$r1->get('/articles', fn () => 'list')->name('articles.index');
$r1->post('/articles', fn () => 'created')->name('articles.store');
$r1->get('/only-get', fn () => 'hello');
$r1->put('/only-put', fn () => 'updated');
$r1->delete('/multi/{id}', fn ($id) => "del:$id");
$r1->patch('/multi/{id}', fn ($id) => "patch:$id");
$r1->get('/multi/{id}', fn ($id) => "get:$id");
$r1->options('/custom-options', fn () => (new HttpResponse('custom-opt', 200))->header('X-Custom', '1'));
$r1->get('/custom-options', fn () => 'get-opt');

$methodCases = [
    ['GET', '/articles'],
    ['HEAD', '/articles'],
    ['OPTIONS', '/articles'],
    ['DELETE', '/articles'],
    ['PUT', '/articles'],
    ['GET', '/only-get'],
    ['HEAD', '/only-get'],
    ['POST', '/only-get'],
    ['OPTIONS', '/only-get'],
    ['GET', '/only-put'],
    ['HEAD', '/only-put'],
    ['OPTIONS', '/only-put'],
    ['POST', '/multi/42'],
    ['OPTIONS', '/multi/42'],
    ['HEAD', '/multi/42'],
    ['OPTIONS', '/custom-options'],
    ['GET', '/missing'],
    ['OPTIONS', '/missing'],
    ['HEAD', '/missing'],
];

$output['method_handling'] = [];
foreach ($methodCases as [$m, $u]) {
    $res = dispatchRouter($r1, $container, $m, $u);
    $output['method_handling'][] = [
        'method' => $m,
        'uri' => $u,
        'status' => $res['status'],
        'allow' => $res['allow'],
        'body' => $res['body'],
    ];
}

// =========================================================================
// 2. Optional parameters & constraints
// =========================================================================
$r2 = makeRouter($container);
$r2->get('/docs/{path}', fn ($path) => "docs:$path")->where('path', '.*');
$r2->pattern('globalId', '[0-9]+');
$r2->get('/users/{name?}', fn ($name = 'guest') => "user:$name");
$r2->get('/archive/{year?}/{month?}', fn ($year = 'all', $month = '00') => "archive:$year/$month");
$r2->get('/num/{id}', fn ($id) => "num:$id")->whereNumber('id');
$r2->get('/alpha/{code}', fn ($code) => "alpha:$code")->whereAlpha('code');
$r2->get('/alnum/{code}', fn ($code) => "alnum:$code")->whereAlphaNumeric('code');
$r2->get('/uuid/{id}', fn ($id) => "uuid:$id")->whereUuid('id');
$r2->get('/ulid/{id}', fn ($id) => "ulid:$id")->whereUlid('id');
$r2->get('/in/{cat}', fn ($cat) => "in:$cat")->whereIn('cat', ['movie', 'song', 'painting']);
$r2->get('/regex/{slug}', fn ($slug) => "regex:$slug")->where('slug', '[a-z0-9-]+');
$r2->get('/global/{globalId}', fn ($globalId) => "global:$globalId");

$constraintCases = [
    '/docs/a/b/c',
    '/users',
    '/users/alice',
    '/archive',
    '/archive/2026',
    '/archive/2026/12',
    '/num/123',
    '/num/abc',
    '/num/12a',
    '/alpha/abcXYZ',
    '/alpha/abc123',
    '/alnum/abc123',
    '/alnum/abc-123',
    '/uuid/550e8400-e29b-41d4-a716-446655440000',
    '/uuid/not-a-uuid',
    '/ulid/01ARZ3NDEKTSV4RRFFQ69G5FAV',
    '/ulid/01ARZ3NDEKTSV4RRFFQ69G5FA', // too short
    '/ulid/01ARZ3NDEKTSV4RRFFQ69G5FAI', // I is invalid Crockford base32
    '/in/movie',
    '/in/song',
    '/in/book',
    '/regex/hello-world-1',
    '/regex/Hello_World',
    '/global/99',
    '/global/abc',
];

$output['optional_and_constraints'] = [];
foreach ($constraintCases as $u) {
    $res = dispatchRouter($r2, $container, 'GET', $u);
    $output['optional_and_constraints'][] = [
        'uri' => $u,
        'status' => $res['status'],
        'body' => $res['body'],
    ];
}

// =========================================================================
// 3. Fallback & redirect routes
// =========================================================================
$r3 = makeRouter($container);
$r3->get('/home', fn () => 'home');
$r3->redirect('/here', '/there');
$r3->redirect('/here-307', '/there', 307);
$r3->permanentRedirect('/old', '/new');
$r3->fallback(fn () => new HttpResponse('fallback-body', 404));
$container->instance(\Illuminate\Routing\UrlGenerator::class, new \Illuminate\Routing\UrlGenerator($r3->getRoutes(), Request::create('/', 'GET')));

$fallbackCases = [
    ['GET', '/home'],
    ['GET', '/here'],
    ['POST', '/here'],
    ['GET', '/here-307'],
    ['GET', '/old'],
    ['GET', '/does-not-exist'],
    ['HEAD', '/does-not-exist'],
    ['POST', '/does-not-exist'],
];

$output['fallback_and_redirects'] = [];
foreach ($fallbackCases as [$m, $u]) {
    $res = dispatchRouter($r3, $container, $m, $u);
    $output['fallback_and_redirects'][] = [
        'method' => $m,
        'uri' => $u,
        'status' => $res['status'],
        'location' => $res['location'],
        'body' => $res['body'],
    ];
}

// =========================================================================
// 4. Resource route tables
// =========================================================================
function dumpRoutes(callable $register, Container $container): array
{
    $router = makeRouter($container);
    $register($router);
    $rows = [];
    foreach ($router->getRoutes()->getRoutes() as $route) {
        $action = $route->getActionName();
        // Extract just the method name after @
        $at = strpos($action, '@');
        $methodName = $at !== false ? substr($action, $at + 1) : $action;
        $rows[] = [
            'methods' => $route->methods(),
            'uri' => $route->uri(),
            'name' => $route->getName(),
            'action' => $methodName,
        ];
    }
    return $rows;
}

foreach (explode(' ', 'movies statuses addresses boxes buses heroes news series status process people children indices categories men women matrices diagnoses quizzes mice teeth geese shoes churches quizzes analyses tomatoes menus aircraft sheep fish data media oxen cookies axes potatoes criteria alumni lives knives leaves cities octopuses users photo-comments Movies STATUSES') as $word) {
    $output['singular'][$word] = Illuminate\Support\Str::singular($word);
}

$output['resources'] = [
    'resource' => dumpRoutes(fn (Router $r) => $r->resource('photos', 'PhotoController'), $container),
    'apiResource' => dumpRoutes(fn (Router $r) => $r->apiResource('photos', 'PhotoController'), $container),
    'nested' => dumpRoutes(fn (Router $r) => $r->resource('photos.comments', 'CommentController'), $container),
    'nested_api' => dumpRoutes(fn (Router $r) => $r->apiResource('photos.comments', 'CommentController'), $container),
    'shallow' => dumpRoutes(fn (Router $r) => $r->resource('photos.comments', 'CommentController')->shallow(), $container),
    'shallow_api' => dumpRoutes(fn (Router $r) => $r->apiResource('photos.comments', 'CommentController')->shallow(), $container),
    'only' => dumpRoutes(fn (Router $r) => $r->resource('photos', 'PhotoController')->only(['index', 'show']), $container),
    'except' => dumpRoutes(fn (Router $r) => $r->resource('photos', 'PhotoController')->except(['create', 'store', 'update', 'destroy']), $container),
    'names' => dumpRoutes(fn (Router $r) => $r->resource('photos', 'PhotoController')->only(['index', 'create'])->names(['create' => 'photos.build']), $container),
    'parameters' => dumpRoutes(fn (Router $r) => $r->resource('users', 'AdminUserController')->only(['show', 'update'])->parameters(['users' => 'admin_user']), $container),
    'singleton' => dumpRoutes(fn (Router $r) => $r->singleton('profile', 'ProfileController'), $container),
    'singleton_creatable' => dumpRoutes(fn (Router $r) => $r->singleton('profile', 'ProfileController')->creatable(), $container),
    'singleton_destroyable' => dumpRoutes(fn (Router $r) => $r->singleton('profile', 'ProfileController')->destroyable(), $container),
    'apiSingleton' => dumpRoutes(fn (Router $r) => $r->apiSingleton('profile', 'ProfileController'), $container),
    'apiSingleton_creatable' => dumpRoutes(fn (Router $r) => $r->apiSingleton('profile', 'ProfileController')->creatable(), $container),
    'nested_singleton' => dumpRoutes(fn (Router $r) => $r->singleton('photos.thumbnail', 'ThumbnailController'), $container),
];

// =========================================================================
// 5. JSON Resources
// =========================================================================
class SampleUserResource extends JsonResource
{
    public function toArray(Request $request): array
    {
        return [
            'id' => $this->resource['id'],
            'name' => $this->resource['name'],
            'secret' => $this->when($this->resource['is_admin'], 'top-secret'),
            'fallback_secret' => $this->when($this->resource['is_admin'], 'yes', 'no'),
            'lazy' => $this->when($this->resource['is_admin'], fn () => 'computed'),
            'nickname' => $this->whenNotNull($this->resource['nickname']),
            $this->mergeWhen($this->resource['is_admin'], [
                'role' => 'admin',
                'level' => 99,
            ]),
        ];
    }

    public function with(Request $request): array
    {
        return ['meta' => ['version' => '1.0']];
    }
}

class CustomWrapResource extends JsonResource
{
    public static $wrap = 'user';

    public function toArray(Request $request): array
    {
        return ['id' => $this->resource['id']];
    }
}

class NestedResource extends JsonResource
{
    public function toArray(Request $request): array
    {
        return ['meta' => [
            'secret' => $this->when(false, 'hidden'),
            'list' => [
                $this->when(false, 'hidden'),
                $this->when(true, null),
                $this->mergeWhen(true, [1, 2]),
                ['name' => 'nested', $this->mergeWhen(true, ['flag' => true]), 'omit' => $this->when(false, 0)],
            ],
        ]];
    }
}

class PlainUserResource extends JsonResource
{
    public function toArray(Request $request): array
    {
        return ['id' => $this->resource['id'], 'name' => $this->resource['name']];
    }
}

$req = Request::create('/api/users', 'GET');
$adminUser = ['id' => 1, 'name' => 'Alice', 'is_admin' => true, 'nickname' => 'ali'];
$regularUser = ['id' => 2, 'name' => 'Bob', 'is_admin' => false, 'nickname' => null];

$singleAdmin = (new SampleUserResource($adminUser))->toResponse($req)->getContent();
$singleRegular = (new SampleUserResource($regularUser))->toResponse($req)->getContent();
$singleAdditional = (new SampleUserResource($regularUser))->additional(['extra' => ['source' => 'api']])->toResponse($req)->getContent();
$collection = SampleUserResource::collection([$adminUser, $regularUser])->additional(['meta' => ['total' => 2]])->toResponse($req)->getContent();
$customWrap = (new CustomWrapResource($adminUser))->toResponse($req)->getContent();

JsonResource::withoutWrapping();
$unwrappedSingle = (new SampleUserResource($regularUser))->toResponse($req)->getContent();
$unwrappedSingleNoWith = (new PlainUserResource($regularUser))->toResponse($req)->getContent();
$unwrappedCollection = SampleUserResource::collection([$adminUser, $regularUser])->toResponse($req)->getContent();
JsonResource::wrap('data');

$output['json_resources'] = [
    'nested' => json_decode((new NestedResource([]))->toResponse($req)->getContent(), true),
    'single_admin' => json_decode($singleAdmin, true),
    'single_regular' => json_decode($singleRegular, true),
    'single_additional' => json_decode($singleAdditional, true),
    'collection' => json_decode($collection, true),
    'custom_wrap' => json_decode($customWrap, true),
    'unwrapped_single_with_meta' => json_decode($unwrappedSingle, true),
    'unwrapped_single' => json_decode($unwrappedSingleNoWith, true),
    'unwrapped_collection' => json_decode($unwrappedCollection, true),
];

// =========================================================================
// 6. JSON options
// =========================================================================
$jsonSample = [
    'url' => 'https://example.com/a/b',
    'unicode' => 'café 日本語',
    'html' => '<script>&\'"</script>',
    'zero_float' => 1.0,
    'list' => ['a', 'b'],
];

$jsonOptionCases = [
    'default' => 0,
    'pretty' => JSON_PRETTY_PRINT,
    'unescaped_slashes' => JSON_UNESCAPED_SLASHES,
    'unescaped_unicode' => JSON_UNESCAPED_UNICODE,
    'unescaped_both' => JSON_UNESCAPED_SLASHES | JSON_UNESCAPED_UNICODE,
    'force_object' => JSON_FORCE_OBJECT,
    'preserve_zero_fraction' => JSON_PRESERVE_ZERO_FRACTION,
    'hex_all' => JSON_HEX_TAG | JSON_HEX_AMP | JSON_HEX_APOS | JSON_HEX_QUOT,
];

$output['json_options'] = [];
foreach ($jsonOptionCases as $name => $flags) {
    $output['json_options'][$name] = json_encode($jsonSample, $flags);
}

// =========================================================================
// 7. Server-Sent Events (eventStream) framing
// =========================================================================
function captureStreamed(\Symfony\Component\HttpFoundation\StreamedResponse $response): array
{
    $body = '';
    ob_start(function (string $chunk) use (&$body): string {
        $body .= $chunk;
        return '';
    });
    $response->sendContent();
    ob_end_clean();
    return [
        'status' => $response->getStatusCode(),
        'content_type' => $response->headers->get('Content-Type'),
        'cache_control' => $response->headers->get('Cache-Control'),
        'x_accel_buffering' => $response->headers->get('X-Accel-Buffering'),
        'body' => $body,
    ];
}

$sseDefault = $responseFactory->eventStream(function () {
    yield new StreamedEvent(event: 'update', data: 'hello world');
    yield 'plain string';
    yield new StreamedEvent(event: 'json', data: ['a' => 1]);
});

$sseCustomEnd = $responseFactory->eventStream(function () {
    yield new StreamedEvent(event: 'ping', data: 'ok');
}, endStreamWith: new StreamedEvent(event: 'done', data: 'bye'));

$sseNoEnd = $responseFactory->eventStream(function () {
    yield new StreamedEvent(event: 'msg', data: 'only');
}, endStreamWith: null);

$output['event_stream'] = [
    'default' => captureStreamed($sseDefault),
    'custom_end' => captureStreamed($sseCustomEnd),
    'no_end' => captureStreamed($sseNoEnd),
];

echo json_encode($output, JSON_PRETTY_PRINT | JSON_UNESCAPED_SLASHES | JSON_UNESCAPED_UNICODE) . "\n";
