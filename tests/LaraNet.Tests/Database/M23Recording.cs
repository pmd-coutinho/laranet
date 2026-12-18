using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;

namespace LaraNet.Tests.Database;

/// <summary>
/// M23: what Laravel 12 does, recorded with PHP by <c>conformance/m23-laravel/run-laravel.sh</c> and committed, so these
/// tests need no PHP.
/// </summary>
internal static class M23Recording
{
    private static readonly Lazy<JsonNode> Recorded = new(() => JsonNode.Parse(File.ReadAllText(Path.Combine(Root(), "recorded", "laravel.json")))!);

    public static JsonNode Laravel => Recorded.Value;

    public static JsonArray Section(string name) => Laravel[name]!.AsArray();

    public static string Root([CallerFilePath] string path = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, "..", "..", "..", "conformance", "m23-laravel"));
}
