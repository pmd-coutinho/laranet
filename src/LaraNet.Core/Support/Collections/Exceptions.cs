namespace LaraNet.Core.Support;

/// <summary>Laravel's <c>ItemNotFoundException</c>: <c>sole</c> or <c>firstOrFail</c> found nothing.</summary>
public sealed class ItemNotFoundException : Exception
{
    /// <summary>Creates the exception.</summary>
    public ItemNotFoundException() : base("Item not found.")
    {
    }
}

/// <summary>Laravel's <c>MultipleItemsFoundException</c>: <c>sole</c> found more than one item.</summary>
public sealed class MultipleItemsFoundException : Exception
{
    /// <summary>Creates the exception.</summary>
    public MultipleItemsFoundException(int count) : base($"{count} items were found.") => Count = count;

    /// <summary>How many items were found.</summary>
    public int Count { get; }
}
