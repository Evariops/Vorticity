// A take keeps the rows it reads ahead as copies, which the scan holds: a copy of a few rows of a list holds the elements
// those rows name, not the chunk's they were cut from; a take across objects lets each copy go once the next batch is asked
// for, as any scan's batch is valid until then; and its copies count in the question the take is a step of.
//
// THE ORACLE IS THE ROWS WRITTEN: the rows taken are those asked for, and a copy's elements are those of its rows.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Arrays;
using Vorticity.Dataset;
using Vorticity.Layouts;
using Vorticity.Paging;
using Xunit;

namespace Vorticity.Tests.Dataset;

public sealed partial class TakenCopiesTests
{
    private const int Frames = 32;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Three rows cut out of a batch of 16 384 rows of 32 frames each, which shares its chunk's 524 288 frames: the copy of
    /// the three holds their frames alone.
    /// </summary>
    [Fact]
    public async Task ACopyOfAFewRowsOfAListHoldsTheElementsTheyName()
    {
        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset dataset = await CreateAsync(store, objects: 1, rowsEach: 16_384);

        bool copied = false;
        await foreach (RecordBatch batch in dataset.ScanBuilder().ExecuteAsync(Ct))
        {
            CanonicalArena arena = batch.Arena;
            int three = CanonicalSlice.SliceAcross(arena, arena, batch.RootIndex, 5, 3);
            int shared = ElementsOf(arena, three);
            using RecordBatch copy = RecordBatch.Own(arena, three, batch.StartRow + 5, batch.Schema, batch.Session, default, 0, Vorticity.Buffers.MemoryAccount.Caller);
            Assert.Equal(3 * Frames, ElementsOf(copy.Arena, copy.RootIndex));
            Assert.True(shared > 3 * Frames, $"the three rows share {shared} frames");
            Assert.True(copy.Arena.HeldBytes(out _) < 256 << 10, $"a copy of three rows holds {copy.Arena.HeldBytes(out _)} bytes");
            Assert.Equal([batch.StartRow + 5, batch.StartRow + 6, batch.StartRow + 7], SequencesOf(copy));
            copied = true;
            break;
        }

        Assert.True(copied);
    }

    /// <summary>
    /// Two rows of each of six objects, a take that reads its objects ahead: each batch it gives is let go once the one after
    /// it is asked for, where every copy stayed held until the take ended.
    /// </summary>
    [Fact]
    public async Task ATakeAcrossObjectsLetsEachCopyGoOnceTheNextIsAsked()
    {
        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset dataset = await CreateAsync(store, objects: 6, rowsEach: 2_048);
        long[] taken = [.. Enumerable.Range(0, 6).SelectMany(o => (long[])[(o * 2_048) + 3, (o * 2_048) + 2_000])];

        List<long> sequences = [];
        RecordBatch? previous = null;
        await foreach (RecordBatch batch in dataset.ScanBuilder().Take(taken).ExecuteAsync(Ct))
        {
            Assert.True(previous is null || previous.IsDisposed, "the batch before was still held");
            sequences.AddRange(SequencesOf(batch));
            previous = batch;
        }

        Assert.Equal(taken, sequences);
    }

    /// <summary>A take that is a step of a question counts the copies it reads ahead in that question's memory.</summary>
    [Fact]
    public async Task ATakeCountsItsCopiesInItsQuestion()
    {
        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset dataset = await CreateAsync(store, objects: 4, rowsEach: 2_048);
        long[] taken = [.. Enumerable.Range(0, 4).Select(o => (long)(o * 2_048) + 11)];

        using Work question = QueryMemoryBudget.Start(dataset.Session);
        int batches = 0;
        await foreach (RecordBatch batch in dataset.ScanBuilder().OfWork(question).Take(taken).ExecuteAsync(Ct))
        {
            Assert.False(batch.IsDisposed);
            Assert.True(question.Taken > 0, "the batch is counted nowhere");
            batches++;
        }

        Assert.True(batches >= 2, $"{batches} batches");
    }

    /// <summary>A dataset of <paramref name="objects"/> objects of <paramref name="rowsEach"/> rows, each its own append.</summary>
    private static async Task<VortexDataset> CreateAsync(MemoryObjectStore store, int objects, int rowsEach)
    {
        VortexDataset dataset = await VortexDataset.CreateAsync(store, Call.Schema, cancellationToken: Ct);
        Random random = new Random(41);
        for (int o = 0; o < objects; o++)
        {
            Call[] calls = [.. Enumerable.Range(o * rowsEach, rowsEach).Select(i => new Call(
                i, [.. Enumerable.Range(0, Frames).Select(_ => $"frame-{random.Next(4_000):D4}-of-a-function")]))];
            await using ObjectDraft draft = dataset.StartObject();
            await draft.Writer.WriteAsync<Call>(calls, Ct);
            await dataset.AppendAsync(draft, Ct);
        }

        return dataset;
    }

    /// <summary>The elements the list column of the struct <paramref name="root"/> holds, those its rows name or not.</summary>
    private static int ElementsOf(CanonicalArena arena, int root)
    {
        int list = arena.GetNode(root).GetFieldIndex(1);
        return arena.GetNode(arena.GetNode(list).ElementsIndex).Length;
    }

    private static long[] SequencesOf(RecordBatch batch)
    {
        long[] sequences = new long[batch.RowCount];
        batch.View.Column<long>(nameof(Call.Sequence)).CopyTo(sequences);
        return sequences;
    }

    [VortexRecord]
    public partial record struct Call(long Sequence, string[] Frames);
}
