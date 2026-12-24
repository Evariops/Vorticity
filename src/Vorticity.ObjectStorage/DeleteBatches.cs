using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Vorticity.ObjectStorage;

/// <summary>
/// The batches a store deletes a list of keys by, sent side by side: a service takes a hundred or a few hundred keys a request,
/// and one after the other a vacuum's thousand keys waited for ten answers in turn.
/// </summary>
internal static class DeleteBatches
{
    /// <summary>The batches on their way at once, at most: a service answers one in a few hundred milliseconds, on a connection each.</summary>
    internal const int AtOnce = 8;

    /// <summary>
    /// Has <paramref name="send"/> delete each batch of <paramref name="most"/> of <paramref name="keys"/>. The first failure
    /// calls off the batches still on their way, and is thrown once they have ended.
    /// </summary>
    internal static async ValueTask SendAsync(
        IReadOnlyList<string> keys, int most, Func<string[], CancellationToken, ValueTask> send, CancellationToken cancellationToken)
    {
        if (keys.Count <= most)
        {
            if (keys.Count > 0)
            {
                await send(BatchOf(keys, 0, most), cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        using CancellationTokenSource stopped = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Queue<Task> sent = new Queue<Task>(AtOnce);
        try
        {
            for (int start = 0; start < keys.Count; start += most)
            {
                if (sent.Count == AtOnce)
                {
                    await sent.Dequeue().ConfigureAwait(false);
                }

                sent.Enqueue(send(BatchOf(keys, start, most), stopped.Token).AsTask());
            }

            while (sent.Count > 0)
            {
                await sent.Dequeue().ConfigureAwait(false);
            }
        }
        finally
        {
            // None is left once every batch is deleted.
            if (sent.Count > 0)
            {
                await stopped.CancelAsync().ConfigureAwait(false);
                await Task.WhenAll(sent).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    private static string[] BatchOf(IReadOnlyList<string> keys, int start, int most)
    {
        string[] batch = new string[Math.Min(most, keys.Count - start)];
        for (int i = 0; i < batch.Length; i++)
        {
            batch[i] = keys[start + i];
        }

        return batch;
    }
}
