namespace LaraNet.Core.Cli;

/// <summary>
/// Dispatched when an Artisan command begins executing (Laravel's <c>Illuminate\Console\Events\CommandStarting</c>).
/// </summary>
public sealed record CommandStarting(string Command, CommandInput Input);

/// <summary>
/// Dispatched when an Artisan command finishes executing (Laravel's <c>Illuminate\Console\Events\CommandFinished</c>).
/// </summary>
public sealed record CommandFinished(string Command, CommandInput Input, int ExitCode, TimeSpan Duration);
