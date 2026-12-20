# LaraNet.Telescope

Local debugging assistant for LaraNet, mirroring Laravel Telescope (`v5.29.0`):

- 18 watchers (requests, commands, schedule, jobs, batches, exceptions, logs, dumps, queries, models, events, mail, notifications, gates, cache, Redis, views, HTTP client requests)
- Bounded off-request-path recording with secret scrubbing before storage
- Off by default in production (`APP_ENV=production`), gated behind `viewTelescope` (local-only default)
- Embedded Inertia v3 + Vue 3 dashboard served from package resources with zero CDN dependencies
- Artisan commands: `telescope:install`, `telescope:publish`, `telescope:prune`, `telescope:clear`, `telescope:pause`, `telescope:resume`, `telescope:list`, `telescope:show`
