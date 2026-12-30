using System.Runtime.CompilerServices;
using Vorticity.Execution;

namespace Vorticity.Benchmarks.Queries;

/// <summary>
/// One lane for every session and writer of the benches that asks for no degree, where the library takes every core: what
/// they measure is compared with one thread of the reference, or with itself on another machine.
/// </summary>
internal static class OneLane
{
    [ModuleInitializer]
    internal static void Set() => LaneBudget.Process = new LaneBudget(1);
}
