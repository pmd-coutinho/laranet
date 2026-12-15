namespace LaraNet.Core.Inertia;

/// <summary>The request and response headers of the Inertia v3 protocol, named as the Laravel adapter names them.</summary>
public static class InertiaHeaders
{
    public const string Inertia = "X-Inertia";
    public const string ErrorBag = "X-Inertia-Error-Bag";
    public const string Location = "X-Inertia-Location";
    public const string Redirect = "X-Inertia-Redirect";
    public const string Version = "X-Inertia-Version";
    public const string PartialComponent = "X-Inertia-Partial-Component";
    public const string PartialOnly = "X-Inertia-Partial-Data";
    public const string PartialExcept = "X-Inertia-Partial-Except";
    public const string Reset = "X-Inertia-Reset";
    public const string InfiniteScrollMergeIntent = "X-Inertia-Infinite-Scroll-Merge-Intent";
    public const string ExceptOnceProps = "X-Inertia-Except-Once-Props";
    public const string Precognition = "Precognition";
    public const string PrecognitionValidateOnly = "Precognition-Validate-Only";
    public const string PrecognitionSuccess = "Precognition-Success";
    public const string Purpose = "Purpose";
}

/// <summary>The session keys the adapter uses, the same as the Laravel adapter's.</summary>
internal static class InertiaSessionKeys
{
    public const string ClearHistory = "inertia.clear_history";
    public const string FlashData = "inertia.flash_data";
    public const string PreserveFragment = "inertia.preserve_fragment";
}
