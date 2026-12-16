<?php

namespace App\Http\Middleware;

use Illuminate\Http\Request;
use Inertia\Inertia;

/**
 * The conformance app's middleware with a shared once prop (shareOnce), as LaraNet's M11OnceSharingMiddleware.
 */
class HandleInertiaRequestsWithOnce extends HandleInertiaRequests
{
    public function shareOnce(Request $request): array
    {
        return [
            ...parent::shareOnce($request),
            'countries' => Inertia::once(fn () => ['PT', 'UK']),
        ];
    }
}
