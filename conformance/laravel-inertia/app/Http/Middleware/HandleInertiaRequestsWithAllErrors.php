<?php

namespace App\Http\Middleware;

/**
 * The conformance app's middleware with every message per field ($withAllErrors), as LaraNet's M11AllErrorsMiddleware.
 */
class HandleInertiaRequestsWithAllErrors extends HandleInertiaRequests
{
    protected $withAllErrors = true;
}
