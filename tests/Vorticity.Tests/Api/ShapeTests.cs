using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace Vorticity.Tests.Api;

/// <summary>
/// The shapes of code that hide a problem rather than solve it, counted over the whole tree: a catch whose body does nothing,
/// a warning turned off, a task nobody waits for, a test that waits for time to pass rather than for what changes. Each count
/// only ever goes down, lowered here in the commit that takes some out; a count at zero stays, so that nothing brings the
/// shape back.
/// </summary>
/// <remarks>
/// The tree is the C# sources and the project files under <c>src</c>, <c>tests</c>, <c>bench</c>, <c>tools</c> and
/// <c>samples</c>, without build outputs, hidden directories and <c>tests/MustNotCompile</c>, whose files exist not to
/// compile. This file is left out of its own counts, since it names the shapes it counts.
/// </remarks>
public sealed class ShapeTests
{
    private static readonly string[] Areas = ["src", "tests", "bench", "tools", "samples"];

    /// <summary>What the tree holds of each shape, by area.</summary>
    private static readonly (string Shape, string Area, int Count)[] Counts =
    [
        // A catch whose body has no statement, a comment or a filter notwithstanding: the failure goes nowhere. A task nobody
        // waits for is awaited without throwing and its end read (ConfigureAwaitOptions.SuppressThrowing), a failure from
        // outside is counted (VortexTelemetry.LetGo), a refusal of the system to delete is counted (Leftovers).
        (EmptyCatch, "src", 0),
        (EmptyCatch, "tests", 0),
        (EmptyCatch, "bench", 0),
        (EmptyCatch, "tools", 0),
        (EmptyCatch, "samples", 0),

        // A warning turned off in the code rather than fixed: the pragmas still standing are named below, file by file.
        (SuppressMessage, "src", 0),
        (SuppressMessage, "tests", 0),
        (SuppressMessage, "bench", 0),
        (SuppressMessage, "tools", 0),
        (SuppressMessage, "samples", 0),

        // A project that keeps warnings from failing its build, or turns one off past the library's experimental API. The
        // one left is the scenarios' project, which also builds in a worktree of an old commit, whose warnings are not ours.
        (WarningsNotErrors, "projects", 1),
        (NoWarnPastExperimental, "projects", 0),

        // A collection of tasks a flow keeps to await later, each with its own loop and its own drain: a window of reads ahead
        // goes through Ahead, a fan-out through Execution.Waits.ForAsync, which keep and drain them in one place.
        (KeptTasks, "src", 57),

        // A block given back, then rented again into the place that named it, with nothing emptied in between: when the rent
        // fails, the place still names bytes the pool lends again, and its owner gives them back a second time. Rent first,
        // or empty the place before the rent.
        (GivenThenRented, "src", 0),

        // Memory a question takes without being granted it, out of what a budget keeps aside of its ceiling: to end a batch
        // begun, or to give back what it holds. Work that asks waits for its turn (MemoryStep.HoldAsync), and is told no.
        (Unasked, "src", 44),

        // The filter that counted a failure let go before the body ran, which the body does now (VortexTelemetry.LetGo).
        (LetsGo, "src", 0),
        (LetsGo, "tests", 0),
        (LetsGo, "bench", 0),
    ];

