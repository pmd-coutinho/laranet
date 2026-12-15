<?php

// M11 conformance: the same routes, components and props as LaraNet's M11 test app
// (tests/LaraNet.Tests/InertiaProtocolM11Tests.cs, M11InertiaHost.Routes). The differential test sends the same
// scripted requests to both (conformance/scenarios.json) and diffs status, headers and the page JSON.

use App\Http\Middleware\DenyEverything;
use App\Http\Middleware\HandleInertiaRequests;
use App\Http\Middleware\HandleInertiaRequestsWithAllErrors;
use App\Http\Middleware\HandleInertiaRequestsWithOnce;
use App\Http\Requests\SignupRequest;
use Illuminate\Auth\AuthenticationException;
use Illuminate\Foundation\Http\Middleware\HandlePrecognitiveRequests;
use Illuminate\Http\Request;
use Illuminate\Support\Carbon;
use Illuminate\Support\Facades\Route;
use Inertia\Inertia;
use Inertia\ScrollMetadata;

Route::get('/m11/login', fn () => response('login', 200, ['Content-Type' => 'text/plain']))->name('login');

// Outside the Inertia middleware: a 302 here is converted only by the global EnsureGetOnRedirect (PUT, PATCH, DELETE).
Route::match(['PUT', 'QUERY'], '/m11/plain-redirect', fn () => redirect('/m11/basic'));

Route::middleware(HandleInertiaRequestsWithOnce::class)->group(function () {
    Route::get('/m11/shared-once', fn () => Inertia::render('SharedOnce', ['plain' => 1]));
});

Route::middleware(HandleInertiaRequestsWithAllErrors::class)->group(function () {
    Route::get('/m11/all-errors/status', fn () => Inertia::render('Status'));
    Route::put('/m11/all-errors/form', function (SignupRequest $request) {
        return redirect('/m11/basic');
    });
});

Route::middleware(HandleInertiaRequests::class)->group(function () {
    Route::get('/m11/basic', fn () => Inertia::render('Basic', [
        'title' => '</script><script>alert(1)</script>',
        'path' => 'a/b',
    ]));
    Route::get('/m11/view-data', fn () => Inertia::render('Basic')->withViewData(['title' => 'From view data']));
    Route::get('/m11/partial', fn () => Inertia::render('Partial', [
        'a' => 'A',
        'b' => fn () => 'B',
        'nested' => ['x' => 1, 'y' => 2],
        'always' => Inertia::always('kept'),
        'optional' => Inertia::optional(fn () => 'O'),
    ]));
    Route::get('/m11/deferred', fn () => Inertia::render('Deferred', [
        'plain' => 1,
        'd1' => Inertia::defer(fn () => 'one'),
        'd2' => Inertia::defer(fn () => 'two', 'sidebar'),
        'd3' => Inertia::defer(fn () => throw new RuntimeException('boom'), rescue: true),
    ]));
    Route::get('/m11/merge', fn () => Inertia::render('Merge', [
        'm' => Inertia::merge([['id' => 1, 'name' => 'a']])->matchOn('id'),
        'p' => Inertia::merge([1, 2])->prepend(),
        'dm' => Inertia::deepMerge(['k' => 1]),
    ]));
    Route::get('/m11/once', function () {
        Carbon::setTestNow(Carbon::parse('2026-12-15 12:00:00', 'UTC'));

        return Inertia::render('Once', [
            'plans' => Inertia::once(fn () => [1, 2, 3]),
            'rates' => Inertia::once(fn () => 42)->until(now()->addHour()),
            'shared' => Inertia::once(fn () => 7)->as('shared-key'),
        ]);
    });
    Route::get('/m11/scroll', function (Request $request) {
        $page = (int) $request->query('page', 2);

        return Inertia::render('Scroll', [
            'items' => Inertia::scroll(
                ['data' => [['id' => $page, 'name' => 'item '.$page]]],
                metadata: new ScrollMetadata('page', $page > 1 ? $page - 1 : null, $page < 3 ? $page + 1 : null, $page),
            ),
        ]);
    });
    Route::get('/m11/history', function () {
        Inertia::encryptHistory();

        return Inertia::render('History');
    });
    Route::post('/m11/clear-history', function () {
        Inertia::clearHistory();

        return redirect('/m11/basic');
    });
    Route::post('/m11/preserve-fragment', fn () => redirect('/m11/basic')->preserveFragment());
    Route::post('/m11/flash', function () {
        Inertia::flash('status', 'Flashed.');

        return redirect('/m11/basic');
    });
    Route::match(['PUT', 'PATCH', 'DELETE', 'POST'], '/m11/redirect', fn () => redirect('/m11/basic'));
    Route::get('/m11/fragment', fn () => redirect('/m11/basic#section'));
    Route::get('/m11/empty', fn () => response('', 200));
    Route::get('/m11/location', fn () => Inertia::location('https://example.com/away'));
    Route::get('/m11/forbidden', fn () => abort(403, 'Not yours.'));
    Route::get('/m11/teapot', fn () => abort(418, 'Short and stout.'));
    Route::get('/m11/unauthenticated', fn () => throw new AuthenticationException('Unauthenticated.'));
    Route::get('/m11/status', fn () => Inertia::render('Status'));
    Route::put('/m11/form', function (SignupRequest $request) {
        Inertia::flash('status', "Saved {$request->validated('name')}.");

        return redirect('/m11/basic');
    });
    Route::post('/m11/precognitive', function (SignupRequest $request) {
        return response('stored', 200, ['Content-Type' => 'text/plain']);
    })->middleware(HandlePrecognitiveRequests::class);
    Route::get('/m11/precognitive-page', fn () => Inertia::render('Status'))->middleware(HandlePrecognitiveRequests::class);
    Route::post('/m11/precognitive-denied', function (SignupRequest $request) {
        return response('stored', 200, ['Content-Type' => 'text/plain']);
    })->middleware([HandlePrecognitiveRequests::class, DenyEverything::class]);

    // An Inertia page rendered with an error status, the documented pattern for error pages from an action.
    foreach ([403, 404, 419, 422] as $code) {
        Route::get("/m11/render-{$code}", fn (Request $request) => Inertia::render('Missing', ['slug' => 'abc'])
            ->toResponse($request)
            ->setStatusCode($code));
    }
    Route::match(['QUERY'], '/m11/redirect', fn () => redirect('/m11/basic'));
    Route::get('/m11/big-integers', fn () => Inertia::render('Big', [
        'big' => 9007199254740993,
        'small' => 42,
        'list' => [1, 9223372036854775807],
    ])->preserveBigIntegers());
    Route::get('/m11/dots', fn () => Inertia::render('Dots', [
        'auth.user' => ['name' => 'Ada'],
        'auth.role' => 'admin',
        'plain' => 1,
    ]));
    Route::get('/m11/shared-once-inline', function () {
        Inertia::share('flags', Inertia::once(fn () => ['beta' => true]));

        return Inertia::render('SharedOnce', ['plain' => 1]);
    });
});
