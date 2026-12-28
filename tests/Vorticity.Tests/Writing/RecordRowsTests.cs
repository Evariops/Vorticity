using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Types;
using Vorticity.Writing;
using Xunit;

namespace Vorticity.Tests.Writing;

/// <summary>
/// Records turned into a builder's columns a slice at a time, in room made for them all first: the rows a whole append
/// gives, whatever their members, and none of them when one is refused. A short text is written without a call when it is
/// ASCII, and as any other when it is not.
/// </summary>
public sealed partial class RecordRowsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Every kind of member, over more rows than two slices, after rows the builder holds already.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(300)]
    [InlineData(20_011)]
    public async Task RecordsOfEveryKindOfMemberAreReadBack(int count)
    {
        Everything[] rows = [.. Enumerable.Range(0, count).Select(Everything.Of)];
        int before = Math.Min(count, 77);
        using ScratchFile scratch = new ScratchFile();
        await using (VortexFileWriter writer = VortexSession.Default.CreateWriter<Everything>(scratch.Path, new VortexWriteOptions { RowBlockSize = 4_096 }))
        {
            Everything.WriteRows(writer.Builder<Everything>(), rows.AsSpan(0, before));
            await writer.WriteAsync<Everything>(rows.AsSpan(before), Ct);
            await writer.CompleteAsync(Ct);
        }

        await using VortexFile file = await VortexFile.OpenAsync(scratch.Path, Ct);
        List<Everything> read = await file.Scan<Everything>().ToRecordsAsync(Ct).ToListAsync(Ct);
        Assert.Equal(count, read.Count);
        for (int i = 0; i < count; i++)
        {
            Assert.Equal(rows[i].Text(), read[i].Text());
        }
    }

    /// <summary>Room made for rows is enough for them: the buffers whose bytes a row are known do not grow as the rows come.</summary>
    [Fact]
    public void RoomMadeForTheRowsIsNotGrownAgain()
    {
        const int Count = 1 << 17;
        TestAccount account = new TestAccount();
        StructStore store = (StructStore)ColumnStores.Create(VortexTypes.ToDType(Fixed.Schema, new DTypeArena()), account, VortexSession.Default.Options.Extensions);
        store.AppendDefault();
        store.EnsureRoom(Count);
        long made = account.Held;
        long most = account.Most;
        Assert.InRange(made, Count * 80L, Count * 200L);
        for (int i = 0; i < Count; i++)
        {
            store.AppendDefault();
        }

        Assert.Equal(made, account.Held);
        Assert.Equal(most, account.Most);
        store.EnsureRoom(0);
        Assert.Equal(made, account.Held);
        store.Release();
        Assert.Equal(0, account.Held);
    }

    /// <summary>A record refused in a later slice takes the slices before it out of the builder with it.</summary>
    [Fact]
    public async Task ARecordRefusedInALaterSliceLeavesTheBuilderAsItWas()
    {
        Named[] rows = [.. Enumerable.Range(0, 30_000).Select(static i => new Named(i, $"name-{i}", i))];
        Named[] refused = [.. rows];
        refused[29_000] = new Named(0, "past the scale", 0.0000000000000000000001m);
        using ScratchFile scratch = new ScratchFile();
        await using (VortexFileWriter writer = VortexSession.Default.CreateWriter<Named>(scratch.Path))
        {
            await Assert.ThrowsAsync<VortexSchemaException>(async () => await writer.WriteAsync<Named>(refused, Ct));
            Assert.Equal(0, writer.Builder<Named>().Store.Rows);
            await writer.WriteAsync<Named>(rows, Ct);
            await writer.CompleteAsync(Ct);
        }

        await using VortexFile file = await VortexFile.OpenAsync(scratch.Path, Ct);
        Assert.Equal(rows, await file.Scan<Named>().ToRecordsAsync(Ct).ToListAsync(Ct));
    }

    /// <summary>
    /// A text of every length around the short ones, ASCII whole or with one character past it at each place, is the UTF-8
    /// the encoding gives, and its view the one its bytes make.
    /// </summary>
    [Fact]
    public void AShortTextIsTheBytesTheEncodingGives()
    {
        List<string> texts = [];
        foreach (int length in Enumerable.Range(0, 70))
        {
            string ascii = new string([.. Enumerable.Range(0, length).Select(static i => (char)((i * 37 % 127) + 1))]);
            texts.Add(ascii);
            for (int at = 0; at < length; at++)
            {
                foreach (char other in (ReadOnlySpan<char>)['\u007F', '\u0080', 'é', '\u0100', '€', '\uFF41', '\uD800'])
                {
                    texts.Add(ascii[..at] + other + ascii[(at + 1)..]);
                }
            }
        }

        DType utf8 = new DTypeArena().Utf8(Nullability.NonNullable);
        VarBinStore chars = new VarBinStore(utf8, TestAccount.Shared);
        VarBinStore bytes = new VarBinStore(utf8, TestAccount.Shared);
        foreach (string text in texts)
        {
            chars.Append(text.AsSpan());
            bytes.Append(Encoding.UTF8.GetBytes(text));
        }

        try
        {
            CanonicalArena arena = new CanonicalArena();
            CanonicalNode one = arena.GetNode(chars.Build(arena, texts.Count));
            CanonicalNode other = arena.GetNode(bytes.Build(arena, texts.Count));
            for (int i = 0; i < texts.Count; i++)
            {
                Assert.True(ViewValues.At(one, i).SequenceEqual(Encoding.UTF8.GetBytes(texts[i])), $"text {i}, of {texts[i].Length} characters");
            }

            Assert.True(one.Views.Span.SequenceEqual(other.Views.Span), "the views are not the ones the bytes make");
        }
        finally
        {
            chars.Release();
            bytes.Release();
        }
    }

    /// <summary>An instant is stored as the whole units before it, on either side of 1970, whatever the unit.</summary>
    [Fact]
    public void AnInstantIsTheWholeUnitsBeforeIt()
    {
        (TimeUnit Unit, long Ticks)[] units =
        [
            (TimeUnit.Microseconds, TimeSpan.TicksPerMicrosecond),
            (TimeUnit.Milliseconds, TimeSpan.TicksPerMillisecond),
            (TimeUnit.Seconds, TimeSpan.TicksPerSecond),
        ];
        long[] ticks = [0, 1, 9, 10, 11, 9_999, 10_000, 10_001, 9_999_999, 10_000_001, 17_000_000_000_000_003];
        DType integers = new DTypeArena().Primitive(PType.I64, Nullability.NonNullable);
        foreach ((TimeUnit unit, long per) in units)
        {
            FixedStore store = new FixedStore(integers, TestAccount.Shared) { TemporalUnit = unit };
            List<long> expected = [];
            foreach (long distance in ticks.Concat(ticks.Select(static t => -t)))
            {
                BuilderValues.AppendTimestamp(store, DateTime.UnixEpoch.AddTicks(distance));
                expected.Add((long)Math.Floor((decimal)distance / per));
            }

            CanonicalArena arena = new CanonicalArena();
            CanonicalNode node = arena.GetNode(store.Build(arena, expected.Count));
            Assert.Equal(expected, MemoryMarshal.Cast<byte, long>(node.Values.Span)[..expected.Count].ToArray());
            store.Release();
        }
    }

    /// <summary>A file of the test's own, deleted with it.</summary>
    private sealed class ScratchFile : IDisposable
    {
        internal string Path { get; } = System.IO.Path.Combine(AppContext.BaseDirectory, $"record-rows-{Environment.ProcessId}-{Guid.NewGuid():N}.vortex");

        public void Dispose() => System.IO.File.Delete(Path);
    }

    [VortexRecord]
    public partial record struct Named(int Id, string Name, decimal Price);

    [VortexRecord]
    public partial record struct Fixed(int A, double? B, bool C, Guid D, string E, DateTime F, int[] G, Point H);

    [VortexRecord]
    public partial record struct Point(int X, string? Label);

    [VortexRecord]
    public partial record struct Everything(
        long Id,
        int? Maybe,
        bool Flag,
        bool? MaybeFlag,
        Guid Trace,
        string Name,
        string? Note,
        DateTime At,
        decimal Price,
        int[] Values,
        List<string> Tags,
        Point Where,
        Point? Then)
    {
        internal static Everything Of(int i) => new Everything(
            i,
            i % 5 == 0 ? null : i,
            i % 3 == 0,
            i % 4 == 0 ? null : i % 2 == 0,
            new Guid(i, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10),
            $"name-{i % 1_000}",
            i % 6 == 0 ? null : $"une note accentuée, la n° {i}",
            new DateTime(1960 + (i % 90), 1, 1, 0, 0, 0, DateTimeKind.Unspecified).AddMilliseconds(i),
            i / 100m,
            [.. Enumerable.Range(i, i % 4)],
            [.. Enumerable.Range(0, i % 3).Select(j => $"tag-{i + j}")],
            new Point(i, i % 2 == 0 ? null : "p"),
            i % 7 == 0 ? null : new Point(-i, "q"));

        internal readonly string Text() =>
            string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"{Id}|{Maybe}|{Flag}|{MaybeFlag}|{Trace}|{Name}|{Note ?? "null"}|{At.Ticks}|{Price:0.00}|{string.Join(',', Values)}|{string.Join(',', Tags)}|{Where}|{Then}");
    }
}
