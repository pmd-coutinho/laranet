<?php

// M23 conformance: records how Laravel 12 answers for the corpora LaraNet's database tests diff against. Writes JSON
// to standard output. Run it with ./run-laravel.sh; the recording (recorded/laravel.json) is committed, so the tests
// need no PHP. The database is SQLite in memory.

declare(strict_types=1);

require __DIR__ . '/vendor/autoload.php';

use Carbon\Carbon;
use Illuminate\Contracts\Debug\ExceptionHandler;
use Illuminate\Database\ConcurrencyErrorDetector;
use Illuminate\Database\Eloquent\MassPrunable;
use Illuminate\Database\Eloquent\Model;
use Illuminate\Database\Eloquent\ModelNotFoundException;
use Illuminate\Database\Eloquent\Prunable;
use Illuminate\Database\Eloquent\SoftDeletes;
use Illuminate\Http\Request;
use Illuminate\Http\Resources\Json\JsonResource;
use Illuminate\Http\Resources\Json\ResourceCollection;
use Illuminate\Pagination\Cursor;
use Illuminate\Pagination\CursorPaginator;
use Illuminate\Pagination\LengthAwarePaginator;
use Illuminate\Pagination\Paginator;
use Illuminate\Pagination\UrlWindow;
use Illuminate\Support\Facades\Artisan;
use Illuminate\Support\Facades\DB;
use Illuminate\Support\Facades\Schema;

$app = require __DIR__ . '/bootstrap/app.php';
$app->make(Illuminate\Contracts\Console\Kernel::class)->bootstrap();
config([
    'database.default' => 'sqlite',
    'database.connections.sqlite.database' => ':memory:',
    'database.migrations' => ['table' => 'migrations', 'update_date_on_publish' => false],
    'app.debug' => false,
]);

// ---------------------------------------------------------------------------------------------------------------
// Models and resources.
// ---------------------------------------------------------------------------------------------------------------
class Item extends Model
{
    protected $table = 'items';
    public $timestamps = false;
    protected $guarded = [];
}

class Post extends Model
{
    use SoftDeletes;

    protected $table = 'posts';
    protected $guarded = [];
    protected $hidden = [];
}

class PrunablePost extends Model
{
    use Prunable;

    protected $table = 'prunable_posts';
    public $timestamps = false;
    protected $guarded = [];

    public function prunable()
    {
        return static::where('id', '<=', 5);
    }
}

class MassPrunablePost extends Model
{
    use MassPrunable;

    protected $table = 'mass_prunable_posts';
    public $timestamps = false;
    protected $guarded = [];
    public $prunableChunkSize = 2;

    public function prunable()
    {
        return static::where('id', '<=', 5);
    }
}

class EmptyPrunable extends Model
{
    use Prunable;

    protected $table = 'prunable_posts';
    public $timestamps = false;

    public function prunable()
    {
        return static::where('id', '<', 0);
    }
}

class ItemResource extends JsonResource
{
    public function toArray($request)
    {
        return ['id' => $this->id, 'title' => $this->title];
    }
}

class ItemCollection extends ResourceCollection
{
    public $collects = ItemResource::class;

    public function with($request)
    {
        return ['meta' => ['extra' => 'yes'], 'links' => ['self' => 'http://localhost/self']];
    }
}

class CustomInfoCollection extends ResourceCollection
{
    public $collects = ItemResource::class;

    public function paginationInformation($request, $paginated, $default)
    {
        $default['links']['custom'] = 'https://example.com';
        unset($default['meta']['links']);

        return $default;
    }
}

$events = [];

class RecordingObserver
{
    public function __call($name, $arguments)
    {
        global $events;
        $events[] = $name;
    }

    public function creating($m) { $this->__call('creating', [$m]); }
    public function created($m) { $this->__call('created', [$m]); }
    public function updating($m) { $this->__call('updating', [$m]); }
    public function updated($m) { $this->__call('updated', [$m]); }
    public function saving($m) { $this->__call('saving', [$m]); }
    public function saved($m) { $this->__call('saved', [$m]); }
    public function deleting($m) { $this->__call('deleting', [$m]); }
    public function deleted($m) { $this->__call('deleted', [$m]); }
    public function trashed($m) { $this->__call('trashed', [$m]); }
    public function restoring($m) { $this->__call('restoring', [$m]); }
    public function restored($m) { $this->__call('restored', [$m]); }
    public function forceDeleting($m) { $this->__call('forceDeleting', [$m]); }
    public function forceDeleted($m) { $this->__call('forceDeleted', [$m]); }
}