    /// <summary>
    /// The files a shape may still stand in, each with how often and why: anywhere else, and past these counts, it fails. A
    /// task started and dropped is one nobody awaits, whose failure goes nowhere unless something else carries it.
    /// </summary>
    private static readonly (string Shape, string File, int Count)[] Named =
    [
        // The upkeep a process holds for its life, started once through Execution.Waits.UpkeepAsync, which is made for it.
        (DroppedTask, "src/Vorticity/Session/QueryMemoryBudget.cs", 1),
        (DroppedTask, "src/Vorticity/Session/SynopsisCache.cs", 1),

        // The flow that completes a channel of parts once its workers ended: it never throws, and its end and its failure
        // are the channel's, which the reader drains to its completion.
        (DroppedTask, "src/Vorticity/Aggregation/MergedParts.cs", 1),
        (DroppedTask, "src/Vorticity/Aggregation/GroupCore.cs", 1),

        // The merge of a slice ahead: it never throws, its runs carry its failure, and its end is the semaphore the taking
        // flow awaits.
        (DroppedTask, "src/Vorticity.Dataset/SlicedMerge.cs", 1),


        // A handover VSTHRD003 cannot read: a task one flow starts for another to await, which is what the rule forbids and
        // here the mechanism meant. The opener hands the open it started to the reader that takes it, and gives back an open
        // nobody took once its lease came; the writer hands its sink the upload it started; a put hands over the start it
        // gave up on, which only its answer names.
        (Pragma, "src/Vorticity.Dataset/ObjectOpener.cs", 2),
        (Pragma, "src/Vorticity/Writing/PipeSegmentSink.cs", 1),
        (Pragma, "src/Vorticity.ObjectStorage/Http/Upload.cs", 1),

        // A delay in a test. A test waits on the thing that changes: a task, a progress, a counter it listens to, or rounds
        // of requests held (Rounds). What reads a condition again, for a state nothing signals, goes through the one helper.
        (TestDelay, "tests/Vorticity.Tests/Eventually.cs", 1),

        // A wait that checks something does not happen: a slow machine makes it truer, not more fragile.
        (TestDelay, "tests/Vorticity.Tests/Aggregation/DistinctCoreTests.cs", 1),
        (TestDelay, "tests/Vorticity.Tests/Dataset/DatasetCompactionLoopTests.cs", 3),
        (TestDelay, "tests/Vorticity.Tests/Dataset/DatasetJobBudgetTests.cs", 1),
        (TestDelay, "tests/Vorticity.Tests/Dataset/ObjectSegmentSourceFailureTests.cs", 1),
        (TestDelay, "tests/Vorticity.Tests/Execution/LaneCrewTests.cs", 1),
        (TestDelay, "tests/Vorticity.Tests/Scan/DegreeOfParallelismTests.cs", 1),
        (TestDelay, "tests/Vorticity.Tests/Writing/HashedBucketsTests.cs", 1),

        // A double whose latency or work is the subject: a slow consumer, a slow put, a slow connection, a service that
        // answers late, a read held open so that lanes overlap.
        (TestDelay, "tests/Vorticity.Tests/Aggregation/DistinctCoreTests.cs", 1),
        (TestDelay, "tests/Vorticity.Tests/Dataset/InFlightStore.cs", 1),
        (TestDelay, "tests/Vorticity.Tests/Dataset/DatasetVacuumTests.cs", 1),
        (TestDelay, "tests/Vorticity.Tests/Dataset/StoreLatency.cs", 1),
        (TestDelay, "tests/Vorticity.Tests/IO/InMemoryRangeTransport.cs", 1),
        (TestDelay, "tests/Vorticity.Tests/ObjectStorage/S3Emulator.cs", 1),
        (TestDelay, "tests/Vorticity.Tests/ObjectStorage/RequestBudgetTests.cs", 1),
        (TestDelay, "tests/Vorticity.Tests/ObjectStorage/TransportTests.cs", 1),
        (TestDelay, "tests/Vorticity.Tests/Scan/DegreeOfParallelismTests.cs", 1),

        // A step counter that bounds its steps and times them: the bounds sit far over what a busy machine adds. An exact
        // round structure holds its requests instead (Rounds).
        (TestDelay, "tests/Vorticity.Tests/IO/GroupRoundTripTests.cs", 1),
        (TestDelay, "tests/Vorticity.Tests/Dataset/DatasetKeyCursorReadTests.cs", 2),
        (TestDelay, "tests/Vorticity.Tests/Keys/SortedRunsCursorTests.cs", 2),

        // A spin that widens the window of a race, which a test of the race needs, or that holds a lock only its own thread
        // may let go.
        (TestDelay, "tests/Vorticity.Tests/Aggregation/GroupCoreTests.cs", 1),
        (TestDelay, "tests/Vorticity.Tests/Execution/LaneCrewTests.cs", 2),
        (TestDelay, "tests/Vorticity.Tests/Execution/LanesTests.cs", 3),
        (TestDelay, "tests/Vorticity.Tests/Scan/LaneGateAllocationTests.cs", 3),
        (TestDelay, "tests/Vorticity.Tests/Sealing/EpochCipherTests.cs", 1),

        // A request parked until it is cancelled, Task.Delay(Timeout.Infinite, token): no time passes in it.
        (TestDelay, "tests/Vorticity.Tests/Execution/LanesTests.cs", 2),
        (TestDelay, "tests/Vorticity.Tests/ObjectStorage/S3Emulator.cs", 1),
        (TestDelay, "tests/Vorticity.Tests/ObjectStorage/TransportTests.cs", 4),
    ];

