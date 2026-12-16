<?php

namespace App\Providers;

use Illuminate\Support\Facades\Gate;
use Illuminate\Support\ServiceProvider;
use Inertia\ExceptionResponse;
use Inertia\Inertia;

class AppServiceProvider extends ServiceProvider
{
    /**
     * Register any application services.
     */
    public function register(): void
    {
        //
    }

    /**
     * Bootstrap any application services.
     */
    public function boot(): void
    {
        // M11 conformance: a policy that denies everyone, guests included (DenyEverything middleware).
        Gate::define('never', fn ($user = null) => false);

        // M11 conformance: 403, 404 and 503 are the Inertia 'Error' page with the shared props, as
        // AddInertiaErrorPages does in LaraNet's test app (the Inertia docs' production error handling).
        Inertia::handleExceptionsUsing(function (ExceptionResponse $response) {
            if (in_array($response->statusCode(), [403, 404, 503], true)) {
                return $response->render('Error', [
                    'status' => $response->statusCode(),
                    'message' => $response->exception->getMessage(),
                ])->withSharedData();
            }
        });
    }
}
