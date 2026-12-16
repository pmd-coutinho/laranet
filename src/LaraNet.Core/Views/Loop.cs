using System.Collections;
using System.ComponentModel;

namespace LaraNet.Core.Views;

/// <summary>
/// Blade's <c>$loop</c>: the state of the innermost <c>@foreach</c> or <c>@forelse</c>, read as <c>loop</c> in a
/// template. <see cref="Last"/> looks one item ahead, so it works for any sequence. <see cref="Count"/> and
/// <see cref="Remaining"/> need a collection that knows its count.
/// </summary>
public sealed class Loop
{
    private readonly int? _count;

    internal Loop(Loop? parent, int? count)
    {
        Parent = parent;
        _count = count;
        Depth = parent is null ? 1 : parent.Depth + 1;
    }

    /// <summary>The zero-based index of the current item.</summary>
    public int Index { get; internal set; }

    /// <summary>The one-based number of the current item.</summary>
    public int Iteration => Index + 1;

    /// <summary>True for the first item.</summary>
    public bool First => Index == 0;

    /// <summary>True for the last item.</summary>
    public bool Last { get; internal set; }

    /// <summary>True when <see cref="Iteration"/> is even.</summary>
    public bool Even => Iteration % 2 == 0;

    /// <summary>True when <see cref="Iteration"/> is odd.</summary>
    public bool Odd => !Even;

    /// <summary>The nesting level: 1 for an outermost loop.</summary>
    public int Depth { get; }

    /// <summary>The enclosing loop, or null.</summary>
    public Loop? Parent { get; }

    /// <summary>The number of items. Throws when the sequence is not a collection.</summary>
    public int Count => _count ?? throw new InvalidOperationException(
        "loop.Count and loop.Remaining need a collection that knows its count (an array, a list or another ICollection). Materialize the sequence in the view model.");

    /// <summary>The items left after the current one.</summary>
    public int Remaining => Count - Iteration;

    internal static int? CountOf<T>(IEnumerable<T> source) => source switch
    {
        ICollection<T> collection => collection.Count,
        IReadOnlyCollection<T> collection => collection.Count,
        ICollection collection => collection.Count,
        _ => null,
    };
}

/// <summary>
/// The <c>loop</c> a template reads: a local of the generated render method, so every render has its own and a view
/// instance can be rendered by several threads at once. It forwards to the innermost <c>@foreach</c> or
/// <c>@forelse</c> of the template; a slot reads the loop of the template that wrote it.
/// </summary>
public sealed class LoopScope
{
    private Loop? _current;

    private Loop Current => _current ?? throw new InvalidOperationException("'loop' is only available inside @foreach or @forelse.");

    /// <inheritdoc cref="Loop.Index"/>
    public int Index => Current.Index;

    /// <inheritdoc cref="Loop.Iteration"/>
    public int Iteration => Current.Iteration;

    /// <inheritdoc cref="Loop.First"/>
    public bool First => Current.First;

    /// <inheritdoc cref="Loop.Last"/>
    public bool Last => Current.Last;

    /// <inheritdoc cref="Loop.Even"/>
    public bool Even => Current.Even;

    /// <inheritdoc cref="Loop.Odd"/>
    public bool Odd => Current.Odd;

    /// <inheritdoc cref="Loop.Depth"/>
    public int Depth => Current.Depth;

    /// <inheritdoc cref="Loop.Parent"/>
    public Loop? Parent => Current.Parent;

    /// <inheritdoc cref="Loop.Count"/>
    public int Count => Current.Count;

    /// <inheritdoc cref="Loop.Remaining"/>
    public int Remaining => Current.Remaining;

    /// <summary>Starts a <c>@foreach</c>: called by generated code.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public LoopIterator<T> Begin<T>(IEnumerable<T> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var state = new Loop(_current, Loop.CountOf(source));
        _current = state;
        return new LoopIterator<T>(source, state);
    }

    /// <summary>Ends a <c>@foreach</c>: called by generated code.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void End() => _current = _current?.Parent;
}

/// <summary>Enumerates a <c>@foreach</c> source and keeps its <see cref="Loop"/> up to date. Used by generated code.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public struct LoopIterator<T> : IDisposable
{
    private readonly IEnumerator<T> _source;
    private readonly Loop _loop;
    private T _current;
    private T _next;
    private bool _started;
    private bool _hasNext;

    internal LoopIterator(IEnumerable<T> source, Loop loop)
    {
        _source = source.GetEnumerator();
        _loop = loop;
        _current = default!;
        _next = default!;
    }

    /// <summary>For <c>foreach</c>.</summary>
    public readonly LoopIterator<T> GetEnumerator() => this;

    /// <summary>The current item.</summary>
    public readonly T Current => _current;

    /// <summary>Moves to the next item, reading one ahead so <see cref="Loop.Last"/> is known.</summary>
    public bool MoveNext()
    {
        if (!_started)
        {
            _started = true;
            if (!_source.MoveNext())
                return false;
            _current = _source.Current;
            _loop.Index = 0;
        }
        else
        {
            if (!_hasNext)
                return false;
            _current = _next;
            _loop.Index++;
        }
        _hasNext = _source.MoveNext();
        _next = _hasNext ? _source.Current : default!;
        _loop.Last = !_hasNext;
        return true;
    }

    /// <summary>Disposes the source enumerator.</summary>
    public readonly void Dispose() => _source.Dispose();
}
