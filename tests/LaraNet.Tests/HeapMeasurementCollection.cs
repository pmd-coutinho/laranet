using Xunit;

namespace LaraNet.Tests;

/// <summary>
/// Tests that measure the whole process's heap (<c>GC.GetTotalMemory</c>) run alone: tests running alongside them
/// allocate too, so their growth would count against the measurement.
/// </summary>
[CollectionDefinition("HeapMeasurement", DisableParallelization = true)]
public sealed class HeapMeasurementCollection;