function useRequest(string $uri, array $headers = []): Request
{
    $request = Request::create($uri, 'GET', [], [], [], $headers);
    app()->instance('request', $request);

    return $request;
}

function json($value): string
{
    return json_encode($value, JSON_THROW_ON_ERROR);
}

$out = [
    'laravel' => \Composer\InstalledVersions::getPrettyVersion('laravel/framework'),
    'php' => PHP_VERSION,
];

// ---------------------------------------------------------------------------------------------------------------
// 1. Items: 47 rows with a score that repeats, for the paginators.
// ---------------------------------------------------------------------------------------------------------------
Schema::create('items', function ($table) {
    $table->increments('id');
    $table->string('title');
    $table->integer('score');
});
Schema::create('empty_items', function ($table) {
    $table->increments('id');
    $table->string('title');
    $table->integer('score');
});
for ($i = 1; $i <= 47; $i++) {
    DB::table('items')->insert(['id' => $i, 'title' => 'Item ' . $i, 'score' => ($i * 7) % 5]);
}

// Length-aware and simple paginators from the query builder, as a controller gets them.
$pageCases = [];
$uris = [
    'first' => 'http://localhost/items',
    'page2' => 'http://localhost/items?page=2',
    'page3' => 'http://localhost/items?page=3',
    'last5' => 'http://localhost/items?page=5',
    'last10' => 'http://localhost/items?page=10',
    'beyond' => 'http://localhost/items?page=99',
    'zero' => 'http://localhost/items?page=0',
    'negative' => 'http://localhost/items?page=-1',
    'text' => 'http://localhost/items?page=abc',
    'decimal' => 'http://localhost/items?page=2.5',
    'trailing' => 'http://localhost/items/?page=2',
];
foreach ([5, 10, 15] as $perPage) {
    foreach ($uris as $name => $uri) {
        foreach (['paginate', 'simplePaginate'] as $kind) {
            useRequest($uri);
            $paginator = Item::query()->select(['id', 'title'])->orderBy('id')->{$kind}($perPage);
            $pageCases[] = ['name' => "$kind/$perPage/$name", 'kind' => $kind, 'table' => 'items', 'uri' => $uri, 'perPage' => $perPage, 'json' => json($paginator)];
        }
    }
}
foreach (['paginate', 'simplePaginate'] as $kind) {
    useRequest('http://localhost/items?page=1');
    $paginator = DB::table('empty_items')->select(['id', 'title'])->orderBy('id')->{$kind}(10);
    $pageCases[] = ['name' => "$kind/empty", 'kind' => $kind, 'table' => 'empty_items', 'uri' => 'http://localhost/items?page=1', 'perPage' => 10, 'json' => json($paginator)];
}
// The default per page (15 from the model), a custom page name and an explicit page.
useRequest('http://localhost/items?p=3&page=2');
$pageCases[] = ['name' => 'paginate/pageName', 'kind' => 'paginate', 'table' => 'items', 'uri' => 'http://localhost/items?p=3&page=2', 'perPage' => 0, 'pageName' => 'p', 'json' => json(Item::query()->select(['id', 'title'])->orderBy('id')->paginate(null, ['*'], 'p'))];
useRequest('http://localhost/items?page=2');
$pageCases[] = ['name' => 'paginate/explicitPage', 'kind' => 'paginate', 'table' => 'items', 'uri' => 'http://localhost/items?page=2', 'perPage' => 10, 'page' => 4, 'json' => json(Item::query()->select(['id', 'title'])->orderBy('id')->paginate(10, ['*'], 'page', 4))];
useRequest('http://localhost/items?page=2');
$pageCases[] = ['name' => 'paginate/total', 'kind' => 'paginate', 'table' => 'items', 'uri' => 'http://localhost/items?page=2', 'perPage' => 10, 'total' => 100, 'json' => json(Item::query()->select(['id', 'title'])->orderBy('id')->paginate(10, ['*'], 'page', null, 100))];
$out['pages'] = $pageCases;

