using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace LaraNet.Core.Http;

[Flags]
public enum JsonEncodingOptions
{
    Default = 0, HexTag = 1, HexAmp = 2, HexApos = 4, HexQuot = 8, ForceObject = 16,
    UnescapedSlashes = 64, PrettyPrint = 128, UnescapedUnicode = 256, PreserveZeroFraction = 1024
}

public sealed partial class Response
{
    public static Response Json(JsonNode? value, JsonEncodingOptions options, int statusCode = 200)
        => Utf8(Encoding.UTF8.GetBytes(new JsonEncoder(options).Encode(value)), "application/json", statusCode);

    /// <summary>M24: PHP's <c>json_encode($value, $flags)</c> of a node, as text (the HTTP client's JSON bodies).</summary>
    internal static string EncodePhpJson(JsonNode? value, JsonEncodingOptions options) => new JsonEncoder(options).Encode(value);

    // Write node values directly so PHP's escape flags never rewrite user-supplied backslashes.
    private sealed class JsonEncoder(JsonEncodingOptions options)
    {
        private readonly StringBuilder _output = new();
        private bool Has(JsonEncodingOptions flag) => (options & flag) != 0;

        public string Encode(JsonNode? value)
        {
            Write(value, 0);
            return _output.ToString();
        }

        private void Indent(int depth)
        {
            if (Has(JsonEncodingOptions.PrettyPrint)) _output.Append('\n').Append(' ', depth * 4);
        }

        private void Write(JsonNode? node, int depth)
        {
            if (depth > 512) throw new ArgumentException("JSON depth exceeds 512.");
            if (node == null) { _output.Append("null"); return; }
            if (node is JsonValue scalar)
            {
                if (scalar.TryGetValue<string>(out var text)) Quote(text);
                else
                {
                    var number = scalar.ToJsonString();
                    _output.Append(number);
                    if (Has(JsonEncodingOptions.PreserveZeroFraction) &&
                        (scalar.TryGetValue<double>(out _) || scalar.TryGetValue<float>(out _)) &&
                        number.AsSpan().IndexOfAny('.', 'e', 'E') < 0) _output.Append(".0");
                }
                return;
            }

            var asObject = node is JsonObject || Has(JsonEncodingOptions.ForceObject);
            _output.Append(asObject ? '{' : '[');
            var count = 0;
            void Entry(string? key, JsonNode? child)
            {
                if (count++ > 0) _output.Append(',');
                Indent(depth + 1);
                if (key != null)
                {
                    Quote(key);
                    _output.Append(Has(JsonEncodingOptions.PrettyPrint) ? ": " : ":");
                }
                Write(child, depth + 1);
            }
            if (node is JsonObject obj)
                foreach (var pair in obj) Entry(pair.Key, pair.Value);
            else
                foreach (var item in node.AsArray()) Entry(asObject ? count.ToString(CultureInfo.InvariantCulture) : null, item);
            if (count > 0) Indent(depth);
            _output.Append(asObject ? '}' : ']');
        }

        private void Quote(string value)
        {
            _output.Append('"');
            foreach (var c in value)
            {
                var escaped = c switch
                {
                    '"' => Has(JsonEncodingOptions.HexQuot) ? @"\u0022" : "\\\"",
                    '\\' => @"\\", '\b' => @"\b", '\f' => @"\f", '\n' => @"\n", '\r' => @"\r", '\t' => @"\t",
                    '/' when !Has(JsonEncodingOptions.UnescapedSlashes) => @"\/",
                    '<' when Has(JsonEncodingOptions.HexTag) => @"\u003C",
                    '>' when Has(JsonEncodingOptions.HexTag) => @"\u003E",
                    '&' when Has(JsonEncodingOptions.HexAmp) => @"\u0026",
                    '\'' when Has(JsonEncodingOptions.HexApos) => @"\u0027",
                    _ => null
                };
                if (escaped != null) _output.Append(escaped);
                else if (c < 32 || c is '\u2028' or '\u2029' || c >= 128 && !Has(JsonEncodingOptions.UnescapedUnicode))
                    _output.Append(@"\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                else _output.Append(c);
            }
            _output.Append('"');
        }
    }
}
