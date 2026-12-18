using System.Globalization;
using LaraNet.Core.Http;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Core.Routing;

internal enum RouteParamConstraint : byte
{
    None = 0,
    Int = 1,
    Long = 2,
    Guid = 3
}

/// <summary>
/// High-performance, method-isolated Radix Tree (compressed prefix tree) router.
/// Lookups scale by path length O(L) with zero heap allocations on match.
/// Supports static segments, typed parameter constraints ({id:int}, {id:long}, {id:guid}, {slug}),
/// and fluent Laravel-style route grouping.
/// </summary>
public sealed class RadixRouter : IRouter
{
    private readonly RadixTree _getTree = new();
    private readonly RadixTree _postTree = new();
    private readonly RadixTree _putTree = new();
    private readonly RadixTree _patchTree = new();
    private readonly RadixTree _deleteTree = new();
    private Dictionary<string, RadixTree>? _otherTrees;
    private readonly List<RouteEndpoint> _endpoints = [];
    private Dictionary<string, RouteParameterConstraint>? _globalPatterns;
    private RouteEndpoint? _fallbackEndpoint;
    private List<(string Prefix, RouteEndpoint Endpoint)>? _groupFallbacks;
    private List<RouteEndpoint>? _lastBatch;

    public IReadOnlyList<RouteEndpoint> Endpoints => _endpoints;

    internal IReadOnlyList<RouteEndpoint> LastMappedEndpoints =>
        _lastBatch is not null ? _lastBatch : (_endpoints.Count > 0 ? [_endpoints[^1]] : []);

    internal void SetLastBatch(List<RouteEndpoint> endpoints) => _lastBatch = endpoints;

    /// <summary>Set by ApplicationBuilder.Build(args) under --routes: template binding errors are collected here instead of thrown.</summary>
    internal List<string>? DeferredValidationErrors { get; set; }

    /// <summary>
    /// M25: the middleware aliases, groups and priority this router resolves route middleware with. Laravel's defaults
    /// unless the application configured its own (<c>WithMiddleware(m =&gt; m.Alias(...))</c>).
    /// </summary>
    public Http.Middleware.MiddlewareCatalog Catalog { get; set; } = Http.Middleware.MiddlewareCatalog.Default;

    private RouteEndpoint NewEndpoint(string method, string template, RouteHandler handler, Func<IServiceProvider, IMiddleware>[] middlewares)
        => new(method, template, handler, Catalog.Prepare(middlewares)) { Catalog = Catalog };

