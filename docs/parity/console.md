# M22 · Artisan, configuration and task scheduling: parity with Laravel 12

This table maps the following Laravel 12 pieces to their LaraNet equivalents, or says why one is left out:

- `.env` loading (`vlucas/phpdotenv`) and `env()` (`Illuminate\Support\Env`).
- The config repository (`Illuminate\Config\Repository`), `config:cache`, `config:clear`, `config:show` and `App::environment()`.
- The console: `Illuminate\Console\Command` and its input, output, question and progress helpers, the components (`Illuminate\Console\View\Components`), `Artisan::call` and the built-in commands.
- The commands that existed before M22 and now run under the console (`migrate*`, `db:seed`, `queue:*`, `cache:*`, `storage:link`).
- The `make:*` generators and `stub:publish`.
- The scheduler (`Illuminate\Console\Scheduling`) and its commands.

The Laravel source compared is `laravel/framework` v12.77.0, with `vlucas/phpdotenv` 5.8.1, `dragonmantank/cron-expression` 3.6.1, `symfony/console` 7.4.27 and `nesbot/carbon` 3.15.2. The recorded answers are in [conformance/m22-laravel](../../conformance/m22-laravel). The decision record is [2026-12-17-m22-console.md](../decisions/2026-12-17-m22-console.md).

Status words:

