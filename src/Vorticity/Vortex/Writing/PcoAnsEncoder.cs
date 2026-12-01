using System;
using System.Numerics;
using System.Runtime.CompilerServices;

using Vorticity.Arrays.Decoders.Compressed.Pco;

namespace Vorticity.Writing;

/// <summary>
/// pco's tANS encoder, <c>ans::Encoder</c>: the states of a table of 2^size-log slots, spread over
/// the symbols by their weights exactly as the decoder spreads them, each symbol's states in slot
/// order; encoding a symbol from a state sheds the state's low bits until it falls in the
/// symbol's range, then moves to the state that range names.
/// </summary>
/// <remarks>
/// Refilled latent variable after latent variable, in arrays that grow to the largest table asked
/// of it, as the decoder's table is: a table runs to 2^14 slots. What one symbol's encoding reads
/// lies in one 16-byte entry, beside the table of next states.
/// </remarks>
internal sealed class PcoAnsEncoder
{
    private uint[] _symbols = [];
    private uint[] _nextStates = [];
    private Symbol[] _table = [];
    private int _symbolCount;

    /// <summary>Log2 of the table size; zero for a single symbol, which encodes to nothing.</summary>
    internal int SizeLog { get; private set; }

    /// <summary>The state every lane starts from, and what a page's final states are stored relative to.</summary>
    internal uint DefaultState => 1u << SizeLog;

    /// <summary>Each symbol's entry, for <see cref="Encode(ReadOnlySpan{Symbol}, ReadOnlySpan{uint}, uint, int, out int)"/>.</summary>
    internal ReadOnlySpan<Symbol> Symbols => _table.AsSpan(0, _symbolCount);

    /// <summary>The states each symbol's range names, symbol after symbol.</summary>
    internal ReadOnlySpan<uint> NextStates => SizeLog == 0 ? default : _nextStates.AsSpan(0, 1 << SizeLog);

    /// <summary>Rebuilds the encoder for one latent variable's weights, which sum to 2^<paramref name="sizeLog"/>.</summary>
    internal void Refill(int sizeLog, ReadOnlySpan<uint> weights)
    {
        SizeLog = sizeLog;
        _symbolCount = 0;
        if (sizeLog == 0)
        {
            return;
        }

        int tableSize = 1 << sizeLog;
        int symbolCount = weights.Length;
        if (_symbols.Length < tableSize)
        {
            _symbols = new uint[tableSize];
            _nextStates = new uint[tableSize];
        }

        if (_table.Length < symbolCount)
        {
            _table = new Symbol[Math.Max(symbolCount, 64)];
        }

        Span<uint> symbols = _symbols.AsSpan(0, tableSize);
        PcoAnsTable.SpreadInto(sizeLog, weights, symbols);

        Span<Symbol> table = _table.AsSpan(0, symbolCount);
        int start = 0;
        for (int s = 0; s < symbolCount; s++)
        {
            uint weight = weights[s];

            // x_s ranges over [weight, 2 weight): the fewest bits shed take a state of the table's
            // top range under 2 weight, one more only for the states at or past the cutoff.
            int minimum = sizeLog - BitOperations.Log2((2 * weight) - 1);
            table[s] = new Symbol((2 * weight) << minimum, minimum, weight, start);
            start += (int)weight;
        }

        // Each symbol's states in slot order, which is the order its range numbers them: every start
        // moves to its symbol's end, and one weight back is its start again.
        Span<uint> nextStates = _nextStates.AsSpan(0, tableSize);
        for (int slot = 0; slot < tableSize; slot++)
        {
            nextStates[table[(int)symbols[slot]].Start++] = (uint)(tableSize + slot);
        }

        for (int s = 0; s < symbolCount; s++)
        {
            table[s].Start -= (int)table[s].Weight;
        }

        _symbolCount = symbolCount;
    }

    /// <summary>
    /// One symbol encoded from <paramref name="state"/>, over an encoder's <see cref="Symbols"/> and
    /// <see cref="NextStates"/>: the next state, and how many of the state's low bits were shed.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint Encode(ReadOnlySpan<Symbol> symbols, ReadOnlySpan<uint> nextStates, uint state, int symbol, out int bits)
    {
        ref readonly Symbol entry = ref symbols[symbol];
        bits = entry.MinimumBits + (state >= entry.Cutoff ? 1 : 0);
        return nextStates[entry.Start + (int)((state >> bits) - entry.Weight)];
    }

    /// <summary>What encoding one symbol reads: the state at which one more bit is shed, the fewest bits shed, the
    /// symbol's weight and where its next states start.</summary>
    internal struct Symbol(uint cutoff, int minimumBits, uint weight, int start)
    {
        internal readonly uint Cutoff = cutoff;
        internal readonly int MinimumBits = minimumBits;
        internal readonly uint Weight = weight;
        internal int Start = start;
    }
}
