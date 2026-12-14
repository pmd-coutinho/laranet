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

    public IReadOnlyList<RouteEndpoint> Endpoints => _endpoints;

    /// <summary>Set by ApplicationBuilder.Build(args) under --routes: template binding errors are collected here instead of thrown.</summary>
    internal List<string>? DeferredValidationErrors { get; set; }

    public void Map(string method, string template, RouteHandler handler, params Func<IServiceProvider, IMiddleware>[] middlewares)
    {
        var normalizedMethod = method.ToUpperInvariant();
        var normalizedTemplate = NormalizeTemplate(template);
        if (DeferredValidationErrors is null)
        {
            RouteBindingValidator.Validate(normalizedMethod, normalizedTemplate, handler);
        }
        else
        {
            // Build(args) with --routes: keep the error and map the route anyway, so the listing shows it.
            try
            {
                RouteBindingValidator.Validate(normalizedMethod, normalizedTemplate, handler);
            }
            catch (InvalidOperationException error)
            {
                DeferredValidationErrors.Add(error.Message);
            }
        }
        var endpoint = new RouteEndpoint(normalizedMethod, normalizedTemplate, handler, middlewares);
        _endpoints.Add(endpoint);

        var tree = GetOrCreateTree(normalizedMethod);
        tree.Insert(normalizedTemplate, endpoint);
    }

    public RouteMatch Match(string method, string path)
    {
        var tree = GetTreeFast(method);
        if (tree is null)
            return default;

        return tree.Match(path);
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

        public void Insert(string template, RouteEndpoint endpoint)
        {
            var tokens = Tokenize(template);
            InsertTokens(_root, tokens, 0, endpoint);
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
                return node.Endpoint;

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

        private static void InsertTokens(RadixNode current, List<RouteToken> tokens, int index, RouteEndpoint endpoint)
        {
            if (index == tokens.Count)
            {
                current.Endpoint = endpoint;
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
                            StaticChildren = child.StaticChildren,
                            ParamChildren = child.ParamChildren
                        };

                        child.Prefix = child.Prefix[..lcp];
                        child.Endpoint = null;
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
                    tokens.Add(new RouteToken(template[i..], false, RouteParamConstraint.None));
                    break;
                }

                if (openBrace > i)
                {
                    tokens.Add(new RouteToken(template[i..openBrace], false, RouteParamConstraint.None));
                }

                var closeBrace = template.IndexOf('}', openBrace + 1);
                if (closeBrace < 0)
                    throw new FormatException($"Unclosed route parameter brace in template '{template}'.");

                var inner = template.AsSpan(openBrace + 1, closeBrace - openBrace - 1);
                var colonIdx = inner.IndexOf(':');
                string paramName;
                RouteParamConstraint constraint;

                if (colonIdx >= 0)
                {
                    paramName = new string(inner[..colonIdx]);
                    var constraintText = inner[(colonIdx + 1)..];
                    constraint = ParseConstraint(constraintText, template);
                }
                else
                {
                    paramName = new string(inner);
                    constraint = RouteParamConstraint.None;
                }

                tokens.Add(new RouteToken(paramName, true, constraint));
                i = closeBrace + 1;
            }

            return tokens;
        }

        private static RouteParamConstraint ParseConstraint(ReadOnlySpan<char> constraint, string template)
        {
            if (constraint.Equals("int", StringComparison.OrdinalIgnoreCase)) return RouteParamConstraint.Int;
            if (constraint.Equals("long", StringComparison.OrdinalIgnoreCase)) return RouteParamConstraint.Long;
            if (constraint.Equals("guid", StringComparison.OrdinalIgnoreCase)) return RouteParamConstraint.Guid;
            if (constraint.Equals("string", StringComparison.OrdinalIgnoreCase)) return RouteParamConstraint.None;

            throw new NotSupportedException($"Unsupported route constraint ':{constraint}' in template '{template}'.");
        }
    }

    private readonly record struct RouteToken(string Text, bool IsParam, RouteParamConstraint Constraint);

    private sealed class RadixNode
    {
        public string Prefix;
        public string? ParamName;
        public RouteParamConstraint Constraint;
        public RouteEndpoint? Endpoint;
        public RadixNode[]? StaticChildren;
        public RadixNode[]? ParamChildren;

        public RadixNode(string prefix)
        {
            Prefix = prefix;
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
