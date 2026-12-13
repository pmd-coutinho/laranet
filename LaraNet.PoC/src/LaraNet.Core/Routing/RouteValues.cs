using System.Globalization;

namespace LaraNet.Core.Routing;

/// <summary>
/// Zero-allocation route parameter container for up to 2 route parameters,
/// with automatic overflow dictionary for 3+ parameters.
/// Stores slices into the matched request path so typed parsing allocates 0 bytes.
/// </summary>
public struct RouteValues
{
    private string? _path;

    private string? _key0;
    private int _start0;
    private int _length0;

    private string? _key1;
    private int _start1;
    private int _length1;

    private Dictionary<string, (int Start, int Length)>? _overflow;
    private int _count;

    public int Count => _count;

    public RouteValues(string path)
    {
        _path = path;
        _count = 0;
    }

    public void Add(string key, int start, int length)
    {
        if (_count == 0)
        {
            _key0 = key;
            _start0 = start;
            _length0 = length;
            _count = 1;
            return;
        }

        if (_count == 1)
        {
            _key1 = key;
            _start1 = start;
            _length1 = length;
            _count = 2;
            return;
        }

        _overflow ??= new Dictionary<string, (int, int)>(4, StringComparer.OrdinalIgnoreCase);
        _overflow[key] = (start, length);
        _count++;
    }

    public readonly bool TryGetSpan(string key, out ReadOnlySpan<char> value)
    {
        if (_path is null || _count == 0)
        {
            value = default;
            return false;
        }

        if (_count >= 1 && string.Equals(_key0, key, StringComparison.OrdinalIgnoreCase))
        {
            value = _path.AsSpan(_start0, _length0);
            return true;
        }

        if (_count >= 2 && string.Equals(_key1, key, StringComparison.OrdinalIgnoreCase))
        {
            value = _path.AsSpan(_start1, _length1);
            return true;
        }

        if (_overflow is not null && _overflow.TryGetValue(key, out var slice))
        {
            value = _path.AsSpan(slice.Start, slice.Length);
            return true;
        }

        value = default;
        return false;
    }

    public readonly string? GetString(string key)
        => TryGetSpan(key, out var span) ? new string(span) : null;

    public readonly bool TryGetInt(string key, out int result)
    {
        if (TryGetSpan(key, out var span))
            return int.TryParse(span, NumberStyles.Integer, CultureInfo.InvariantCulture, out result);
        result = default;
        return false;
    }

    public readonly int GetInt(string key)
        => TryGetInt(key, out var value)
            ? value
            : throw new InvalidOperationException($"Route parameter '{key}' is missing or not a valid Int32.");

    public readonly bool TryGetLong(string key, out long result)
    {
        if (TryGetSpan(key, out var span))
            return long.TryParse(span, NumberStyles.Integer, CultureInfo.InvariantCulture, out result);
        result = default;
        return false;
    }

    public readonly long GetLong(string key)
        => TryGetLong(key, out var value)
            ? value
            : throw new InvalidOperationException($"Route parameter '{key}' is missing or not a valid Int64.");

    public readonly bool TryGetGuid(string key, out Guid result)
    {
        if (TryGetSpan(key, out var span))
            return Guid.TryParse(span, out result);
        result = default;
        return false;
    }

    public readonly Guid GetGuid(string key)
        => TryGetGuid(key, out var value)
            ? value
            : throw new InvalidOperationException($"Route parameter '{key}' is missing or not a valid Guid.");
}