    private const string EmptyCatch = "a catch with an empty body";
    private const string Pragma = "#pragma warning disable";
    private const string SuppressMessage = "[SuppressMessage]";
    private const string WarningsNotErrors = "TreatWarningsAsErrors false";
    private const string NoWarnPastExperimental = "NoWarn past VX0003";
    private const string DroppedTask = "a task dropped with _ =";
    private const string LetsGo = "VortexTelemetry.LetsGo";
    private const string TestDelay = "a delay in a test";
    private const string KeptTasks = "a collection of kept tasks";
    private const string Unasked = "memory taken without being granted";
    private const string GivenThenRented = "a block given back then rented into the place that named it";

    private static readonly Regex CatchLine = new Regex(@"^[ \t]*(?:\}[ \t]*)?catch\b", RegexOptions.Multiline | RegexOptions.CultureInvariant);
    private static readonly Regex PragmaLine = new Regex(@"^[ \t]*#pragma[ \t]+warning[ \t]+disable\b", RegexOptions.Multiline | RegexOptions.CultureInvariant);
    private static readonly Regex SuppressAttribute = new Regex(@"\[(?:[\w.]*\.)?(?:Unconditional)?SuppressMessage(?:Attribute)?\b", RegexOptions.CultureInvariant);
    private static readonly Regex Dropped = new Regex(@"^[ \t]*_ = (?!await\b)[^;\n]*(?:Async\(|\.ContinueWith\()", RegexOptions.Multiline | RegexOptions.CultureInvariant);
    private static readonly Regex LetsGoCall = new Regex(@"\bLetsGo\b", RegexOptions.CultureInvariant);
    private static readonly Regex Delay = new Regex(@"\bTask\.Delay\(|\bThread\.Sleep\(|\bSpinWait\b", RegexOptions.CultureInvariant);
    private static readonly Regex TaskCollection = new Regex(@"\b(?:List|Queue|Stack)<\(?[^>;\n]*\bTask\b|\bTask(?:<[^;\n]*>)?\??\[\]", RegexOptions.CultureInvariant);
    private static readonly Regex TakenUnasked = new Regex(@"^(?![ \t]*///).*(?:\.(?:TryForce|TryPass|HoldOn|HoldBeside|Overdraw)\(|\bOverdraws = (?!false\b))", RegexOptions.Multiline | RegexOptions.CultureInvariant);
    private static readonly Regex TreatWarningsFalse = new Regex(@"<TreatWarningsAsErrors>\s*false\s*<", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex NoWarn = new Regex(@"<NoWarn>([^<]*)</NoWarn>", RegexOptions.CultureInvariant);
    private static readonly Regex GiveLine = new Regex(@"^[ \t]*(?:[\w.]+\.)?(?:Return|ReturnBytes|Give)\((?:[\w.]+,[ \t]*)?(?<place>[\w.]+?)(?:\.Bytes)?\);[ \t]*\r?$", RegexOptions.Multiline | RegexOptions.CultureInvariant);
    private static readonly Regex LeavesLine = new Regex(@"^[ \t]*(?:\}[ \t]*)?(?:(?:return|throw|break|continue|goto|else|catch|finally|case)\b|yield[ \t]+break\b|default[ \t]*:)", RegexOptions.CultureInvariant);
    private static readonly Regex Discard = new Regex(@"\G_[ \t]*=[ \t]*@?[A-Za-z_][A-Za-z0-9_]*[ \t]*;", RegexOptions.CultureInvariant);

    [Fact]
    public void EveryShapeIsCountedAtWhatTheTreeStillHolds()
    {
        string root = RepositoryRoot();
        Dictionary<(string Shape, string Area), int> found = [];
        Dictionary<(string Shape, string File), int> sites = [];
        foreach (string area in Areas)
        {
            foreach (string file in Files(root, area, "*.cs"))
            {
                string text = System.IO.File.ReadAllText(file);
                string relative = Path.GetRelativePath(root, file).Replace('\\', '/');
                Add(found, EmptyCatch, area, EmptyCatches(text));
                Add(sites, Pragma, relative, PragmaLine.Count(text));
                Add(found, SuppressMessage, area, SuppressAttribute.Count(text));
                if (area == "src")
                {
                    Add(found, GivenThenRented, area, GivenThenRentedIn(text));
                    Add(sites, DroppedTask, relative, Dropped.Count(text));
                    Add(found, KeptTasks, area, TaskCollection.Count(text));
                    Add(found, Unasked, area, TakenUnasked.Count(text));
                }

                if (area == "tests")
                {
                    Add(sites, TestDelay, relative, Delay.Count(text));
                }
                Add(found, LetsGo, area, LetsGoCall.Count(text));
            }
        }

        IEnumerable<string> projects = Areas
            .SelectMany(area => Files(root, area, "*.*proj").Concat(Files(root, area, "*.props")).Concat(Files(root, area, "*.targets")))
            .Concat(Directory.EnumerateFiles(root, "Directory.Build.*"));
        foreach (string project in projects)
        {
            string text = System.IO.File.ReadAllText(project);
            Add(found, WarningsNotErrors, "projects", TreatWarningsFalse.Count(text));
            Add(found, NoWarnPastExperimental, "projects", NoWarn.Matches(text).Count(match => PastExperimental(match.Groups[1].Value)));
        }

        List<string> moved = [];
        foreach ((string shape, string area, int count) in Counts)
        {
            int now = found.GetValueOrDefault((shape, area));
            if (now != count)
            {
                moved.Add($"{shape} in {area}: {now} where {count} are counted");
            }
        }

        foreach (((string shape, string file), int now) in sites)
        {
            int named = Named.Where(site => site.Shape == shape && site.File == file).Sum(site => site.Count);
            if (now != named)
            {
                moved.Add($"{shape} in {file}: {now} where {named} are named");
            }
        }

        foreach ((string shape, string file, int count) in Named)
        {
            if (!sites.ContainsKey((shape, file)))
            {
                moved.Add($"{shape} in {file}: the file is gone where {count} are named");
            }
        }

        Assert.True(moved.Count == 0, "Shapes moved; a count only goes down, lowered here as the code goes:\n" + string.Join('\n', moved));
    }

    /// <summary>
    /// The catches of <paramref name="text"/> whose body holds nothing but blanks, comments and discards of a name
    /// (<c>_ = failure;</c>): a discard quiets the compiler about the name, and the failure still goes nowhere.
    /// </summary>
    internal static int EmptyCatches(string text)
    {
        int empty = 0;
        foreach (Match match in CatchLine.Matches(text))
        {
            int at = text.IndexOf("catch", match.Index, StringComparison.Ordinal) + "catch".Length;
            at = PastBlanks(text, at);
            if (at < text.Length && text[at] == '(')
            {
                at = PastBalanced(text, at, '(', ')');
                at = PastBlanks(text, at);
            }

            if (string.CompareOrdinal(text, at, "when", 0, 4) == 0)
            {
                at = PastBalanced(text, PastBlanks(text, at + 4), '(', ')');
                at = PastBlanks(text, at);
            }

            if (at < text.Length && text[at] == '{')
            {
                int inside = PastBlanks(text, at + 1);
                while (Discard.Match(text, inside) is { Success: true } discard && discard.Index == inside)
                {
                    inside = PastBlanks(text, inside + discard.Length);
                }

                if (inside < text.Length && text[inside] == '}')
                {
                    empty++;
                }
            }
        }

        return empty;
    }

    [Theory]
    [InlineData("try { Go(); }\ncatch { }", 1)]
    [InlineData("try { Go(); }\ncatch (IOException failure) { _ = failure; }", 1)]
    [InlineData("try { Go(); }\ncatch (IOException failure) when (Quiet)\n{\n    // gone\n    _ = failure;\n}", 1)]
    [InlineData("try { Go(); }\ncatch (IOException failure) { _ = Count(failure); }", 0)]
    [InlineData("try { Go(); }\ncatch (IOException failure) { _ = failure; throw; }", 0)]
    [InlineData("try { Go(); }\ncatch (IOException failure) { Seen = failure; }", 0)]
    public void ACatchThatOnlyDiscardsItsFailureIsEmpty(string text, int empty)
    {
        Assert.Equal(empty, EmptyCatches(text));
    }

    /// <summary>
    /// The blocks of <paramref name="text"/> given back, then rented again into the place that named them within the few lines
    /// after, with no line that empties the place (<c>= default</c>, <c>= null</c>) between. The search goes on past the end
    /// of the block that gave it back, which the flow leaves for the lines after it, and stops at a line that leaves the flow
    /// (<c>return</c>, <c>throw</c>, <c>break</c>, <c>continue</c>) or starts another branch (<c>else</c>, <c>catch</c>,
    /// <c>finally</c>, <c>case</c>).
    /// </summary>
    internal static int GivenThenRentedIn(string text)
    {
        int found = 0;
        foreach (Match give in GiveLine.Matches(text))
        {
            string place = Regex.Escape(give.Groups["place"].Value);
            Regex emptied = new Regex($@"^[ \t]*{place}[ \t]*=[ \t]*(?:default|null)\b", RegexOptions.CultureInvariant);
            Regex rented = new Regex($@"^[ \t]*{place}[ \t]*=[^;]*\b(?:Rent\w*|Whole|Allocate)\b", RegexOptions.CultureInvariant);
            string[] after = text[(give.Index + give.Length)..].Split('\n', 10);
            foreach (string line in after[1..Math.Min(after.Length, 9)])
            {
                if (emptied.IsMatch(line) || LeavesLine.IsMatch(line))
                {
                    break;
                }

                if (rented.IsMatch(line))
                {
                    found++;
                    break;
                }
            }
        }

        return found;
    }

    [Theory]
    [InlineData("Give(_slots);\n_slots = Rent<int>(2 * capacity);", 1)]
    [InlineData("Blocks.ReturnBytes(block.Bytes);\nblock = ScratchBlock<T>.Rent(length);", 1)]
    [InlineData("_account.Return(_keys);\n_account.Return(_slots);\n_keys = default;\n_slots = Blocks.Allocate<uint>(32);", 1)]
    [InlineData("Blocks.Return(account, block);\nblock = default;\nblock = Rent<T>(account, length);", 0)]
    [InlineData("Block<int> slots = Rent<int>(2 * capacity);\nGive(_slots);\n_slots = slots;", 0)]
    [InlineData("if (x)\n{\n    Blocks.Return(_moved);\n}\n_moved = Whole<byte>(size);", 1)]
    [InlineData("if (x)\n{\n    Blocks.Return(_moved);\n    return;\n}\n_moved = Whole<byte>(size);", 0)]
    [InlineData("if (x)\n{\n    Give(_slots);\n}\nelse\n{\n    _slots = Rent<int>(4);\n}", 0)]
    [InlineData("try\n{\n    Give(_slots);\n}\ncatch (OutOfMemoryException)\n{\n    _slots = Rent<int>(4);\n}", 0)]
    public void ABlockGivenBackThenRentedIntoItsPlaceIsFound(string text, int found)
    {
        Assert.Equal(found, GivenThenRentedIn(text));
    }

    /// <summary>Whether a NoWarn list names a diagnostic past the project's experimental API.</summary>
    private static bool PastExperimental(string list) =>
        list.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(id => id is not "$(NoWarn)" and not "VX0003");

    /// <summary>Past white space and comments.</summary>
    private static int PastBlanks(string text, int at)
    {
        while (at < text.Length)
        {
            if (char.IsWhiteSpace(text[at]))
            {
                at++;
            }
            else if (string.CompareOrdinal(text, at, "//", 0, 2) == 0)
            {
                int end = text.IndexOf('\n', at);
                at = end < 0 ? text.Length : end + 1;
            }
            else if (string.CompareOrdinal(text, at, "/*", 0, 2) == 0)
            {
                int end = text.IndexOf("*/", at + 2, StringComparison.Ordinal);
                at = end < 0 ? text.Length : end + 2;
            }
            else
            {
                break;
            }
        }

        return at;
    }

    /// <summary>Past the bracketed run that opens at <paramref name="at"/>, the strings in it skipped.</summary>
    private static int PastBalanced(string text, int at, char open, char close)
    {
        if (at >= text.Length || text[at] != open)
        {
            return at;
        }

        int depth = 0;
        while (at < text.Length)
        {
            char c = text[at];
            if (c == '"' || c == '\'')
            {
                at++;
                while (at < text.Length && text[at] != c)
                {
                    at += text[at] == '\\' ? 2 : 1;
                }
            }
            else if (c == open)
            {
                depth++;
            }
            else if (c == close && --depth == 0)
            {
                return at + 1;
            }

            at++;
        }

        return at;
    }

    private static void Add(Dictionary<(string, string), int> found, string shape, string area, int count) =>
        found[(shape, area)] = found.GetValueOrDefault((shape, area)) + count;

    private static IEnumerable<string> Files(string root, string area, string pattern)
    {
        string top = Path.Combine(root, area);
        if (!Directory.Exists(top))
        {
            yield break;
        }

        foreach (string file in Directory.EnumerateFiles(top, pattern, SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (relative.Contains("/obj/", StringComparison.Ordinal) || relative.Contains("/bin/", StringComparison.Ordinal)
                || relative.Contains("/.", StringComparison.Ordinal) || relative.StartsWith("tests/MustNotCompile/", StringComparison.Ordinal)
                || relative.EndsWith("/" + nameof(ShapeTests) + ".cs", StringComparison.Ordinal))
            {
                continue;
            }

            yield return file;
        }
    }

    internal static string RepositoryRoot()
    {
        for (DirectoryInfo? directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (System.IO.File.Exists(Path.Combine(directory.FullName, "Vorticity.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException($"No Vorticity.slnx above {AppContext.BaseDirectory}.");
    }
}
