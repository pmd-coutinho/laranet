<?php

namespace App\Http\Middleware;

use Illuminate\Http\Request;
use Inertia\Middleware;

/**
 * The conformance app's Inertia middleware: the same version, shared prop and root view as LaraNet's
 * M11InertiaMiddleware (tests/LaraNet.Tests/InertiaProtocolM11Tests.cs).
 */
class HandleInertiaRequests extends Middleware
{
    protected $rootView = 'app';

    public function version(Request $request): ?string
    {
        return 'v1';
    }

    public function share(Request $request): array
    {
        return [
            ...parent::share($request),
            'appName' => 'LaraNet',
        ];
    }
}
