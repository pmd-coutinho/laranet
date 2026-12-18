using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LaraNet.Core.Routing;
using LaraNet.Core.Scheduling;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Core.Cli;

/// <summary>One row of <c>route:list</c>: Laravel's <c>getRouteInformation</c>.</summary>
internal sealed record RouteListRow(string? Domain, string Method, string Uri, string? Name, string Action, IReadOnlyList<string> Middleware, string? Path, bool Vendor);

/// <summary>The filters, sort and layout of <c>route:list</c>.</summary>
internal sealed record RouteListOptions
{
    public string? Method { get; init; }
    public string? Action { get; init; }
    public string? Name { get; init; }
    public string? Domain { get; init; }
    public string? Middleware { get; init; }
    public string? Path { get; init; }
    public string? ExceptPath { get; init; }
    public bool Reverse { get; init; }
    public string? Sort { get; init; } = "uri";
    public bool ExceptVendor { get; init; }
    public bool OnlyVendor { get; init; }
    public bool Json { get; init; }

    /// <summary>The namespace stripped from actions in the terminal listing (Laravel's <c>App\Http\Controllers</c>).</summary>
    public string? RootControllerNamespace { get; init; }
}

/// <summary>
/// <c>route:list</c>, ported from Laravel 12's <c>RouteListCommand</c>, over M21's route table. It replaces M7's
/// <c>--routes</c> flag: <c>route:list -vv</c> prints LaraNet's detailed binding listing instead, and <c>--routes</c> stays as its deprecated alias.
/// </summary>
internal static partial class RouteListCommand
{
    private static readonly Dictionary<string, string> VerbColors = new(StringComparer.Ordinal)
    {
        ["ANY"] = "red",
        ["GET"] = "blue",
        ["HEAD"] = "#6C7280",
        ["OPTIONS"] = "#6C7280",
        ["POST"] = "yellow",
        ["PUT"] = "yellow",
        ["PATCH"] = "yellow",
        ["DELETE"] = "red",
    };

    private static readonly string[] VerbOrder = ["GET", "HEAD", "POST", "PUT", "PATCH", "DELETE", "OPTIONS"];

    /// <summary>The command.</summary>
    public static CommandDescriptor Descriptor() => CommandDescriptor.Parse(
        "route:list {--json : Output the route list as JSON} {--method= : Filter the routes by method} {--action= : Filter the routes by action} " +
        "{--name= : Filter the routes by name} {--domain= : Filter the routes by domain} {--middleware= : Filter the routes by middleware} " +
        "{--path= : Only show routes matching the given path pattern} {--except-path= : Do not display the routes matching the given path pattern} " +
        "{--r|reverse : Reverse the ordering of the routes} {--sort=uri : The column (domain, method, uri, name, action, middleware, definition) to sort by} " +
        "{--except-vendor : Do not display routes defined by vendor packages} {--only-vendor : Only display routes defined by vendor packages}",
        static _ => new Handler(), "List all registered routes");

