namespace LaraNet.Core.Http.Middleware;

/// <summary>
/// What the M25 global middleware decided for one request: the trusted proxies (<see cref="TrustProxies"/>), and how
/// input is normalized where it is read (<see cref="TrimStrings"/>, <see cref="ConvertEmptyStringsToNull"/>). One
/// reference on <see cref="Request"/> instead of four fields, so a request pays nothing for it.
/// </summary>
/// <remarks>
/// Immutable. Each step's result is remembered on the state it started from, so in the steady state (the same
/// middleware, in the same order, on every request) no step allocates. The memo holds one entry per kind of step;
/// a race only costs an allocation.
/// </remarks>
internal sealed class RequestLayerState
{
    private RequestLayerState? _withTrust;
    private RequestLayerState? _withTrim;
    private RequestLayerState? _withConvert;

    private RequestLayerState(TrustProxies? trust, TrimStrings? trim, bool convert, bool convertBeforeTrim)
    {
        Trust = trust;
        Trim = trim;
        Convert = convert;
        ConvertBeforeTrim = convertBeforeTrim;
    }

    /// <summary>No step has run (what a null reference on the request means, as an object to memoize on).</summary>
    internal static readonly RequestLayerState Empty = new(null, null, false, false);

    public TrustProxies? Trust { get; }

    public TrimStrings? Trim { get; }

    public bool Convert { get; }

    /// <summary>ConvertEmptyStringsToNull ran before TrimStrings, so an empty string is converted before it is trimmed.</summary>
    public bool ConvertBeforeTrim { get; }

    public RequestLayerState WithTrust(TrustProxies trust)
    {
        if (ReferenceEquals(Trust, trust))
            return this;
        var next = Volatile.Read(ref _withTrust);
        if (next is not null && ReferenceEquals(next.Trust, trust))
            return next;
        next = new RequestLayerState(trust, Trim, Convert, ConvertBeforeTrim);
        Volatile.Write(ref _withTrust, next);
        return next;
    }

    public RequestLayerState WithTrim(TrimStrings trim)
    {
        if (ReferenceEquals(Trim, trim) && ConvertBeforeTrim == Convert)
            return this;
        var next = Volatile.Read(ref _withTrim);
        if (next is not null && ReferenceEquals(next.Trim, trim))
            return next;
        next = new RequestLayerState(Trust, trim, Convert, Convert);
        Volatile.Write(ref _withTrim, next);
        return next;
    }

    public RequestLayerState WithConvert()
    {
        if (Convert)
            return this;
        var next = Volatile.Read(ref _withConvert);
        if (next is not null)
            return next;
        next = new RequestLayerState(Trust, Trim, true, ConvertBeforeTrim);
        Volatile.Write(ref _withConvert, next);
        return next;
    }
}
