# Laravel Reverb reference app (M12)

A Laravel 13 skeleton with Laravel Reverb 1.15.0 and inertia-laravel 3.8.0. It is the reference for LaraNet's
broadcasting conformance. `config/reverb.php` defines the four apps the differential uses. `scripts/` holds the
golden generators. See `../broadcast/README.md` for how to run it. `composer install` restores `vendor/`, and
`run.sh` creates `.env` from `.env.example` when it is missing.