// Query strings, appends, fragments, paths and onEachSide on a length-aware and a simple paginator.
$urlCases = [];
$urlScenarios = [
    ['name' => 'withQueryString', 'uri' => 'http://localhost/items?page=2&sort=title&dir=asc', 'ops' => [['withQueryString']]],
    ['name' => 'withQueryStringNested', 'uri' => 'http://localhost/items?page=2&filter%5Bstatus%5D=open&filter%5Btag%5D%5B%5D=a&filter%5Btag%5D%5B%5D=b&tags[]=x&tags[]=y', 'ops' => [['withQueryString']]],
    ['name' => 'withQueryStringMangled', 'uri' => 'http://localhost/items?page=2&user.name=ada&first+name=x&a%20b=c&q=%C3%A9+%2F+%26&empty=&flag', 'ops' => [['withQueryString']]],
    ['name' => 'withQueryStringDuplicate', 'uri' => 'http://localhost/items?sort=a&page=2&sort=b&x[5]=five&x[]=six', 'ops' => [['withQueryString']]],
    ['name' => 'withQueryStringBracket', 'uri' => 'http://localhost/items?page=2&a[b=1&c]=2&d[e]f=3', 'ops' => [['withQueryString']]],
    ['name' => 'appends', 'uri' => 'http://localhost/items?page=2', 'ops' => [['appends', 'sort', 'votes'], ['appends', 'page', '9'], ['appends', 'q', 'a b/c?d&e'], ['appends', 'none', null]]],
    ['name' => 'appendsArray', 'uri' => 'http://localhost/items?page=2', 'ops' => [['appendsArray', ['sort' => 'votes', 'filter' => ['status' => 'open', 'ids' => [1, 2]], 'yes' => true, 'no' => false]]]],
    ['name' => 'appendsOverwrite', 'uri' => 'http://localhost/items?page=2&sort=a', 'ops' => [['withQueryString'], ['appends', 'sort', 'b'], ['appends', 'extra', '1']]],
    ['name' => 'fragment', 'uri' => 'http://localhost/items?page=2', 'ops' => [['fragment', 'results']]],
    ['name' => 'fragmentAndQuery', 'uri' => 'http://localhost/items?page=2&sort=title', 'ops' => [['withQueryString'], ['fragment', 'list']]],
    ['name' => 'withPath', 'uri' => 'http://localhost/items?page=2', 'ops' => [['withPath', '/custom/path/']]],
    ['name' => 'withPathQuery', 'uri' => 'http://localhost/items?page=2', 'ops' => [['withPath', 'http://example.com/list?mode=grid']]],
    ['name' => 'onEachSide1', 'uri' => 'http://localhost/items?page=4', 'ops' => [['onEachSide', 1]]],
    ['name' => 'onEachSide0', 'uri' => 'http://localhost/items?page=6', 'ops' => [['onEachSide', 0]]],
];
foreach ($urlScenarios as $scenario) {
    foreach (['paginate', 'simplePaginate'] as $kind) {
        $request = useRequest($scenario['uri']);
        $paginator = Item::query()->select(['id', 'title'])->orderBy('id')->{$kind}(3);
        foreach ($scenario['ops'] as $op) {
            switch ($op[0]) {
                case 'withQueryString': $paginator->withQueryString(); break;
                case 'appends': $paginator->appends($op[1], $op[2]); break;
                case 'appendsArray': $paginator->appends($op[1]); break;
                case 'fragment': $paginator->fragment($op[1]); break;
                case 'withPath': $paginator->withPath($op[1]); break;
                case 'onEachSide': $paginator->onEachSide($op[1]); break;
            }
        }
        $urlCases[] = ['name' => $scenario['name'] . '/' . $kind, 'kind' => $kind, 'uri' => $scenario['uri'], 'ops' => $scenario['ops'], 'query' => $request->query(), 'json' => json($paginator)];
    }
}
$out['urls'] = $urlCases;

// The page resolver.
$resolved = [];
foreach (['2', '-1', '0', 'abc', '2.5', ' 3', '+4', '0x1A', '1e3', '007', '3 ', '', null] as $value) {
    $request = Request::create('http://localhost/items', 'GET', $value === null ? [] : ['page' => $value]);
    app()->instance('request', $request);
    $resolved[] = ['value' => $value, 'page' => Paginator::resolveCurrentPage('page')];
}
$out['pageResolver'] = $resolved;

