using System;
using System.Threading;
using System.Threading.Tasks;

namespace Vorticity.Aggregating;

/// <summary>
/// The tables the lanes ended their pass with, merged a packet at a time where they are: while there is memory for them, none
/// of their groups is written anywhere. Each stays at rest between two readings, and may be laid out in pages like any state:
/// its groups that no packet took yet then go to the packets' pages, where whoever merges those finds them.
/// </summary>
/// <remarks>
/// A packet is taken from all of the tables, or from none: one that is halfway through them when a table goes begins again,
/// from the tables left. What it had is still in those, or in its pages by then.
/// </remarks>
internal sealed class HeldTables(AggregationPartition[] tables, Packets packets) : IDisposable
{
    private readonly Lock _gate = new Lock();
    private readonly bool[] _taken = new bool[packets.Count];
    private int _left = packets.Count;
    private int _layouts;

    /// <summary>The packets they are read by.</summary>
    internal Packets Packets => packets;

    /// <summary>The tables.</summary>
    internal ReadOnlySpan<AggregationPartition> Tables => tables;

    /// <summary>How many times one of them began to go to pages.</summary>
    internal int Layouts
    {
        get
        {
            lock (_gate)
            {
                return _layouts;
            }
        }
    }

    /// <summary>One of the tables goes to pages: whether each packet was taken by then, and is to be left out.</summary>
    internal bool[] Leave()
    {
        lock (_gate)
        {
            _layouts++;
            return [.. _taken];
        }
    }

    /// <summary>
    /// Packet <paramref name="packet"/> has all the tables held of it; false when one began to go to pages past the first
    /// <paramref name="layouts"/> of them, and laid the packet out too.
    /// </summary>
    internal bool TryTake(int packet, int layouts)
    {
        bool isLast;
        lock (_gate)
        {
            if (_layouts != layouts)
            {
                return false;
            }

            _taken[packet] = true;
            isLast = --_left == 0;
        }

        if (isLast)
        {
            Dispose();
        }

        return true;
    }

    /// <summary>Whether the states of the groups but their distinct values were taken from the tables, and are laid out with them no more.</summary>
    internal bool StatesTaken { get; private set; }

    /// <summary>The states of the groups are taken, as <see cref="TryTake"/> says of a packet.</summary>
    internal bool TryTakeStates(int layouts)
    {
        lock (_gate)
        {
            StatesTaken = _layouts == layouts;
            return StatesTaken;
        }
    }

    /// <summary>Has every table go to pages: a packet needs more memory than there is beside them.</summary>
    internal async ValueTask LayOutAsync(CancellationToken cancellationToken)
    {
        foreach (AggregationPartition table in tables)
        {
            await table.EmptyAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Lets go of the tables.</summary>
    public void Dispose()
    {
        foreach (AggregationPartition table in tables)
        {
            table.Dispose();
        }
    }
}
