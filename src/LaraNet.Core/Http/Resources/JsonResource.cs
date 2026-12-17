using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace LaraNet.Core.Http.Resources;

[JsonSerializable(typeof(JsonNode))]
internal partial class ResourceJsonContext : JsonSerializerContext;

/// <summary>Conditional fields distinguish an omitted value from a JSON null.</summary>
public sealed class ResourceObject
{
    internal JsonObject Fields { get; } = new();

    /// <summary>A detached snapshot suitable for nesting in any JSON object or array.</summary>
    public JsonObject ToJson() => (JsonObject)Fields.DeepClone();

    public ResourceObject Add(string key, JsonNode? value)
    {
        Fields[key] = value?.DeepClone();
        return this;
    }

    public ResourceObject When(string key, bool condition, Func<JsonNode?> value, Func<JsonNode?>? otherwise = null)
        => condition ? Add(key, value()) : otherwise == null ? this : Add(key, otherwise());

    public ResourceObject When(string key, bool condition, JsonNode? value)
        => condition ? Add(key, value) : this;

    public ResourceObject WhenLoaded(string key, bool loaded, Func<JsonNode?> value)
        => When(key, loaded, value);

    public ResourceObject WhenCounted(string key, int? count)
        => When(key, count.HasValue, count);

    public ResourceObject WhenNotNull(string key, JsonNode? value)
        => When(key, value != null, value);

    public ResourceObject MergeWhen(bool condition, Func<ResourceObject> fields)
    {
        if (condition)
            foreach (var pair in fields().Fields)
                Add(pair.Key, pair.Value);
        return this;
    }
}

/// <summary>Missing entries are omitted before indexing, so a list always has contiguous indices.</summary>
public sealed class ResourceArray
{
    private readonly JsonArray _items = [];

    public ResourceArray Add(JsonNode? value)
    {
        _items.Add(value?.DeepClone());
        return this;
    }

    public ResourceArray When(bool condition, Func<JsonNode?> value, Func<JsonNode?>? otherwise = null)
        => condition ? Add(value()) : otherwise == null ? this : Add(otherwise());

    public ResourceArray MergeWhen(bool condition, Func<ResourceArray> values)
    {
        if (condition)
            foreach (var item in values()._items)
                Add(item);
        return this;
    }

    public JsonArray ToJson() => (JsonArray)_items.DeepClone();
}

public abstract class JsonResource
{
    private string? _wrap = "data";
    private JsonObject? _additional;

    public JsonResource Wrap(string key) { _wrap = key; return this; }
    public JsonResource WithoutWrapping() { _wrap = null; return this; }
    public JsonResource Additional(JsonObject fields) { _additional = fields; return this; }
    protected virtual JsonObject? With(Request request) => null;
    protected virtual Response WithResponse(Request request, Response response) => response;
    public abstract JsonNode Resolve(Request request);

    public Response ToResponse(Request request)
    {
        var data = Resolve(request);
        var with = With(request);
        if ((_wrap != null && !(data is JsonObject obj && obj.ContainsKey(_wrap))) ||
            (_wrap == null && (with?.Count > 0 || _additional?.Count > 0)))
            data = new JsonObject { [_wrap ?? "data"] = data };
        if (data is JsonObject result)
        {
            Merge(result, with);
            Merge(result, _additional);
        }
        return WithResponse(request, Response.Json(data, ResourceJsonContext.Default.JsonNode));
    }

    private static void Merge(JsonObject target, JsonObject? extra)
    {
        if (extra == null) return;
        foreach (var (key, value) in extra)
        {
            if (!target.TryGetPropertyValue(key, out var current)) target[key] = value?.DeepClone();
            else if (current is JsonObject nested && value is JsonObject more) Merge(nested, more);
            else
            {
                var array = current is JsonArray items ? (JsonArray)items.DeepClone() : new JsonArray(current?.DeepClone());
                if (value is JsonArray list)
                    foreach (var item in list) array.Add(item?.DeepClone());
                else array.Add(value?.DeepClone());
                target[key] = array;
            }
        }
    }
}

public abstract class JsonResource<T>(T model) : JsonResource
{
    protected T Model => model;
    protected abstract ResourceObject ToArray(Request request);
    public override JsonNode Resolve(Request request) => ToArray(request).Fields;
}

/// <summary>Override With to attach collection metadata, including pagination links when available.</summary>
public class ResourceCollection(IEnumerable<JsonResource> items) : JsonResource
{
    public override JsonNode Resolve(Request request)
        => new JsonArray(items.Select(item => item.Resolve(request)).ToArray());
}