// ---------------------------------------------------------------------------------------------------------------
// 2. UrlWindow for many page counts and positions.
// ---------------------------------------------------------------------------------------------------------------
$windows = [];
foreach ([0, 1, 2, 3, 4] as $onEachSide) {
    for ($lastPage = 1; $lastPage <= 30; $lastPage++) {
        for ($page = 1; $page <= $lastPage + 1; $page++) {
            $paginator = new LengthAwarePaginator([], $lastPage * 10, 10, $page, ['path' => '/p']);
            $paginator->onEachSide($onEachSide);
            $window = UrlWindow::make($paginator);
            $pages = fn ($part) => is_array($part) ? array_keys($part) : null;
            $windows[] = [
                'onEachSide' => $onEachSide, 'lastPage' => $lastPage, 'page' => $page,
                'first' => $pages($window['first']), 'slider' => $pages($window['slider']), 'last' => $pages($window['last']),
            ];
        }
    }
}
$out['windows'] = $windows;

// ---------------------------------------------------------------------------------------------------------------
// 3. links() HTML for every ported view.
// ---------------------------------------------------------------------------------------------------------------
$views = ['tailwind', 'simple-tailwind', 'bootstrap-4', 'simple-bootstrap-4', 'bootstrap-5', 'simple-bootstrap-5', 'default', 'simple-default'];
$lengthStates = [
    ['total' => 0, 'perPage' => 10, 'page' => 1],
    ['total' => 7, 'perPage' => 10, 'page' => 1],
    ['total' => 50, 'perPage' => 10, 'page' => 1],
    ['total' => 50, 'perPage' => 10, 'page' => 3],
    ['total' => 50, 'perPage' => 10, 'page' => 5],
    ['total' => 300, 'perPage' => 10, 'page' => 1],
    ['total' => 300, 'perPage' => 10, 'page' => 15],
    ['total' => 300, 'perPage' => 10, 'page' => 27],
    ['total' => 300, 'perPage' => 10, 'page' => 30],
    ['total' => 300, 'perPage' => 10, 'page' => 31],
    ['total' => 300, 'perPage' => 10, 'page' => 9, 'onEachSide' => 1, 'query' => ['sort' => 'a&b', 'q' => '"x"<y>'], 'fragment' => 'top'],
];
$html = [];
foreach ($views as $view) {
    foreach ($lengthStates as $state) {
        $count = max(0, min($state['perPage'], $state['total'] - ($state['page'] - 1) * $state['perPage']));
        $items = range(1, max(1, $count));
        if ($count === 0) {
            $items = [];
        }
        $paginator = new LengthAwarePaginator($items, $state['total'], $state['perPage'], $state['page'], ['path' => 'http://localhost/items']);
        if (isset($state['onEachSide'])) {
            $paginator->onEachSide($state['onEachSide']);
        }
        if (isset($state['query'])) {
            $paginator->appends($state['query']);
        }
        if (isset($state['fragment'])) {
            $paginator->fragment($state['fragment']);
        }
        $html[] = ['view' => $view, 'kind' => 'lengthAware', 'state' => $state, 'items' => count($items), 'html' => $paginator->links('pagination::' . $view)->toHtml()];
    }
}
$simpleStates = [
    ['page' => 1, 'items' => 3, 'perPage' => 10],
    ['page' => 1, 'items' => 11, 'perPage' => 10],
    ['page' => 2, 'items' => 11, 'perPage' => 10],
    ['page' => 3, 'items' => 4, 'perPage' => 10],
    ['page' => 3, 'items' => 0, 'perPage' => 10],
];
foreach ($views as $view) {
    if (!str_starts_with($view, 'simple-')) {
        continue;
    }
    foreach ($simpleStates as $state) {
        $paginator = new Paginator($state['items'] ? range(1, $state['items']) : [], $state['perPage'], $state['page'], ['path' => 'http://localhost/items']);
        $html[] = ['view' => $view, 'kind' => 'simple', 'state' => $state, 'html' => $paginator->links('pagination::' . $view)->toHtml()];
    }
    $cursorStates = [
        ['cursor' => null, 'items' => 3],
        ['cursor' => null, 'items' => 11],
        ['cursor' => ['id' => 10, 'next' => true], 'items' => 11],
        ['cursor' => ['id' => 10, 'next' => true], 'items' => 4],
        ['cursor' => ['id' => 21, 'next' => false], 'items' => 11],
        ['cursor' => ['id' => 11, 'next' => false], 'items' => 10],
    ];
    foreach ($cursorStates as $state) {
        $cursor = $state['cursor'] === null ? null : new Cursor(['id' => $state['cursor']['id']], $state['cursor']['next']);
        $items = array_map(fn ($i) => ['id' => $i], range(1, $state['items']));
        $paginator = new CursorPaginator($items, 10, $cursor, ['path' => 'http://localhost/items', 'parameters' => ['id']]);
        $html[] = ['view' => $view, 'kind' => 'cursor', 'state' => $state, 'html' => $paginator->links('pagination::' . $view)->toHtml()];
    }
}
$out['html'] = $html;

