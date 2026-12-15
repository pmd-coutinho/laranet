using Xunit;

namespace LaraNet.Tests;

/// <summary>
/// A test that only means something in an optimized build, such as an allocation count: a Debug build compiles
/// async state machines as classes, so it allocates where Release does not. In Debug the test shows as skipped.
/// </summary>
public sealed class ReleaseOnlyFactAttribute : FactAttribute
{
    public ReleaseOnlyFactAttribute()
    {
#if DEBUG
        Skip = "Measures allocations, which only an optimized (Release) build can show.";
#endif
    }
}