- **Same** behaves as Laravel's. The test named in the row proves it.
- **Different** exists but differs as described; the difference is in [documented differences](#documented-differences) or in the row.
- **Extension** is a LaraNet addition that Laravel 12 does not have.
- **Left out** does not exist; the reason is given.

Test names are `Class.Method`, all in `tests/LaraNet.Tests/Console/` unless another path is given. "Recorded" means the test compares LaraNet's answer with Laravel's recorded answer for the cases listed.

---

## `.env` and `env()`

| Laravel | LaraNet | Status | Test |
|---|---|---|---|
| `.env` loading at startup | Off unless the application calls `WithEnvironmentFile()` | Different | Laravel always loads `.env`. Loading it by default would make an existing LaraNet application with a `.env` it never read (for example a docker-compose file) fail to start on upgrade (decision 3). `ReviewRegressionM22Tests.A_docker_compose_env_file_does_not_stop_an_existing_application`, `ReviewAdditionsM22Tests.The_env_file_loads_when_the_application_asks_for_it`. Every row below assumes `WithEnvironmentFile()` |
| `.env` syntax: names, `=` spacing, single and double quotes, escapes in double quotes, `${VAR}` interpolation (earlier lines and the real environment, nested, chained), multiline quoted values, comments, `export`, empty values, duplicates, BOM, CRLF, Unicode, dotted names | `DotEnvParser`, `DotEnvLoader` | Same | `ConsoleConformanceM22Tests.Dotenv_files_load_as_phpdotenv_loads_them` (28 recorded files) |
| phpdotenv's errors (unterminated quote, unexpected whitespace, leading `=`, invalid name, unexpected escape, text after a single-quoted value) and their messages | `DotEnvParseException` | Same | `ConsoleConformanceM22Tests.Dotenv_files_load_as_phpdotenv_loads_them` |
| Immutable loading: a variable already set (the real environment) wins | `Env.LoadFile(path, store)` | Same | `ConsoleConformanceM22Tests.Dotenv_files_load_as_phpdotenv_loads_them` (`real_env_wins`), `ApplicationConsoleM22Tests.The_env_file_feeds_the_configuration_and_real_variables_win` |
| `.env.{--env}`, else `.env.{APP_ENV}`, else `.env` (`checkForSpecificEnvironmentFile`) | `ConfigurationBootstrapper.EnvironmentFile` | Same | `ApplicationConsoleM22Tests.App_env_and_the_env_option_pick_the_environment_file` |
| "The environment file is invalid!" and exit code 1 | Startup throws; `Build(args)` keeps the error, and every command prints it and exits 1 | Same | `ApplicationConsoleM22Tests.An_invalid_env_file_fails_startup_with_Laravels_message` |
| `env($key, $default)` with `true`/`(true)`/`false`/`empty`/`null` conversions and quote stripping; a closure default | `Env.Get(key, default)`, `Env.Get(key, Func<object?>)`, `Env.Convert` | Same | `ConsoleConformanceM22Tests.Env_converts_values_as_Laravel_does` |
| `Env::getOrFail($key)` and its message | `Env.GetOrFail(key)` | Same | `ConsoleConformanceM22Tests.Env_converts_values_as_Laravel_does` |
| `Env::writeVariable`, `writeVariables` (used by `key:generate`): replace a line, append a missing one, keep comments and other lines, the error for a missing file | `Env.WriteVariable`, `Env.WriteVariables` | Same | `ConsoleConformanceM22Tests.Env_write_variables_edits_the_file_as_Laravel_does` (10 recorded cases), `ArtisanConformanceM22Tests.Key_generate_writes_the_env_file_as_Laravel_does` |
| `Env::enablePutenv`, `disablePutenv`, `getRepository` | `IEnvironmentStore` (`ProcessEnvironmentStore`, `InMemoryEnvironmentStore`), `Env.SetGlobalStore`, `Env.UseStore` | Different | One store abstraction instead of phpdotenv's adapters; tests use an in-memory store so they never change the process |
| — | `Env.String`, `Env.Bool`, `Env.Int` typed reads | Extension | `ConsoleConformanceM22Tests.Env_converts_values_as_Laravel_does` |

## Configuration (`config()`, `Config`)

| Laravel (`Illuminate\Config\Repository`) | LaraNet (`ConfigRepository`) | Status | Test |
|---|---|---|---|
| `get($key, $default)` with dot notation, a null nested value, a top-level null giving the default, list indexes (`app.providers.1`), a literal dotted key | `Get(key)`, `Get(key, default)` | Same | `ConsoleConformanceM22Tests.Config_repository_matches_Laravels` (31 recorded operations) |
| `has`, `getMany` | `Has`, `GetMany` | Same | `ConsoleConformanceM22Tests.Config_repository_matches_Laravels` |
| `string`, `integer`, `float`, `boolean`, `array` and their type-error messages | `String`, `Integer`, `Float`, `Boolean`, `Array` (plus `List`, `Tree`) | Same | `ConsoleConformanceM22Tests.Config_repository_matches_Laravels` |
| `set` (single, many, over a scalar), `prepend`, `push` | `Set`, `Prepend`, `Push` | Same | `ConsoleConformanceM22Tests.Config_repository_matches_Laravels` |
| `all` | `All()` (a deep copy) | Same | `ConsoleConformanceM22Tests.Config_repository_matches_Laravels` (the recorded `all` after every other operation), `ApplicationConsoleM22Tests.Config_cache_wins_over_the_env_file_until_it_is_cleared` |
| `ArrayAccess`, `macro` | — | Left out | Use `Get`/`Set`; C# extension methods |
| `config/*.php` files | `IConfigFile` classes (registered by the generator when their own base list names `IConfigFile`), `WithConfigFile(name, define)`, and `config/*.json` (the file name is the key; `{"$env": "NAME", "default": ...}` where Laravel calls `env()`; merged over the classes, under options set in code) | Different | C# classes return a `ConfigTree` built from `Env`; JSON files are loaded with size, name and symbolic-link limits and refuse invalid JSON at startup ([decision](../decisions/2026-12-22-config-json.md)). `JsonConfigFilesTests`, `CommandGeneratorM22Tests.A_command_and_a_config_file_are_registered_at_build_time`, `CommandGeneratorM22Tests.A_config_file_is_found_from_its_own_base_list_only`, `ApplicationConsoleM22Tests.The_env_file_feeds_the_configuration_and_real_variables_win` |
| Framework config merged under the app's (`LoadConfiguration`, mergeable options one level deeper) | `ConfigurationBootstrapper.Load` with `FrameworkConfig.Defaults()` (`app`) | Same | `ApplicationConsoleM22Tests.About_reports_the_environment_and_cache_state` (defaults with an app value); only `app` has framework defaults so far |
| Reading config on the hot path | `Get` and the typed readers allocate nothing | Extension | `ConfigAllocationM22Tests.Typed_and_untyped_reads_do_not_allocate` |
| `config:cache` (`bootstrap/cache/config.php`) | `bootstrap/cache/config.json` with a format, a version and a SHA-256 of the items | Different | Decision 5. `ApplicationConsoleM22Tests.Config_cache_wins_over_the_env_file_until_it_is_cleared`, `ApplicationConsoleM22Tests.A_corrupted_cache_is_refused`, `ApplicationConsoleM22Tests.The_cache_keeps_every_value_type` |
| The cache wins; `.env` is not loaded, so `env()` sees only real variables | Same | Same | `ApplicationConsoleM22Tests.Config_cache_wins_over_the_env_file_until_it_is_cleared` |
| "Your configuration files are not serializable." | Same message for closures, objects and non-finite floats | Same | `ApplicationConsoleM22Tests.The_cache_keeps_every_value_type` |
| `config:clear` | `config:clear` | Same | `ApplicationConsoleM22Tests.Config_cache_wins_over_the_env_file_until_it_is_cleared` |
| `config:show {config}` (a file or a key, `⇁` between nested keys, an unknown key's error) | `config:show` | Same | `ApplicationConsoleM22Tests.Config_show_prints_a_file_or_a_key` |
| `config:publish` | — | Left out | There are no framework config files to copy; the defaults live in `FrameworkConfig` |
| `App::environment()`, `environment('local', 'staging')`, `environment('prod*')` | `Application.Environment.Name`, `.Is(...)` (`ApplicationEnvironment`, injectable); the `APP_KEY` check uses the same environment | Same | `ApplicationConsoleM22Tests.App_env_and_the_env_option_pick_the_environment_file`, `ReviewRegressionM22Tests.The_key_check_uses_the_applications_environment` |
| `App::isLocal()`, `isProduction()`, `runningUnitTests()` | `IsLocal()`, `IsProduction()`, `RunningUnitTests()` | Same | `ApplicationConsoleM22Tests.App_env_and_the_env_option_pick_the_environment_file` |
| `--env=` global option | `--env` (picks the file and the environment) | Same | `ApplicationConsoleM22Tests.App_env_and_the_env_option_pick_the_environment_file` |

## Console: commands, input and `Artisan`

| Laravel | LaraNet | Status | Test |
|---|---|---|---|
| `protected $signature` (arguments, optional, defaults, arrays, options with values, shortcuts, descriptions, negatable options) | `[Signature("...")]` on a `Command`, parsed by the generator | Same | `ConsoleConformanceM22Tests.Signatures_parse_as_Laravels_parser_does` (37 recorded signatures, errors included) |
| `$description`, `$help`, `$hidden`, `$aliases` | `Description`, `Help`, `Hidden`, `Aliases` on the attribute | Same | `CommandGeneratorM22Tests.The_generated_registration_runs_with_injected_services` |
| Signature errors at runtime | LN340–LN345 at build time, with Laravel's messages | Different | Decision 2. `CommandGeneratorM22Tests.Invalid_commands_are_reported_at_build_time`, `CommandGeneratorM22Tests.Two_commands_with_one_name_are_reported`, `CommandGeneratorM22Tests.A_nested_command_is_checked_against_its_own_signature` |
| A repeated identical option (`{--a} {--a}`) is one option, as Symfony's `InputDefinition` keeps it | `SignatureParser` | Same | `ReviewRegressionM22Tests.A_repeated_identical_option_is_one_option` |
| Command discovery (`app/Console/Commands`) and `handle()` injection | Generated registration; constructor injection from DI | Different | No reflection or folder scan. `CommandGeneratorM22Tests.The_generated_registration_runs_with_injected_services` |
| `Artisan::command('name {arg}', fn)` | `WithCommand(signature, handler, description)` | Same | `ApplicationConsoleM22Tests.List_and_help_describe_the_registered_commands` |
| Argv parsing (`ArgvInput`): `--opt=value`, `--opt value`, `-o value`, bundled short flags, `--`, arrays, negation, errors | `CommandInput.Parse` | Same | `ConsoleConformanceM22Tests.Input_parses_as_Symfonys_ArgvInput_does` (31 recorded command lines) |
| `argument`, `arguments`, `option`, `options`, `hasArgument`, `hasOption` | `Argument`, `ArgumentValues`, `Arguments()`, `Option`, `OptionValues`, `Flag`, `Options()`, `HasArgument`, `HasOption`, `OptionGiven` | Same | `ConsoleConformanceM22Tests.Input_parses_as_Symfonys_ArgvInput_does` |
| `Artisan::call($command, $parameters)`, `Artisan::output()` | `Artisan.CallAsync`, `Call`, `Output()` | Same | `CommandGeneratorM22Tests.The_generated_registration_runs_with_injected_services`, `ApplicationConsoleM22Tests.List_and_help_describe_the_registered_commands` |
| `$this->call`, `$this->callSilently` | `CallAsync`, `CallSilentlyAsync` | Same | `MakeCommandsM22Tests.Existing_reserved_and_test_options_behave_as_in_Laravel` (`--test` calls `make:test`), `ApplicationConsoleM22Tests.Config_cache_wins_over_the_env_file_until_it_is_cleared` (`config:cache` calls `config:clear`) |
| `Artisan::queue` | — | Left out | Dispatch a job that calls `Artisan.CallAsync` |
| `list`, `help`, `--help`, an unknown command's "Did you mean" | `list`, `help` | Same | `ApplicationConsoleM22Tests.List_and_help_describe_the_registered_commands` |
| `--version` ("Laravel Framework 12.x"); `--version`/`-V` anywhere before `--`, even after a command name, prints the version and runs nothing | `--version` ("LaraNet" and the version), read as Symfony's `hasParameterOption` | Different (the text only) | `ApplicationConsoleM22Tests.List_and_help_describe_the_registered_commands`, `RecheckRegressionM22Tests.Version_after_a_command_prints_the_version_and_runs_nothing` |
| Global options `-q`, `-v`/`-vv`/`-vvv`, `--ansi`/`--no-ansi`, `-n` | Same | Same | `ConsoleConformanceM22Tests.With_progress_bar_and_the_classic_writers_match_Laravel` (quiet), `SchedulerConformanceM22Tests.Schedule_list_matches_Laravel_in_every_mode` (`-v`), `ApplicationConsoleM22Tests.List_and_help_describe_the_registered_commands` (`--ansi`, `--no-ansi`), `SchedulerRunM22Tests.Schedule_test_runs_one_task_by_name_or_choice` (questions without `-n`) |
| The console kernel reports and renders an exception, exit code 1 | `Artisan.RunAsync` logs it, renders Symfony's box, returns 1; an `OperationCanceledException` is a cancellation only when the run's own token was cancelled | Same | `ConsoleServicesM22Tests.Cache_clear_and_forget_use_the_cache_manager` (unknown store), `ReviewAdditionsM22Tests.A_command_that_throws_OperationCanceledException_on_its_own_fails_with_exit_1`; Collision's code frame is left out |
| Commands run only when the startup checks pass, as the web host does (the framework's own `list`, `help`, `about`, `env`, `route:list`, `key:generate`, `config:clear`, `down`, `up`, `stub:publish` and `make:*` generators, and `--help`/`--version` before `--`, still run, to inspect or repair the application) | `Application.RunConsoleAsync` | Different | Laravel has no startup checks. `ReviewRegressionM22Tests.Schedule_run_does_not_run_when_the_startup_checks_fail`, `ReviewAdditionsM22Tests.Only_the_commands_that_inspect_a_broken_application_run_despite_failed_checks`, `RecheckRegressionM22Tests.The_allow_list_reads_the_command_line_as_Artisan_does`, `RecheckRegressionM22Tests.Only_the_frameworks_generators_skip_the_startup_checks`, `RecheckRegressionM22Tests.An_application_command_that_replaces_a_framework_one_is_checked` |
| Signals (`trap`), isolatable commands (`Isolatable`), `PromptsForMissingInput`, Laravel Prompts | — | Left out | Not in M22's scope; cancellation reaches the command through `CancellationToken` |

## Console output

| Laravel | LaraNet (`Command`) | Status | Test |
|---|---|---|---|
| `info`, `line`, `comment`, `question`, `error`, `warn`, `alert`, `newLine`, verbosity, quiet | `Info`, `Line`, `Comment`, `Question`, `Error`, `Warn`, `Alert`, `NewLine` | Same | `ConsoleConformanceM22Tests.With_progress_bar_and_the_classic_writers_match_Laravel` (9 recorded writers) |
| `table($headers, $rows, $style)`: default, compact, borderless, box, box-double, symfony-style-guide; multibyte, multiline, ragged rows, nulls and booleans, no rows, no headers | `Table(headers, rows, style)` | Same | `ConsoleConformanceM22Tests.Tables_render_as_Symfony_renders_them` (13 recorded tables) |
| `withProgressBar`, `createProgressBar` (`start`, `advance`, `finish`, known and unknown maximum, redraw throttling) | `WithProgressBar`, `CreateProgressBar` | Same | `ConsoleConformanceM22Tests.Progress_bars_draw_as_Symfony_draws_them`, `ConsoleConformanceM22Tests.With_progress_bar_and_the_classic_writers_match_Laravel` |
| `components->info`, `error`, `warn`, `alert`, `twoColumnDetail`, `bulletList`, `success`, `task` (spacing, the `DONE`/`FAIL` result, run time) | `Components.Info`, `Error`, `Warn`, `Alert`, `TwoColumnDetail`, `BulletList`, `Success`, `TaskAsync` | Same | `ConsoleConformanceM22Tests.Components_render_as_Laravels_do` (10 recorded components) |
| `components->ask`, `confirm`, `choice`, `secret`, `anticipate` | — | Left out | The classic question helpers below cover them |
| `ask` (default, validator, attempts), `confirm`, `choice` (index or value, default, attempts, errors) | `Ask`, `Confirm`, `Choice` | Same | `ConsoleConformanceM22Tests.Questions_ask_and_validate_as_SymfonyStyle_does` (27 recorded questions) |
| `secret` (no echo; null when not interactive) | `Secret` | Same | `QuestionsM22Tests.Secret_reads_a_line_without_echoing_it_and_is_null_when_not_interactive` |
| `anticipate` | `Anticipate` | Different | Reads a line with the default but offers no tab completion. `QuestionsM22Tests.Anticipate_reads_an_answer_or_gives_the_default` |
| `choice(..., multiple: true)` | `Choices` | Same | `QuestionsM22Tests.Choices_accepts_several_indexes_or_values` |
| `ConfirmableTrait` (`confirmToProceed` in production, `--force`), on every command that uses it in Laravel and exists here: `migrate`, `migrate:fresh`, `migrate:rollback`, `db:seed`, `key:generate`, `queue:clear` | `FrameworkCommands.ConfirmToProceed` | Same | `DatabaseConsoleM22Tests.Production_asks_for_confirmation_unless_forced`, `ReviewAdditionsM22Tests.Key_generate_asks_first_in_production`, `ConsoleServicesM22Tests.Queue_clear_asks_first_in_production` |

## Built-in commands

| Laravel | LaraNet | Status | Test |
|---|---|---|---|
| `about` (`--only`, `--json`) | `about` | Different | Shows "LaraNet Version" and ".NET Version" instead of the Laravel, PHP and Composer versions. `ApplicationConsoleM22Tests.About_reports_the_environment_and_cache_state` |
| `env` | `env` | Same | `ApplicationConsoleM22Tests.App_env_and_the_env_option_pick_the_environment_file` |
| `key:generate` (`--show`, `--force`, the `.env` rewrite, no `APP_KEY` line, the production confirmation) | `key:generate` | Same | `ArtisanConformanceM22Tests.Key_generate_writes_the_env_file_as_Laravel_does`, `ReviewAdditionsM22Tests.Key_generate_asks_first_in_production`, `RecheckRegressionM22Tests.Key_generate_replaces_an_existing_key_line_and_asks_first_in_production` |
| — | Without `WithEnvironmentFile()`, `key:generate` writes nothing: it prints a key, says to set `APP_KEY` in the environment, and exits 1 | Different | Laravel always loads `.env`. `RecheckRegressionM22Tests.Key_generate_leaves_an_env_file_the_application_does_not_load_untouched` |
| `down` (`--redirect`, `--retry` seconds or date, `--refresh`, `--secret`, `--with-secret`, `--status`), the `down` file, "options updated" | `down` | Same | `ArtisanConformanceM22Tests.Down_and_up_match_Laravel_in_output_file_and_responses`, `ReviewRegressionM22Tests.Down_takes_an_application_down_without_further_setup` |
| `down --redirect=/\host` (Laravel sends it, and browsers read it as `//host`) | Refused, and a stored one is served as `/` | Different | `ReviewRegressionM22Tests.A_protocol_relative_redirect_is_refused` |
| — | `down` warns when the application was built with `WithoutMaintenanceMode()`, because requests are still served | Extension | `ReviewAdditionsM22Tests.Without_maintenance_mode_down_says_requests_are_still_served` |
| `down --render` | `down --render` with an `IMaintenancePageRenderer` | Different | No Blade views to pre-render |
| `up` | `up` | Same | `ArtisanConformanceM22Tests.Down_and_up_match_Laravel_in_output_file_and_responses` |
| `PreventRequestsDuringMaintenance` (503, `Retry-After`, `Refresh`, redirect, the secret route and bypass cookie, `$except`), in the global middleware by default | Registered by default; `WithMaintenanceMode(o => o.Except...)` configures it, `WithoutMaintenanceMode()` leaves it out | Same | `ReviewRegressionM22Tests.Down_takes_an_application_down_without_further_setup`, `ArtisanConformanceM22Tests.Down_and_up_match_Laravel_in_output_file_and_responses`, `MaintenanceHostsM22Tests.Down_blocks_requests_except_allowed_paths_and_the_bypass_on_both_hosts` (raw Kestrel and the ASP.NET Core adapter) |
| `APP_MAINTENANCE_DRIVER=cache`, `APP_MAINTENANCE_STORE` | `CacheMaintenanceMode` | Same | `MaintenanceHostsM22Tests.The_cache_driver_keeps_the_state_in_the_cache_store` |
| `route:list` (layout, `--method`, `--name`, `--path`, `--except-path`, `--domain`, `--action`, `--middleware`, `--except-vendor`, `--only-vendor`, `--sort`, `--reverse`, `--json`, `-v`) | `route:list` | Same | `ArtisanConformanceM22Tests.Route_list_filters_sorts_and_lays_out_as_Laravel_does` (12 recorded runs), `ArtisanConformanceM22Tests.Route_list_lists_the_applications_routes` |
| — | `--routes` | Different | A deprecated alias of `route:list -vv`, which prints LaraNet's detailed listing (services, lifetimes, binders) instead of Laravel's table. It prints a deprecation line on standard error, then exactly what `route:list -vv` prints, failed startup checks included. `ArtisanConformanceM22Tests.Route_list_very_verbose_prints_the_detailed_listing_that_routes_aliases`, `RoutesFlagDeprecationM22Tests.The_routes_flag_says_it_is_deprecated_and_prints_what_route_list_very_verbose_prints`, `ReviewRegressionM22Tests.Route_list_very_verbose_reports_failed_checks_as_the_routes_flag_does` |
| `cache:clear {store?} {--tags=}`, `cache:forget {key} {store?}` | Same | Same | `ConsoleServicesM22Tests.Cache_clear_and_forget_use_the_cache_manager` |
| `queue:work`, `queue:failed`, `queue:retry`, `queue:forget`, `queue:flush`, `queue:prune-failed`, `queue:prune-batches`, `queue:retry-batch`, `queue:restart`, `queue:clear`, `queue:pause`, `queue:resume` | Same signatures; M16's implementations | Same | `ConsoleServicesM22Tests.Queue_commands_keep_their_behaviour_under_the_console`; the behaviour tests are M16's (`tests/LaraNet.Tests/Queue/`) |
| `queue:work` pauses while the application is down; `--force` works anyway | The worker reads `IMaintenanceMode` | Same | `ConsoleServicesM22Tests.The_worker_takes_no_job_while_the_application_is_down_unless_forced` |
| `storage:link` (`--relative`, `--force`), `storage:unlink` | Registered by `AddStorage` | Same | `ConsoleServicesM22Tests.Storage_link_and_unlink_run_from_the_applications_console` |
| `migrate` (`--force`, `--seed`, `--seeder`, `--step`), `migrate:status` (`--pending`), `db:seed` (`{class?}`, `--class`, `--force`) | `AddMigrationCommands<TContext>()`, `AddSeeder<T>()` | Same | `DatabaseConsoleM22Tests.Migrate_status_rollback_fresh_and_seed` |
| `migrate:fresh` | Migrates down to the empty database, then up | Different | Laravel drops every table; EF can only undo its migrations. `DatabaseConsoleM22Tests.Migrate_status_rollback_fresh_and_seed` |
| `migrate:rollback` (`--step`, batches) | Rolls back one migration, or `--step` migrations | Different | EF has no batches. `DatabaseConsoleM22Tests.Migrate_status_rollback_fresh_and_seed` |
| `migrate:install`, `migrate:refresh`, `migrate:reset`, `db:wipe`, `db:show`, `db:table`, `db:monitor`, `make:migration` | — | Left out | M23 (database developer experience); `dotnet ef` covers creating migrations |
| `optimize`, `optimize:clear`, `event:*`, `view:*`, `schedule:*` `--env` variants, `serve`, `tinker`, `vendor:publish`, `package:discover`, `lang:publish`, `install:*` | — | Left out | No PHP opcode, view or package caches to manage; `dotnet run` and `dotnet watch` serve |

## `make:*` and `stub:publish`

| Laravel | LaraNet | Status | Test |
|---|---|---|---|
| `make:controller` (plain, `--resource`, `--api`, `--invokable`, `--force`, `--test`) | C# under `App/Http/Controllers` | Different | C# from stubs, in the project's root namespace plus the folder. `MakeCommandsM22Tests.Every_generator_writes_a_class_that_compiles` |
| `make:request`, `make:job` (`--sync`), `make:mail`, `make:notification`, `make:policy` (`--model`), `make:test` (`--unit`) | Same folders as Laravel's `app/...` and `tests/...`, as C# | Different | `MakeCommandsM22Tests.Every_generator_writes_a_class_that_compiles` (every stub compiles with Roslyn) |
| "… already exists.", "… created successfully.", reserved names | Same messages; C# keywords are reserved; a non-identifier is refused with its own message | Different | `MakeCommandsM22Tests.Existing_reserved_and_test_options_behave_as_in_Laravel` |
| `stub:publish` (`--existing`, `--force`), custom stubs in `stubs/` | Same | Same | `MakeCommandsM22Tests.Published_stubs_replace_the_frameworks` |
| `make:model`, `make:migration`, `make:seeder`, `make:factory`, `make:middleware`, `make:command`, `make:event`, `make:listener`, `make:resource`, `make:rule`, `make:cast`, `make:channel`, `make:component`, `make:view`, `make:provider` and the rest | — | Left out | The roadmap asked for controllers, requests, jobs, mail, notifications, policies and tests; the others follow the same pattern when needed |

## The scheduler

```csharp
Application.Configure()
    .WithSchedule(schedule =>
    {
        schedule.Command("emails:send", [new("0", "Taylor"), new("--force", true)]).DailyAt("13:00").InTimezone("UTC");
        schedule.Job(_ => new ProcessPodcast()).EveryFiveMinutes().OnOneServer();
        schedule.Call(() => Cleanup()).Hourly().WithoutOverlapping().Name("cleanup");
        schedule.Exec("node /home/forge/script.js").Weekdays().At("17:00").AppendOutputTo("storage/logs/script.log");
    });
```

| Laravel (`Schedule`, `Event`, `CallbackEvent`) | LaraNet (`Schedule`, `ScheduledEvent`) | Status | Test |
|---|---|---|---|
| `command($command, $parameters)` and `compileParameters` (the command line is split with the shell's quoting, as `sh` would) | `Command(command, parameters)` | Same | `SchedulerRunM22Tests.Commands_and_shell_commands_write_their_output_to_files`, `SchedulerConformanceM22Tests.Schedule_list_matches_Laravel_in_every_mode`, `ReviewRegressionM22Tests.A_quoted_parameter_reaches_the_command_as_written`, `ReviewAdditionsM22Tests.Scheduled_command_lines_split_with_the_shells_quoting`, `RecheckRegressionM22Tests.A_line_continuation_between_words_is_not_an_argument` |
| `command(SendEmails::class)` (by class, with its description) | `Command<TCommand>(parameters)` | Same | `SchedulerApiM22Tests.A_command_class_is_scheduled_by_its_name_and_description` |
| `exec($command, $parameters)` | `Exec` (through `/bin/sh`) | Same | `SchedulerRunM22Tests.Commands_and_shell_commands_write_their_output_to_files` |
| `call($callback)` (a `false` result is a failure) | `Call(...)` | Same | `SchedulerRunM22Tests.Only_due_events_run_and_an_idle_run_says_so`, `SchedulerRunM22Tests.Hooks_run_in_order_and_failures_run_the_failure_hooks` |
| `job($job, $queue, $connection)` (queued for `ShouldQueue`, else now; named after the class) | `Job<TJob>(factory, queue, connection)` | Same | `SchedulerRunM22Tests.Jobs_are_dispatched_to_the_queue_or_run_now` |
| `group`, pending attributes (`Schedule::daily()->command(...)`, Laravel 11+) | `Group`, `WithAttributes` | Same | `SchedulerApiM22Tests.Groups_and_pending_attributes_apply_to_the_events_they_cover` |
| `useCache($store)` | `UseCache(store)` | Same | `SchedulerApiM22Tests.Use_cache_moves_the_locks_to_another_store` |
| `cron($expression)` and every frequency helper (`everySecond` … `everyThirtySeconds`, `everyMinute` … `everyThirtyMinutes`, `hourly`, `hourlyAt`, `everyOddHour`, `everyTwoHours` … `everySixHours`, `daily`, `at`, `dailyAt`, `twiceDaily`, `twiceDailyAt`, `weekdays`, `weekends`, `mondays` … `sundays`, `weekly`, `weeklyOn`, `monthly`, `monthlyOn`, `twiceMonthly`, `lastDayOfMonth`, `quarterly`, `quarterlyOn`, `yearly`, `yearlyOn`, `days`), chained, and their errors | `Cron` and the same helpers in PascalCase | Same | `SchedulerConformanceM22Tests.Frequency_helpers_match_Laravel` (63 helpers, chains, errors), `ReviewRegressionM22Tests.Last_day_of_month_is_the_application_time_zones_month` |
| Next and previous run dates (`dragonmantank/cron-expression`): `L`, `W`, `#`, ranges, steps, lists, nicknames, DST gaps and overlaps, several zones | `CronExpression` | Same | `CronConformanceM22Tests.Run_dates_match_dragonmantank_in_every_zone` (1,560 recorded cases: 39 expressions × 5 zones × dates), `CronConformanceM22Tests.Validity_matches_dragonmantank` |
| `timezone($tz)`, `app.schedule_timezone`, `app.timezone` | `InTimezone(tz)`, the same configuration keys | Same | `SchedulerConformanceM22Tests.Schedule_list_matches_Laravel_in_every_mode` |
| `environments(...)`, `evenInMaintenanceMode()` | `Environments`, `EvenInMaintenanceMode` | Same | `SchedulerRunM22Tests.Filters_environments_and_maintenance_mode_decide_what_runs` |
| `when`, `skip`, `between`, `unlessBetween` (overnight ranges too) | `When`, `Skip`, `Between`, `UnlessBetween` | Same | `SchedulerRunM22Tests.Filters_environments_and_maintenance_mode_decide_what_runs` |
| `withoutOverlapping($minutes)`, the mutex name (`framework/schedule-sha1`), `createMutexNameUsing`; the lock is released when the run fails or is cancelled; a skipped run has no exit code | `WithoutOverlapping`, `MutexName`, `CreateMutexNameUsing` | Same | `SchedulerRunM22Tests.Without_overlapping_skips_while_the_lock_is_held_and_releases_it_after`, `ReviewRegressionM22Tests.A_cancelled_run_releases_its_overlap_lock` (array and database stores), `ReviewRegressionM22Tests.A_run_skipped_by_the_overlap_lock_has_no_exit_code`, `SchedulerConformanceM22Tests.Mutex_name_hashes_the_expression_and_normalised_command_as_Laravel_does` |
| `onOneServer()` | `OnOneServer` | Same | `OnOneServerM22Tests.A_one_server_task_runs_once_a_minute_across_two_processes` (two real processes, Redis and PostgreSQL), `SchedulerRunM22Tests.On_one_server_runs_once_per_minute_across_schedulers_that_share_a_cache` |
| `runInBackground()` (closures refused) | `RunInBackground` | Different | Runs on a task in the same process, awaited by `schedule:run` (decision 6); the exit code is null until it finishes. `SchedulerRunM22Tests.Background_tasks_are_awaited_before_the_run_returns`, `ReviewRegressionM22Tests.A_background_run_has_no_exit_code_until_it_finishes` |
| `before`, `after`, `then`, `onSuccess`, `onFailure`, `thenWithOutput`, `onSuccessWithOutput`, `onFailureWithOutput` | Same names | Same | `SchedulerRunM22Tests.Hooks_run_in_order_and_failures_run_the_failure_hooks` |
| `pingBefore`, `pingBeforeIf`, `thenPing`, `thenPingIf`, `pingOnSuccess`, `pingOnSuccessIf`, `pingOnFailure`, `pingOnFailureIf` | Same names | Same | `SchedulerRunM22Tests.Ping_hooks_send_a_get_at_the_right_moments` |
| `sendOutputTo`, `appendOutputTo`, `storeOutput` | Same names | Same | `SchedulerRunM22Tests.Commands_and_shell_commands_write_their_output_to_files` |
| `emailOutputTo`, `emailWrittenOutputTo`, `emailOutputOnFailure` | — | Left out | Not wired to M18 mail yet; use `OnFailureWithOutput` |
| `description`, `name` | `Describe`, `Name` | Same | `SchedulerConformanceM22Tests.Schedule_list_matches_Laravel_in_every_mode` |
| `user($user)` | `AsUser` (`sudo -n -u … -- sh -c` for `Exec`, so a missing sudo rule fails instead of waiting for a password; stdin is closed) | Same | `SchedulerApiM22Tests.As_user_runs_the_shell_command_through_sudo` (the command line), `ReviewAdditionsM22Tests.A_task_run_as_another_user_uses_sudo_without_a_prompt_and_an_empty_stdin` (runs it through a stand-in `sudo` that records its arguments) |
| `ScheduledTaskStarting`, `ScheduledTaskFinished`, `ScheduledTaskFailed`, `ScheduledTaskSkipped` events | Same records, through `IEventDispatcher` | Same | `SchedulerApiM22Tests.Schedule_run_dispatches_the_task_events` |

## Scheduler commands

| Laravel | LaraNet | Status | Test |
|---|---|---|---|
| `schedule:run` (due events, filters, one-server skip message, "No scheduled commands are ready to run.", `--whisper`); a task that fails, even with an `OperationCanceledException` of its own, fails alone and the run goes on; a cancelled run stops its shell processes | `schedule:run` | Same | `SchedulerRunM22Tests.Only_due_events_run_and_an_idle_run_says_so`, `SchedulerRunM22Tests.On_one_server_runs_once_per_minute_across_schedulers_that_share_a_cache`, `ReviewRegressionM22Tests.An_OperationCanceledException_from_a_task_fails_that_task_alone`, `ReviewRegressionM22Tests.A_cancelled_shell_task_stops_its_processes` |
| A failed task's result | **FAIL** | Different | Laravel shows DONE (see differences). `SchedulerRunM22Tests.Hooks_run_in_order_and_failures_run_the_failure_hooks` |
| Sub-minute tasks repeat until the minute ends; `schedule:interrupt` | Same | Same | `SchedulerRunM22Tests.Sub_minute_tasks_repeat_until_the_minute_ends_or_an_interrupt`, `SchedulerRunM22Tests.Schedule_interrupt_sets_the_flag_until_the_end_of_the_minute` |
| `schedule:work` (`--run-output-file`, `--whisper`) | A tick per minute in-process; two ticks can run one event at once, and each run's hooks see its own exit code | Different | Decision 6. `SchedulerRunM22Tests.Schedule_work_runs_a_tick_at_the_start_of_each_minute_until_stopped`, `ReviewRegressionM22Tests.Overlapping_runs_of_one_event_each_see_their_own_exit_code`. A tick that throws is logged and the worker goes on; no test covers that log |
| `schedule:list` (`--timezone`, `--next`, `--json`, `-v`, repeat seconds, the time-zone converter) | `schedule:list` | Same | `SchedulerConformanceM22Tests.Schedule_list_matches_Laravel_in_every_mode` (5 recorded runs), `SchedulerConformanceM22Tests.Diff_for_humans_matches_Carbon` |
| `schedule:test` (`--name`, a choice when there is no name, "normally in background") | `schedule:test` | Same | `SchedulerRunM22Tests.Schedule_test_runs_one_task_by_name_or_choice` |
| `schedule:clear-cache` | `schedule:clear-cache` | Same | `SchedulerRunM22Tests.Without_overlapping_skips_while_the_lock_is_held_and_releases_it_after` |
| `schedule:finish` | — | Left out | Only used by Laravel's background child processes |

## Native AOT

The [console proof](../../tests/aot/LaraNet.Console.AotProof) publishes with Native AOT and no warnings. It runs the published binary as a child process through `Application.RunAsync(args)` (the real entry point: `list`, a generated command with arguments and options, a missing argument, `schedule:run`, an unknown command and their exit codes), then runs `list`, `help`, a generated command with arguments and options, a generated configuration file fed by `.env`, `config:cache` and reads from the cache, `config:clear`, `schedule:list` (plain, `-v`, `--json`), a `schedule:run` tick, `about --json` and `route:list --json`.

## Documented differences

1. **`config:cache` writes JSON** (`bootstrap/cache/config.json`) with a format, a version and a hash, instead of a PHP file; a corrupted or older file is refused with a message rather than loaded. The hash detects damage, not tampering: anyone who can write the file can recompute it.
2. **Scheduled commands run in-process**, and `RunInBackground` uses a task that `schedule:run` awaits; `schedule:work` ticks in-process. A command that calls `Environment.Exit` ends the scheduler.
3. **`schedule:run` and `schedule:test` show FAIL** for a failed task. Laravel's `Task` component receives a boolean and shows DONE even when the command exited non-zero.
4. **`about`** shows LaraNet and .NET versions, not Laravel, PHP and Composer.
5. **`down --render`** needs an `IMaintenancePageRenderer`.
6. **Migrations are EF Core's**: `migrate:fresh` migrates down instead of dropping all tables, `migrate:rollback` has no batches, `migrate:status` shows no batch.
7. **`make:*` writes C#** under PascalCase folders in the project's root namespace; generated code assumes `ImplicitUsings`.
8. **Command registration is generated** at build time; signature errors are compiler diagnostics (LN340–LN345) instead of runtime exceptions.
9. **The bypass cookie** is named `laranet_maintenance`; the redirect after the secret has a relative `Location` and no HTML body.
10. **`anticipate`** offers no tab completion.
11. **`.env` is loaded only with `WithEnvironmentFile()`.** Laravel always loads it; LaraNet asks, so an existing application with an unrelated `.env` keeps starting.
12. **Commands check the application first.** A command other than the inspection and repair commands exits 1 with the startup errors, as the web host does. Laravel has no startup checks.
13. **`down --redirect` must be a path on this application.** Laravel accepts `/\host`, which browsers follow off-site.