// ---------------------------------------------------------------------------------------------------------------
// 4. Cursors: the encoding, decoding, and cursor pagination over the items.
// ---------------------------------------------------------------------------------------------------------------
$encodings = [];
foreach ([
    [['id' => 15], true],
    [['id' => 15], false],
    [['score' => 3, 'id' => 12], true],
    [['items.id' => 7], true],
    [['created_at' => '2025-01-02 03:04:05', 'id' => 1], true],
    [['title' => 'a/b?c&d=e', 'id' => 2], false],
    [['title' => 'café ☕ 😀', 'id' => 3], true],
    [['price' => 1.5, 'ratio' => 1.0, 'big' => 12345678901234, 'neg' => -3], true],
    [['flag' => true, 'off' => false, 'none' => null], true],
    [['title' => "quote \" back \\ tab \t nl \n ctrl \x01", 'id' => 4], true],
    [['title' => '<script>', 'id' => 5], true],
] as [$parameters, $next]) {
    $cursor = new Cursor($parameters, $next);
    $encodings[] = ['parameters' => $parameters, 'next' => $next, 'encoded' => $cursor->encode()];
}
$out['cursorEncodings'] = $encodings;

$decodings = [];
foreach ([
    'eyJpZCI6MTUsIl9wb2ludHNUb05leHRJdGVtcyI6dHJ1ZX0',
    'eyJpZCI6MTUsIl9wb2ludHNUb05leHRJdGVtcyI6dHJ1ZX0=',
    'eyJpZCI6MTUsIl9wb2ludHNUb05leHRJdGVtcyI6dHJ1ZX0==',
    'not a cursor',
    '',
    'e30',
    'W10',
    'MTIz',
    'eyJpZCI6WzEsMl0sIl9wb2ludHNUb05leHRJdGVtcyI6dHJ1ZX0',
] as $encoded) {
    $level = error_reporting(0);
    try {
        $cursor = Cursor::fromEncoded($encoded);
        $decodings[] = ['encoded' => $encoded, 'null' => $cursor === null, 'array' => $cursor?->toArray()];
    } catch (Throwable $e) {
        $decodings[] = ['encoded' => $encoded, 'error' => get_class($e)];
    } finally {
        error_reporting($level);
    }
}
$out['cursorDecodings'] = $decodings;

