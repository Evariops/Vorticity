using Xunit;

namespace Vorticity.Tests.Aggregation;

/// <summary>
/// The tests that measure the most memory a query holds, and set a budget under it: they run alone. Beside other tests, the
/// lanes a query starts on and the order they take their memory in follow the machine's load, and the peaks with them.
/// </summary>
[CollectionDefinition(nameof(MemoryPeaksCollection), DisableParallelization = true)]
public sealed class MemoryPeaksCollection
{
}
