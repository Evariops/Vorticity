// A piece of a word looked for in the words a token index lists: the blocks left are those that hold a word with the piece in
// its place, whatever the segments the words lie in, and never fewer than those that hold a row that matches.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Compute;
using Vorticity.Expressions;
using Vorticity.Indexes;
using Vorticity.Writing;
using Xunit;

namespace Vorticity.Tests.Indexes;

public sealed partial class WordPartTests
{
    private const int Block = 64;
    private const int Rows = 16_384;

    private static readonly string[] s_words = ["request", "Timeout", "session", "cache", "erreur", "terreur", "erreurs", "déjà", "x1"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(65_536, false)]
    [InlineData(32, false)]
    [InlineData(32, true)]
    public async Task APieceOfAWordLeavesTheBlocksOfTheWordsThatHoldIt(int segmentWords, bool folds)
    {
        string[] texts = Texts();
        string scratch = TestScratch.Create("vorticity-word-parts-");
        try
        {
            string path = Path.Combine(scratch, "lines.vortex");
            await WriteAsync(path, texts, IndexSpec.TokenPostings(folds).WithSegmentEntries(segmentWords));
            await using VortexFile file = await VortexSession.Default.OpenAsync(path, cancellationToken: Ct);
            (string Piece, WordPlace Place)[] pieces =
            [
                ("deadl", WordPlace.Inside), ("eadloc", WordPlace.Inside), ("éjà", WordPlace.Inside), ("zebra", WordPlace.Inside), ("7a3", WordPlace.Inside),
                ("deadl", WordPlace.Start), ("1f", WordPlace.Start), ("1f0", WordPlace.Start), ("zzz", WordPlace.Start),
                ("locked", WordPlace.End), ("reur", WordPlace.End), ("3f0", WordPlace.End), (new string('w', 70), WordPlace.Inside), (new string('w', 70), WordPlace.Start),
            ];
            foreach ((string piece, WordPlace place) in pieces)
            {
                // Between spaces, or at an end of the pattern that is not one of the value.
                string pattern = (place == WordPlace.Start ? " " : string.Empty) + piece + (place == WordPlace.End ? " " : string.Empty);
                BlockMask live = await LiveAsync(file, Expr.Contains(Expr.Field("Text"), Bytes(pattern)));
                for (int block = 0; block < Rows / Block; block++)
                {
                    string[] rows = texts[(block * Block)..((block + 1) * Block)];
                    bool matches = rows.Any(text => text.Contains(pattern, StringComparison.Ordinal));
                    bool holds = rows.SelectMany(static text => text.Split(' ', ',')).Any(word => Holds(word, piece, place, folds));
                    Assert.True(live.IsLive(block) || !matches, $"Block {block} holds '{pattern}' and was ruled out.");
                    Assert.True(piece.Length < WordPart.Least || live.IsLive(block) == holds, $"Block {block}: '{pattern}' {(holds ? "is in a word" : "is in no word")} of it.");
                }
            }
        }
        finally
        {
            Refusals.DeleteDirectory(scratch);
        }
    }