$cursorWalks = [];
$orders = [
    'idAsc' => [['id', 'asc']],
    'idDesc' => [['id', 'desc']],
    'scoreDescIdAsc' => [['score', 'desc'], ['id', 'asc']],
    'scoreAscIdDesc' => [['score', 'asc'], ['id', 'desc']],
    'none' => [],
];
foreach ($orders as $name => $orderBy) {
    foreach ([5, 15, 47, 50] as $perPage) {
        $steps = [];
        $cursorString = null;
        $direction = 'next';
        // Forward to the end, then back to the start.
        for ($step = 0; $step < 40; $step++) {
            $uri = 'http://localhost/items' . ($cursorString === null ? '' : '?cursor=' . $cursorString);
            useRequest($uri);
            $query = Item::query()->select(['id', 'title', 'score']);
            foreach ($orderBy as [$column, $dir]) {
                $query->orderBy($column, $dir);
            }
            $paginator = $query->cursorPaginate($perPage);
            $array = $paginator->toArray();
            $steps[] = ['uri' => $uri, 'json' => json($paginator)];
            if ($direction === 'next') {
                if ($array['next_cursor'] === null) {
                    $direction = 'prev';
                    $cursorString = $array['prev_cursor'];
                } else {
                    $cursorString = $array['next_cursor'];
                }
            } else {
                $cursorString = $array['prev_cursor'];
            }
            if ($cursorString === null) {
                break;
            }
        }
        $cursorWalks[] = ['order' => $name, 'orderBy' => $orderBy, 'perPage' => $perPage, 'steps' => $steps];
    }
}
// An empty table and a query string with a fragment.
useRequest('http://localhost/items?sort=x');
$cursorWalks[] = ['order' => 'idAsc', 'orderBy' => [['id', 'asc']], 'perPage' => 5, 'table' => 'empty_items', 'steps' => [['uri' => 'http://localhost/items?sort=x', 'json' => json(DB::table('empty_items')->orderBy('id')->cursorPaginate(5))]]];
useRequest('http://localhost/items?sort=x&page=3');
$cursorWalks[] = ['order' => 'idAsc', 'orderBy' => [['id', 'asc']], 'perPage' => 5, 'withQueryString' => true, 'fragment' => 'f', 'steps' => [['uri' => 'http://localhost/items?sort=x&page=3', 'json' => json(Item::query()->select(['id', 'title', 'score'])->orderBy('id')->cursorPaginate(5)->withQueryString()->fragment('f'))]]];
$out['cursorWalks'] = $cursorWalks;

// ---------------------------------------------------------------------------------------------------------------
// 5. Paginated API resources.
// ---------------------------------------------------------------------------------------------------------------
$resources = [];
foreach (['paginate', 'simplePaginate', 'cursorPaginate'] as $kind) {
    foreach (['collection', 'custom', 'customInfo', 'preserveQuery', 'withQuery', 'additional'] as $variant) {
        $request = useRequest('http://localhost/items?page=2&sort=title');
        $paginator = Item::query()->select(['id', 'title'])->orderBy('id')->{$kind}(5);
        $resource = match ($variant) {
            'collection' => ItemResource::collection($paginator),
            'custom' => new ItemCollection($paginator),
            'customInfo' => new CustomInfoCollection($paginator),
            'preserveQuery' => ItemResource::collection($paginator)->preserveQuery(),
            'withQuery' => ItemResource::collection($paginator)->withQuery(['sort' => 'votes', 'page' => '7']),
            'additional' => ItemResource::collection($paginator)->additional(['meta' => ['extra' => 1], 'status' => 'ok']),
        };
        $response = $resource->toResponse($request);
        $resources[] = ['kind' => $kind, 'variant' => $variant, 'status' => $response->getStatusCode(), 'body' => $response->getContent()];
    }
}
$out['resources'] = $resources;

// ---------------------------------------------------------------------------------------------------------------
// 6. findOrFail, firstOrFail, sole and the 404.
// ---------------------------------------------------------------------------------------------------------------
$notFound = [];
foreach ([
    'findOrFail' => fn () => Item::findOrFail(99),
    'findOrFailString' => fn () => Item::findOrFail('abc'),
    'findOrFailMany' => fn () => Item::findOrFail([1, 98, 99, 98]),
    'firstOrFail' => fn () => Item::where('id', '>', 100)->firstOrFail(),
    'sole' => fn () => Item::where('id', '>', 100)->sole(),
    'soleMany' => fn () => Item::where('id', '<', 3)->sole(),
] as $name => $call) {
    try {
        $call();
        $notFound[] = ['name' => $name, 'exception' => null];
    } catch (Throwable $e) {
        $notFound[] = ['name' => $name, 'exception' => get_class($e), 'message' => $e->getMessage()];
    }
}
$found = Item::findOrFail([1, 2]);
$out['notFound'] = $notFound;
$out['findOrFailManyFound'] = $found->pluck('id')->all();
try {
    Item::findOrFail(99);
} catch (ModelNotFoundException $e) {
    $request = useRequest('http://localhost/items/99', ['HTTP_ACCEPT' => 'application/json']);
    $response = app(ExceptionHandler::class)->render($request, $e);
    $out['notFoundJson'] = ['status' => $response->getStatusCode(), 'body' => $response->getContent()];
}

