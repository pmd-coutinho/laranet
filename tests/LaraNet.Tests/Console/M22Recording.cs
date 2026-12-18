using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;

namespace LaraNet.Tests.Console;

/// <summary>
/// M22: what Laravel 12 does, recorded with PHP by <c>conformance/m22-laravel/run-laravel.sh</c> and committed, so these
/// tests need no PHP.
/// </summary>
internal static class M22Recording
{
    private static readonly Lazy<JsonNode> Recorded = new(() => JsonNode.Parse(File.ReadAllText(Path.Combine(Root(), "recorded", "laravel.json")))!);

    public static JsonNode Laravel => Recorded.Value;

    public static string Root([CallerFilePath] string path = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, "..", "..", "..", "conformance", "m22-laravel"));
}
