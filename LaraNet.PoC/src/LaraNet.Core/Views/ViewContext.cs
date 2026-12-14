using System.Buffers;
using System.ComponentModel;

namespace LaraNet.Core.Views;

/// <summary>
/// The state of one render: the writer, the sections a view and its layouts define, and the <c>@push</c> stacks.
/// Create one per render, call <see cref="Complete"/> after the outermost template, then dispose it.
/// <see cref="ViewRenderer"/> does all three.
/// </summary>
/// <remarks>
/// Output is written into the target (for a response, Kestrel's pipe, which sends nothing until the render
/// flushes it at the end) until the first <c>@stack</c>. A stack can still receive pushes after it is written, so
/// from that point the context collects the rest of the page in pooled memory and <see cref="Complete"/> writes the
/// stacks and the collected output in order.
/// </remarks>
public sealed class ViewContext : IDisposable
{
    private readonly IBufferWriter<byte> _output;
    private Dictionary<string, List<Action<ViewContext>>>? _sections;
    private List<(string Name, int Depth)>? _renderingSections;
    private Dictionary<string, StackContent>? _stacks;
    private List<(string? Stack, PooledBufferWriter? Buffer)>? _deferred;
    private PooledBufferWriter? _deferredTail;
    private List<(IBufferWriter<byte> Previous, PooledBufferWriter Capture, string Stack, bool Prepend, int AttributeDepth)>? _captures;
    private bool _completed;

    /// <summary>Creates a context that writes to <paramref name="output"/>, for example a response's <c>BodyWriter</c>.</summary>
    public ViewContext(IBufferWriter<byte> output)
        : this(output, null)
    {
    }

    /// <summary>
    /// Creates a context that writes to <paramref name="output"/> and reads the request through
    /// <paramref name="environment"/> (<c>@csrf</c>, <c>old()</c>, <c>@error</c>, <c>@auth</c>, <c>route()</c>, <c>@vite</c>).
    /// </summary>
    public ViewContext(IBufferWriter<byte> output, ViewEnvironment? environment)
    {
        _output = output ?? throw new ArgumentNullException(nameof(output));
        Writer = new HtmlWriter(output);
        Environment = environment ?? ViewEnvironment.None;
    }

    /// <summary>The writer generated templates write to.</summary>
    public HtmlWriter Writer { get; }

    /// <summary>The request the view renders for, or <see cref="ViewEnvironment.None"/>.</summary>
    public ViewEnvironment Environment { get; }

    /// <summary>The message of the innermost <c>@error</c> block being rendered; set and restored by generated code.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public string? ErrorMessage { get; set; }

    /// <summary><c>@csrf</c>: the hidden <c>_token</c> field, with the session's token encoded.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void WriteCsrfField()
    {
        var token = Environment.CsrfToken;
        Writer.WriteLiteral("<input type=\"hidden\" name=\"_token\" value=\""u8);
        Writer.Write(token);
        Writer.WriteLiteral("\">"u8);
    }

    /// <summary><c>@vite('resources/js/app.js')</c>: the entry points' tags, built by the Vite integration from its manifest.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void WriteVite(params string[] entries)
    {
        // The tags are trusted markup from the manifest, written raw, so they cannot go into an attribute value
        // (a section with @vite yielded into title="..."): encoding them would break them, writing them raw would
        // end the attribute.
        if (Writer.InAttributeValue)
        {
            throw new InvalidOperationException(
                "@vite writes <script> and <link> elements, but this content is being written inside an attribute value (through @yield, @include, @parent or a slot placed in a quoted attribute). Put @vite in text, in <head>.");
        }
        Writer.WriteRaw(Environment.ViteTags(entries));
    }

    /// <summary>True when a view or layout defined the section.</summary>
    public bool HasSection(string name) => _sections?.ContainsKey(name) == true;

    /// <summary>
    /// Called by generated code for <c>@section</c>: registers the section's render delegate, which runs when a
    /// layout yields the section. The first definition wins; later ones are its parents.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void DefineSection(string name, Action<ViewContext> render)
    {
        _sections ??= new Dictionary<string, List<Action<ViewContext>>>(StringComparer.Ordinal);
        if (!_sections.TryGetValue(name, out var definitions))
            _sections[name] = definitions = [];
        definitions.Add(render);
    }

    /// <summary>Called by generated code for <c>@yield</c> and <c>@show</c>. False when no template defined it.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public bool RenderSection(string name) => RenderSectionAt(name, 0);

    /// <summary>Called by generated code for <c>@parent</c>: the next definition of the section being rendered.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void RenderParentSection()
    {
        if (_renderingSections is not { Count: > 0 })
            throw new InvalidOperationException("@parent is only valid while a section renders.");
        var (name, depth) = _renderingSections[^1];
        RenderSectionAt(name, depth + 1);
    }

