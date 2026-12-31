# Aggregates

Ask for answers instead of rows: several in one pass, one row per group, with an aggregator of your
own, on as many cores as the session allows.

```csharp
Scan<Reading> recent = file.Scan<Reading>().Where(r => r.Day >= 900);
Summary s = await recent
    .AggregateAsync<Summary>(a => (a.Min(r => r.Celsius), a.Max(r => r.Celsius), a.Count(), a.CountDistinct(r => r.City)));

[VortexRecord]
public partial record struct Summary(double? Min, double? Max, long Rows, long Cities);
```

```
AggregateAsync, four answers       1.9 ms  min 10.1, max 49.9, 100000 rows, 8 cities; 1 blocks decoded
```

## Several answers in one pass

`AggregateAsync` takes a lambda over an `Aggregates<Reading>` and computes all its answers in a single
pass over the rows the scan keeps. One answer comes back as itself, as in
`await scan.AggregateAsync(a => a.Count())`. Several answers, any number of them, go into the record
named by `AggregateAsync<TResult>`, whose members take them in order. Each member has the type of
its answer or its nullable form.

The members of `a` are `Count()`, `CountDistinct`, `Sum`, `Min`, `Max`, `Average`, `Variance`,
`StandardDeviation` and `Aggregate`, each over a column named as in a filter. There are also `Count`,
`Any` and `All` of a predicate, and `Where`, which filters the aggregates that follow it (see
[a filtered group](#a-filtered-group)). `Variance` and `StandardDeviation` are the sample statistics,
divided by `n − 1`, and null below two values.

As with a filter, the lambda runs once and describes the work. Nothing is evaluated per row in your
code. Here the `Where` let the zone maps skip 109 blocks, and the four answers came from the 14 left.
Only one of them had a column brought to its plain form, and the others were read as runs and
dictionaries.

For a single answer, the scan also has its own sinks: `CountAsync`, `AnyAsync`, `MinAsync`,
`MaxAsync`, `SumAsync`, `AverageAsync`, `CountDistinctAsync`, and `AggregateAsync` with an
[aggregator of your own](#an-aggregator-of-your-own). An aggregate runs
block by block on the encoded form, never hands a batch to your code, keeps one state per chunk and
merges the states at the end. [The query design](../design/16-queries.md#92-aggregates-block-by-block)
lists what each encoding lets it skip.

## Group by

```csharp
Scan<CitySpread> byCity = file.Scan<Reading>()
    .GroupBy(r => r.City)
    .Select(g => (g.Key, g.Average(r => r.Celsius), g.Aggregate<double, Welford<double>, WelfordState>(r => r.Celsius)))
    .As<CitySpread>();
await foreach (CitySpread city in byCity.ToRecordsAsync())
{
    lines[line++] = $"  {city.City,-10} mean {city.Mean:F4}  variance {city.State.Variance:F4}";
}

[VortexRecord]
public partial record struct CitySpread(string City, double? Mean, WelfordState State);
```

```
  Paris      mean 29.9563  variance 133.2439
  Lyon       mean 29.9993  variance 133.1939
  ...
  Lille      mean 30.0009  variance 133.6092
```

`Welford<double>` is the aggregator of [the section below](#an-aggregator-of-your-own): a mean and a
variance in one pass. `g.Key` is the key, and the other members of `g` are those of `Aggregates`.

A selection of one value, such as `Select(g => g.Count())`, is an `Aggregation<long>` that you
enumerate with `await foreach`, one `long` per group. Several values have no .NET type until a record
gives them one. The selection is then an `Aggregation`, and `As<TRecord>()` turns it into a
`Scan<TRecord>` of the result, whose members take the values in order. You read it like a file's
scan: as batches by default, whose columns are borrowed and allocate nothing per group, or as
records through `ToRecordsAsync()`, one record per group. A state is a column like any other.
`WelfordState` is a `[VortexRecord]`, three columns in one.

A composite key is a tuple of columns of any length, and its names become the key's, as in
`g.Key.City` and `g.Key.Day`:

```csharp
await foreach (var (city, day, total, state) in file.Scan<Reading>()
    .GroupBy(r => (r.City, r.Day))
    .Select(g => (g.Key.City, g.Key.Day, g.Sum(r => r.Celsius), g.Aggregate<double, Welford<double>, WelfordState>(r => r.Celsius)))
    .As<CityDaySpread>()
    .ToRecordsAsync())
```

The same query in query syntax builds the same plan:

```csharp
(from r in file.Scan<Reading>()
 group r by (r.City, r.Day) into g
 select (g.Key.City, g.Key.Day, g.Sum(x => x.Celsius)))
.As<CityDayTotal>()
```

A list of text, binary or numbers is a key like another, alone or in a tuple. Two lists are one group when they hold the same elements in the same order, and the key comes back as the list:

```csharp
await foreach (StackTotal stack in file.Scan<Sample>()
    .GroupBy(r => (r.Stack, r.StackFiles))
    .OrderByDescending(g => g.Sum(r => r.Value)).Take(5_000)
    .Select(g => (g.Key.Stack, g.Key.StackFiles, g.Sum(r => r.Value)))
    .As<StackTotal>()
    .ToRecordsAsync())

[VortexRecord]
public partial record struct StackTotal(ReadOnlyMemory<string> Stack, ReadOnlyMemory<string> StackFiles, long Value);
```

No column of fingerprints is needed to group stacks, and no chosen row to bring their frames back: the key is the frames. A null list is a group of its own, apart from the empty list, and `OrderBy(g => g.Key)` orders the lists element by element, a list before the lists it starts. A key of more than eight columns cannot hold a list.

The result's scan is a scan like any other. A `Where` filters its batches, a `GroupBy` aggregates it
again (the daily totals from the hourly ones), `CountAsync` and the other single answers read it, and
a writer writes it with `writer.WriteAsync(result)`, a batch at a time.

Without an `OrderBy`, the order of the groups is not defined. It follows how the key is numbered,
which depends on the key column's encoding, on whether a filter keeps only some rows, and on several
lanes on how the key space is cut into parts: on one lane, a text key of 300 values comes in neither
the order its values were first met nor their sorted order. A group by on a key the statistics say is
sorted delivers its groups in key order as they close ([queries.md](queries.md)). When your code relies on an order, ask
for it with `OrderBy`. A null key is a group of its own. Memory follows the number of groups, 8 000
for this composite key, not the number of rows.

## A filtered group

`g.Where(r => p)` is the subset of the group's rows where `p` is true, with every aggregate
available. It is SQL's `FILTER (WHERE …)`, computed beside the aggregates of the whole group in the
same pass.

```csharp
await foreach (CityHeat city in file.Scan<Reading>()
    .GroupBy(r => r.City)
    .Select(g => (
        g.Key,
        g.Count(),
        g.Count(r => r.Celsius > 45.0),
        g.Where(r => r.Celsius > 45.0).Average(r => r.Celsius),
        g.Any(r => r.Celsius >= 49.9),
        g.All(r => r.Celsius >= 10.0)))
    .As<CityHeat>()
    .ToRecordsAsync())

[VortexRecord]
public partial record struct CityHeat(string City, long Rows, long Hot, double? HotMean, bool AnyTop, bool AllWarm);
```

```
  Paris      15001 of 125006 above 45, mean 47.50, any at 49.9 False, all at 10 or more False
  Lyon       15352 of 125000 above 45, mean 47.46, any at 49.9 True, all at 10 or more False
  ...
```

`g.Count(r => p)` is shorthand for `g.Where(r => p).Count()`. `g.Any(r => p)` asks whether `p` holds
for some row of the group, and `g.All(r => p)` whether it holds for every row. The predicate uses the
language of a scan's `Where`, and a row counts where it is true, not where it is unknown. Every
temperature present is above 10, but one in fifty is missing, so `All` is false. Two `Where` calls
keep the rows both keep. In `AggregateAsync`, `a.Where`, `a.Count(p)`, `a.Any` and `a.All` do the same
over the scan's rows.

Each predicate is evaluated once per batch, however many aggregates read it, and its columns join
the pass. On a million requests grouped by endpoint, the count, the failures and their mean latency
took 3.4 ms in one pass, against 4.6 ms for the failures alone filtered before the group by. A
filter before the group by is still the right choice when the other rows are not wanted and the zone
maps can skip blocks with it.

## Chosen rows

`g.First()` and `g.Last()` are the group's first and last rows in file order. `g.MinBy(r => e)` and
`g.MaxBy(r => e)` are the rows holding the smallest and the largest value of `e`. Each one is a probe
whose columns are results of the group:

```csharp
.Select(g => (g.Key, g.First().Celsius, g.Max(r => r.Celsius), g.MaxBy(r => r.Celsius).Day, g.Last().Celsius))
.As<CityHottest>()

[VortexRecord]
public partial record struct CityHottest(string City, double? First, double? Hottest, int? HottestDay, double? Last);
```

```
  Paris      first , hottest 49.8 on day 0, last 49.8
  Lyon       first 10.7, hottest 49.9 on day 0, last 49.9
  ...
```

File order is the order in which the rows the scan keeps lie in the file, whatever its `OrderBy`, and
it is the same at every degree of parallelism. Among equal values, `MinBy` and `MaxBy` take the first
row, and a null or a NaN is never chosen. Paris's first row has no temperature, so its `First` is
null: `First()` is a row, not the first value. Columns read from one chosen row come from the same
row, so `g.MaxBy(r => r.Celsius).Day` and `.City` describe the same reading. A group with no
candidate, every value null, reads null where the member is nullable and the type's default where it
is not.

The pass keeps each group's chosen row as a position and the value it was chosen by. The columns
read from those rows are fetched once the groups are known, by position, and only those rows are
decoded where the encoding allows it. This happens for the groups the result delivers, or, when a
`Where` or an `OrderBy` after the group by compares one of these columns, for the groups that reach
it. So an `OrderByDescending` with `Take(10)` reads ten rows whatever the number of groups, and the
first and last rows of a day share one read. A chosen row's column is a result: a `Where` or an
`OrderBy` after the group by can compare it, but an aggregate cannot read it.

A chosen row's column can be of any type, a list or a variant as well as a number or a text:

```csharp
.Select(g => (g.Key, g.First().Frames, g.MaxBy(r => r.At).Attributes))
.As<LatestStack>()

[VortexRecord]
public partial record struct LatestStack(string Service, ReadOnlyMemory<string> Frames, Variant? Attributes);
```

A list or a variant is kept as the row it is: copied from the read into a store of its column's type, then into
the result, without becoming a .NET value on the way, so a list of a thousand elements costs bytes, not objects,
until the record reads it. It is read through a record, `As<TRecord>()` or `AggregateAsync<TResult>(…)`, since it
is a column of the result rather than one value. A `Where` after the group by can test it, `IsNull` say; an
`OrderBy` cannot, a list and a variant having no order.

## Prefixes of a list

`GroupByPrefixes(r => list, end)` puts each row in every prefix of its list: the empty one, every row's, then one
element more at a time up to the whole list. `end` says which end the prefixes start from. A profile's stack is
written from its leaf to its root, so `ListEnd.Last` groups it by its paths from the root, and the result is a flame
graph:

```csharp
List<FlameNode> nodes = await file.Scan<Sample>()
    .Where(r => r.Service == "checkout")
    .GroupByPrefixes(r => r.Stack, ListEnd.Last)
    .Where(g => g.Sum(r => r.Value) >= floor)
    .Select(g => (g.Key, g.Count(), g.Sum(r => r.Value), g.Ending.Sum(r => r.Value)))
    .As<FlameNode>().ToRecordsAsync().ToListAsync();

[VortexRecord]
public partial record struct Sample(string Service, string[] Stack, long Value);

[VortexRecord]
public partial record struct FlameNode(ReadOnlyMemory<string> Path, long Rows, long Total, long Self);
```

`g.Key` is the prefix, delivered in the list's own order: a stack `[leaf, mid, root]` lies in `[root]`,
`[mid, root]` and `[leaf, mid, root]`. A group's aggregates read the rows through its prefix, its total. `g.Ending`
reads the rows whose list ends there, its self value. A row with an empty list ends at the empty prefix.

A key can be several lists walked together, `r => (r.Stack, r.StackFiles)`: an element of the path is then the
pair of elements of one rank, so a function in two files is two frames. Each list is delivered under its own name,
`g.Key.Stack` and `g.Key.StackFiles`. The lists of a row must have the same length, or the query throws
`VortexSchemaException` when it runs.

The aggregates are counts of rows and sums of integer columns, delivered as a `long`, exact whatever the degree.
Any other aggregate, and a filtered group, throw `NotSupportedException` when the query is built. `Where` keeps the
groups whose aggregates pass it, each judged on its own: a path that reaches a floor keeps its parents, whose
totals are larger. `OrderByDescending(g => g.Sum(r => r.Value)).Take(100)` gives the hundred heaviest paths, ties
broken by depth, a prefix before what it starts, then by a hash of the path, so the answer is the same bits on one
lane or many and a window of the first holds the parents of what it holds. Without an order, the groups come in no
promised order.

The paths are held under the session's memory budget. Those it has no room for go to disk and are read back a
part of the tree at a time: the answer is the same, and takes longer.

A dataset can keep the paths of a list by emitter in its objects (`DatasetOptions.ListPaths`), and a group by
prefixes that fixes the emitter then reads those trees in place of the rows, for every object its filter keeps
whole:

```csharp
DatasetOptions options = new()
{
    ListPaths = [new ListPaths(["Stack"], ListEnd.Last, ["Service", "ProfileType"]) { Measures = ["Value"] }],
};
```

The question is the same; its answer is the same to the unit. Only the objects a job wrote while the handle declared
the paths keep them, an object the window cuts is read as rows, and an emitter whose tree in an object would pass
`MostNodes` keeps none there and is read as rows: a source whose stacks repeat keeps its trees, one that samples events
and rarely meets a stack twice does not
([10-indexes.md](../design/10-indexes.md#4101-vorticitypathcountsv1-the-paths-of-a-list-by-emitter)).

The memory is one node per distinct prefix met: its element's bytes, a parent, and its states, all under the
question's memory. It follows the distinct paths, not the rows: stacks that repeat share their nodes, and a million
rows of a few thousand stacks make a tree of a few thousand nodes.

## Points in order

```csharp
await foreach (ServedHour hour in counterFile.Scan<Served>()
    .Where(r => r.Service == "checkout")
    .GroupBy(r => r.At.Truncate(CalendarUnit.Hour))
    .OrderBy(g => g.Key)
    .Select(g => (g.Key, g.OrderedBy(r => r.At).Increase(r => r.Requests), g.OrderedBy(r => r.At).First(r => r.Requests), g.OrderedBy(r => r.At).Last(r => r.Requests)))
    .As<ServedHour>()
    .ToRecordsAsync())

[VortexRecord]
public partial record struct Served(string Service, DateTimeOffset At, long Requests);

[VortexRecord]
public partial record struct ServedHour(DateTimeOffset Hour, long? Requests, long? First, long? Last);
```

```
OrderedBy(At).Increase             0.4 ms  6 hours
  00:00  3590 requests, read 13 then 3603
  01:00  3588 requests, read 3613 then 7201
  02:00  3574 requests, read 7219 then 2989
  ...
```

`g.OrderedBy(r => e)` takes the group's points in the order of `e`, an integer or an instant, a date or
a time, then in the order of their values. A point is a row where both `e` and the value hold one; a
float's NaN or infinity is none, and its −0 reads as +0. `Increase(r => v)` is the growth of a counter
that counts since its process started: for each point after the first, its rise from the point before
it, or its whole value where it fell, the counter having started again from zero. For 100, 130, 160, 5,
20 it is 30 + 30 + 5 + 15 = 80. The checkout service restarts at 02:10, and its hour still counts 3 574
requests. `First(r => v)` and `Last(r => v)` are the values of the first and the last point. A rate is
the growth over the step, here an hour.

The growth from one hour to the next, from the last reading of one to the first of the other, is the
caller's to add: each hour gives both, and it is `next.First - previous.Last`, or `next.First` where it
fell. The growth is exact, rounded once to the column's type: a float's through the exact sum of a
`Sum`, an integer's in 128 bits, which `OverflowException` says does not fit the type. It is null for a
group of no point and 0 for one of one, and the same bits at every degree, however the rows lie in
files, objects or levels.

Each group keeps the exact sum of the values its falls came from and its runs of points, the points of
a piece of the source read in order: 120 bytes a group of floats, 96 of integers, whatever its points.
Two thousand series of 24 and of 240 points allocated 97 216 and 97 272 bytes a query. A group's points
side by side, as a dataset sorted by its series then its instant keeps them, are folded four at a time
where they rise: 4.8 million points of 20 000 groups in 6.8 ms, where the least instant and the
greatest value of each took 7.1 (`vortex-queries --micro growth`).

A group whose runs cross is read again after the pass, from the rows those runs lie between alone, and
its points sorted, in shares when the query's memory does not hold them. A late row appended into a
later object crosses its group's run, and so do rows in no order. On a day of requests appended by four
writers, a row in fifty a few seconds late, the growth of each service's hours read 1 077 of 7 759
groups again on the mean, 138 000 rows, and took 42 ms where the last value of each group in the same
order, read from the same rows, took 11 (`vortex-queries --micro lifecycle --growth`, 32 lanes). Only
the groups read are settled: an `OrderBy(g => g.Key).Take(10)` settles ten, an order or a filter on the
growth every group it reads.

A group by that holds a growth waits for the end of its pass, its groups not streamed. A growth takes no
parts and no estimate, which say so: its states are runs of points, which a row of states does not hold,
and a share of the rows has no growth of its own.

## Buckets of time and of numbers

```csharp
TimeZoneInfo paris = TimeZoneInfo.FindSystemTimeZoneById("Europe/Paris");
DateTime second = new DateTime(2026, 9, 2, 0, 0, 0, DateTimeKind.Utc);
Scan<Visit> day = visitFile.Scan<Visit>().Where(v => v.StartedAt.Truncate(CalendarUnit.Day) == second);
await foreach (VisitHour hour in day
    .GroupBy(v => v.StartedAt.Truncate(CalendarUnit.Hour, paris))
    .Select(g => (g.Key, g.Count(), g.Average(v => v.DurationMs)))
    .As<VisitHour>()
    .ToRecordsAsync())

[VortexRecord]
public partial record struct VisitHour(DateTime Hour, long Visits, double? MeanMs);
```

```
GroupBy(StartedAt, by hour)        0.7 ms  24 hours; 5 blocks decoded
  2026-09-02 02:00 Paris  1200 visits, mean 29400 ms
  2026-09-02 03:00 Paris  1200 visits, mean 30600 ms
  ...
```

`Truncate(unit)` returns the start of the `Minute`, `Hour`, `Day`, `Week` (starting on Monday),
`Month`, `Quarter` or `Year` that holds an instant or a date. `Truncate(unit, zone)` does the same on
a time zone's calendar. `Bucket(width)` returns the bucket of a `TimeSpan` that holds an instant,
counted from 1970-01-01. Each of these is a column of the column's type, usable anywhere a column is:
as a key, in a filter, as an aggregate's input, in a selection.

A `DateTime` is truncated as it is stored, here in UTC, so the day is the UTC day, and its hours on
Paris's calendar start at 02:00 in Paris. On a zone's calendar, each instant takes the offset of its
interval, so the hour repeated in autumn appears as two hours, and that day has 25. A
`DateTimeOffset` read from a zoned column is truncated on its column's calendar. A null stays null.

The filter is not evaluated through the function. A comparison of a function with a constant becomes
the range of the underlying column, here `StartedAt >= 2026-09-02 && StartedAt < 2026-09-03`, so the
zone maps, the statistics and a sorted column prune, count and locate it exactly as they would the
range written by hand. The scan decoded only the 5 blocks out of 13 that hold that day. The instants
are sorted, so their hours are too, and the group by streams an hour at a time.

When every aggregate is a count, a minimum or a maximum, a block whose rows all fall in one bucket is
not read at all. Its zone map gives the bucket, the row count and the extremes of its columns, and
the group by decodes only the blocks that straddle a boundary. On a log of a million requests, one
per second, the days with their count, their fastest and their slowest request took 1.3 ms, against
4.1 ms when every block is read. Under a filter, a block is answered from its zone map when the zone
maps prove the filter keeps it whole.

On a number, `Bucket(width)` computes `⌊v / w⌋ × w`, in integers for an integer column and rounded to
the column's type for a float:

```csharp
.GroupBy(v => v.DurationMs.Bucket(15_000))
.Select(g => (g.Key, g.Count()))
.As<DurationBucket>()
```

```
  from      0 ms  25000 visits
  from  15000 ms  15000 visits
  ...
  from  75000 ms  15000 visits
```

A comparison with a float's bucket, an `In` over a function and a comparison of two functions are
evaluated through the function, and prune with the zone bounds mapped through it. Buckets of a
decimal column are not supported yet and throw `NotSupportedException`. A function has no key source
of its own, so it cannot be the key of a scan's `OrderBy` or of `Keys`.

## Quantiles and approximate distinct counts

```csharp
await foreach (CityQuantiles city in file.Scan<Reading>()
    .GroupBy(r => r.City)
    .Select(g => (
        g.Key,
        g.Quantile(r => r.Celsius, 0.5),
        g.Quantile(r => r.Celsius, 0.99),
        g.ApproximateCountDistinct(r => r.Day),
        g.CountDistinct(r => r.Day)))
    .As<CityQuantiles>()
    .ToRecordsAsync())

Distribution? d = await file.Scan<Reading>().AggregateAsync(a => a.Distribution(r => r.Celsius));

[VortexRecord]
public partial record struct CityQuantiles(string City, double? Median, double? P99, long Days, long ExactDays);
```

```
GroupBy(City), quantiles          63.6 ms  8 groups
  Paris      median 30.12, 99th percentile 49.75, about 1009 days of 1000
  Lyon       median 29.87, 99th percentile 49.75, about 1009 days of 1000
  ...
Distribution(Celsius)              6.8 ms  980000 values, median 29.87, 148 buckets, within 0.78 %
```

`Quantile(column, q)` is the value at share `q` of the group's values in ascending order: 0.5 is the
median, 0.99 the 99th percentile. It is within a relative error of a true value at that rank, 1 % by
default, or the error you pass as a third argument. The values fall into buckets that split each power
of two into equal parts, 64 of them at 1 %, and the answer is a bucket's middle, so a median of 30.12
stands for a true median within 0.78 % of it. `Distribution(column)` keeps the whole distribution: its
`Quantile`, its `Median` and its `Histogram`, the buckets that hold values. A distribution is no column,
so a selection of groups takes quantiles, and an answer over a whole scan takes the distribution.

`ApproximateCountDistinct(column)` counts distinct values in at most 16 KiB a group, whatever their
number: exactly up to 64 of them, then about 0.8 % off, here 1 009 for 1 000. `CountDistinct` is
exact and keeps every value it meets.

Both are the same bits however the scan is cut and at any degree of parallelism: a bucket's count and a
register are integers, and merging adds the counts or keeps the larger register. A NaN is skipped, and
an approximate count takes 0.0 and -0.0, or two NaNs, as one value, as the exact count does.

## The most frequent values

`MostFrequentAsync` gives the values a column holds most often, with exact counts:

```csharp
FrequentValues<string> cities = await file.Scan<Reading>().MostFrequentAsync(r => r.City, 10);
foreach (FrequentValue<string> city in cities.Values)
{
    Console.WriteLine($"{city.Value}: {city.Count} rows of {cities.Rows}");
}
```

Its memory does not grow with the values, where a `GroupBy` holds one group for each. It reads the rows twice,
and gives only values that hold more than a 16 384th of the rows when the column has more values than that:
`MostLeftOut` tells how many rows a value it leaves out may have. For the most frequent values of each group,
count the pairs with a `GroupBy`, then keep the first of each group with
[`TakeBy`](read-rows.md#the-first-rows-of-each-value).

## An aggregator of your own

```csharp
public readonly struct Welford<T> : IEncodedAggregator<T, WelfordState>
    where T : unmanaged, INumber<T>
{
    public static WelfordState Seed() => default;

    public static void Step(ref WelfordState s, ReadOnlySpan<T> values, ReadOnlySpan<ulong> validity, Selection rows)
    {
        foreach (int i in rows)
        {
            if (validity.IsEmpty || (validity[i >> 6] >> (i & 63) & 1) != 0)
            {
                s.Add(double.CreateTruncating(values[i]), 1);
            }
        }
    }

    public static void StepRunEnd(ref WelfordState s, ReadOnlySpan<uint> runEnds, ReadOnlySpan<T> values, Selection rows)
    {
        for (int r = 0, start = 0; r < runEnds.Length; r++)
        {
            int end = (int)runEnds[r];
            s.Add(double.CreateTruncating(values[r]), rows.IsAll ? end - start : Selected(rows.Words, start, end));
            start = end;
        }
    }

    public static void StepConstant(ref WelfordState s, T value, int count) => s.Add(double.CreateTruncating(value), count);

    public static void Merge(ref WelfordState into, in WelfordState other)
    {
        if (other.Count == 0)
        {
            return;
        }

        long count = into.Count + other.Count;
        double delta = other.Mean - into.Mean;
        into.M2 += other.M2 + delta * delta * into.Count * other.Count / count;
        into.Mean += delta * other.Count / count;
        into.Count = count;
    }
}
```

The sample holds the rest: `StepDictionary`, which counts the rows per code and adds each distinct
value once with its weight, the `Selected` popcount helper, and `WelfordState`, a count, a mean and a
sum of squared deviations with a weighted `Add`.

Every member is static, so the scan calls them monomorphised, without a virtual call per value. `Step`
receives a block in its plain form: the values, the validity words and the rows that passed the
filter, and it must honour both. An `IAggregator` only has `Step`, `Seed` and `Merge`, and forces the
decode of the column it reads. An `IEncodedAggregator` adds a step per encoded form, called with the
nulls already removed from `rows`. `Merge` joins the states of two chunks, which is what makes a
parallel run correct. `T` must be exactly the column's storage type, `int` for an `i32` column and
`double` for `f64`, and any other type is refused with `VortexSchemaException`.

What the encoded steps are worth, against `CanonicalWelford<T>`, the same fold with `Step` only:

```
Welford(Celsius), encoded          6.7 ms  980000 values, mean 30.0000, variance 133.2501, 123 blocks decoded
Welford(Celsius), canonical        6.6 ms  980000 values, mean 30.0000, variance 133.2501, 123 blocks decoded
Welford(Day), encoded              0.2 ms  1000000 values, mean 499.5000, variance 83333.3333, 0 blocks decoded
Welford(Day), canonical            3.8 ms  1000000 values, mean 499.5000, variance 83333.3333, 123 blocks decoded
```

`Day` is stored as runs, so `StepRunEnd` sees 1 121 runs instead of a million values and runs more
than ten times faster. `Celsius` is a dictionary whose distinct values include the null, and such a
block is handed to `Step` decoded, so the two variants cost the same
([encoded-forms.md](encoded-forms.md)). `BlocksDecoded` counts the blocks where a column reached its
plain form: every block of `Celsius`, and none of `Day`.

An aggregate that reads several columns of a row together, or does work of its own per row that no column aggregate expresses, folds whole batches instead. An `IBatchAggregator<TRecord, TState>` gets the borrowed `Columns<TRecord>` of each batch in `Step`, on the thread that decoded it:

```csharp
readonly struct HotCities : IBatchAggregator<Reading, int>
{
    public static int Seed() => 0;

    public static void Step(ref int state, Columns<Reading> batch)
    {
        Column<double?> celsius = batch.Column<double?>(1);
        Column<string> city = batch.Column<string>(2);
        for (int i = 0; i < batch.RowCount; i++)
        {
            state += celsius[i] > 30 && city[i].StartsWith("L"u8) ? 1 : 0;
        }
    }

    public static void Merge(ref int into, in int other) => into += other;
}

int hot = await file.Scan<Reading>().AggregateAsync<HotCities, int>();
```

The scan is cut into at most 64 parts, a file's where every column it reads starts a chunk and a dataset's at its objects, each part is read and folded on a lane of the scan's degree, and the parts' states are merged in their order. The parts do not depend on the lanes, so the state is the same, bit for bit, at every degree. The same loop over `await foreach` folds every batch on one thread, whatever the degree.

## On more cores

```csharp
await using VortexFile shared = await VortexFile.OpenAsync(path);   // every core the process has

await using VortexSession alone = VortexSession.Create(options => options.MaxDegreeOfParallelism = 1);
await using VortexFile file = await alone.OpenAsync(path);          // one
```

```
GroupBy(City, Day), degree 1      19.2 ms  8000 groups, the widest spread Lille on day 13, variance 144.07
GroupBy(City, Day), degree 14      6.3 ms  8000 groups, the widest spread Lille on day 13, variance 144.07
Welford(Celsius), degree 14        1.5 ms  980000 values, mean 30.0000, variance 133.2501, 123 blocks decoded
```

Parallelism comes from the session, whose work takes the cores the process has unless it is given a
number of them. On more than one, chunks aggregate concurrently, one state per group per chunk,
and `Merge` joins them. The answers are identical, 3 times faster for the composite group by on 14
cores and 4.5 times for the Welford fold. A group by whose key streams keeps streaming on every lane:
ranges of rows are grouped side by side, each following the one before it in row order, so the
groups still come out in key order as they close, the first ones as soon as the first block is
grouped, and memory stays at the ranges in flight. `ScanOptions.DegreeOfParallelism` overrides the
session for one scan ([threads.md](threads.md)).

The first groups of an order on the key cost only what they keep. `OrderBy(g => g.Key).Take(10)`
keeps, on each lane, the ten best keys met so far and trims the rest as others arrive, and a row
whose integer key lies beyond them is not grouped at all. A key of a million values is held ten
groups per lane at a time. On a sorted key, `OrderByDescending(g => g.Key).Take(7)` reads the file's
chunks from the last one backwards and stops once the seventh group is out. A top on an aggregate,
such as `OrderByDescending(g => g.Count()).Take(10)`, holds every group until the end, because a
count is only known then, except on a sorted key of one column in a file: a group is whole as soon
as the next key comes, so each lane keeps the ten best of those it has read past, and the question
needs neither the memory nor the merge of every group.

## A question in parts, on several nodes

When one process is not enough, a question can be cut into parts that other nodes run, each over a
range of rows, and merged where the answer is wanted. The question is code, so every node builds the
same one, over the same version of the same dataset:

```csharp
static Aggregation Hourly(Scan<Request> scan) => scan
    .Where(r => r.At >= from && r.At < to)
    .GroupBy(r => (r.Region, r.At.Truncate(CalendarUnit.Hour)))
    .Select(g => (g.Key.Region, g.Key.Item2, g.Count(), g.Sum(r => r.Bytes), g.Average(r => r.Latency), g.Quantile(r => r.Latency, 0.9)));

// The coordinator cuts the rows.
RowRange[] parts = await Hourly(dataset.Scan<Request>()).PartsAsync(nodes);

// Each node runs its part and sends back the bytes of its partial.
AggregationPartial partial = await Hourly(dataset.Scan<Request>().Rows(part)).PartialAsync();
ReadOnlyMemory<byte> sent = partial.Bytes;

// The coordinator merges what it received.
List<HourTotal> answers = await Hourly(dataset.Scan<Request>())
    .Merge(received.Select(AggregationPartial.FromBytes))
    .As<HourTotal>().ToRecordsAsync().ToListAsync();
```

`PartsAsync` cuts a dataset at its objects, and a large object at its chunks, and a file at its
chunks. It then gathers the pieces into ranges of about as many rows each, which follow one another.
A partial holds no answers, only each group's states: the rows it counts, each measure's exact sum,
count of values, least and greatest, and the sketches of its quantiles and approximate distinct
counts. The merge folds these states the way the whole question folds its rows. Integer and float
sums are exact, and a sketch's buckets are integer counts, so the merged answers are the same bits as
the whole question's, whatever order the partials arrive in.

The filters on groups, the order and the window (`Where` on `g`, `OrderBy`, `Take`) apply at the
merge, never in a part: a part cannot know which groups the whole question keeps. A node can also
merge a few partials and send on their partial, `Merge(partials).PartialAsync()`, so the merges can
form a tree.

The size of a partial follows its groups. In the tests, a question by region and hour with a
quantile and an approximate distinct count wrote partials of 68 to 81 KB for 28 to 35 groups each, the
sketches taking most of that. A question by key over 800 000 rows gave partials of 2.2 to 3.8 MB for
about 170 000 to 290 000 groups. A part runs under its session's memory budget like any question, and a part
whose groups do not fit writes them to disk and still gives its states. The merge does the same.

A question takes parts when every aggregate in it is one a state answers whole: a count of rows, a
sum, least, greatest or mean of a number column, a distribution or quantile of one, or an approximate
distinct count. `PartsAsync`, `PartialAsync` and `Merge` throw `NotSupportedException` for any other
aggregate, such as an exact distinct count, a filtered aggregate, a chosen row, a variance, a decimal
sum or an aggregator of your own. A partial whose keys or measures are not the question's throws
`InvalidDataException` when the merge reads it. A partial of the same shape but another filter cannot
be told apart, so the question on each node is yours to keep the same. To keep the version the same,
open the dataset at the version the coordinator cut (`VortexDataset.OpenAsync(store, version)`).

`Merge` also takes the partials as an `IAsyncEnumerable<AggregationPartial>`. The merge then folds each
partial as it arrives, while the other parts still run. An exception the sequence throws ends the
merge with that exception.

The library stops at the bytes. Your application decides which nodes run the parts, how the bytes
travel and who may send them, how long to wait for a part, and where to run it again when a node
fails, with the network stack and the security it already has. A part reads immutable objects, so it
can run again on any node.

## Exact, estimated or progressive, and at what cost

Every way of asking gives the exact answer in the end, or says it does not. Which one to take depends on
what the exact answer costs, which `CostAsync()` says before anything is read:

| you want | ask | what comes back |
|---|---|---|
| the exact answer | the question itself, `ToListAsync()`, `ToRecordsAsync()` | the rows' answer, to the bit; on a dataset each object answered by the cheapest path its plan proves (counts, blocks, partials, rows) |
| the exact answer when it is cheap, estimates when it is not | `EstimateAsync(new EstimateOptions { ExactUnder = … })` | under the threshold, the exact answer at once; over it, the tiers below |
| something soon, then better, then exact | `EstimateAsync()` | tiers from 0.1 %, 1 % and 10 % of the rows, each count, sum and mean with a 95 % margin, then the exact answer |
| a long range of a dataset, newest first | `AskByValuesAsync` ([datasets.md](datasets.md)) | each part's exact answer, the newest first |
| the answer from several nodes | `PartsAsync`, `PartialAsync`, `Merge` | the exact answer, the same bits as one node gives |
| the answer over several datasets | the scan of a `VortexDatasetSet` ([datasets.md](datasets.md#several-datasets-as-one)) | the exact answer, the same bits as one dataset holding their rows gives, each dataset read as it would be alone |

The price is the time the exact answer's reads take cold on an object store, at the planner's paths:
1.25 GB/s, a request worth 293 KB of transfer. It says nothing of a warm cache, which answers faster,
and a single file's source cannot say. It counts what each object's path reads, the columns the
question filters by included, and bounds it: on 182 questions over every column of a dataset, in the
order of arrival and sorted by service, a cold read took at most an eighth more bytes than the price, and much
less where an index of values or the blocks narrowed it.

## Estimates first, then the exact answer

A question over a long window can be answered first from a share of its rows, each count and sum with
its margin, then from more rows, until the exact answer:

```csharp
Aggregation question = dataset.Scan<Hit>().Where(r => r.At >= from)
    .GroupBy(r => (r.Region, r.Status))
    .Select(g => (g.Key.Region, g.Key.Status, g.Count(), g.Sum(r => r.Bytes), g.Average(r => r.Latency)));

await foreach (AggregationEstimate tier in question.EstimateAsync())
{
    List<HitEstimate> groups = await tier.As<HitEstimate>().ToRecordsAsync().ToListAsync();
    Console.WriteLine($"{tier.Share:P1} of the rows, {tier.Groups} groups{(tier.IsExact ? ", exact" : "")}");
}

[VortexRecord]
public partial record struct HitEstimate(
    string Region, int Status, long Rows, long Bytes, double? Latency,
    double RowsMargin, double BytesMargin, double LatencyMargin);
```

By default the tiers read 0.1 %, 1 % and 10 % of the question's rows, then all of them. Each tier
reads the rows of the one before and adds more. The rows are read in ranges, never block by block. A
range runs between two places where the chunks of every column the question reads end together, and it
holds at least 1 MiB of the narrowest of those columns, so it costs a few requests. The ranges are drawn
at random within strata, runs of neighbouring objects, at least two ranges in each stratum.

A tier scales the counts and sums of the ranges it read up to every row. Each comes with a margin, the
half-width of a 95 % interval computed from how much the ranges of each stratum differ. A mean is the
ratio of the scaled sum to the scaled count of its values, with a margin of its own. A least, a
greatest, a distribution, a quantile or an approximate distinct count is the value over the rows read,
without a margin: the least of those rows is never below the least of all rows. A group that no range
read is missing from the tier. The last tier reads every range and is the exact answer, the same bits
as the question itself gives, every margin 0.

The record of a tier takes the selection's elements in order, then one `double` for each count of rows,
sum and mean among them, in the same order. `EstimateOptions` sets the shares, whether the exact tier
comes at the end, the bytes of a range and the seed of the draw.

Each tier also says what the exact answer costs before it is read, `ExactCost`: the time its reads take
cold over a link of 1.25 GB/s, each request worth its round trip, as the dataset's planner prices them
object by object (counts, blocks or rows) from what its entries say, with no read. Under
`EstimateOptions.ExactUnder`, a second by default, the exact answer comes at once, one tier and no
estimate: on the tests' 400 000 rows it costs 7.6 ms. `TimeSpan.Zero` draws the tiers whatever the cost,
and so does a source that cannot price its reads, a single file's. `CostAsync()` gives the same price
before anything is asked, from the entries alone, null for a source that cannot say: the exact answer,
the estimates or a threshold of the application's own can be chosen from it.

```csharp
TimeSpan? cost = await question.CostAsync();
IAsyncEnumerable<AggregationEstimate> tiers = question.EstimateAsync(
    new EstimateOptions { ExactUnder = cost < TimeSpan.FromSeconds(5) ? TimeSpan.FromSeconds(5) : TimeSpan.Zero });
```

In the tests, with 140 groups spread over 400 000 rows and 200 draws, the margins held the exact counts,
sums and means 94.8 % of the time at 5 % of the rows, with three ranges drawn per stratum, and 95.1 % of
the time at 20 %. A tier made about one request per range and per column read: 53 requests for 14
ranges of four columns.

An estimate answers every group it meets, so a question with `Where` on its groups, an order or a
window throws `NotSupportedException`; it takes the aggregates a question in parts takes. A stratum
draws two ranges at least, so the first tier of a source with few ranges reads more than its share.
Read each tier before asking for the next.

## Decimals at any precision

A decimal column sums exactly, whatever its precision and its row count. The total is kept in 320
bits, spilled from a 128-bit or 256-bit total only when that would overflow, so a column alternating
the largest 76-digit value and its opposite sums to exactly what it should. The sum is converted
once, at the end:

```csharp
decimal total = await file.Scan<Invoice>().SumAsync(i => i.Amount);          // decimal(18, 2): as decimal
VortexDecimal wide = await file.Scan<Ledger>().SumAsync(l => l.Balance);     // decimal(76, 10): as VortexDecimal
double? mean = await file.Scan<Ledger>().AverageAsync(l => l.Balance);
```

A sum returned as `VortexDecimal` carries 38 digits while it fits them, like a SQL sum of a narrower
decimal, and 76 beyond that. Past 76 digits it throws `OverflowException`, just as a `decimal` sum
does past 96 bits. An `Int128`, a `UInt128` or a `BigInteger` member sums as its own type, and the
`BigInteger` sum never throws. `MinAsync` and `MaxAsync` order decimals as the numbers they are,
group keys may be 256-bit decimals, and every aggregate reads the column where it lies, dictionary
and run-end blocks included.

## Watch out

* A sum widens what could overflow. An `sbyte`, `short` or `int` column sums as a `long`, a `byte`,
  `ushort` or `uint` column as a `ulong`, and a `Half` or `float` column as a `double`. So
  `SumAsync(v => v.DurationMs)` over the `int` column of the visits file returns a `long`. A `long`,
  a `ulong` or a `decimal` column sums as itself, exactly, and throws `OverflowException` only when
  the exact total does not fit. When that total may pass a `long`, ask for it widened:
  `SumAsync(v => v.DurationNs.AsInt128())` returns the exact total as an `Int128`, and `AsUInt128()`
  does the same for a `ulong`. Internally the engine keeps 64 bits per group when the file
  statistics prove the rows times the column's largest value fit, and 128 bits otherwise.
* The file carries no sum. `MinAsync`, `MaxAsync` and `CountAsync` without a filter are answered from the file statistics when they hold the value exactly, while `SumAsync` and `AverageAsync` read the column ([scan-a-table.md](scan-a-table.md)). A string column written by Vortex Rust 0.93 or later holds bounds there, not values, so its minimum and maximum read the column too.
* NaN is skipped by a float sum, mean, minimum and maximum, and counts as one value in a distinct
  count. An aggregation ignores the scan's `OrderBy`.
* A float sum gives the same bits at every degree, in every order of the rows and however the data
  is cut into files or objects, and it is closer to the exact sum than a plain loop. Each value is
  split into three integer parts on a grid of exponents, those parts are summed exactly, and the total
  is rounded once. Over a file or a dataset, whose rows are known, it accepts 2^36 values, about 69
  billion, in one group or one scan. Over more rows, or a source that does not know its rows, such as
  a query's result read again, it uses a state eight bytes larger and accepts about 3.5 × 10¹³ values.
  It throws `OverflowException` beyond them. Grouped row by row it costs about a fifth more than a
  plain sum, and nothing measurable over runs and sorted keys.
* Encoded steps need generic instantiation at run time. Under Native AOT, the scan calls `Step` with
  the plain form instead ([native-aot.md](native-aot.md)).
* The first passes of a process run on code the JIT has not optimized yet. Tiered compilation starts
  every method unoptimized and recompiles the busy ones, so the best of three passes on one lane is a
  fifth to a half slower than with everything optimized from the start: 12.4 ms against 10.2 for
  `GroupBy(City)`, 19.2 against 12.7 for `GroupBy(City, Day)`. The gap grows with the lanes. On
  group bys of one to ten million keys at fourteen lanes, the first three passes took 1.6 to 3.8
  times as long as the same code compiled ahead of time. The library cannot choose this for its host,
  but the host can: `<TieredCompilation>false</TieredCompilation>` optimizes every method on its
  first call at the cost of a slower start, and Native AOT leaves nothing to warm up.

The figures come from the sample on the demonstration file of a million rows, on a 14-core machine.
Each timing is the best of three passes in a process and the median of seven processes. From one
process to the next they vary by a fifth or more.

## Run it

```
dotnet run -c Release --project samples/Vorticity.Samples -- aggregates
```
