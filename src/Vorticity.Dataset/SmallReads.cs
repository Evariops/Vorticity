using System;

namespace Vorticity.Dataset;

/// <summary>
/// How many objects' small reads, their sheets, their sparse indexes, the counts of their paths, a walk asks ahead of the one
/// it judges: a kilobyte or a few each, a request or two an object, so that the store's round trips alone bound them.
/// </summary>
/// <remarks>
/// At sixteen throughout, two hundred objects cost thirteen round trips one after the other, with an eighth of the requests a
/// remote store takes at once.
/// </remarks>
internal static class SmallReads
{
    /// <summary>The objects asked ahead at first, and over a store whose profile prices a request at no latency.</summary>
    internal const int First = 16;

    /// <summary>The objects asked ahead at most.</summary>
    internal const int Most = 64;

    /// <summary>
    /// The objects <paramref name="dataset"/> asks ahead at once: half the reads the session has in flight, within
    /// <see cref="First"/> and <see cref="Most"/>, over a store a request to which waits.
    /// </summary>
    internal static int Of(VortexDataset dataset) =>
        dataset.Profile.Store.Latency > TimeSpan.Zero ? Math.Clamp(dataset.Session.Options.MaxConcurrentReads / 2, First, Most) : First;
}
