using System;
using System.IO;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Expressions;
using Xunit;

namespace Vorticity.Tests.Expressions;

/// <summary>The text of a filter: what it prints is what the grammar reads back, and what the lexer refuses.</summary>
public sealed partial class FilterTextTests
{
    /// <summary>A whole-word match prints as the grammar reads it, and reads back as itself.</summary>
    [Fact]
    public void AWholeWordMatchReadsBackAsItself()
    {
        VortexExpr filter = Expr.HasToken(Expr.Field("message"), FilterLiteral.From("timeout"));
        Assert.Equal("message has token 'timeout'", filter.ToString());
        Assert.Equal(filter.ToString(), VortexExpr.Parse(filter.ToString()).ToString());
        Assert.Throws<FormatException>(() => VortexExpr.Parse("message has token 'two words'"));
        Assert.Throws<FormatException>(() => VortexExpr.Parse("message has token 42"));
    }

    /// <summary>An escape that is a quote, or a byte past ASCII, prints as a literal the lexer reads back, not as an open text.</summary>
    [Theory]
    [InlineData((byte)'\'')]
    [InlineData((byte)'!')]
    [InlineData((byte)0xA7)]
    public void AnEscapeReadsBackAsItself(byte escape)
    {
        VortexExpr filter = Expr.Like(Expr.Field("name"), FilterLiteral.From("50!%%"), escape);
        StringMatchExpr read = Assert.IsType<StringMatchExpr>(VortexExpr.Parse(filter.ToString()));
        Assert.Equal(escape, read.Escape);
        Assert.Equal(filter.ToString(), read.ToString());
    }

    /// <summary>A marker past the parameters given, or past an int, is a format error, not a null that keeps no row nor an overflow.</summary>
    [Fact]
    public void AMarkerThatNamesNoParameterIsAFormatError()
    {
        FilterLiteral[] parameters = [FilterLiteral.From(1L)];
        Assert.Equal("day = 1", ExprText.Parse("day = ?0", parameters).ToString());
        Assert.Throws<FormatException>(() => ExprText.Parse("day = ?1", parameters));
        Assert.Throws<FormatException>(() => ExprText.Parse("day = ?99999999999", parameters));
    }

    /// <summary>An integer past a ulong is a double, as the grammar says.</summary>
    [Fact]
    public void AnIntegerPastAULongIsADouble()
    {
        ComparisonExpr comparison = Assert.IsType<ComparisonExpr>(VortexExpr.Parse("big > 18446744073709551616"));
        Assert.Equal(FilterLiteralKind.Float, comparison.Value.Kind);
        Assert.Equal(18446744073709551616d, comparison.Value.FloatValue);
    }

    /// <summary>An interpolated filter takes as many holes as it is written with, each checked against the column before it.</summary>
    [Fact]
    public async Task AFilterTakesSeveralHoles()
    {
        await using VortexFile file = await WrittenAsync<Line>([new Line(1, "one"), new Line(2, "two"), new Line(3, "three"), new Line(4, "two")]);
        Assert.Equal(1, await file.Scan().Where($"id > {2L} and message = {"two"}").CountAsync(Ct));
        Assert.Equal(3, await file.Scan().Where($"id in ({1L}, {3L}, {4L})").CountAsync(Ct));
        Assert.Equal(1, await file.Scan().Where($"id >= {2L} and id <= {3L} and message != {"two"}").CountAsync(Ct));
        Assert.Throws<VortexSchemaException>(() => file.Scan().Where($"message = {"two"} and id = {"2"}"));
    }

