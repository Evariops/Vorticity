using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Vorticity.Arrays;
using Xunit;
using Xunit.Sdk;

namespace Vorticity.Tests;

/// <summary>
/// Every arena a test makes with the tests' constructor is held until the test ends. An arena's buffers are pointers the
/// collector does not follow, and this project compiles every method optimized, so nothing keeps an arena alive past the
/// last use of its reference: an arena a test dropped once it passed it to the library could be taken while the library
/// still read it, its blocks given back to their slab and written over by another test's arena. Held by the test, the
/// arena lives as long as anything the test asked of it.
/// </summary>
/// <remarks>
/// Held by the test's object, which the runner lets go once the test ends: the arenas go with it, and the collector takes
/// them as it took them before. An arena made outside a test, by a fixture or a static, is held by what made it.
/// </remarks>
internal static class HeldArenas
{
    private static readonly ConditionalWeakTable<ITest, List<CanonicalArena>> s_held = new();

    [ModuleInitializer]
    internal static void Hold() => CanonicalArena.Made = arena =>
    {
        if (TestContext.Current.Test is not { } test)
        {
            return;
        }

        List<CanonicalArena> held = s_held.GetOrCreateValue(test);
        lock (held)
        {
            held.Add(arena);
        }
    };
}
