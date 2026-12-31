using System;
using System.Threading;

namespace Vorticity.ObjectStorage.Http;

/// <summary>
/// How long the first attempt of a read waits for its first byte, from how long the service took to answer the reads before: the
/// mean and four times the mean deviation, as a TCP sender waits for an acknowledgement (RFC 6298).
/// </summary>
/// <remarks>
/// A request that lands on a bad connection or a slow server is lost most often, and another one is answered at once: waited for
/// as long as a service in trouble needs, fifteen seconds, it held a whole question back. The attempt that follows has that long,
/// and its answer counts here: a service that slows down as a whole is waited for longer a few requests later.
/// </remarks>
internal sealed class FirstByteWait
{
    /// <summary>The answers before which nothing is known of a service.</summary>
    internal const int LeastAnswers = 16;

    /// <summary>The least a first attempt waits, however fast the service: what a pause of either side may take.</summary>
    internal static readonly TimeSpan Least = TimeSpan.FromSeconds(2);

    private readonly Lock _gate = new Lock();
    private double _mean;
    private double _deviation;
    private int _answers;

    /// <summary>Notes that the service answered after <paramref name="elapsed"/>.</summary>
    internal void Answered(TimeSpan elapsed)
    {
        double milliseconds = elapsed.TotalMilliseconds;
        lock (_gate)
        {
            if (_answers == 0)
            {
                (_mean, _deviation) = (milliseconds, milliseconds / 2);
            }
            else
            {
                _deviation += (Math.Abs(milliseconds - _mean) - _deviation) / 4;
                _mean += (milliseconds - _mean) / 8;
            }

            _answers = Math.Min(_answers + 1, LeastAnswers);
        }
    }

    /// <summary>What a first attempt waits: <paramref name="most"/>, or less once the service's answers say so.</summary>
    internal TimeSpan Of(TimeSpan most)
    {
        lock (_gate)
        {
            TimeSpan wait = TimeSpan.FromMilliseconds(Math.Max(Least.TotalMilliseconds, _mean + (4 * _deviation)));
            return _answers < LeastAnswers || wait > most ? most : wait;
        }
    }
}
