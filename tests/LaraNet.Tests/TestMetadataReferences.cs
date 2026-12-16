using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;

namespace LaraNet.Tests;

/// <summary>
/// One <see cref="MetadataReference"/> per assembly file for the whole test run. Each
/// <c>MetadataReference.CreateFromFile</c> reads the image into native memory that the GC does not count, so creating
/// fresh references for every generator test compilation grew the test host past 10 GB; Roslyn references are
/// immutable and meant to be shared between compilations.
/// </summary>
internal static class TestMetadataReferences
{
    private static readonly ConcurrentDictionary<string, PortableExecutableReference> Cache = new(StringComparer.Ordinal);

    public static PortableExecutableReference FromFile(string path) =>
        Cache.GetOrAdd(path, static p => MetadataReference.CreateFromFile(p));
}