    /// <summary>Pieces with whole words, in a pattern, in both sides of an or and of an and: what each leaves is combined as the filter says.</summary>
    [Fact]
    public async Task PiecesCombineWithWordsAndWithEachOther()
    {
        string[] texts = Texts();
        string scratch = TestScratch.Create("vorticity-word-parts-");
        try
        {
            string path = Path.Combine(scratch, "lines.vortex");
            await WriteAsync(path, texts, IndexSpec.TokenPostings().WithSegmentEntries(100));
            await using VortexFile file = await VortexSession.Default.OpenAsync(path, cancellationToken: Ct);
            FieldExpr text = Expr.Field("Text");
            (VortexExpr Filter, Func<string, bool> Keep)[] cases =
            [
                (Expr.Like(text, Bytes("%adlock%")), static t => t.Contains("adlock", StringComparison.Ordinal)),
                (Expr.Like(text, Bytes("%session%adlock%")), static t => t.IndexOf("session", StringComparison.Ordinal) is >= 0 and int at && t.IndexOf("adlock", at + 7, StringComparison.Ordinal) >= 0),
                (Expr.StartsWith(text, Bytes("deadlo")), static t => t.StartsWith("deadlo", StringComparison.Ordinal)),
                (Expr.Contains(text, Bytes("che deadlocked ses")), static t => t.Contains("che deadlocked ses", StringComparison.Ordinal)),
                (Expr.Or(Expr.Contains(text, Bytes("adlock")), Expr.HasToken(text, Bytes("zebra"))), static t => t.Contains("adlock", StringComparison.Ordinal)),
                (Expr.And(Expr.Contains(text, Bytes("adlock")), Expr.Contains(text, Bytes("essio"))), static t => t.Contains("adlock", StringComparison.Ordinal) && t.Contains("essio", StringComparison.Ordinal)),
            ];
            foreach ((VortexExpr filter, Func<string, bool> keep) in cases)
            {
                BlockMask live = await LiveAsync(file, filter);
                for (int block = 0; block < Rows / Block; block++)
                {
                    Assert.True(live.IsLive(block) || !texts[(block * Block)..((block + 1) * Block)].Any(keep), $"Block {block} matches {filter} and was ruled out.");
                }

                Assert.InRange(live.LiveCount, 0, Rows / Block / 4);
            }
        }
        finally
        {
            Refusals.DeleteDirectory(scratch);
        }
    }

    /// <summary>A piece that lies in some word of every block stops the reading of the others; one of a filter others left few blocks to is not looked for.</summary>
    [Fact]
    public async Task WordsThatWouldTellNothingAreNotRead()
    {
        string[] texts = Texts();
        string scratch = TestScratch.Create("vorticity-word-parts-");
        try
        {
            string path = Path.Combine(scratch, "lines.vortex");
            await WriteAsync(path, texts, IndexSpec.TokenPostings());
            await using VortexFile file = await VortexSession.Default.OpenAsync(path, cancellationToken: Ct);
            KeyIndexPruner everywhere = await PrunerAsync(file, Expr.Contains(Expr.Field("Text"), Bytes("essio")));
            BlockMask live = new BlockMask(file.RowCount, Block);
            await everywhere.RefineAsync(file, live, Ct);
            Assert.Equal(Rows / Block, live.LiveCount);

            KeyIndexPruner few = await PrunerAsync(file, Expr.Contains(Expr.Field("Text"), Bytes("adlock")));
            BlockMask one = new BlockMask(file.RowCount, Block);
            one.KeepOnly(new RowRange(0, Block));
            await few.RefineAsync(file, one, Ct);
            Assert.Equal((0, 0L, 1), (few.Segments, few.Bytes, one.LiveCount));
        }
        finally
        {
            Refusals.DeleteDirectory(scratch);
        }
    }

