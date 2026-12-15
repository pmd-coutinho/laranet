namespace LaraNet.Testing;

/// <summary>
/// Thrown by every LaraNet.Testing assertion when it fails, the way PHPUnit's <c>ExpectationFailedException</c> is
/// thrown by Laravel's. Test runners report any exception as a failure, so the helpers need no test framework.
/// </summary>
public sealed class AssertionFailedException : Exception
{
    public AssertionFailedException(string message) : base(message)
    {
    }

    public AssertionFailedException(string message, Exception inner) : base(message, inner)
    {
    }
}

/// <summary>The assertion helpers' common checks.</summary>
internal static class Check
{
    public static void That(bool condition, string message)
    {
        if (!condition)
            throw new AssertionFailedException(message);
    }

    public static AssertionFailedException Fail(string message) => new(message);
}