    /// <summary>A hole after <c>has token</c> is a value of the column before it, whatever the file calls its other columns.</summary>
    [Fact]
    public async Task AHoleAfterHasTokenIsAValueOfTheColumnBeforeIt()
    {
        string word = "timeout";
        await using VortexFile plain = await WrittenAsync<Line>([new Line(1, "read timeout"), new Line(2, "timeouts"), new Line(3, "a timeout, twice")]);
        Assert.Equal(2, await plain.Scan().Where($"message has token {word}").CountAsync(Ct));
        Assert.Equal(1, await plain.Scan().Where($"id > {1L} and message HAS TOKEN {word}").CountAsync(Ct));
        Assert.Equal(1, await plain.Scan().Where($"not (message has token {word})").CountAsync(Ct));
        Assert.Throws<VortexSchemaException>(() => plain.Scan().Where($"id has token {word}"));
        Assert.Throws<FormatException>(() => plain.Scan().Where($"has token {word}"));

        // A column of integers named token does not take the word, and is not asked to.
        await using VortexFile beside = await WrittenAsync<NumberedLine>([new NumberedLine("read timeout", 7, 1), new NumberedLine("timeouts", 8, 2)]);
        Assert.Equal(1, await beside.Scan().Where($"message has token {word}").CountAsync(Ct));
        Assert.Equal(1, await beside.Scan().Where($"message has token {word} and token = {7}").CountAsync(Ct));
        Assert.Equal(1, await beside.Scan().Where($"has = {2} and token = {8}").CountAsync(Ct));
    }

    /// <summary>A column named token is a column before every operator, and prints without quotes.</summary>
    [Fact]
    public async Task AColumnNamedTokenTakesTheHoleOfEveryOperator()
    {
        await using VortexFile numbers = await WrittenAsync<NumberedLine>([new NumberedLine("a", 7, 1), new NumberedLine("b", 8, 2), new NumberedLine("c", 9, 3)]);
        Assert.Equal(1, await numbers.Scan().Where($"token = {8}").CountAsync(Ct));
        Assert.Equal(2, await numbers.Scan().Where($"token != {8}").CountAsync(Ct));
        Assert.Equal(1, await numbers.Scan().Where($"token < {8}").CountAsync(Ct));
        Assert.Equal(2, await numbers.Scan().Where($"token <= {8}").CountAsync(Ct));
        Assert.Equal(1, await numbers.Scan().Where($"token > {8}").CountAsync(Ct));
        Assert.Equal(2, await numbers.Scan().Where($"token >= {8}").CountAsync(Ct));
        Assert.Equal(2, await numbers.Scan().Where($"token in ({7}, {9})").CountAsync(Ct));
        Assert.Equal(1, await numbers.Scan().Where($"token not in ({7}, {9})").CountAsync(Ct));

        await using VortexFile texts = await WrittenAsync<TokenLine>([new TokenLine("read timeout"), new TokenLine("timeouts"), new TokenLine("write")]);
        Assert.Equal(1, await texts.Scan().Where($"token has token {"timeout"}").CountAsync(Ct));
        Assert.Equal(2, await texts.Scan().Where($"token contains {"timeout"}").CountAsync(Ct));
        Assert.Equal(1, await texts.Scan().Where($"token starts with {"timeout"}").CountAsync(Ct));
        Assert.Equal(1, await texts.Scan().Where($"token like {"%out"}").CountAsync(Ct));

        Assert.Equal("token has token 'timeout'", VortexExpr.Parse("token has token 'timeout'").ToString());
        Assert.Equal("has = 1", VortexExpr.Parse("has = 1").ToString());
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<VortexFile> WrittenAsync<TRow>(TRow[] rows)
        where TRow : IVortexRecord<TRow>
    {
        using MemoryStream stream = new MemoryStream();
        await using (VortexFileWriter writer = VortexSession.Default.CreateWriter(PipeWriter.Create(stream, new StreamPipeWriterOptions(leaveOpen: true)), TRow.Schema))
        {
            await writer.WriteAsync<TRow>(rows, Ct);
            await writer.CompleteAsync(Ct);
        }

        return await MemoryFiles.OpenAsync(stream.ToArray());
    }

    [VortexRecord]
    public partial record struct Line([VortexColumn("id")] long Id, [VortexColumn("message")] string Message);

    [VortexRecord]
    public partial record struct NumberedLine(
        [VortexColumn("message")] string Message, [VortexColumn("token")] int Token, [VortexColumn("has")] int Has);

    [VortexRecord]
    public partial record struct TokenLine([VortexColumn("token")] string Token);
}