// ---------------------------------------------------------------------------------------------------------------
// 7. Soft deletes.
// ---------------------------------------------------------------------------------------------------------------
Schema::create('posts', function ($table) {
    $table->increments('id');
    $table->string('title');
    $table->timestamps();
    $table->softDeletes();
});
Carbon::setTestNow('2025-01-02 03:04:05');
for ($i = 1; $i <= 6; $i++) {
    Post::create(['title' => 'Post ' . $i]);
}
Post::observe(RecordingObserver::class);
$rows = fn () => DB::table('posts')->orderBy('id')->get()->map(fn ($r) => (array) $r)->all();
$soft = [];
$step = function (string $name, callable $action) use (&$soft, $rows) {
    global $events;
    $events = [];
    $result = $action();
    $soft[] = ['step' => $name, 'result' => $result, 'events' => $events, 'rows' => $rows()];
};
Carbon::setTestNow('2025-02-03 04:05:06');
$step('delete2', fn () => Post::find(2)->delete());
$step('queries', fn () => [
    'all' => Post::pluck('id')->all(),
    'withTrashed' => Post::withTrashed()->pluck('id')->all(),
    'onlyTrashed' => Post::onlyTrashed()->pluck('id')->all(),
    'withoutTrashed' => Post::withoutTrashed()->pluck('id')->all(),
    'find2' => Post::find(2)?->id,
    'withTrashedFind2Trashed' => Post::withTrashed()->find(2)->trashed(),
    'find1Trashed' => Post::find(1)->trashed(),
    'count' => Post::count(),
    'withTrashedCount' => Post::withTrashed()->count(),
]);
Carbon::setTestNow('2025-03-04 05:06:07');
$step('restore2', fn () => Post::withTrashed()->find(2)->restore());
$step('forceDelete3', fn () => Post::find(3)->forceDelete());
$step('deleteThenForceDelete4', function () {
    Post::find(4)->delete();

    return Post::withTrashed()->find(4)->forceDelete();
});
Carbon::setTestNow('2025-04-05 06:07:08');
$step('bulkDelete', fn () => Post::where('id', '>=', 5)->delete());
$step('bulkRestore', fn () => Post::onlyTrashed()->where('id', 5)->restore());
$step('bulkForceDelete', fn () => Post::withTrashed()->where('id', 6)->forceDelete());
$step('bulkForceDeleteSkipsTrashed', function () {
    Post::find(5)->delete();

    return Post::where('id', 5)->forceDelete();
});
$out['softDeletes'] = $soft;

// ---------------------------------------------------------------------------------------------------------------
// 8. Pruning.
// ---------------------------------------------------------------------------------------------------------------
Schema::create('prunable_posts', function ($table) {
    $table->increments('id');
});
Schema::create('mass_prunable_posts', function ($table) {
    $table->increments('id');
});
$seedPrunable = function () {
    DB::table('prunable_posts')->delete();
    DB::table('mass_prunable_posts')->delete();
    for ($i = 1; $i <= 8; $i++) {
        DB::table('prunable_posts')->insert(['id' => $i]);
        DB::table('mass_prunable_posts')->insert(['id' => $i]);
    }
};
$prune = [];
foreach ([
    'pretend' => ['--model' => [PrunablePost::class, MassPrunablePost::class, EmptyPrunable::class], '--pretend' => true],
    'prune' => ['--model' => [PrunablePost::class, MassPrunablePost::class, EmptyPrunable::class]],
    'chunk' => ['--model' => [PrunablePost::class], '--chunk' => 2],
    'notPrunable' => ['--model' => [Item::class]],
] as $name => $arguments) {
    $seedPrunable();
    $code = Artisan::call('model:prune', $arguments);
    $prune[] = [
        'name' => $name, 'arguments' => $arguments, 'code' => $code, 'output' => Artisan::output(),
        'remaining' => DB::table('prunable_posts')->orderBy('id')->pluck('id')->all(),
        'massRemaining' => DB::table('mass_prunable_posts')->orderBy('id')->pluck('id')->all(),
    ];
}
$out['prune'] = $prune;

