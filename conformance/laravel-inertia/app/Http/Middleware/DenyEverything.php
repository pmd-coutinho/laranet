<?php

namespace App\Http\Middleware;

use Closure;
use Illuminate\Http\Request;
use Illuminate\Support\Facades\Gate;
use Symfony\Component\HttpFoundation\Response;

/**
 * A policy that denies everyone, run as route middleware before the action (Laravel's `can` middleware), as
 * LaraNet's M11DenyMiddleware. A precognitive request to the route must get the 403, not a validation answer.
 */
class DenyEverything
{
    public function handle(Request $request, Closure $next): Response
    {
        Gate::authorize('never');

        return $next($request);
    }
}
