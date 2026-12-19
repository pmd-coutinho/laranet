using System.Collections.Concurrent;
using System.Diagnostics;
using LaraNet.Core.Exceptions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LaraNet.Core.Support;

/// <summary>
/// Laravel's <c>Concurrency</c> helper.
/// <para>
/// Unlike PHP (which serializes closures into child processes or forks), .NET runs delegates directly on the thread pool
/// as <see cref="Task"/>s with zero serialization or deserialization of arbitrary types. Process forking is unsafe inside
/// a multi-threaded Kestrel host.
/// </para>
/// <para>
/// <see cref="Defer(HttpResponse, Func{Task}, IServiceProvider?, Action{Exception}?)"/> runs after the HTTP response
/// has been sent (via <see cref="HttpResponse.OnCompleted(Func{Task})"/>), and <see cref="BeginScope"/> defers work
/// until the end of a request, console command, or test scope. Unhandled exceptions are never swallowed: they are
/// reported to <c>onError</c>, the application's <see cref="ExceptionHandler"/> / <see cref="ILogger"/>,
/// or <see cref="UnhandledException"/> / <see cref="Trace"/>.
/// </para>
/// </summary>
public static class Concurrency
{
    private static readonly ConcurrentDictionary<Task, byte> BackgroundTasks = new();
    private static readonly AsyncLocal<DeferredScope?> CurrentScope = new();
    private static Action<Exception>? s_defaultErrorHandler;

    /// <summary>Raised whenever a deferred callback throws and no <c>onError</c> callback handled it.</summary>
    public static event Action<Exception>? UnhandledException;

    /// <summary>Sets a default error reporter (e.g. forwarding to <see cref="ExceptionHandler.Report(Exception)"/>) for deferred callbacks.</summary>
    public static void SetDefaultErrorHandler(Action<Exception>? handler) => Volatile.Write(ref s_defaultErrorHandler, handler);

    /// <summary>Runs the callbacks concurrently as tasks and returns their results in input order.</summary>
    public static async Task<T[]> RunAsync<T>(params Func<T>[] tasks)
    {
        ArgumentNullException.ThrowIfNull(tasks);
        if (tasks.Length == 0)
            return [];
        var running = new Task<T>[tasks.Length];
        for (var i = 0; i < tasks.Length; i++)
        {
            var fn = tasks[i];
            running[i] = Task.Run(fn);
        }
        return await Task.WhenAll(running).ConfigureAwait(false);
    }

    /// <summary>Runs async callbacks concurrently as tasks and returns their results in input order.</summary>
    public static async Task<T[]> RunAsync<T>(params Func<CancellationToken, Task<T>>[] tasks)
        => await RunAsync(CancellationToken.None, tasks).ConfigureAwait(false);

    /// <summary>Runs async callbacks concurrently as tasks with cancellation and returns their results in input order.</summary>
    public static async Task<T[]> RunAsync<T>(CancellationToken cancellationToken, params Func<CancellationToken, Task<T>>[] tasks)
    {
        ArgumentNullException.ThrowIfNull(tasks);
        if (tasks.Length == 0)
            return [];
        var running = new Task<T>[tasks.Length];
        for (var i = 0; i < tasks.Length; i++)
        {
            var fn = tasks[i];
            running[i] = Task.Run(() => fn(cancellationToken), cancellationToken);
        }
        return await Task.WhenAll(running).ConfigureAwait(false);
    }

    /// <summary>Runs callbacks concurrently and blocks until all complete.</summary>
    public static T[] Run<T>(params Func<T>[] tasks)
        => RunAsync(tasks).GetAwaiter().GetResult();

    /// <summary>Runs callbacks sequentially on the current thread (<c>Concurrency::driver('sync')</c>).</summary>
    public static T[] Sync<T>(params Func<T>[] tasks)
    {
        ArgumentNullException.ThrowIfNull(tasks);
        var results = new T[tasks.Length];
        for (var i = 0; i < tasks.Length; i++)
            results[i] = tasks[i]();
        return results;
    }

