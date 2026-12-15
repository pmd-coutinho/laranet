<?php
// M12: the page objects inertia-laravel 3.8.0 renders for live props, recorded as goldens for LaraNet's tests.
//   nix shell nixpkgs#php84 -c php scripts/live-props.php > ../broadcast/recorded/live-props.json
use Illuminate\Broadcasting\Channel;
use Illuminate\Broadcasting\EncryptedPrivateChannel;
use Illuminate\Broadcasting\PresenceChannel;
use Illuminate\Broadcasting\PrivateChannel;
use Illuminate\Http\Request;
use Inertia\Inertia;

require __DIR__.'/../vendor/autoload.php';
$app = require __DIR__.'/../bootstrap/app.php';
$app->make(Illuminate\Contracts\Console\Kernel::class)->bootstrap();
config(['inertia.ssr.enabled' => false, 'inertia.expose_shared_prop_keys' => false]);

$event = new class {
    public function broadcastOn() { return [new PrivateChannel('orders.1'), 'orders']; }
    public function broadcastAs() { return 'order.shipped'; }
};

$props = fn () => [
    'posts' => Inertia::live(fn () => [1, 2], 'PostPublished', 'posts'),
    'post' => Inertia::always(fn () => ['id' => 1])->live(['PostUpdated', 'PostDeleted'], new PrivateChannel('posts.1'), 500),
    'stats' => Inertia::defer(fn () => 3)->live('StatsChanged', new PresenceChannel('room')),
    'opt' => Inertia::optional(fn () => 4)->live('OptChanged', [new EncryptedPrivateChannel('vault'), 'public-x']),
    'once' => Inertia::once(fn () => 5)->live('OnceChanged', new Channel('private-raw')),
    'multi' => Inertia::live(fn () => 6, 'A', 'c1')->live('B', 'c1')->live('A', 'c2')->live('C', ['c2', new PrivateChannel('c1')]),
    'evented' => Inertia::live(fn () => 7, $event),
    'plain' => fn () => 8,
];

$render = function (array $headers) use ($props) {
    $server = [];
    foreach ($headers as $name => $value) {
        $server['HTTP_'.strtoupper(str_replace('-', '_', $name))] = $value;
    }
    $request = Request::create('/live', 'GET', [], [], [], $server);
    app()->instance('request', $request);
    $page = json_decode(Inertia::render('Live', $props())->toResponse($request)->getContent(), true);
    unset($page['url'], $page['version']);
    return $page;
};

$errors = [];
foreach ([
    'merge then live' => fn () => Inertia::merge(fn () => 1)->live('X', 'c'),
    'live then merge' => fn () => Inertia::defer(fn () => 1)->live('X', 'c')->merge(),
    'no event' => fn () => Inertia::live(fn () => 1, null, 'c')->liveListeners(),
    'string event without channel' => fn () => Inertia::live(fn () => 1, 'X')->liveListeners(),
] as $name => $make) {
    try {
        $make();
        $errors[$name] = null;
    } catch (Throwable $e) {
        $errors[$name] = $e->getMessage();
    }
}

echo json_encode([
    'full' => $render(['X-Inertia' => 'true']),
    'partialPosts' => $render(['X-Inertia' => 'true', 'X-Inertia-Partial-Component' => 'Live', 'X-Inertia-Partial-Data' => 'posts']),
    'partialExceptPosts' => $render(['X-Inertia' => 'true', 'X-Inertia-Partial-Component' => 'Live', 'X-Inertia-Partial-Except' => 'posts']),
    'broadcastProps' => Inertia::broadcastProps([
        'posts' => fn () => [1, 2],
        'a.b' => 2,
        'nested' => ['x' => fn () => 'y'],
        'deferred' => Inertia::defer(fn () => 9),
        'rescued' => Inertia::defer(fn () => throw new RuntimeException('down'), 'default', true),
        'live' => Inertia::live(fn () => 10, 'X', 'c'),
    ]),
    'errors' => $errors,
], JSON_PRETTY_PRINT | JSON_UNESCAPED_SLASHES)."\n";
