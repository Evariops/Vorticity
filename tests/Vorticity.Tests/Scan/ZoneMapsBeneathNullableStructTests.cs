// The zone maps of a field beneath a nullable struct. The struct's absent rows store some value of the field, where a
// filter reads null, and what a zone map says of them depends on the release that wrote it: Vortex 0.86.1 counts what is
// stored, 0.90 to 0.95 write no map, and 0.99 counts the rows as null and says so in the map's metadata (`logical_stats`).
//
// The file of 0.86.1 is `struct{a: i32, b: struct{c: utf8?, d: struct{e: bool, f: list(i64)}}?}`, 1,024 rows, `b` absent
// from one in six: a map that calls `b.d.e` free of nulls, over 170 rows a filter reads null.
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Columns;
using Vorticity.Expressions;
using Vorticity.Layouts;
using Vorticity.Scanning;
using Vorticity.Types;
using Xunit;

namespace Vorticity.Tests.Scan;

public sealed class ZoneMapsBeneathNullableStructTests
{
    private const string Earlier = "earlier";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Each field asked for its nulls, for its values and for one of them: as many rows with the zone maps as without.</summary>
    [Theory]
    [InlineData(Earlier)]
    [InlineData("types/struct_flat_nullable_r1024")]
    [InlineData("types/struct_flat_nullable_r8193")]
    [InlineData("types/struct_nested_deep_nonnull_r8193")]
    [InlineData("types/struct_nested_deep_nullable_r8193")]
    public async Task AFilterFindsTheRowsItFindsWithoutZoneMaps(string name)
    {
        await using VortexFile file = await VortexFile.OpenAsync(PathOf(name), Ct);
        List<string> wrong = [];
        int asked = 0;
        foreach ((string path, DType type) in Leaves(file.DType, string.Empty))
        {
            foreach (VortexExpr filter in Questions(Expr.Field(path), type))
            {
                long pruned = await RowsAsync(file.ScanBuilder().Where(filter));
                long whole = await RowsAsync(file.ScanBuilder().Where(filter).WithPruning(false));
                long counted = await file.ScanBuilder().Where(filter).CountAsync(Ct);
                asked++;
                if (pruned != whole || counted != whole)
                {
                    wrong.Add($"{filter}: {pruned} rows, {counted} counted, for {whole}");
                }
            }
        }

        Assert.Empty(wrong);
        Assert.True(asked >= 6, $"only {asked} filters asked");
    }

    /// <summary>The rows of the earlier file that `b` is absent from, which its zone map counts no null in.</summary>
    [Fact]
    public async Task TheRowsOfAnAbsentStructAreNullInItsFields()
    {
        await using VortexFile file = await VortexFile.OpenAsync(PathOf(Earlier), Ct);
        Assert.Equal(170, await file.ScanBuilder().Where(Expr.IsNull(Expr.Field("b.d.e"))).CountAsync(Ct));
        Assert.Equal(854, await file.ScanBuilder().Where(Expr.IsNotNull(Expr.Field("b.d.e"))).CountAsync(Ct));
    }

    /// <summary>A map that says it counts absent rows as null prunes, and one that does not say so does not; a field of no nullable struct keeps its own.</summary>
    [Fact]
    public async Task OnlyAMapOfWhatAFilterReadsPrunes()
    {
        await using VortexFile earlier = await VortexFile.OpenAsync(PathOf(Earlier), Ct);
        Assert.Equal((1, 0, 3), Maps(earlier));

        await using VortexFile nullableRoot = await VortexFile.OpenAsync(PathOf("types/struct_flat_nullable_r8193"), Ct);
        (int above, int usable, int beneath) = Maps(nullableRoot);
        Assert.Equal(0, above);
        Assert.True(beneath > 0, "no zone map beneath the nullable root");
        Assert.Equal(beneath, usable);
    }

    /// <summary>How many maps prune with no nullable struct above them, how many beneath one do, and how many lie beneath one.</summary>
    private static (int Above, int Usable, int Beneath) Maps(VortexFile file)
    {
        int above = 0;
        int usable = 0;
        int beneath = 0;
        Walk(file.LayoutTree.Root, false);
        return (above, usable, beneath);

        void Walk(LayoutNode node, bool absent)
        {
            if (node.Encoding == LayoutEncodingId.Zoned && node.TryGetZoneMap(out ZoneMap map))
            {
                beneath += absent ? 1 : 0;
                usable += absent && map.IsPruningAvailable ? 1 : 0;
                above += !absent && map.IsPruningAvailable ? 1 : 0;
            }

            bool below = absent || (node.Encoding == LayoutEncodingId.Struct && node.DType.IsNullable);
            for (int i = 0; i < node.ChildCount; i++)
            {
                Walk(node.GetChild(i), below);
            }
        }
    }

    private static IEnumerable<VortexExpr> Questions(FieldExpr field, DType type)
    {
        yield return Expr.IsNull(field);
        yield return Expr.IsNotNull(field);
        switch (type.Kind)
        {
            case DTypeKind.Primitive:
                yield return Expr.Eq(field, Expr.Literal(FilterLiteral.From(99)));
                yield return Expr.Gt(field, Expr.Literal(FilterLiteral.From(8_000)));
                yield return Expr.Lt(field, Expr.Literal(FilterLiteral.From(0)));
                break;
            case DTypeKind.Bool:
                yield return Expr.Eq(field, Expr.Literal(FilterLiteral.From(true)));
                yield return Expr.Eq(field, Expr.Literal(FilterLiteral.From(false)));
                break;
            case DTypeKind.Utf8:
                yield return Expr.Gt(field, Expr.Literal(FilterLiteral.From("m")));
                break;
            default:
                break;
        }
    }

    private static IEnumerable<(string Path, DType Type)> Leaves(DType type, string above)
    {
        for (int i = 0; i < type.FieldCount; i++)
        {
            string path = above + type.GetFieldName(i);
            DType field = type.GetField(i);
            if (field.Kind != DTypeKind.Struct)
            {
                yield return (path, field);
                continue;
            }

            foreach ((string, DType) leaf in Leaves(field, path + "."))
            {
                yield return leaf;
            }
        }
    }

    private static async Task<long> RowsAsync(ScanBuilder scan)
    {
        long rows = 0;
        await foreach (RecordBatch batch in scan.ExecuteAsync().WithCancellation(Ct))
        {
            using (batch)
            {
                rows += batch.RowCount;
            }
        }

        return rows;
    }

    private static string PathOf(string name, [CallerFilePath] string source = "") => name == Earlier
        ? Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "..", "Data", "earlier-releases", "nested-nullable-struct-0.86.1.vortex"))
        : Corpus.Path(name);
}