    /// <summary>Registers a global parameter regex constraint (Laravel's <c>Route::pattern</c>).</summary>
    public void Pattern(string parameterName, string regex)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(parameterName);
        var constraint = RouteParameterConstraint.FromRegex(regex);
        _globalPatterns ??= new Dictionary<string, RouteParameterConstraint>(StringComparer.OrdinalIgnoreCase);
        _globalPatterns[parameterName] = constraint;
    }

    /// <summary>Registers the fallback endpoint (Laravel's <c>Route::fallback</c>).</summary>
    public RouteEndpoint SetFallback(RouteHandler handler, params Func<IServiceProvider, IMiddleware>[] middlewares)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var endpoint = NewEndpoint("GET", "/{fallbackPlaceholder}", handler, middlewares);
        endpoint.IsFallback = true;
        RegisterFallback(endpoint);
        _fallbackEndpoint = endpoint;
        _lastBatch = [endpoint];
        return endpoint;
    }

    internal RouteEndpoint GroupFallback(string prefix, RouteHandler handler, Func<IServiceProvider, IMiddleware>[] middlewares)
    {
        if (string.IsNullOrEmpty(prefix) || prefix == "/") return SetFallback(handler, middlewares);
        var endpoint = NewEndpoint("GET", prefix + "/{fallbackPlaceholder}", handler, middlewares);
        endpoint.IsFallback = true;
        RegisterFallback(endpoint);
        (_groupFallbacks ??= []).Add((prefix.TrimEnd('/') + "/", endpoint));
        _lastBatch = [endpoint];
        return endpoint;
    }

    private void RegisterFallback(RouteEndpoint endpoint)
    {
        RouteBindingValidator.Validate(endpoint.Method, endpoint.Template, endpoint.Handler, endpoint);
        _endpoints.Add(endpoint);
    }

    internal RouteMatch MatchFallback(string path)
    {
        var fallback = FindFallback(path);
        if (fallback == null) return default;
        var start = fallback.Template.Length - "{fallbackPlaceholder}".Length;
        var values = new RouteValues(path);
        values.Add("fallbackPlaceholder", start, path.Length - start);
        return new RouteMatch(fallback, values);
    }

    private RouteEndpoint? FindFallback(string path)
    {
        if (_groupFallbacks != null)
            foreach (var (prefix, endpoint) in _groupFallbacks)
                if (path.StartsWith(prefix, StringComparison.Ordinal)) return endpoint;
        return _fallbackEndpoint;
    }

    public void Map(string method, string template, RouteHandler handler, params Func<IServiceProvider, IMiddleware>[] middlewares)
    {
        var normalizedMethod = method.ToUpperInvariant();
        var normalizedTemplate = NormalizeTemplate(template);
        var endpoint = NewEndpoint(normalizedMethod, normalizedTemplate, handler, middlewares);
        if (DeferredValidationErrors is null)
        {
            RouteBindingValidator.Validate(normalizedMethod, normalizedTemplate, handler, endpoint);
        }
        else
        {
            // Build(args) with --routes: keep the error and map the route anyway, so the listing shows it.
            try
            {
                RouteBindingValidator.Validate(normalizedMethod, normalizedTemplate, handler, endpoint);
            }
            catch (InvalidOperationException error)
            {
                DeferredValidationErrors.Add(error.Message);
            }
        }
        var tree = GetOrCreateTree(normalizedMethod);
        // Laravel keys routes by method and URI (binding fields stripped), so a re-registration replaces the earlier
        // route whatever constraints either carries. Fluent constraints arrive after Map, so the replacement happens here.
        var key = RouteKey(normalizedTemplate);
        for (var i = _endpoints.Count - 1; i >= 0; i--)
        {
            var existing = _endpoints[i];
            if (existing.IsFallback || existing.Method != normalizedMethod || RouteKey(existing.Template) != key)
                continue;
            tree.Remove(existing);
            _endpoints.RemoveAt(i);
        }
        tree.Insert(normalizedTemplate, endpoint, _globalPatterns);
        _endpoints.Add(endpoint);
        _lastBatch = null;
    }

    public RouteMatch Match(string method, string path)
    {
        var tree = GetTreeFast(method);
        var match = tree is null ? default : tree.Match(path);
        if (!match.IsMatch && string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase))
            match = _getTree.Match(path);
        return match;
    }

    /// <summary>
    /// Checks all registered HTTP method trees for <paramref name="path"/> and builds Laravel's <c>Allow</c> header
    /// in canonical verb order (<c>GET, HEAD, POST, PUT, PATCH, DELETE</c> + any other registered methods).
    /// Returns <see langword="null"/> if no route matches <paramref name="path"/> under any method.
    /// Called only on route miss (405 / OPTIONS), never on the hot path.
    /// </summary>
    internal string? GetAllowedMethods(string path, bool includeSpaces)
    {
        // Canonical order matches Laravel's Router::$verbs: GET, HEAD, POST, PUT, PATCH, DELETE, OPTIONS
        var hasGet = FindFallback(path) is not null || _getTree.Match(path).IsMatch;
        var hasHead = hasGet || (_otherTrees is not null && _otherTrees.TryGetValue("HEAD", out var headTree) && headTree.Match(path).IsMatch);
        var hasPost = _postTree.Match(path).IsMatch;
        var hasPut = _putTree.Match(path).IsMatch;
        var hasPatch = _patchTree.Match(path).IsMatch;
        var hasDelete = _deleteTree.Match(path).IsMatch;

        List<string>? extra = null;
        if (_otherTrees is not null)
        {
            foreach (var (verb, tree) in _otherTrees)
            {
                if (string.Equals(verb, "HEAD", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (tree.Match(path).IsMatch)
                    (extra ??= []).Add(verb);
            }
        }

        if (!hasGet && !hasHead && !hasPost && !hasPut && !hasPatch && !hasDelete && extra is null)
            return null;

        var sep = includeSpaces ? ", " : ",";
        var sb = new System.Text.StringBuilder(32);
        void AppendVerb(string verb)
        {
            if (sb.Length > 0) sb.Append(sep);
            sb.Append(verb);
        }

        if (hasGet) AppendVerb("GET");
        if (hasHead) AppendVerb("HEAD");
        if (hasPost) AppendVerb("POST");
        if (hasPut) AppendVerb("PUT");
        if (hasPatch) AppendVerb("PATCH");
        if (hasDelete) AppendVerb("DELETE");
        if (extra is not null)
        {
            foreach (var verb in extra)
                AppendVerb(verb);
        }

        return sb.ToString();
    }

    public IRouter Get(string template, RouteHandler handler, params Func<IServiceProvider, IMiddleware>[] middlewares)
    {
        Map("GET", template, handler, middlewares);
        return this;
    }

    public IRouter Post(string template, RouteHandler handler, params Func<IServiceProvider, IMiddleware>[] middlewares)
    {
        Map("POST", template, handler, middlewares);
        return this;
    }

    public IRouter Put(string template, RouteHandler handler, params Func<IServiceProvider, IMiddleware>[] middlewares)
    {
        Map("PUT", template, handler, middlewares);
        return this;
    }

    public IRouter Patch(string template, RouteHandler handler, params Func<IServiceProvider, IMiddleware>[] middlewares)
    {
        Map("PATCH", template, handler, middlewares);
        return this;
    }

    public IRouter Delete(string template, RouteHandler handler, params Func<IServiceProvider, IMiddleware>[] middlewares)
    {
        Map("DELETE", template, handler, middlewares);
        return this;
    }

    public RouteGroupBuilder Prefix(string prefix)
        => new(this, prefix, []);

    public RouteGroupBuilder Middleware<TMiddleware>() where TMiddleware : class, IMiddleware
        => new(this, string.Empty, [MiddlewareFactory.For<TMiddleware>()]);

    private RadixTree? GetTreeFast(string method)
    {
        if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase)) return _getTree;
        if (string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase)) return _postTree;
        if (string.Equals(method, "PUT", StringComparison.OrdinalIgnoreCase)) return _putTree;
        if (string.Equals(method, "PATCH", StringComparison.OrdinalIgnoreCase)) return _patchTree;
        if (string.Equals(method, "DELETE", StringComparison.OrdinalIgnoreCase)) return _deleteTree;

        if (_otherTrees is not null && _otherTrees.TryGetValue(method, out var tree))
            return tree;

        return null;
    }

    private RadixTree GetOrCreateTree(string normalizedMethod)
    {
        return normalizedMethod switch
        {
            "GET" => _getTree,
            "POST" => _postTree,
            "PUT" => _putTree,
            "PATCH" => _patchTree,
            "DELETE" => _deleteTree,
            _ => (_otherTrees ??= new Dictionary<string, RadixTree>(StringComparer.OrdinalIgnoreCase))
                .TryGetValue(normalizedMethod, out var existing)
                ? existing
                : (_otherTrees[normalizedMethod] = new RadixTree())
        };
    }

    /// <summary>The route's identity as Laravel's route collection keys it: the URI with <c>:field</c> or <c>:type</c> removed from each parameter.</summary>
    private static string RouteKey(string template)
    {
        if (template.IndexOf(':') < 0) return template;
        var sb = new System.Text.StringBuilder(template.Length);
        var inParam = false;
        var skipping = false;
        foreach (var c in template)
        {
            if (c == '{') inParam = true;
            else if (c == '}') inParam = skipping = false;
            else if (c == '?' && inParam) skipping = false;
            else if (c == ':' && inParam) skipping = true;
            if (!skipping) sb.Append(c);
        }
        return sb.ToString();
    }

    private static string NormalizeTemplate(string template)
    {
        if (string.IsNullOrWhiteSpace(template) || template == "/")
            return "/";

        var trimmed = template.Trim();
        if (!trimmed.StartsWith('/'))
            trimmed = "/" + trimmed;

        if (trimmed.Length > 1 && trimmed.EndsWith('/'))
            trimmed = trimmed.TrimEnd('/');

        return trimmed;
    }

    private sealed class RadixTree
    {
        private readonly RadixNode _root = new(string.Empty);

        public void Insert(string template, RouteEndpoint endpoint, Dictionary<string, RouteParameterConstraint>? globalPatterns)
        {
            var tokens = Tokenize(template);

            // Record custom binding fields ({post:slug}) and apply global patterns.
            var paramIndex = 0;
            for (var i = 0; i < tokens.Count; i++)
            {
                var token = tokens[i];
                if (!token.IsParam) continue;
                if (token.BindingField is not null)
                {
                    if (!endpoint.HasModel(token.Text))
                        throw new FormatException($"Unknown constraint ':{token.BindingField}' on '{token.Text}'. Binding fields require a generated route model.");
                    endpoint.SetBindingField(token.Text, token.BindingField);
                    // Laravel auto-scopes bindings when a child (2nd+) parameter declares a custom binding key.
                    if (paramIndex > 0 && endpoint.ScopeBindingsEnabled is null)
                        endpoint.ScopeBindingsEnabled = true;
                }
                if (globalPatterns is not null && globalPatterns.TryGetValue(token.Text, out var pattern))
                    endpoint.SetConstraint(token.Text, pattern);
                paramIndex++;
            }

            // Expand optional trailing segments at registration time so match time stays O(L) and 0-allocation.
            // For example, /archive/{year?}/{month?} inserts /archive, /archive/{year}, and /archive/{year}/{month}.
            var firstOptional = -1;
            for (var i = 0; i < tokens.Count; i++)
            {
                if (tokens[i].IsParam && tokens[i].IsOptional)
                {
                    firstOptional = i;
                    break;
                }
            }

            if (firstOptional < 0)
            {
                InsertTokens(_root, tokens, 0, endpoint);
                return;
            }

            for (int i = firstOptional; i < tokens.Count; i++)
                if ((i - firstOptional) % 2 == 0 ? !tokens[i].IsOptional : tokens[i].Text != "/")
                    throw new FormatException("Optional route parameters must be trailing segments.");

            // Insert full template first, then each shorter prefix where an optional parameter (and its preceding '/') is omitted.
            InsertTokens(_root, tokens, 0, endpoint);
            for (var cut = tokens.Count - 1; cut >= firstOptional; cut--)
            {
                if (!(tokens[cut].IsParam && tokens[cut].IsOptional))
                    continue;
                var prefixTokens = TrimTrailingSlash(tokens, cut);
                InsertTokens(_root, prefixTokens, 0, endpoint);
            }
        }

        /// <summary>Removes every reference to <paramref name="endpoint"/>, including optional-segment expansions. Registration time only.</summary>
        public void Remove(RouteEndpoint endpoint) => RemoveFrom(_root, endpoint);

        private static void RemoveFrom(RadixNode node, RouteEndpoint endpoint)
        {
            node.RemoveEndpoint(endpoint);
            if (node.StaticChildren is not null)
                foreach (var child in node.StaticChildren) RemoveFrom(child, endpoint);
            if (node.ParamChildren is not null)
                foreach (var child in node.ParamChildren) RemoveFrom(child, endpoint);
        }

        private static List<RouteToken> TrimTrailingSlash(List<RouteToken> tokens, int count)
        {
            var result = new List<RouteToken>(count);
            for (var i = 0; i < count; i++)
                result.Add(tokens[i]);

            if (result.Count > 0 && !result[^1].IsParam)
            {
                var last = result[^1];
                if (last.Text == "/")
                {
                    if (result.Count == 1)
                        return result; // Keep root "/"
                    result.RemoveAt(result.Count - 1);
                }
                else if (last.Text.EndsWith('/'))
                {
                    result[^1] = last with { Text = last.Text[..^1] };
                }
            }
            return result;
        }

        public RouteMatch Match(string path)
        {
            var len = path.Length;
            if (len == 0)
                return default;

            // Normalize trailing slash (except root "/")
            if (len > 1 && path[len - 1] == '/')
                len--;

            var values = new RouteValues(path);
            var endpoint = MatchNode(_root, path, 0, len, ref values);
            return endpoint is not null ? new RouteMatch(endpoint, values) : default;
        }

        private static RouteEndpoint? MatchNode(
            RadixNode node,
            string path,
            int pos,
            int end,
            ref RouteValues values)
        {
            if (pos == end)
                return MatchEndpointAtLeaf(node, values);

            // 1. Static children take priority over parameterized children
            var staticChildren = node.StaticChildren;
            if (staticChildren is not null)
            {
                var firstChar = path[pos];
                for (var i = 0; i < staticChildren.Length; i++)
                {
                    var child = staticChildren[i];
                    var prefix = child.Prefix;
                    if (prefix[0] != firstChar)
                        continue;

                    var remaining = end - pos;
                    if (remaining < prefix.Length)
                        continue;

                    if (path.AsSpan(pos, prefix.Length).SequenceEqual(prefix.AsSpan()))
                    {
                        var matched = MatchNode(child, path, pos + prefix.Length, end, ref values);
                        if (matched is not null)
                            return matched;
                    }
                }
            }

            // 2. Parameterized children (typed constraints are ordered before untyped)
            var paramChildren = node.ParamChildren;
            if (paramChildren is not null)
            {
                var segStart = pos;
                var slashOffset = path.AsSpan(pos, end - pos).IndexOf('/');
                var segEnd = slashOffset >= 0 ? pos + slashOffset : end;
                var segLen = segEnd - segStart;

                if (segLen > 0)
                {
                    var segSpan = path.AsSpan(segStart, segLen);
                    for (var i = 0; i < paramChildren.Length; i++)
                    {
                        var paramChild = paramChildren[i];
                        if (!SatisfiesConstraint(segSpan, paramChild.Constraint))
                            continue;

                        var snapshot = values;
                        snapshot.Add(paramChild.ParamName!, segStart, segLen);

                        var matched = MatchNode(paramChild, path, segEnd, end, ref snapshot);
                        if (matched is null && segEnd < end && paramChild.Constraint == RouteParamConstraint.None)
                        {
                            // Only a terminal parameter with an explicit regex may consume slashes.
                            snapshot = values;
                            snapshot.Add(paramChild.ParamName!, segStart, end - segStart);
                            matched = MatchEndpointAtLeaf(paramChild, snapshot, paramChild.ParamName);
                        }
                        if (matched is not null)
                        {
                            values = snapshot;
                            return matched;
                        }
                    }
                }
            }

            return null;
        }

        private static bool SatisfiesConstraint(ReadOnlySpan<char> segment, RouteParamConstraint constraint)
        {
            return constraint switch
            {
                RouteParamConstraint.None => true,
                RouteParamConstraint.Int => int.TryParse(segment, NumberStyles.Integer, CultureInfo.InvariantCulture, out _),
                RouteParamConstraint.Long => long.TryParse(segment, NumberStyles.Integer, CultureInfo.InvariantCulture, out _),
                RouteParamConstraint.Guid => Guid.TryParse(segment, out _),
                _ => false
            };
        }

        private static RouteEndpoint? MatchEndpointAtLeaf(RadixNode node, in RouteValues values, string? catchAll = null)
        {
            var endpoint = node.Endpoint;
            if (endpoint != null && (catchAll == null || endpoint.HasRegex(catchAll)) && (!endpoint.HasConstraints || endpoint.SatisfiesConstraints(values)))
                return endpoint;
            var extra = node.ExtraEndpoints;
            if (extra is not null)
            {
                for (var i = extra.Length - 1; i >= 0; i--)
                {
                    var candidate = extra[i];
                    if ((catchAll == null || candidate.HasRegex(catchAll)) && (!candidate.HasConstraints || candidate.SatisfiesConstraints(values)))
                        return candidate;
                }
            }

            return null;
        }

        private static void InsertTokens(RadixNode current, List<RouteToken> tokens, int index, RouteEndpoint endpoint)
        {
            if (index == tokens.Count)
            {
                current.SetEndpoint(endpoint);
                return;
            }

            var token = tokens[index];
            if (token.IsParam)
            {
                var paramChild = current.GetOrAddParamChild(token.Text, token.Constraint);
                InsertTokens(paramChild, tokens, index + 1, endpoint);
                return;
            }

            InsertStatic(current, token.Text, tokens, index + 1, endpoint);
        }

        private static void InsertStatic(RadixNode parent, string text, List<RouteToken> tokens, int nextTokenIndex, RouteEndpoint endpoint)
        {
            if (parent.StaticChildren is not null)
            {
                for (var i = 0; i < parent.StaticChildren.Length; i++)
                {
                    var child = parent.StaticChildren[i];
                    var lcp = LongestCommonPrefix(child.Prefix, text);
                    if (lcp == 0)
                        continue;

                    if (lcp < child.Prefix.Length)
                    {
                        // Split existing child node at lcp
                        var splitChild = new RadixNode(child.Prefix[lcp..])
                        {
                            Endpoint = child.Endpoint,
                            ExtraEndpoints = child.ExtraEndpoints,
                            StaticChildren = child.StaticChildren,
                            ParamChildren = child.ParamChildren
                        };

                        child.Prefix = child.Prefix[..lcp];
                        child.Endpoint = null;
                        child.ExtraEndpoints = null;
                        child.StaticChildren = [splitChild];
                        child.ParamChildren = null;
                    }

                    if (lcp == text.Length)
                    {
                        InsertTokens(child, tokens, nextTokenIndex, endpoint);
                    }
                    else
                    {
                        InsertStatic(child, text[lcp..], tokens, nextTokenIndex, endpoint);
                    }
                    return;
                }
            }

            var newNode = new RadixNode(text);
            parent.AddStaticChild(newNode);
            InsertTokens(newNode, tokens, nextTokenIndex, endpoint);
        }

        private static int LongestCommonPrefix(string a, string b)
        {
            var max = Math.Min(a.Length, b.Length);
            var i = 0;
            while (i < max && a[i] == b[i])
                i++;
            return i;
        }

        private static List<RouteToken> Tokenize(string template)
        {
            var tokens = new List<RouteToken>(4);
            var i = 0;
            while (i < template.Length)
            {
                var openBrace = template.IndexOf('{', i);
                if (openBrace < 0)
                {
                    tokens.Add(new RouteToken(template[i..], false, RouteParamConstraint.None, false, null));
                    break;
                }

                if (openBrace > i)
                {
                    tokens.Add(new RouteToken(template[i..openBrace], false, RouteParamConstraint.None, false, null));
                }

                var closeBrace = template.IndexOf('}', openBrace + 1);
                if (closeBrace < 0)
                    throw new FormatException($"Unclosed route parameter brace in template '{template}'.");

                var inner = template.AsSpan(openBrace + 1, closeBrace - openBrace - 1);
                var isOptional = inner.EndsWith("?");
                if (isOptional) inner = inner[..^1];
                var colonIdx = inner.IndexOf(':');
                ReadOnlySpan<char> nameSpan;
                RouteParamConstraint constraint = RouteParamConstraint.None;
                string? bindingField = null;

                if (colonIdx >= 0)
                {
                    nameSpan = inner[..colonIdx];
                    var afterColon = inner[(colonIdx + 1)..];
                    if (TryParseBuiltInConstraint(afterColon, out var parsedConstraint))
                    {
                        constraint = parsedConstraint;
                    }
                    else
                    {
                        // Custom model binding key such as {post:slug}
                        if (afterColon.IsEmpty)
                            throw new FormatException($"Empty constraint or binding key in template '{template}'.");
                        bindingField = new string(afterColon);
                    }
                }
                else
                {
                    nameSpan = inner;
                }

                if (nameSpan.IsEmpty)
                    throw new FormatException($"Empty route parameter name in template '{template}'.");

                tokens.Add(new RouteToken(new string(nameSpan), true, constraint, isOptional, bindingField));
                i = closeBrace + 1;
            }

            return tokens;
        }

        private static bool TryParseBuiltInConstraint(ReadOnlySpan<char> constraint, out RouteParamConstraint parsed)
        {
            if (constraint.Equals("int", StringComparison.OrdinalIgnoreCase)) { parsed = RouteParamConstraint.Int; return true; }
            if (constraint.Equals("long", StringComparison.OrdinalIgnoreCase)) { parsed = RouteParamConstraint.Long; return true; }
            if (constraint.Equals("guid", StringComparison.OrdinalIgnoreCase)) { parsed = RouteParamConstraint.Guid; return true; }
            if (constraint.Equals("string", StringComparison.OrdinalIgnoreCase)) { parsed = RouteParamConstraint.None; return true; }
            parsed = RouteParamConstraint.None;
            return false;
        }
    }

    private readonly record struct RouteToken(string Text, bool IsParam, RouteParamConstraint Constraint, bool IsOptional, string? BindingField);

    private sealed class RadixNode
    {
        public string Prefix;
        public string? ParamName;
        public RouteParamConstraint Constraint;
        public RouteEndpoint? Endpoint;
        public RouteEndpoint[]? ExtraEndpoints;
        public RadixNode[]? StaticChildren;
        public RadixNode[]? ParamChildren;

        public RadixNode(string prefix)
        {
            Prefix = prefix;
        }

        public void SetEndpoint(RouteEndpoint endpoint)
        {
            if (Endpoint is null)
            {
                Endpoint = endpoint;
                return;
            }
            if (ReferenceEquals(Endpoint, endpoint))
                return;

            // Keep earlier endpoints in registration order for fluent constraints added after mapping.
            if (ExtraEndpoints is null)
            {
                ExtraEndpoints = [Endpoint];
            }
            else
            {
                var next = new RouteEndpoint[ExtraEndpoints.Length + 1];
                Array.Copy(ExtraEndpoints, next, ExtraEndpoints.Length);
                next[^1] = Endpoint;
                ExtraEndpoints = next;
            }
            Endpoint = endpoint;
        }

        public void RemoveEndpoint(RouteEndpoint endpoint)
        {
            if (ExtraEndpoints is not null && Array.IndexOf(ExtraEndpoints, endpoint) >= 0)
            {
                var kept = Array.FindAll(ExtraEndpoints, e => !ReferenceEquals(e, endpoint));
                ExtraEndpoints = kept.Length == 0 ? null : kept;
            }
            if (!ReferenceEquals(Endpoint, endpoint))
                return;
            if (ExtraEndpoints is null)
            {
                Endpoint = null;
                return;
            }
            Endpoint = ExtraEndpoints[^1];
            ExtraEndpoints = ExtraEndpoints.Length == 1 ? null : ExtraEndpoints[..^1];
        }

        public void AddStaticChild(RadixNode child)
        {
            if (StaticChildren is null)
            {
                StaticChildren = [child];
                return;
            }

            var next = new RadixNode[StaticChildren.Length + 1];
            Array.Copy(StaticChildren, next, StaticChildren.Length);
            next[^1] = child;
            StaticChildren = next;
        }

        public RadixNode GetOrAddParamChild(string paramName, RouteParamConstraint constraint)
        {
            if (ParamChildren is not null)
            {
                for (var i = 0; i < ParamChildren.Length; i++)
                {
                    var existing = ParamChildren[i];
                    if (existing.Constraint == constraint &&
                        string.Equals(existing.ParamName, paramName, StringComparison.OrdinalIgnoreCase))
                    {
                        return existing;
                    }
                }
            }

            var created = new RadixNode(string.Empty)
            {
                ParamName = paramName,
                Constraint = constraint
            };

            if (ParamChildren is null)
            {
                ParamChildren = [created];
                return created;
            }

            // Keep constrained parameters before unconstrained catch-all parameters
            var list = new List<RadixNode>(ParamChildren) { created };
            list.Sort(static (a, b) =>
            {
                var aHas = a.Constraint != RouteParamConstraint.None ? 0 : 1;
                var bHas = b.Constraint != RouteParamConstraint.None ? 0 : 1;
                return aHas.CompareTo(bHas);
            });
            ParamChildren = list.ToArray();
            return created;
        }
    }
}