// ---------------------------------------------------------------------------------------------------------------
// 9. The concurrency error detector.
// ---------------------------------------------------------------------------------------------------------------
$detector = new ConcurrencyErrorDetector();
$concurrency = [];
foreach ([
    'SQLSTATE[40001]: Serialization failure: 7 ERROR:  could not serialize access due to concurrent update',
    'SQLSTATE[40P01]: Deadlock detected: 7 ERROR:  deadlock detected',
    '40P01: deadlock detected',
    '40001: could not serialize access due to read/write dependencies among transactions',
    "SQLite Error 5: 'database is locked'.",
    "SQLite Error 6: 'database table is locked'.",
    'SQLSTATE[HY000]: General error: 5 database is locked',
    'The database file is locked',
    'A table in the database is locked',
    'Transaction (Process ID 52) was deadlocked on lock resources with another process and has been chosen as the deadlock victim. Rerun the transaction.',
    'SQLSTATE[40001]: Serialization failure: 1213 Deadlock found when trying to get lock; try restarting transaction',
    'SQLSTATE[HY000]: General error: 1205 Lock wait timeout exceeded; try restarting transaction',
    'WSREP detected deadlock/conflict and aborted the transaction. Try restarting the transaction',
    'Record has changed since last read in table \'posts\'',
    'DEADLOCK DETECTED',
    'Deadlock Detected',
    '23505: duplicate key value violates unique constraint "posts_pkey"',
    'SQLSTATE[08006] [7] connection to server failed',
    '',
] as $message) {
    $concurrency[] = ['message' => $message, 'code' => null, 'result' => $detector->causedByConcurrencyError(new RuntimeException($message))];
}
foreach (['40001', '40P01', '23505'] as $code) {
    $e = new PDOException('some error');
    $reflection = new ReflectionProperty(Exception::class, 'code');
    $reflection->setValue($e, $code);
    $concurrency[] = ['message' => 'some error', 'code' => $code, 'result' => $detector->causedByConcurrencyError($e)];
}
$out['concurrency'] = $concurrency;

// ---------------------------------------------------------------------------------------------------------------
// 10. migrate:status (and the outputs around it).
// ---------------------------------------------------------------------------------------------------------------
$migrations = [];
$call = function (string $name, string $command, array $arguments = []) use (&$migrations) {
    $code = Artisan::call($command, $arguments);
    $output = preg_replace('/ \.+ [0-9.]+ ?ms DONE/', ' DONE', Artisan::output());
    $migrations[] = ['name' => $name, 'command' => $command, 'arguments' => $arguments, 'code' => $code, 'output' => $output];
};
$call('statusWithoutTable', 'migrate:status');
$call('install', 'migrate:install');
$call('statusAllPending', 'migrate:status');
$call('statusPendingFlag', 'migrate:status', ['--pending' => true]);
$call('migrateFirst', 'migrate', ['--path' => 'database/migrations/2025_01_01_000000_create_flights_table.php', '--force' => true]);
$call('migrateRest', 'migrate', ['--force' => true]);
$call('migrateNothing', 'migrate', ['--force' => true]);
$call('statusAllRan', 'migrate:status');
$call('statusPendingNone', 'migrate:status', ['--pending' => true]);
$call('rollback', 'migrate:rollback', ['--force' => true]);
$call('statusAfterRollback', 'migrate:status');
$call('statusPendingSome', 'migrate:status', ['--pending' => true]);
$call('statusPendingCode', 'migrate:status', ['--pending' => '1']);
$call('migrateStep', 'migrate', ['--step' => true, '--force' => true]);
$call('statusAfterStep', 'migrate:status');
$call('rollbackStep', 'migrate:rollback', ['--step' => 2, '--force' => true]);
$call('rollbackBatch', 'migrate:rollback', ['--batch' => 1, '--force' => true]);
$call('rollbackNothing', 'migrate:rollback', ['--force' => true]);
$call('migrateAgain', 'migrate', ['--force' => true]);
$call('reset', 'migrate:reset', ['--force' => true]);
$call('resetNothing', 'migrate:reset', ['--force' => true]);
$out['migrations'] = $migrations;

echo json_encode($out, JSON_PRETTY_PRINT | JSON_UNESCAPED_SLASHES | JSON_UNESCAPED_UNICODE | JSON_THROW_ON_ERROR), "\n";