    /// <summary>
    /// Opens a deferred-callback scope (for an HTTP request, console command, or test). Calls to
    /// <see cref="Defer(Func{Task}, Action{Exception}?)"/> inside this scope are queued and executed after the scope
    /// completes (not concurrently with the request), without draining other callers' work.
    /// </summary>
    public static DeferredScope BeginScope(IServiceProvider? services = null)
    {
        var scope = new DeferredScope(CurrentScope.Value, services);
        CurrentScope.Value = scope;
        return scope;
    }

    /// <summary>
    /// Defers <paramref name="action"/> to run after <paramref name="response"/> has been sent
    /// (<see cref="HttpResponse.OnCompleted(Func{Task})"/>), without capturing the request's <see cref="ExecutionContext"/>.
    /// </summary>
    public static void Defer(HttpResponse response, Func<Task> action, IServiceProvider? services = null, Action<Exception>? onError = null)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(action);
        var scopeFactory = services?.GetService<IServiceScopeFactory>();
        response.OnCompleted(() =>
        {
            var task = RunIsolatedAsync(action, scopeFactory, services, onError);
            TrackBackground(task);
            return task;
        });
    }

    /// <summary>Defers a synchronous callback to run after <paramref name="response"/> has been sent.</summary>
    public static void Defer(HttpResponse response, Action action, IServiceProvider? services = null, Action<Exception>? onError = null)
    {
        ArgumentNullException.ThrowIfNull(action);
        Defer(response, () =>
        {
            action();
            return Task.CompletedTask;
        }, services, onError);
    }

    /// <summary>
    /// Defers <paramref name="action"/>. Inside a <see cref="BeginScope"/>, it runs after the scope finishes;
    /// outside a scope, it runs on the thread pool with <see cref="ExecutionContext.SuppressFlow"/> so it never
    /// captures request-scoped state. Unhandled exceptions are always reported, never swallowed.
    /// </summary>
    public static void Defer(Func<Task> action, Action<Exception>? onError = null)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (CurrentScope.Value is { IsActive: true } scope)
        {
            scope.Enqueue(action, onError);
            return;
        }
        var task = RunIsolatedAsync(action, scopeFactory: null, services: null, onError);
        TrackBackground(task);
    }

    /// <summary>Defers a synchronous callback.</summary>
    public static void Defer(Action action, Action<Exception>? onError = null)
    {
        ArgumentNullException.ThrowIfNull(action);
        Defer(() =>
        {
            action();
            return Task.CompletedTask;
        }, onError);
    }

    /// <summary>
    /// Registers a shutdown hook on <paramref name="lifetime"/> so in-flight deferred callbacks are drained when the
    /// host stops, bounded by <paramref name="timeout"/> (default 10 seconds) so shutdown never hangs indefinitely.
    /// </summary>
    public static CancellationTokenRegistration DrainOnShutdown(IHostApplicationLifetime lifetime, TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(lifetime);
        var cap = timeout ?? TimeSpan.FromSeconds(10);
        return lifetime.ApplicationStopping.Register(() =>
        {
            try
            {
                DrainAsync().WaitAsync(cap).GetAwaiter().GetResult();
            }
            catch (TimeoutException ex)
            {
                ReportError(ex, services: null, onError: null);
            }
            catch (Exception ex)
            {
                ReportError(ex, services: null, onError: null);
            }
        });
    }

    /// <summary>Waits for all currently in-flight background deferred callbacks to finish.</summary>
    public static async Task DrainAsync()
    {
        while (true)
        {
            var snapshot = BackgroundTasks.Keys.ToArray();
            if (snapshot.Length == 0)
                return;
            await Task.WhenAll(snapshot).ConfigureAwait(false);
        }
    }

    private static void TrackBackground(Task task)
    {
        BackgroundTasks.TryAdd(task, 0);
        _ = task.ContinueWith(static t => BackgroundTasks.TryRemove(t, out _), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    internal static Task RunIsolatedAsync(Func<Task> action, IServiceScopeFactory? scopeFactory, IServiceProvider? services, Action<Exception>? onError)
    {
        // Suppress ExecutionContext flow so deferred work never holds onto a completed HTTP request's AsyncLocals.
        var suppressed = false;
        if (!ExecutionContext.IsFlowSuppressed())
        {
            ExecutionContext.SuppressFlow();
            suppressed = true;
        }
        try
        {
            return Task.Run(async () =>
            {
                AsyncServiceScope? ownedScope = scopeFactory?.CreateAsyncScope();
                try
                {
                    await action().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    ReportError(ex, ownedScope?.ServiceProvider ?? services, onError);
                }
                finally
                {
                    if (ownedScope is { } s)
                        await s.DisposeAsync().ConfigureAwait(false);
                }
            });
        }
        finally
        {
            if (suppressed)
                ExecutionContext.RestoreFlow();
        }
    }

    internal static void ReportError(Exception ex, IServiceProvider? services, Action<Exception>? onError)
    {
        if (onError is not null)
        {
            try
            {
                onError(ex);
                return;
            }
            catch (Exception handlerEx)
            {
                ex = new AggregateException("Deferred callback error handler threw.", ex, handlerEx);
            }
        }

        var reported = false;
        if (services?.GetService<ExceptionHandler>() is { } exceptionHandler)
        {
            try
            {
                exceptionHandler.Report(ex, services);
                reported = true;
            }
            catch
            {
            }
        }

        if (!reported && services?.GetService<ILoggerFactory>() is { } loggerFactory)
        {
            loggerFactory.CreateLogger("LaraNet.Core.Support.Concurrency").LogError(ex, "Unhandled exception in deferred callback.");
            reported = true;
        }

        if (!reported && Volatile.Read(ref s_defaultErrorHandler) is { } defaultHandler)
        {
            try
            {
                defaultHandler(ex);
                reported = true;
            }
            catch
            {
            }
        }

        if (UnhandledException is { } listeners)
        {
            try
            {
                listeners(ex);
                reported = true;
            }
            catch
            {
            }
        }

        if (!reported)
        {
            var message = $"[LaraNet.Core.Support.Concurrency] Unhandled exception in deferred callback: {ex}";
            Trace.TraceError(message);
            try { Console.Error.WriteLine(message); } catch { }
        }
    }

    /// <summary>
    /// A per-request, per-command, or per-test scope for <see cref="Defer(Func{Task}, Action{Exception}?)"/>.
    /// Deferred callbacks execute only when <see cref="FlushAsync"/> or <see cref="DisposeAsync"/> is called.
    /// </summary>
    public sealed class DeferredScope : IAsyncDisposable, IDisposable
    {
        private readonly DeferredScope? _previous;
        private readonly IServiceProvider? _services;
        private readonly Lock _gate = new();
        private readonly List<(Func<Task> Action, Action<Exception>? OnError)> _items = [];
        private bool _disposed;

        internal bool IsActive => !Volatile.Read(ref _disposed);

        internal DeferredScope(DeferredScope? previous, IServiceProvider? services)
        {
            _previous = previous;
            _services = services;
        }

        /// <summary>Number of deferred callbacks waiting in this scope.</summary>
        public int PendingCount
        {
            get { lock (_gate) return _items.Count; }
        }

        internal void Enqueue(Func<Task> action, Action<Exception>? onError)
        {
            lock (_gate)
                _items.Add((action, onError));
        }

        /// <summary>Runs all deferred callbacks queued in this scope (with <see cref="ExecutionContext.SuppressFlow"/>) and awaits completion.</summary>
        public async Task FlushAsync()
        {
            (Func<Task> Action, Action<Exception>? OnError)[] snapshot;
            lock (_gate)
            {
                if (_items.Count == 0)
                    return;
                snapshot = [.. _items];
                _items.Clear();
            }

            var scopeFactory = _services?.GetService<IServiceScopeFactory>();
            var running = new Task[snapshot.Length];
            for (var i = 0; i < snapshot.Length; i++)
                running[i] = RunIsolatedAsync(snapshot[i].Action, scopeFactory, _services, snapshot[i].OnError);
            await Task.WhenAll(running).ConfigureAwait(false);
        }

        /// <inheritdoc/>
        public async ValueTask DisposeAsync()
        {
            if (_disposed)
                return;
            _disposed = true;
            if (ReferenceEquals(CurrentScope.Value, this))
                CurrentScope.Value = _previous;
            await FlushAsync().ConfigureAwait(false);
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            if (ReferenceEquals(CurrentScope.Value, this))
                CurrentScope.Value = _previous;
            FlushAsync().GetAwaiter().GetResult();
        }
    }
}
