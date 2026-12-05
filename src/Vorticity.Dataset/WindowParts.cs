using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Vorticity.Dataset;

/// <summary>
/// A range cut in parts and asked part by part, several at once, each answer delivered in the parts' order: what lets a
/// page show the newest values of a range while the rest is read (<see cref="VortexDataset.AskByValuesAsync"/>).
/// </summary>
internal static class WindowParts
{
    /// <summary>
    /// The most parts asked at once: each one a question that reads its objects as many at once as the session lets
    /// reads be in flight, so that more parts would only share those reads with the newest one, whose answer comes first.
    /// </summary>
    internal const int Width = 16;

    /// <summary>
    /// Asks <paramref name="question"/> over each of <paramref name="parts"/>, taken as they are asked, as many at once as
    /// <paramref name="width"/> says, and delivers the answers in the parts' order, each once it and every part before it
    /// are in, as the part <paramref name="part"/> makes of it with the share of the range covered.
    /// </summary>
    internal static async IAsyncEnumerable<TPart> AskAsync<TBound, TAnswer, TPart>(
        IEnumerable<(TBound From, TBound To, double Covered)> parts, int width,
        Func<TBound, TBound, CancellationToken, ValueTask<TAnswer>> question,
        Func<TBound, TBound, double, TAnswer, TPart> part,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // The questions asked ahead of a consumer that stopped, or of a failure, are called off and awaited as it ends.
        Ahead<(TBound From, TBound To, double Covered), TAnswer> ahead = new(width, "dataset.read_ahead", cancellationToken);
        await using ConfiguredAsyncDisposable asked = ahead.ConfigureAwait(false);
        foreach ((TBound from, TBound to, double covered) in parts)
        {
            if (!ahead.HasRoom)
            {
                ((TBound start, TBound end, double share), TAnswer answer) = await ahead.NextAsync().ConfigureAwait(false);
                yield return part(start, end, share, answer);
            }

            ahead.Begin((from, to, covered), question(from, to, ahead.Token));
        }

        while (ahead.Count > 0)
        {
            ((TBound start, TBound end, double share), TAnswer answer) = await ahead.NextAsync().ConfigureAwait(false);
            yield return part(start, end, share, answer);
        }
    }
}
