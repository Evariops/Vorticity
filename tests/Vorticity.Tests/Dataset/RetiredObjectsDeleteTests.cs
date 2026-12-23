// What a turn of deletes could not delete is due at the next turn, before what is not due yet: a store that refused it, or a
// turn called off, delays it by a turn and not by a retention window, and loses none of it.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Dataset;
using Vorticity.IO;
using Xunit;

namespace Vorticity.Tests.Dataset;

public sealed class RetiredObjectsDeleteTests
{
    private static readonly DateTimeOffset Start = new DateTimeOffset(2026, 11, 15, 8, 0, 0, TimeSpan.Zero);
    private static readonly RetentionSettings Hour = new RetentionSettings(0, 3_600);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// A delete the store refuses is asked for again at the next turn, though a commit noted after it is not past the
    /// retention, and what that commit replaced stays.
    /// </summary>
    [Fact]
    public async Task ADeleteTheStoreRefusedIsDueAtTheNextTurn()
    {
        await using MemoryObjectStore memory = new MemoryObjectStore();
        FailingDeletes store = new FailingDeletes(memory) { Failing = _ => new ObjectStoreException("refused") };
        RetiredObjects retired = new RetiredObjects();
        retired.Note(2, Start, ["data/a", "data/b"]);
        retired.Note(3, Start + TimeSpan.FromMinutes(50), ["data/c"]);

        DateTimeOffset now = Start + TimeSpan.FromMinutes(61);
        Assert.Equal(0, await retired.DeleteDueAsync(store, 3, Hour, now, Ct));
        Assert.IsType<ObjectStoreException>(retired.LastFailure);
        Assert.Equal(3, retired.Pending);
        Assert.Empty(store.Deleted);

        store.Failing = null;
        Assert.Equal(2, await retired.DeleteDueAsync(store, 3, Hour, now, Ct));
        Assert.Equal(["data/a", "data/b"], store.Deleted);
        Assert.Equal(1, retired.Pending);
        Assert.Equal(2, retired.Deleted);

        Assert.Equal(1, await retired.DeleteDueAsync(store, 3, Hour, Start + TimeSpan.FromMinutes(111), Ct));
        Assert.Equal(["data/a", "data/b", "data/c"], store.Deleted);
        Assert.Equal(0, retired.Pending);
    }

    /// <summary>
    /// A turn called off within its second batch has deleted its first, and leaves noted the keys of the batch under way and
    /// those never asked for, which the next turn deletes.
    /// </summary>
    [Fact]
    public async Task ATurnCalledOffLosesNoKey()
    {
        await using MemoryObjectStore memory = new MemoryObjectStore();
        using CancellationTokenSource calledOff = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        FailingDeletes store = new FailingDeletes(memory);
        store.Failing = _ =>
        {
            if (store.Deleted.Count == 0)
            {
                return null;
            }

            calledOff.Cancel();
            return new OperationCanceledException(calledOff.Token);
        };
        RetiredObjects retired = new RetiredObjects();
        string[] first = Keys("a", 1_500);
        string[] second = Keys("b", 900);
        retired.Note(2, Start, first);
        retired.Note(3, Start, second);

        DateTimeOffset now = Start + TimeSpan.FromHours(2);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await retired.DeleteDueAsync(store, 3, Hour, now, calledOff.Token));
        Assert.Equal(1_000, retired.Deleted);
        Assert.Equal(1_400, retired.Pending);

        store.Failing = null;
        Assert.Equal(1_400, await retired.DeleteDueAsync(store, 3, Hour, now, Ct));
        Assert.Equal([.. first, .. second], store.Deleted.Order(StringComparer.Ordinal));
        Assert.Equal(0, retired.Pending);
    }

    /// <summary>
    /// What a turn left noted is judged again by the retention of the turn that takes it: the versions kept whatever their age
    /// raised in between, an object an earlier version reads stays.
    /// </summary>
    [Fact]
    public async Task WhatATurnLeftIsJudgedAgain()
    {
        await using MemoryObjectStore memory = new MemoryObjectStore();
        FailingDeletes store = new FailingDeletes(memory) { Failing = _ => new ObjectStoreException("refused") };
        RetiredObjects retired = new RetiredObjects();
        retired.Note(4, Start, ["data/a"]);

        DateTimeOffset now = Start + TimeSpan.FromHours(2);
        Assert.Equal(0, await retired.DeleteDueAsync(store, 5, Hour, now, Ct));
        store.Failing = null;
        Assert.Equal(0, await retired.DeleteDueAsync(store, 5, Hour with { Versions = 3 }, now, Ct));
        Assert.Empty(store.Deleted);
        Assert.Equal(1, retired.Pending);
        Assert.Equal(1, await retired.DeleteDueAsync(store, 7, Hour with { Versions = 3 }, now, Ct));
        Assert.Equal(["data/a"], store.Deleted);
    }

    /// <summary>A batch the store always refuses does not keep the batches after it from being deleted, each at a later turn.</summary>
    [Fact]
    public async Task ABatchAlwaysRefusedLetsTheOthersGo()
    {
        await using MemoryObjectStore memory = new MemoryObjectStore();
        FailingDeletes store = new FailingDeletes(memory)
        {
            Failing = keys => keys.Contains("data/a/0000") ? new ObjectStoreException("refused") : null,
        };
        RetiredObjects retired = new RetiredObjects();
        string[] refused = Keys("a", 1_000);
        string[] others = Keys("b", 1_200);
        retired.Note(2, Start, refused);
        retired.Note(3, Start, others);

        DateTimeOffset now = Start + TimeSpan.FromHours(2);
        Assert.Equal(0, await retired.DeleteDueAsync(store, 3, Hour, now, Ct));
        Assert.Equal(1_000, await retired.DeleteDueAsync(store, 3, Hour, now, Ct));
        Assert.Equal(1_200, retired.Pending);
        store.Failing = null;
        Assert.Equal(1_200, await retired.DeleteDueAsync(store, 3, Hour, now, Ct));
        Assert.Equal([.. refused, .. others], store.Deleted.Order(StringComparer.Ordinal));
    }

    private static string[] Keys(string commit, int count) => [.. Enumerable.Range(0, count).Select(i => $"data/{commit}/{i:D4}")];

    /// <summary>A store that keeps the keys it was asked to delete, or fails a delete as the test says.</summary>
    private sealed class FailingDeletes(IObjectStore inner) : ForwardingStore(inner)
    {
        internal List<string> Deleted { get; } = [];

        /// <summary>What a delete of these keys fails with; null, or a null answer, for one that succeeds.</summary>
        internal Func<IReadOnlyList<string>, Exception?>? Failing { get; set; }

        public override ValueTask DeleteAsync(IReadOnlyList<string> keys, CancellationToken cancellationToken)
        {
            if (Failing?.Invoke(keys) is { } failure)
            {
                return ValueTask.FromException(failure);
            }

            Deleted.AddRange(keys);
            return ValueTask.CompletedTask;
        }
    }
}
