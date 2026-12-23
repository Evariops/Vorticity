// A union of sources asks its members side by side: a member that fails ends the question only once the others have
// answered, so that none reads on after it.
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Expressions;
using Vorticity.Keys;
using Vorticity.Scanning;
using Vorticity.Types;
using Xunit;

namespace Vorticity.Tests.Scan;

public sealed class UnionScanSourceTests
{
    private static readonly VortexSchema Columns = VortexSchema.Create([new VortexField("key", VortexType.Primitive(PType.I64))]);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ColumnShape Key => new ColumnShape(new ColumnSym(new ColumnFieldExpr("key"), Columns[0].Type, null, null, -1, []));

    /// <summary>
    /// The bounds of a key, of which one member fails at once: the question waits for the members still reading, then fails
    /// with the first member's failure, whatever another failed with after it.
    /// </summary>
    [Fact]
    public async Task AMemberThatFailsWaitsForTheOthersToEnd()
    {
        TaskCompletionSource<KeyBounds?> reading = new TaskCompletionSource<KeyBounds?>();
        TaskCompletionSource<KeyBounds?> failing = new TaskCompletionSource<KeyBounds?>();
        UnionScanSource union = new UnionScanSource([
            new Member(Task.FromException<KeyBounds?>(new IOException("The first member's root is gone."))),
            new Member(reading.Task),
            new Member(failing.Task),
        ]);

        Task<KeyBounds?> question = union.Statistics.BoundsAsync(Key, Ct).AsTask();
        Assert.False(question.IsCompleted);
        reading.SetResult(new KeyBounds(1, 2));
        Assert.False(question.IsCompleted);
        failing.SetException(new InvalidDataException("The third member's root is broken."));

        IOException failed = await Assert.ThrowsAsync<IOException>(async () => await question);
        Assert.Equal("The first member's root is gone.", failed.Message);
    }

    /// <summary>The bounds of a key hold every member that has rows, and none holds when such a member gives none.</summary>
    [Fact]
    public async Task TheBoundsOfAKeyHoldEveryMemberWithRows()
    {
        Member low = new Member(Task.FromResult<KeyBounds?>(new KeyBounds(-5, 3)));
        Member high = new Member(Task.FromResult<KeyBounds?>(new KeyBounds(1, 90)));
        Member unknown = new Member(Task.FromResult<KeyBounds?>(null));
        Member empty = new Member(Task.FromException<KeyBounds?>(new InvalidOperationException("A member without a row was asked.")), rows: 0);

        Assert.Equal(new KeyBounds(-5, 90), await new UnionScanSource([low, empty, high]).Statistics.BoundsAsync(Key, Ct));
        Assert.Null(await new UnionScanSource([low, unknown, high]).Statistics.BoundsAsync(Key, Ct));
        Assert.Null(await new UnionScanSource([empty]).Statistics.BoundsAsync(Key, Ct));
    }

    /// <summary>A source of a few rows nobody reads, whose bounds are the answer the test gives.</summary>
    private sealed class Member(Task<KeyBounds?> bounds, long rows = 10) : ScanSource, IRowsCapability, IStatisticsCapability
    {
        public long RowBound => rows;

        internal override VortexSchema Schema => Columns;

        internal override VortexSession Session => VortexSession.Default;

        internal override LogicalSource Logical => new LogicalSource(LogicalSourceKind.File);

        internal override IRowsCapability Rows => this;

        internal override IStatisticsCapability Statistics => this;

        public ValueTask<KeyBounds?> BoundsAsync(ColumnShape key, CancellationToken cancellationToken) => new ValueTask<KeyBounds?>(bounds);

        public IAsyncEnumerable<RecordBatch> BatchesAsync(ScanSpec spec, ScanCounters metrics) => throw new NotSupportedException();

        public ValueTask<FormAnswer> AnswerAsync(ScanSpec spec, LogicalShape form, ScanCounters metrics, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask<ScanPlan> ExplainAsync(ScanSpec spec, bool analyze, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
