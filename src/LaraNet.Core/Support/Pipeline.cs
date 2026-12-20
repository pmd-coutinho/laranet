namespace LaraNet.Core.Support;

/// <summary>A pipe: receives the passable and the rest of the pipeline.</summary>
public delegate TResult Pipe<TPassable, TResult>(TPassable passable, Func<TPassable, TResult> next);

/// <summary>An asynchronous pipe.</summary>
public delegate Task<TResult> AsyncPipe<TPassable, TResult>(TPassable passable, Func<TPassable, Task<TResult>> next);

/// <summary>A pipe as a class (Laravel's <c>handle($passable, $next)</c>), resolved from the service provider.</summary>
public interface IPipe<TPassable, TResult>
{
    /// <summary>Handles the passable and calls <paramref name="next"/> to continue.</summary>
    TResult Handle(TPassable passable, Func<TPassable, TResult> next);
}

/// <summary>
/// Laravel's <c>Pipeline</c>: <c>Pipeline.Send(user).Through(pipeA, pipeB).Then(final)</c>. Each pipe gets the passable
/// and a <c>next</c> function; the first pipe runs first. Pipes are typed delegates or <see cref="IPipe{TPassable, TResult}"/>
/// classes (resolved from <see cref="Pipeline{TPassable, TResult}.Using"/>'s provider, never by name from a string).
/// </summary>
public static class Pipeline
{
    /// <summary><c>Pipeline::send($passable)</c>.</summary>
    public static Pipeline<TPassable, TPassable> Send<TPassable>(TPassable passable) => new(passable);

    /// <summary><c>Pipeline::send($passable)</c> with a result type that differs from the passable's.</summary>
    public static Pipeline<TPassable, TResult> Send<TPassable, TResult>(TPassable passable) => new(passable);

    /// <summary>Starts an asynchronous pipeline for <paramref name="passable"/>.</summary>
    public static AsyncPipeline<TPassable, TPassable> SendAsync<TPassable>(TPassable passable) => new(passable);

    /// <summary>Starts an asynchronous pipeline with a distinct result type.</summary>
    public static AsyncPipeline<TPassable, TResult> SendAsync<TPassable, TResult>(TPassable passable) => new(passable);
}

/// <summary>A pipeline over one passable.</summary>
public sealed class Pipeline<TPassable, TResult>
{
    private readonly TPassable _passable;
    private readonly List<Func<IServiceProvider?, Pipe<TPassable, TResult>>> _pipes = [];
    private IServiceProvider? _services;
    private Action<TPassable>? _finally;

    internal Pipeline(TPassable passable) => _passable = passable;

    /// <summary><c>container</c>: where class pipes come from.</summary>
    public Pipeline<TPassable, TResult> Using(IServiceProvider services)
    {
        _services = services;
        return this;
    }

    /// <summary><c>through($pipes)</c>.</summary>
    public Pipeline<TPassable, TResult> Through(params IEnumerable<Pipe<TPassable, TResult>> pipes)
    {
        _pipes.Clear();
        foreach (var pipe in pipes)
            _pipes.Add(_ => pipe);
        return this;
    }

    /// <summary><c>through</c> with a class pipe: resolved from the service provider once per run.</summary>
    public Pipeline<TPassable, TResult> Through<TPipe>() where TPipe : class, IPipe<TPassable, TResult>
        => Pipe<TPipe>();

    /// <summary><c>pipe($pipes)</c>: appends a delegate.</summary>
    public Pipeline<TPassable, TResult> Pipe(Pipe<TPassable, TResult> pipe)
    {
        _pipes.Add(_ => pipe);
        return this;
    }

    /// <summary><c>pipe($class)</c>: appends a class pipe.</summary>
    public Pipeline<TPassable, TResult> Pipe<TPipe>() where TPipe : class, IPipe<TPassable, TResult>
    {
        _pipes.Add(services =>
        {
            var instance = (TPipe?)services?.GetService(typeof(TPipe))
                ?? throw new InvalidOperationException($"{typeof(TPipe).FullName} is not registered, and the pipeline has no service provider (call Using).");
            return instance.Handle;
        });
        return this;
    }

    /// <summary><c>finally($callback)</c>: runs after the pipeline, even when a pipe throws.</summary>
    public Pipeline<TPassable, TResult> Finally(Action<TPassable> callback)
    {
        _finally = callback;
        return this;
    }

    /// <summary><c>when($condition, $callback)</c>: conditionally configures the pipeline.</summary>
    public Pipeline<TPassable, TResult> When(bool condition, Action<Pipeline<TPassable, TResult>> configure)
    {
        if (condition)
            configure(this);
        return this;
    }

    /// <summary><c>unless($condition, $callback)</c>: configures the pipeline when <paramref name="condition"/> is false.</summary>
    public Pipeline<TPassable, TResult> Unless(bool condition, Action<Pipeline<TPassable, TResult>> configure)
        => When(!condition, configure);

    /// <summary><c>then($destination)</c>: runs the pipes, ending in <paramref name="destination"/>.</summary>
    public TResult Then(Func<TPassable, TResult> destination)
    {
        try
        {
            var pipes = _pipes.Select(p => p(_services)).ToArray();
            var pipeline = destination;
            for (var i = pipes.Length - 1; i >= 0; i--)
            {
                var pipe = pipes[i];
                var next = pipeline;
                pipeline = passable => pipe(passable, next);
            }
            return pipeline(_passable);
        }
        finally
        {
            _finally?.Invoke(_passable);
        }
    }
}

/// <summary>An asynchronous pipeline.</summary>
public sealed class AsyncPipeline<TPassable, TResult>
{
    private readonly TPassable _passable;
    private readonly List<AsyncPipe<TPassable, TResult>> _pipes = [];

    /// <summary><c>Pipeline::send($passable)</c> for async pipes.</summary>
    public AsyncPipeline(TPassable passable) => _passable = passable;

    /// <summary><c>through($pipes)</c>.</summary>
    public AsyncPipeline<TPassable, TResult> Through(params IEnumerable<AsyncPipe<TPassable, TResult>> pipes)
    {
        _pipes.Clear();
        _pipes.AddRange(pipes);
        return this;
    }

    /// <summary><c>then($destination)</c>.</summary>
    public Task<TResult> Then(Func<TPassable, Task<TResult>> destination)
    {
        var pipeline = destination;
        for (var i = _pipes.Count - 1; i >= 0; i--)
        {
            var pipe = _pipes[i];
            var next = pipeline;
            pipeline = passable => pipe(passable, next);
        }
        return pipeline(_passable);
    }

    /// <summary>Alias for <see cref="Then"/>.</summary>
    public Task<TResult> ThenAsync(Func<TPassable, Task<TResult>> destination) => Then(destination);
}

/// <summary>Laravel's <c>thenReturn()</c> for pipelines whose result is the passable.</summary>
public static class PipelineExtensions
{
    /// <summary><c>thenReturn()</c>: the passable after every pipe.</summary>
    public static TPassable ThenReturn<TPassable>(this Pipeline<TPassable, TPassable> pipeline) => pipeline.Then(static p => p);

    /// <summary>Asynchronous <c>thenReturn()</c>.</summary>
    public static Task<TPassable> ThenReturnAsync<TPassable>(this AsyncPipeline<TPassable, TPassable> pipeline) => pipeline.Then(static p => Task.FromResult(p));
}