    /// <summary>Some megabytes of words, gone over by one lane or by several: the rows are those of a scan of every line.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    public async Task LanesGoOverTheWordsTogether(int degree)
    {
        Random random = new Random(5);
        string[] texts = new string[400_000];
        for (int row = 0; row < texts.Length; row++)
        {
            texts[row] = $"id {random.NextInt64(1L << 60):x} of {s_words[row % s_words.Length]}";
        }

        string scratch = TestScratch.Create("vorticity-word-parts-");
        try
        {
            string path = Path.Combine(scratch, "lines.vortex");
            await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = degree);
            await using (VortexFileWriter writer = session.CreateWriter<Line>(path, new VortexWriteOptions { Indexes = IndexPolicy.None.TokenPostings("Text", required: true).WithBudgetPerMille(100_000) }))
            {
                await writer.WriteAsync<Line>(Array.ConvertAll(texts, static text => new Line(text)), Ct);
                await writer.CompleteAsync(Ct);
            }

            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            foreach (string piece in new[] { "ab12c", "ab12c3", " f00d", "essio", "zebra" })
            {
                Projection<string> rows = file.Scan<Line>().Where(line => line.Text.Contains(piece)).Select(line => line.Text);
                Assert.Equal(texts.Where(text => text.Contains(piece, StringComparison.Ordinal)).Order(StringComparer.Ordinal), (await rows.ToListAsync(Ct)).Order(StringComparer.Ordinal));
                Assert.True(piece != "zebra" || rows.Metrics.BlocksDecoded == 0, $"{rows.Metrics.BlocksDecoded} blocks decoded for a piece of no word.");
            }
        }
        finally
        {
            Refusals.DeleteDirectory(scratch);
        }
    }

    private static async Task<BlockMask> LiveAsync(VortexFile file, VortexExpr filter)
    {
        KeyIndexPruner? pruner = await KeyIndexPruner.BuildAsync(file, filter, Block, Ct);
        BlockMask live = new BlockMask(file.RowCount, Block);
        if (pruner is not null)
        {
            await pruner.RefineAsync(file, live, Ct);
        }

        return live;
    }

    private static async Task<KeyIndexPruner> PrunerAsync(VortexFile file, VortexExpr filter) =>
        Assert.IsType<KeyIndexPruner>(await KeyIndexPruner.BuildAsync(file, filter, Block, Ct));

    /// <summary>Whether the index says that <paramref name="word"/> may hold the piece: as it keeps it, its first 64 bytes, folded when it folds.</summary>
    private static bool Holds(string word, string piece, WordPlace place, bool folds)
    {
        string kept = word.Length > Tokens.Longest ? word[..Tokens.Longest] : word;
        string asked = piece.Length > Tokens.Longest ? piece[..Tokens.Longest] : piece;
        StringComparison how = folds ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return place switch
        {
            WordPlace.Start => kept.StartsWith(asked, how),
            WordPlace.End => kept.Length == Tokens.Longest || kept.EndsWith(asked, how),
            _ => kept.Length == Tokens.Longest || kept.Contains(asked, how),
        };
    }

    /// <summary>Lines of a few words of a vocabulary and one of its own, rare ones in one line of four thousand.</summary>
    private static string[] Texts()
    {
        Random random = new Random(13);
        string[] texts = new string[Rows];
        for (int row = 0; row < Rows; row++)
        {
            List<string> words = [.. Enumerable.Range(0, random.Next(2, 6)).Select(_ => s_words[random.Next(s_words.Length)])];
            words.Insert(random.Next(words.Count), random.NextInt64(1L << 40).ToString("x", System.Globalization.CultureInfo.InvariantCulture));
            if (random.Next(1_500) == 0)
            {
                words.Insert(random.Next(words.Count + 1), random.Next(2) == 0 ? "deadlocked" : "DEADLOCK");
            }

            if (random.Next(3_000) == 0)
            {
                words.Insert(random.Next(words.Count + 1), new string('w', random.Next(60, 90)));
            }

            texts[row] = string.Join(random.Next(3) == 0 ? "," : " ", words);
        }

        texts[5_000] = "deadlock at the start of the line";
        texts[9_000] = "the cache deadlocked session";
        return texts;
    }

    private static async Task WriteAsync(string path, string[] texts, IndexSpec index)
    {
        VortexWriteOptions options = new VortexWriteOptions
        {
            RowBlockSize = Block,
            IndexBudgetPerMille = 1_000_000,
            WritePolicy = WritePolicy.None.For("Text", index),
        };
        await using VortexFileWriter writer = VortexSession.Default.CreateWriter<Line>(path, options);
        await writer.WriteAsync<Line>(Array.ConvertAll(texts, static text => new Line(text)), Ct);
        await writer.CompleteAsync(Ct);
    }

    private static FilterLiteral Bytes(string text) => FilterLiteral.From(Encoding.UTF8.GetBytes(text));

    [VortexRecord]
    public partial record struct Line(string Text);
}