    /// <summary>
    /// The rows for the application's routes, in definition order. A GET route lists as <c>GET|HEAD</c> (the router answers HEAD
    /// for it), and consecutive endpoints of one action on one template (a resource's PUT and PATCH) merge into one row.
    /// </summary>
    public static IReadOnlyList<RouteListRow> Rows(IReadOnlyList<RouteEndpoint> endpoints, IServiceProvider? services = null)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var described = RouteListing.Describe(endpoints, [], services);
        var rows = new List<(RouteEndpoint Endpoint, HashSet<string> Methods, RouteDescription Description)>();
        for (var i = 0; i < endpoints.Count; i++)
        {
            var endpoint = endpoints[i];
            var method = endpoint.Method.ToUpperInvariant();
            if (rows.Count > 0 && rows[^1] is var last && last.Endpoint.Template == endpoint.Template && last.Endpoint.Name == endpoint.Name
                && last.Endpoint.Handler.Method == endpoint.Handler.Method && last.Description.Handler == described[i].Handler && !last.Methods.Contains(method))
            {
                last.Methods.Add(method);
                continue;
            }
            var methods = new HashSet<string>(StringComparer.Ordinal) { method };
            if (method == "GET")
                methods.Add("HEAD");
            rows.Add((endpoint, methods, described[i]));
        }
        return rows.Select(r =>
        {
            var description = r.Description;
            var methods = string.Join('|', r.Methods.OrderBy(static m => Array.IndexOf(VerbOrder, m) is var i && i < 0 ? int.MaxValue : i).ThenBy(static m => m, StringComparer.Ordinal));
            var uri = r.Endpoint.Template.Trim('/') is { Length: > 0 } trimmed ? trimmed : "/";
            string action;
            string? path = null;
            var vendor = false;
            if (description.IsGenerated && description.Controller is { } controller)
            {
                var methodName = description.Handler[(description.Handler.LastIndexOf('.') + 1)..];
                action = controller.ServiceType.Name + "@" + methodName;
                vendor = IsVendor(controller.ServiceType.Assembly.GetName().Name);
            }
            else
            {
                action = "Closure";
                path = description.Handler;
                vendor = IsVendor(r.Endpoint.Handler.Method.DeclaringType?.Assembly.GetName().Name);
            }
            var middleware = description.Middleware.Where(static m => m.Stage != RouteMiddlewareStage.Global).Select(static m => m.Name).ToList();
            return new RouteListRow(null, methods, uri, r.Endpoint.Name, action, middleware, path, vendor);
        }).ToList();
    }

    // A route a LaraNet package defines (Laravel's routes from vendor/).
    private static bool IsVendor(string? assembly) => assembly is not null && assembly.StartsWith("LaraNet.", StringComparison.Ordinal);

    /// <summary>Filters, sorts and renders <paramref name="rows"/> as Laravel's <c>route:list</c> does.</summary>
    public static int Render(ConsoleOutput output, IReadOnlyList<RouteListRow> rows, RouteListOptions options)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(options);
        var components = new ConsoleComponents(output);
        if (rows.Count == 0)
        {
            components.Error("Your application doesn't have any routes.");
            return 0;
        }
        var routes = rows.Where(r => Keep(r, options)).ToList();
        routes = Sort(routes, options.Sort ?? "uri");
        if (options.Reverse)
            routes.Reverse();
        if (routes.Count == 0)
        {
            components.Error("Your application doesn't have any routes matching the given criteria.");
            return 0;
        }
        if (options.Json)
            output.WriteLine(OutputFormatter.Escape(Json(routes)));
        else
            output.WriteLines(ForCli(output, routes, options));
        return 0;
    }

    private static bool Keep(RouteListRow route, RouteListOptions o)
    {
        var middleware = string.Join('\n', route.Middleware);
        if ((!string.IsNullOrEmpty(o.Name) && !(route.Name ?? "").Contains(o.Name, StringComparison.Ordinal))
            || (!string.IsNullOrEmpty(o.Action) && !route.Action.Contains(o.Action, StringComparison.Ordinal))
            || (!string.IsNullOrEmpty(o.Path) && !route.Uri.Contains(o.Path, StringComparison.Ordinal))
            || (!string.IsNullOrEmpty(o.Method) && !route.Method.Contains(o.Method.ToUpperInvariant(), StringComparison.Ordinal))
            || (!string.IsNullOrEmpty(o.Domain) && !(route.Domain ?? "").Contains(o.Domain, StringComparison.Ordinal))
            || (!string.IsNullOrEmpty(o.Middleware) && !middleware.Contains(o.Middleware, StringComparison.Ordinal))
            || (o.ExceptVendor && route.Vendor)
            || (o.OnlyVendor && !route.Vendor))
            return false;
        if (!string.IsNullOrEmpty(o.ExceptPath))
        {
            foreach (var path in o.ExceptPath.Split(','))
            {
                if (route.Uri.Contains(path, StringComparison.Ordinal))
                    return false;
            }
        }
        return true;
    }

    // Collection::sortBy (stable; PHP compares strings, null sorts first). "definition" keeps the order.
    private static List<RouteListRow> Sort(List<RouteListRow> routes, string sort)
    {
        if (sort == "definition")
            return routes;
        var keys = sort.Split(',');
        return [.. routes.Order(Comparer<RouteListRow>.Create((a, b) =>
        {
            foreach (var key in keys)
            {
                var c = string.CompareOrdinal(Column(a, key), Column(b, key));
                if (c != 0)
                    return c;
            }
            return 0;
        }))];
    }

    private static string? Column(RouteListRow row, string column) => column switch
    {
        "domain" => row.Domain,
        "method" => row.Method,
        "uri" => row.Uri,
        "name" => row.Name,
        "action" => row.Action,
        "middleware" => string.Join('\n', row.Middleware),
        "path" => row.Path,
        _ => null,
    };

    private static string Json(List<RouteListRow> routes)
    {
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Encoder = ScheduleCommands.PhpJsonEncoder.Instance }))
        {
            json.WriteStartArray();
            foreach (var route in routes)
            {
                json.WriteStartObject();
                Write(json, "domain", route.Domain);
                json.WriteString("method", route.Method);
                json.WriteString("uri", route.Uri);
                Write(json, "name", route.Name);
                json.WriteString("action", route.Action);
                json.WriteStartArray("middleware");
                foreach (var m in route.Middleware)
                    json.WriteStringValue(m);
                json.WriteEndArray();
                Write(json, "path", route.Path);
                json.WriteEndObject();
            }
            json.WriteEndArray();
        }
        return Encoding.UTF8.GetString(stream.ToArray());

        static void Write(Utf8JsonWriter json, string name, string? value)
        {
            if (value is null)
                json.WriteNull(name);
            else
                json.WriteString(name, value);
        }
    }

    private static string FormatAction(RouteListRow route, RouteListOptions options)
    {
        var name = route.Name;
        if (route.Action == "Closure")
        {
            if (name is not null && route.Path is not null)
                return name + "   " + route.Path;
            return name ?? route.Path ?? "";
        }
        var prefix = name is null ? "" : name + "   ";
        if (options.RootControllerNamespace is { Length: > 0 } root && route.Action.StartsWith(root, StringComparison.Ordinal))
            return prefix + route.Action[(root.Length + 1)..];
        return prefix + route.Action;
    }

    private static List<string> ForCli(ConsoleOutput output, List<RouteListRow> routes, RouteListOptions options)
    {
        var width = output.Width;
        var shaped = routes.Select(r => (
            Action: FormatAction(r, options),
            Method: r.Method == "GET|HEAD|POST|PUT|PATCH|DELETE|OPTIONS" ? "ANY" : r.Method,
            Uri: r.Domain is { Length: > 0 } domain ? domain + "/" + r.Uri.TrimStart('/') : r.Uri,
            r.Middleware)).ToList();
        // Collection::max on strings: the greatest string, not the longest.
        var maxMethod = shaped.Select(static s => s.Method).Max(StringComparer.Ordinal)!.Length;
        var lines = new List<string> { "" };
        foreach (var (actionText, method, uri, middleware) in shaped)
        {
            var action = actionText;
            var spaces = new string(' ', Math.Max(maxMethod + 6 - method.Length, 0));
            var dots = new string('.', Math.Max(width - (method + spaces + uri + action).Length - 6 - (action.Length > 0 ? 1 : 0), 0));
            dots = dots.Length == 0 ? dots : " " + dots;
            if (action.Length > 0 && !output.IsVerbose && (method + spaces + uri + action + dots).Length > width - 6)
                action = Substr(action, width - 7 - (method + spaces + uri + dots).Length) + "…";
            var coloured = string.Join("<fg=#6C7280>|</>", method.Split('|').Select(static m => $"<fg={(VerbColors.TryGetValue(m, out var colour) ? colour : "default")}>{m}</>"));
            lines.Add($"  <fg=white;options=bold>{coloured}</> {spaces}<fg=white>{Parameter().Replace(OutputFormatter.Escape(uri), "<fg=yellow>$1</>")}</><fg=#6C7280>{dots} {OutputFormatter.Escape(action).Replace("   ", " › ", StringComparison.Ordinal)}</>");
            if (output.IsVerbose && middleware.Count > 0)
                lines.Add("<fg=#6C7280>" + string.Join('\n', middleware.Select(m => $"         {new string(' ', maxMethod)}⇂ {OutputFormatter.Escape(m)}")) + "</>");
        }
        lines.Add("");
        var count = $"Showing [{routes.Count.ToString(CultureInfo.InvariantCulture)}] routes";
        lines.Add(new string(' ', Math.Max(width - count.Length - 2, 0)) + $"<fg=blue;options=bold>{count}</>");
        lines.Add("");
        return lines;
    }

    // PHP substr with a negative length counts from the end.
    private static string Substr(string text, int length)
    {
        if (length < 0)
            length = Math.Max(text.Length + length, 0);
        return text[..Math.Min(length, text.Length)];
    }

    [GeneratedRegex(@"(\{[^}]+\})")]
    private static partial Regex Parameter();

    /// <summary>Reads the options from a command's input.</summary>
    public static RouteListOptions Options(Command command)
    {
        ArgumentNullException.ThrowIfNull(command);
        return new RouteListOptions
        {
            Method = command.Option("method"),
            Action = command.Option("action"),
            Name = command.Option("name"),
            Domain = command.Option("domain"),
            Middleware = command.Option("middleware"),
            Path = command.Option("path"),
            ExceptPath = command.Option("except-path"),
            Reverse = command.Flag("reverse"),
            Sort = command.Option("sort"),
            ExceptVendor = command.Flag("except-vendor"),
            OnlyVendor = command.Flag("only-vendor"),
            Json = command.Flag("json"),
        };
    }

    private sealed class Handler : Command
    {
        public override Task<int> HandleAsync()
        {
            var state = Services.GetService<RouteValidationErrors>();
            int code;
            // LaraNet's own detailed listing (services, lifetimes, binders) at -vv; --routes is its deprecated alias.
            if (Output.IsVeryVerbose && !Flag("json") && state?.Describe is { } describe)
            {
                Output.Write(OutputFormatter.Escape(RouteListing.Format(describe())));
                code = Success;
            }
            else
            {
                var router = Services.GetService<IRouter>();
                var rows = router is null ? [] : Rows(router.Endpoints, Services);
                code = Render(Output, rows, RouteListCommand.Options(this));
            }
            if (state is { Errors.Count: > 0 } errors)
            {
                // The same text as --routes (Application.WriteRoutes): a blank line, the header, then each error.
                var stderr = (Output.ErrorOutput ?? Output).Writer;
                stderr.WriteLine();
                if (errors.WriteErrors is { } write)
                {
                    write(stderr);
                }
                else
                {
                    foreach (var error in errors.Errors)
                    {
                        stderr.WriteLine();
                        stderr.WriteLine(error);
                    }
                }
                stderr.Flush();
                return Task.FromResult(Failure);
            }
            return Task.FromResult(code);
        }
    }
}

/// <summary>The startup check failures of an application built with <c>Build(args)</c>, for <c>route:list</c> to report.</summary>
internal sealed class RouteValidationErrors
{
    public IReadOnlyList<string> Errors { get; internal set; } = [];

    /// <summary>The application's detailed route descriptions, which <c>route:list -vv</c> prints.</summary>
    internal Func<IReadOnlyList<RouteDescription>>? Describe { get; set; }

    /// <summary>Writes <see cref="Errors"/> with the header <c>Application.WriteValidationErrors</c> uses.</summary>
    internal Action<TextWriter>? WriteErrors { get; set; }
}