    /// <summary>
    /// Called by generated code for <c>@push</c> and <c>@prepend</c>: captures output until <see cref="EndPush"/>.
    /// The content is written where the stack is, so it is captured in normal mode even when the <c>@push</c> runs in
    /// content inserted into an attribute value; <see cref="EndPush"/> restores the mode.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void BeginPush(string stack, bool prepend)
    {
        var capture = new PooledBufferWriter();
        _captures ??= [];
        _captures.Add((Writer.Target, capture, stack, prepend, Writer.AttributeDepth));
        Writer.Target = capture;
        Writer.AttributeDepth = 0;
    }

    /// <summary>Called by generated code for <c>@endpush</c> and <c>@endprepend</c>.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void EndPush()
    {
        if (_captures is not { Count: > 0 })
            throw new InvalidOperationException("@endpush without @push.");
        var (previous, capture, stack, prepend, attributeDepth) = _captures[^1];
        _captures.RemoveAt(_captures.Count - 1);
        Writer.Target = previous;
        Writer.AttributeDepth = attributeDepth;
        _stacks ??= new Dictionary<string, StackContent>(StringComparer.Ordinal);
        if (!_stacks.TryGetValue(stack, out var content))
            _stacks[stack] = content = new StackContent();
        if (prepend)
            content.Prepends.Add(capture);
        else
            content.Pushes.Add(capture);
    }

    /// <summary>
    /// Called by generated code for <c>@stack</c>. Marks where the stack goes; its content is written by
    /// <see cref="Complete"/>, so pushes made after this point are included. Throws inside an attribute value
    /// (a section or partial with <c>@stack</c> yielded or included into a quoted attribute): the stack's markup is
    /// written by <see cref="Complete"/> as captured, so it cannot be encoded for the attribute.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void RenderStack(string name)
    {
        if (_captures is { Count: > 0 })
            throw new InvalidOperationException("@stack cannot be used inside @push.");
        if (Writer.InAttributeValue)
        {
            throw new InvalidOperationException(
                $"@stack('{name}') cannot be written inside an attribute value (through @yield, @include, @parent or a slot placed in a quoted attribute): a stack holds markup, which would end the attribute.");
        }
        _deferred ??= [];
        if (_deferredTail is not null)
            _deferred.Add((null, _deferredTail));
        _deferred.Add((name, null));
        _deferredTail = new PooledBufferWriter(4096);
        Writer.Target = _deferredTail;
    }

    /// <summary>Writes the stacks and any output buffered after the first <c>@stack</c>. Call once, after the outermost template.</summary>
    public void Complete()
    {
        if (_completed)
            return;
        _completed = true;
        if (_captures is { Count: > 0 })
            throw new InvalidOperationException("A @push was not closed.");
        Writer.Target = _output;
        if (_deferred is null)
            return;
        if (_deferredTail is not null)
            _deferred.Add((null, _deferredTail));
        _deferredTail = null;
        foreach (var (stack, buffer) in _deferred)
        {
            if (buffer is not null)
            {
                _output.WriteBytes(buffer.WrittenSpan);
                continue;
            }
            if (_stacks is null || !_stacks.TryGetValue(stack!, out var content))
                continue;
            // A later @prepend goes in front of an earlier one.
            for (var i = content.Prepends.Count - 1; i >= 0; i--)
                _output.WriteBytes(content.Prepends[i].WrittenSpan);
            foreach (var push in content.Pushes)
                _output.WriteBytes(push.WrittenSpan);
        }
    }

    /// <summary>Returns the pooled buffers.</summary>
    public void Dispose()
    {
        if (_deferred is not null)
        {
            foreach (var (_, buffer) in _deferred)
                buffer?.Dispose();
            _deferred = null;
        }
        _deferredTail?.Dispose();
        _deferredTail = null;
        if (_stacks is not null)
        {
            foreach (var content in _stacks.Values)
            {
                foreach (var buffer in content.Prepends)
                    buffer.Dispose();
                foreach (var buffer in content.Pushes)
                    buffer.Dispose();
            }
            _stacks = null;
        }
        if (_captures is not null)
        {
            foreach (var capture in _captures)
                capture.Capture.Dispose();
            _captures = null;
        }
    }

    private bool RenderSectionAt(string name, int depth)
    {
        if (_sections is null || !_sections.TryGetValue(name, out var definitions) || depth >= definitions.Count)
            return false;
        _renderingSections ??= [];
        _renderingSections.Add((name, depth));
        try
        {
            definitions[depth](this);
        }
        finally
        {
            _renderingSections.RemoveAt(_renderingSections.Count - 1);
        }
        return true;
    }

    private sealed class StackContent
    {
        public List<PooledBufferWriter> Prepends { get; } = [];
        public List<PooledBufferWriter> Pushes { get; } = [];
    }
}
