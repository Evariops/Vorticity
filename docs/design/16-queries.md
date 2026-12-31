# Queries: select, group, aggregate, as a flow of batches

What a typed scan answers beyond its rows: values computed from them, groups, aggregates over the
groups or over the whole scan, and what follows a group by (a filter on the groups, an order, a
top-k). The API has the shape of LINQ, in method and query syntax, and the plan is built by lambdas
over symbols that run once (see [the symbolic algebra](14-public-api.md#52-the-symbolic-algebra)). A
query runs as a flow of batches, block by block on the encoded form. It answers as soon as its first
batch is final, holds what is still open rather than what it read, and stops its reads when its
consumer stops. The rules every signature follows are those of [14-public-api.md](14-public-api.md),
the engine is described in [03-architecture.md](03-architecture.md), the meaning of a predicate in
[08-semantics.md](08-semantics.md), and the order of keys in [key order per
dtype](12-index-reads.md#34-key-order-per-dtype).

## 1. The shape

```csharp
[VortexRecord]
public partial record struct CityHour(DateTime Hour, string City, long Readings, double? Mean);

Scan<CityHour> hourly =
    (from r in file.Scan<Reading>()
     where r.Day >= 900
     group r by (Hour: r.At.Truncate(CalendarUnit.Hour), r.City) into g
     where g.Count() > 10
     orderby g.Key.Hour, g.Average(x => x.Celsius) descending
     select (g.Key.Hour, g.Key.City, g.Count(), g.Average(x => x.Celsius)))
    .Take(100)
    .As<CityHour>();

await foreach (CityHour h in hourly.ToRecordsAsync())
{
    Console.WriteLine($"{h.Hour:HH:mm} {h.City,-10} {h.Readings,6} {h.Mean:F1}");
}
```

The compiler translates the query into the method chain, and both build the same plan:

```csharp
Scan<CityHour> hourly = file.Scan<Reading>()
    .Where(r => r.Day >= 900)
    .GroupBy(r => (Hour: r.At.Truncate(CalendarUnit.Hour), r.City))
    .Where(g => g.Count() > 10)
    .OrderBy(g => g.Key.Hour).ThenByDescending(g => g.Average(x => x.Celsius))
    .Select(g => (g.Key.Hour, g.Key.City, g.Count(), g.Average(x => x.Celsius)))
    .Take(100)
    .As<CityHour>();
```

One value comes as itself, and several come into a record. `select g.Count()` is an
`Aggregation<long>`, one value per group. A `select` of several values has no .NET type until a
record gives it one: the record names and types the values, and `As<TRecord>()` makes the result a
scan of that record, read as batches or as records like a file's (see [results](#61-results-select)
and [results are scans](#7-results-are-scans)). It is the same price a scan already asks for reading
two columns of a file, and it buys names, batches by default, and no cap on the number of values.

| on | operators | returns |
|---|---|---|
| `Scan<TRecord>` | `Where`, `Rows`, `OrderBy`, `OrderByDescending`, `With` | `Scan<TRecord>` |
| `Scan<TRecord>` | `TakeBy(n, r => key)` | `Scan<TRecord>` over the rows kept ([`TakeBy`](#76-takeby)) |
| `Scan<TRecord>` | `MostFrequentAsync(r => e, n)` | the values the column holds most often ([most frequent values](#81-the-most-frequent-values)) |
| `Scan<TRecord>` | `Select(r => e)`, or `Select(r => (e1, e2, …))` | `Projection<T>`, or `Projection` for several values ([select on a scan](#73-select-on-a-scan)) |
| `Scan<TRecord>` | `GroupBy(r => …)` | `GroupedScan<TRecord, TKey>` ([keys](#4-keys)) |
| `GroupedScan` | `Where(g => …)`, `OrderBy`, `OrderByDescending`, `Skip`, `Take` | `GroupedScan`, and once ordered `OrderedGroupedScan`, which adds `ThenBy` and `ThenByDescending` |
| `GroupedScan` | `Select(g => r)`, or `Select(g => (r1, r2, …))` | `Aggregation<T>`, or `Aggregation` for several values ([results](#61-results-select)) |
| `Aggregation<T>`, `Aggregation`, `Projection<T>`, `Projection` | `Skip`, `Take`, and `Distinct()` on a projection | the same kind, or an aggregation for `Distinct` |
| `Aggregation<T>`, `Aggregation`, `Projection<T>`, `Projection` | `As<TRecord>()` | `Scan<TRecord>` over the result ([`As<TRecord>`](#71-astrecord)) |
| `Aggregation<T>`, `Projection<T>` | `WithCancellation`, `ToListAsync`, `ToArrayAsync`, `ToValuesAsync` | the same kind, `ValueTask<…>` ([values and records](#72-values-and-records)), or `IAsyncEnumerable<T>` |
| `Scan<TRecord>` | `AggregateAsync(a => e)`, `AggregateAsync<TResult>(a => (e1, e2, …))`, `CountAsync`, `AverageAsync` and the other single answers | `ValueTask<…>` ([one row](#8-one-row-the-aggregates-of-the-whole-scan)) |
| `Scan<TRecord>`, `Scan` | `PathsAsync` on a variant column, or several | `ValueTask<VariantPaths>`: the column's paths among the rows kept, with their class and rows ([the paths of a window](21-variant-columns.md#7-decisions)) |

An operator that returns a query only describes it and runs nothing. `await foreach` runs it,
`ExplainAsync` plans it without reading a data segment, and a method that returns a `ValueTask` runs
at once. The names follow the rule of [14-public-api.md](14-public-api.md): `Async` names what runs.
A builder never reads, because what it checks (a column, a type, a record's members) is in the schema
the open already read. The one read a binding may make is the operating system's time-zone database,
once, when a zoned timestamp binds (see [temporal
extensions](07-dotnet-mapping.md#3-temporal-extensions-one-resolution-at-binding)), and the BCL has
no asynchronous form of it.

The plan ends at the right place. `Aggregation<T>` and `Projection<T>`, of one value, are enumerated with `await foreach`, through the pattern a scan is enumerated by, rather than as an `IAsyncEnumerable<T>`. VSTHRD200, an error in this repository, requires a method that returns a stream to await to end in `Async`, and `Select` only builds a query. Their `GetAsyncEnumerator` returns a `ValueEnumerator<T>`, which, like a scan's `AsyncEnumerator`, implements `IAsyncDisposable` and not `IAsyncEnumerator<T>`: `await foreach` finds its members by name, and the rule has nothing to ask of it. `WithCancellation` gives them a token as it gives a scan one, and `ToValuesAsync()` hands their values to `System.Linq.AsyncEnumerable`, whose operators then run on the values delivered. A `Where`, an `OrderBy` or a `GroupBy` written there is LINQ to objects, correct but not pushed down, while their own `Skip`, `Take`, `ToListAsync` and `As` stay in the plan. `Aggregation` and `Projection`, of several values, are not enumerable at all, and `As<TRecord>()` is how they are read. Either way, `As<TRecord>()` returns a scan, on which the plan's own operators continue (see [`As<TRecord>`](#71-astrecord)).

What does not compile marks where a query over one table ends:

| written | why |
|---|---|
| a column outside an aggregate after `into g`, or in `g => …` | the row's probe is out of scope. A group's columns only exist inside the lambda of an aggregate, so a result is a key or an aggregate (CS0103) |
| `let`, `join`, a second `from` | there is no `Select` of an anonymous type, no `Join` and no `SelectMany` (CS0029, CS1936) |
| arithmetic on a column or a result | the operators are `[Obsolete(error)]`, since computing with results is C# after the sink |
| a literal of a different type from the symbol's | as in a filter ([the symbolic algebra](14-public-api.md#52-the-symbolic-algebra)) |
| `await` on a builder, `foreach` over a `GroupedScan` | a builder is not awaitable, and a group is not a value: a `Select` says what to deliver of it |
| several values read without a record: `await foreach` over a `select (a, b)`, `AggregateAsync(a => (x, y))` | several values have no .NET type until a record gives them one (CS8411, CS0411) |

What compiles but still cannot run throws when the operator runs ([errors](#11-errors-cancellation-disposal)),
and an analyzer flags it at compile time where it can see it: VX1009 for a key component that is not
a symbol, and VX1010 for an `As<TRecord>` or an `AggregateAsync<TResult>` whose record does not match
the values. VX1011 accompanies the compiler's error of the last row and names the fix, `As<TRecord>()`
and the record to declare.

### 1.1 The tool path

A program that learns its columns at run time groups the tool scan by names and writes its results
as text: `file.Scan().Where(text).GroupBy("Service").Select("Service", "count()", "sum(Bytes)")`,
and `Aggregate(results)` for a whole scan. A result is a column of the key, or one of `count()`,
`count_distinct(c)`, `sum(c)`, `min(c)`, `max(c)` and `avg(c)`. The engine builds the nodes the typed
path's lambdas build, so the plan is the same, indexes included, and the result is a
tool scan of the groups whose columns the texts name. A sum takes the widest type of its kind, a long,
an unsigned long or a double, and a minimum, a maximum and a key keep their column's .NET type,
chosen by a switch over the storage rather than by reflection, which Native AOT would refuse. The
operators on groups, a filter on their results, an order and a window, are left to the typed path for
now.

## 2. The flow

### 2.1 Batches, pulled

Every source, operator and sink of a query exchanges batches (blocks in the arena described in [the
object model](03-architecture.md#33-arrays-an-arena-not-an-object-graph), encoded or canonical), and
nothing else crosses an `await`. A `MoveNextAsync` is a batch, and every loop inside a batch is
synchronous (see [two phases](03-architecture.md#36-two-phases-materialize-then-execute)). The
consumer pulls: a stage computes its next batch when asked for one, and its sources decode ahead of it
by a bounded window, the read-ahead and the lanes described in
[parallelism](09-contracts.md#2-parallelism). Nothing is buffered beyond that window, so a consumer
slower than the file is the backpressure. Every enumerator is written by hand and allocates nothing
per batch (see [async enumeration](03-architecture.md#37-async-enumeration)).

A query's result is a stream of batches too, with one column per element of its `select`. One value
per row or per group is a view over them, a `T` at a time, and several values are read through the
record of `As<TRecord>()`, as batches whose columns are borrowed or as records. The only allocations a
query makes per row are the strings and objects those views create (see [values and
records](#72-values-and-records)).

### 2.2 What each operator holds, and when it answers

| operator | holds | its first batch after |
|---|---|---|
| a scan, a filter, `Select` on a scan, `Truncate`, `Bucket`, `Skip`, `Take` | its window | its first split |
| `Distinct` | the values met, or only the last one on a column that streams ([`Distinct`](#74-distinct)) | its first split under a window or on a column that streams, since a value goes out the first time it is met; the end of its input otherwise |
| `GroupBy` on a key that streams ([below](#23-a-group-by-that-streams)) | the groups still open | the first group closed |
| `GroupBy` on any other key | one state per group | the end of its input |
| `Where` on groups, `Select` of groups, `Skip`, `Take` | nothing more | its input's |
| `OrderBy` on a key that streams in that order | nothing more | its input's |
| `OrderBy` then `Take(k)` | `k` groups | the end of its input |
| `OrderBy`, any other | every group | the end of its input |
| `AggregateAsync` and the single answers | one state per aggregate | the end of its input, or at once when the statistics answer ([one row](#8-one-row-the-aggregates-of-the-whole-scan)) |

This gives three promises, each backed by a gate ([how it is tested](#13-how-it-is-tested)):

* The first batch of a streaming query only waits for its first split, not for the file, so its time
  to first batch does not grow with the file.
* Memory is the window plus the open state. A streaming group by holds the groups still open, however
  many it delivers. A top-k on the key holds one and a half times `k` groups per lane, plus a batch. A
  blocking group by, including a top-k on an aggregate of a key in no order, holds one state per group
  at any degree (see [parallelism and the merge](#94-parallelism-and-the-merge)), since a group's value
  is only known at its end. Nothing is held per row read.
* Nothing is allocated per batch in steady state on every path that delivers batches, and nothing per
  group on the path that delivers groups as batches ([`As<TRecord>`](#71-astrecord)).

### 2.3 A group by that streams

A group is final when no row still to come can hold its key. On a key component the statistics say
is sorted, or on a non-decreasing function of one ([value expressions](#3-value-expressions)), that
happens as soon as the value changes: the groups of the previous value go out in key order, and their
states are reused.

On a column the zone maps cover, a group is final as soon as every block still to come has bounds
above the group's value. That holds for data appended roughly in time order without being sorted: the
groups below the smallest bound still to come go out in key order, and the memory is the groups the
overlap keeps open. The zone maps are read before the pass, for a key of one integer column as
stored (a timestamp's included), under no order other than the key's ascending one. The groups stream
when no value waits past its own block for more than an eighth of the blocks, and otherwise go out
once the pass has run. Each range a lane groups absorbs the few groups the ranges before it left open,
and stands for them from then on, rather than folding all of its own into them.

Compared with the blocking pass, a nearly sorted key of a million values over four million rows
answers first after 1 to 2 ms rather than 34. On one lane it holds a fifteenth of the memory and runs
in 0.84 of the time. On fourteen lanes it holds a third of the memory but runs 2.1 times as long
(12 ms against 5.7), because its ranges are taken in series in row order, while the blocking pass
builds its parts side by side. So on several lanes the pass blocks, unless the query asks for a window
(`Take`) or its budget is short of 32 bytes per row of the source, where the stream's memory pays. On
one lane it streams.

On such a key:

* one key holds one open group, and a composite key with such a component holds the groups of that
  component's current value, so `(Day, City)` on a file sorted by time holds one day's cities
* the groups of one value that do not fit the memory budget go to disk: the stream stops at the last
  group it delivered, and the blocking pass answers the rest, in the same order (see
  [memory](#95-memory))
* `orderby g.Key` ascending, and on a composite key an order that starts with that component, sorts
  nothing
* `Take(n)` stops the read once `n` groups have gone out, so `group r by
  r.At.Truncate(CalendarUnit.Day)` followed by `Take(7)` reads seven days of a year
* `Where` and `Skip` on the groups stream along with it

A group by does not stream on a key with no such component, under an order by an aggregate, or on a
sorted column that holds a NaN, which is not sorted at all (see [key order per
dtype](12-index-reads.md#34-key-order-per-dtype)). On a dataset it only streams on the first component of
the sort key, or a function of it, under a take that stops the read early, where the dataset
reads its rows in key order, merging the objects and opening each one once it may hold the next row;
without a take, a read in key order would go one object at a time, and the objects are read side by
side (see [order beyond the lookup](13-dataset.md#66-order-beyond-the-lookup)).
The null group of the streaming component is final at the end, and comes last.

Under a descending order of the component, a group by streams backwards when a window follows the
order, which stops the read: `orderby g.Key descending take 7` reads the last seven days of a year,
not the whole year. A sorted column's splits come last one first, each in file order, which is all a
group by needs: the group a split leaves open is the one of its first row, the others are final, and
the groups closed together are sorted. A dataset reads its rows in key order backwards. Nothing before
the order may depend on row order (a window, a first or last row, a tie, a custom aggregate), since
backwards the rows of a group come last first and a window would take the groups from the other end.
Without a window, a descending order uses the blocking pass, on every lane and with the blocks the
zone maps settle (see [statistics and zone maps](#93-statistics-and-zone-maps)). The plan says which
component streams, or why none does ([plan and metrics](#10-plan-and-metrics)).

### 2.4 Stopping early

When a `Take` is satisfied, a loop is left by `break` or a cancellation arrives, the query stops
asking its sources for batches, so nothing past the window in flight is read or decoded. A `Take`
narrows the read-ahead to what it can still use, so `Take(10)` over a projection decodes one split,
not a window of them. `DisposeAsync` awaits the reads in flight and returns every pooled buffer,
without blocking a thread.

### 2.5 In parallel, in order

At a degree above one, the splits of a scan decode on their lanes and come back in row order through
a bounded window ([parallelism](09-contracts.md#2-parallelism)). A streaming operator either runs on
that ordered stream (decoding, the heavy part, is parallel, and grouping a sorted key costs one lookup
per run), or runs per range of rows and joins the groups that straddle two ranges. Either way its
batches go out in order.

A group by that streams does the second at a degree above one, because grouping is as heavy as
decoding on a composite key or a custom aggregate, and a single thread would hold the lanes back. Its
ranges are cut at the file's boundaries, the first one a block and each next one twice as long, up to
a quarter of a lane's share, with as many in flight as lanes. Each range is grouped on its lane, then
follows the groups still open in row order, which merges the group that straddles the boundary and
carries along the last value met. A blocking operator runs per range on its lanes and merges at the
end (see [parallelism and the merge](#94-parallelism-and-the-merge)). Nothing it holds goes out before
its input ends, so it has no order to keep while it runs.

### 2.6 The first batch of each source

* For a file, the first batch of a filtered scan waits for the zone maps of the columns it filters
  (one segment each, however many zones it holds), then for the first window's data, so a file sixteen
  times larger asks for as many segments. Nothing walks the whole file's zones first. The scan only
  asks an exact source (a sorted column, sorted runs) for the rows it proves where the file may hold
  one, which its statistics and its index directory say without a read. Reading the first window's
  zones before the others' would leave the first batch behind the same two dependent reads, save the
  bytes of the other zones and cost one more request, so the zone maps are read whole (see [the
  performance contract](14-public-api.md#9-the-performance-contract-and-the-gates-that-hold-it)).
* For a dataset, the first batch only waits for the first object. Once the consumer reads past it,
  with prefetch on, the next object is opened and its first batch read and decoded while the current
  one is still being read. An object's open, its first request and its first decode wait on nothing the consumer does, and a consumer that stops at the first batch opens one. Past the second object, a scan opens the objects it covers ahead of its turn, at any degree, one more each time it comes back, then twice as many, within 16 MiB and the session's reads in flight ([the read-path budget](13-dataset.md#91-dependent-round-trips-not-bytes)). A group by reads the objects side by side at a degree above one, their opens ahead of its lanes in the order the lanes take them (see [parallelism and the merge](#94-parallelism-and-the-merge) and [13-dataset.md](13-dataset.md)).
* For a result, which is a stream itself ([`As<TRecord>`](#71-astrecord)), the first batch is its
  query's first.

## 3. Value expressions

A value expression is a column's symbol, or a function of one. It is valid in a row filter, as a key
component, as the input of an aggregate and as an element of a projection, but not as the key of a
scan's `OrderBy`, which walks a column's key source (see [rows in key
order](12-index-reads.md#5-rows-in-key-order)).

| function | on | gives |
|---|---|---|
| `Truncate(CalendarUnit unit)` | `DateTime`, `DateTimeOffset`, `DateOnly`, and their nullable forms | the start of the unit holding the value: `Minute`, `Hour`, `Day`, `Week` (Monday, ISO 8601), `Month`, `Quarter`, `Year`. A `DateOnly` takes the units from `Day` up |
| `Truncate(CalendarUnit unit, TimeZoneInfo zone)` | `DateTime`, `DateTimeOffset` | the same, on the calendar of `zone`, so a day in Paris starts at 22:00 or 23:00 UTC |
| `Bucket(TimeSpan width)` | `DateTime`, `DateTimeOffset` | `epoch + ⌊(value − epoch) / width⌋ × width`, with the epoch at 1970-01-01T00:00Z, the storage's own origin |
| `Bucket(T width)` | integers, floats | `⌊value / width⌋ × width`, in integers for an integer, rounded to the column's type for a float |

The result has the column's type. A naive or UTC timestamp, bound as `DateTime`, is truncated as it
is stored, and a zoned one, bound as `DateTimeOffset`, on the calendar of its column's zone unless a
zone is given (see [temporal
extensions](07-dotnet-mapping.md#3-temporal-extensions-one-resolution-at-binding)). A null stays null
and a NaN stays NaN. A width that is not positive or that the column's unit cannot divide, or a unit
finer than a `DateOnly`'s day, throws `ArgumentOutOfRangeException` when the lambda runs. A decimal's
bucket is not implemented yet and throws `NotSupportedException`. `CalendarUnit` is not `TimeUnit`,
which is the unit a timestamp is stored in.

Over integers both functions are floors: non-decreasing and never above the value. Where the floor
would fall below the storage's least value, they give that value, so one function holds over the
whole storage. A zone's calendar holds over the years a `DateTime` covers. An instant before them
takes the storage's least value, and one after them the start of the last unit they cover. Three
things follow:

1. In a filter, a comparison with a constant becomes the range of column values whose image compares
   that way. `r.At.Truncate(CalendarUnit.Day) == day` is `r.At >= day && r.At < day + 1 day`, the
   least value whose image reaches the constant being found by bisection on the function. The scan
   takes the range, so every structure of the column (zone maps, statistics, sorted runs, indexes)
   prunes, counts and locates for it as for the range written by hand, and a null row is unknown to
   both, under a negation too. Where there is no such range (a float's bucket, an `In`, two columns
   compared), a zone's bounds go through the function and prune as the column's would.
2. A key the statistics say is sorted stays sorted through the function, so it still groups by runs
   ([keys, block by block](#91-keys-block-by-block)) and still streams ([a group by that
   streams](#23-a-group-by-that-streams)).
3. A block whose bounds map to one value holds one key, and some aggregates of it can be answered
   from the zone map ([statistics and zone maps](#93-statistics-and-zone-maps)).

On the encoded form a function is evaluated once per dictionary value, per run and per constant, and
per value on a canonical block, in the storage's integers: a timestamp's `i64` in its unit, months
and years by a days-from-civil computation, and no `DateTime` per value. A zone is applied through
its offset intervals. The transitions of a year are found the first time an instant of that year is
met and then kept (two a year where daylight saving applies), so a value takes its interval's offset,
an integer truncation and the offset back, a lookup among the two or three intervals of its year. The
repeated hour in autumn is two hours, with two offsets, and so two buckets.

Another function (date parts, text functions, a coalesce) would take the same path: a function on a
symbol, evaluated where the block lies.

### 3.6 Variant paths

A variant column's symbol walks into each row's value: `r.Attributes["http.route"]` takes one whole
key, dots included, `["cart"]["items"]` a nested key, and `[3]` an element of an array. A path is a
value, as a map's key is, so the compiler checks the column and not the keys, which are data. It
becomes a column of the scan through what it is read as:

| member | gives |
|---|---|
| `AsInt64()`, `AsDouble()`, `AsString()`, `AsBool()`, `AsTimestamp()` | the value as stored when it is of that type, and null otherwise. `AsInt64()` takes an integer of any width, `AsDouble()` a float or a double |
| `ToInt64()`, `ToDouble()` | the value converted: a number without a fraction, a boolean, text that parses. Null when it does not convert |
| `Has(key)`, `Exists` | whether the path is present: true or false, never unknown |

The text `"502"` is not the integer `502`, and only `ToInt64()` reads it as one. A path that is
absent, of another type, or under a null row is null, so a filter on it is unknown and keeps no row
([three-valued logic](08-semantics.md#3-three-valued-logic)). A path read as a column is valid
wherever a value expression is: in a row filter, as a key component, as an aggregate's input and as
an element of a projection.

A batch extracts each path once, from the rows' bytes: the path's keys are looked up in the row's
dictionary once per run of rows of the same metadata, an object's field is found by halves when the
dictionary is sorted, a string is a view of the variant's own bytes, and the batch allocates its
output and nothing else. The variant column's statistics describe the column, not a path in it: its
null count says nothing of whether a path is absent. So a filter over a path is fenced from the
pruners that read a column's own statistics, and a key over one takes no bound and no sort from them.
The path's own structures prune it instead. An object's path directory refutes the object, and its
slices, for a path it never holds, a class it never holds there, or values outside its bounds. A
shredded key's block statistics kill the blocks they refute, and a Bloom filter or hashed postings on
a key in its class probe it ([10-indexes.md, the variant's kinds](10-indexes.md#45-vorticityvariantpathsv1-where-each-shredded-key-of-a-variant-lies)).
A key an object shreds is read from its typed column through the chunk's path map, without the bytes
of the other keys, and a key left in the residual is parsed from the rows of the shapes that hold it.
A key no chunk of the object shreds is parsed from each chunk's residual alone, the keys the chunk
shreds neither decoded nor put back into its rows: a question over such a key of 36 000 log records
took 6.6 ms of a core, two thirds of it putting the shredded keys back, against 2.2.
The keys a window holds, with their counts, are the union of its objects' path directories.

## 4. Keys

```csharp
.GroupBy(r => r.City)                                            // g.Key: Sym<string>
.GroupBy(r => (r.City, r.Day))                                   // g.Key.City, g.Key.Day
.GroupBy(r => (Hour: r.At.Truncate(CalendarUnit.Hour), r.City))  // g.Key.Hour, g.Key.City
```

`GroupBy<T>(Func<Probe<TRecord>, Sym<T>>)` groups by one component, and
`GroupBy<TKey>(Func<Probe<TRecord>, TKey>) where TKey : struct, ITuple` by a tuple of them, of any
length. The tuple's type is captured whole, so its names, written or inferred from `r.City`, become
the names of `g.Key`. Overloads by arity, such as `GroupBy<TKey1, TKey2>`, would win over it and lose
the names, so there are none.

`g.Key` is the tuple of symbols the key lambda returned, and each component is a result of the group
([results](#61-results-select)). A composite `g.Key` as a whole is not a result, only its components
are.

A component is a value expression ([value expressions](#3-value-expressions)) of a type that groups: an integer, a float, a decimal of 128 or 256 bits, a uuid, a bool, text, binary, a temporal type by its storage, an enum by its underlying integer, or a list of text, binary or numbers. Any other type, a record, a map or a list of anything else, throws `VortexUnsupportedException` when `GroupBy` is called. A component that is not a symbol of the scan, such as a literal or a captured value, throws `ArgumentException`, and VX1009 flags it at compile time.

Two lists are one key when they hold as many elements, equal one by one as the file stores them, a null element equal to a null element alone. A null list is a group of its own, apart from the empty list. A lane numbers each distinct element once, in a table of their bytes, and a row's key is the numbers of its elements, found in a table of keys by them, so two lists are never taken for one. An element is found by its view of sixteen bytes before its bytes: the element at the same place in the row before, counted from the end or from the start, then a table of the views the batch has met. A dictionary's values decoded share their views, so a batch reads the bytes of each distinct element once, and stacks that share their root find most of their frames in the row before. A group's hash is folded from its elements' bytes' hashes, so one list hashes alike in every lane, and the merge translates a lane's numbers into another's by the elements' bytes. `OrderBy(g => g.Key)` orders the lists element by element, each by its bytes, a value before a null element and a list before the lists it starts, either direction, the null list last; a number's bytes are big-endian with the sign flipped, the whole word of a negative float, so that they order as its value. A list is one component among others in a key of two to eight, each column grouped by an index of its own. A key of more than eight columns writes each row's values as bytes of a format that holds no list, and refuses one. A list key is delivered through a record, a member `ReadOnlyMemory<T>` or `ReadOnlyMemory<T>?` for a list that can be null.

Two keys are equal as the file stores them. A null is a group of its own, component by component.
Every NaN falls into one group, and −0.0 and +0.0 are one group. Text and binary compare bytewise, a
decimal by its unscaled value (since a column has one scale), and a timestamp by its integer.

## 5. Aggregates

The aggregates are the members of `Group<TRecord, TKey>`, and of `Aggregates<TRecord>` for
`AggregateAsync` ([one row](#8-one-row-the-aggregates-of-the-whole-scan)), which has every one but `Key`. Each takes a
lambda over the rows' probe, as LINQ's do, and the probe only exists inside it.

| member | result | skips | with no value |
|---|---|---|---|
| `Count()` | `long` | nothing | 0 |
| `Count(x => p)` | `long` | the rows where `p` is not true | 0 |
| `CountDistinct(x => e)` | `long` | null, and every NaN counts as one value | 0 |
| `Any(x => p)`, `All(x => p)` | `bool` | the rows where `p` is not true | `false`, `true` |
| `Sum(x => e)` | see [sums](#51-sums-exact-and-the-same-bits-whatever-the-cut) | null, NaN | 0 |
| `Average(x => e)` | `double?` | null, NaN | null |
| `Min(x => e)`, `Max(x => e)` | the symbol's type | null, NaN | null, or the default of a value type that is not nullable |
| `Variance(x => e)`, `StandardDeviation(x => e)` | `double?`, of the sample (n − 1) | null, NaN | null below two values |
| `Aggregate<T, TAggregator, TState>(x => e)` | `TState` | what the aggregator skips | `TAggregator.Seed()` |

`p` is a predicate over the rows, in the language of `Where`, and a row counts when it is true, not
when it is unknown (see [three-valued logic](08-semantics.md#3-three-valued-logic)).
`All(x => p)` is `Count(x => p) == Count()`, and `Any(x => p)` is `Count(x => p) > 0`. "With no
value" only happens in a group for an aggregate of a filtered group ([a filtered
group](#52-a-filtered-group)) or of a column whose every row is null, and in `AggregateAsync` for a
scan that keeps no row.

### 5.1 Sums: exact, and the same bits whatever the cut

| column | sum | accumulated |
|---|---|---|
| `sbyte`, `short`, `int` | `long` | exactly, in integers |
| `byte`, `ushort`, `uint` | `ulong` | exactly, in integers |
| `long`, `ulong` | its own type | exactly, in integers |
| `decimal`, `VortexDecimal`, and `Int128`, `UInt128`, `BigInteger` over a decimal of scale 0 | its own type | exactly, in 128 bits spilled into 320 ([aggregates.md](../guide/aggregates.md)) |
| `Half`, `float`, `double` | `double` | reproducibly: the same bits whatever the split |

A sum widens what could overflow on the way and keeps the type of what could not, and it only throws
`OverflowException` when the exact total does not fit the type it is delivered as. A `long` or `ulong`
column whose total may pass its type is widened by name, `g.Sum(r => r.DurationNs.AsInt128())`, and
its sum is then delivered whole as an `Int128` or a `UInt128`. The widening changes no value, so it is
the input of a sum and of nothing else: a comparison, an order or a projection of it throws. A
nullable column sums as its type without the nullability. The engine accumulates an integer sum in the narrowest
integer the statistics prove cannot overflow (the rows times the largest magnitude they give): a
64-bit state where they prove it, 128 bits where they prove nothing. The width is the engine's choice,
and the exactness is the promise.

A float sum is the same bits at every degree of parallelism, in every row order, and under every
split of the data into chunks, files or objects, so compacting a dataset changes no sum. It is an
indexed sum (Demmel and Nguyen, ReproBLAS). All sums share one grid of exponent bins, bin `j` having
the unit `2^(27j − 1074)`, and each sum keeps three of them: the bin its largest value calls for and
the two below, at least 53 bits under that value. A value is split from the top bin down by the
pre-rounding of an extractor `1.5 · 2^52` units wide, each part being an integer multiple of its
bin's unit. A bin above a value takes nothing of it, so the value's parts do not depend on when the
sum's top moved, and each bin is the exact sum of its parts in a `long`. When the top moves up, the
bins it leaves below the three fall out, as a final top that high would not keep them either. Nothing
carries from one bin into another, since a later drop would make that depend on the order. The answer
is the bins' exact total, rounded once to the nearest double. The error is that rounding plus the bits
values hold more than 53 below the largest one, which makes the sum more accurate than a plain one,
whose error grows with the rows.

The top is each sum's own, taken from its own values, and no statistics are read, so a group of small
values keeps its precision next to a group of large ones, a result's scan and a dataset sum exactly
as a file does, and a filter changes no grid. A part is at most 2^26 units, so a sum's state of 32
bytes takes 2^36 values, some 69 billion, in one group or one scan. The engine takes it where the
source proves its rows within those values, as a file, a Parquet file and a dataset do. Elsewhere, as
for a query's result read again, it takes a wide state of 40 bytes, which settles each bin's multiples
of 2^56 into a high part every 2^35 values and at every merge, and takes some 3.5 × 10¹³ values. A
settling moves value within a bin, so the bits are the narrow state's. Past its values a state throws
`OverflowException` rather than lose its exactness. The wide state costs 3.5 % to 15 % more on every
group of a grouped float sum, from a hundred groups to a million, which is why the narrow one stays
wherever the rows are proven (vortex-queries --micro floatsum). A NaN is skipped. A sum holding +∞ and not −∞ is +∞, and one holding both is
NaN, as IEEE 754 says.

An average is that sum divided by the count. A variance comes from the reproducible sums of `x − c`
and `(x − c)²`, where `c` is the midpoint of the column's bounds over the whole source where its
statistics hold them (a file's), and zero where they do not, fixed per query. The nearer `c` lies to
a group's mean, the fewer digits the difference of the two sums cancels. A dataset's `c` is zero,
because the bounds of its entries, which a deletion loosens and a compaction tightens, would move `c`,
and the bits with it, from one compaction to the next.

Every answer in this section is therefore the same bits at every degree and in every split, except
those that depend on row order by definition: `First`, `Last`, and a tie of `MinBy` or `MaxBy`. An
order declared on a column is not row order: the growth and the first and last points of §5.10 depend
on the values alone.

### 5.2 A filtered group

`g.Where(x => p)` is the group's rows where `p` is true, with every aggregate and its key, which is
SQL's `FILTER (WHERE …)`:

```csharp
select (g.Key, g.Count(), g.Where(x => x.Status >= 500).Count(), g.Where(x => x.Status >= 500).Average(x => x.DurationMs))
```

`g.Count(x => p)` is `g.Where(x => p).Count()`, two `Where` calls join with `AND`, and
`a.Where(x => p)` filters the scan's aggregates the same way. The predicate is evaluated once per
batch however many aggregates read it, on the encoded form as a scan's filter is, and the columns it
reads join the pass, which the plan shows ([plan and metrics](#10-plan-and-metrics)).

### 5.3 A chosen row

`g.First()` and `g.Last()` are the group's first and last rows in file order, the order of the rows
the scan keeps, ignoring its `OrderBy`. `g.MinBy(x => e)` and `g.MaxBy(x => e)` are the row holding
the smallest and largest value of `e` (never a null or a NaN), the first in file order on a tie. Each
is a probe whose columns are results:

```csharp
select (g.Key, g.First().Price, g.Max(x => x.Price), g.Min(x => x.Price), g.Last().Price)   // open, high, low, close
select (g.Key, g.Max(x => x.Celsius), g.MaxBy(x => x.Celsius).At)                           // and when
```

A chosen row is kept as its position plus the value it is chosen by, and the columns read from it are
fetched once the groups are known, by position: for the groups the result delivers, or, when a
`Where` or an `OrderBy` on groups reads one, for the groups that reach the first of them. One take
serves every chosen row, reads each row once whatever choices it serves, and only decodes those rows
where the encoding allows it ([90-registry.md](90-registry.md)): a top ten reads the chunks of ten
rows, and an open and a close read their chunks once. Carrying the columns along in the pass would
only spare the take's second decode, a few percent of a query that reads every group's row, so the
engine always fetches. A streaming group by fetches them per batch of groups it closes, after its
operators.

Columns read from one chosen row share it, so `g.MaxBy(x => x.Celsius).At` and `.City` come from the
same row. When `MinBy` or `MaxBy` has no candidate, its columns are null, or the default of a value
type that is not nullable. The order is the file's at every degree of parallelism: a range of rows
keeps its own, and the merge keeps the earlier range's row. A chosen row's column is a result, not a
row, so it is no aggregate's input, and naming it in one throws `InvalidOperationException`.

### 5.4 An aggregator of one's own

`IAggregator` and `IEncodedAggregator` work as described in [aggregates.md](../guide/aggregates.md).
The call names three types, since the compiler infers none of them from the column, so an aggregator
ships an extension member that makes it read like a built-in:

```csharp
public static class WelfordAggregates
{
    extension<TRecord, TKey>(Group<TRecord, TKey> g)
    {
        public Sym<WelfordState> Welford(Func<Probe<TRecord>, Sym<double>> column) =>
            g.Aggregate<double, Welford<double>, WelfordState>(column);
    }
}
```

A range of rows of one group costs the aggregator its rows, not its batch's. A range of fewer rows
than its batch has words of selection is folded row by row ([keys, block by
block](#91-keys-block-by-block)).

A state is a result like any other, so its type must be one a column can hold: a number, a decimal,
text, a date or a time, a uuid, a bool, or a `[VortexRecord]`, which a result holds as a struct
column of its members and which a record of the selection declares as a member of that type. `Select`
refuses a state of any other type with `VortexSchemaException`, while `AggregateAsync` of a single
answer over a whole scan delivers any state as it is.

### 5.5 One aggregate, wherever it is written

Two aggregates are the same when they have the same function, the same input expression and the same
filter, so the `g.Count()` of a `where`, an `orderby` and a `select` is counted once. An average
shares the sum and the count of its column with a sum and a count of that column.

### 5.6 Distributions and quantiles

`g.Quantile(r => r.Millis, 0.99)` is the value at that share of the group's values in ascending order,
within a relative error, 1 % by default, and `Distribution(r => r.Millis)` the whole distribution,
its quantiles and its histogram, which a selection of groups cannot hold as a column and an answer
over a whole scan can. Both fold the values into a sketch: counts per bucket of a log-linear grid,
each power of two split into `2^k` equal buckets, the fewest `k` whose buckets hold the error (`k = 6`
at 1 %, which holds 0.77 %). A value's bucket is the top bits of its double, its exponent and the first
`k` bits of its mantissa, so it is the same integer on every machine, and every count is an integer, so
merges in any order and at any degree give the same buckets and the same bits of every quantile. A
quantile is answered with `2LU / (L + U)` of its bucket `[L, U)`, within the error of every value of it.

The grid was weighed against DDSketch's logarithmic grid and a decimal one, of buckets
`[d · 10^e, (d + 1) · 10^e)`, on entries of a thousand latencies, log-normal around 50 ms
(`vortex-queries --micro sketches`, 10⁷ values, 2026-10-19): 395 buckets an entry and 1.6 ns a value
for the bits, 258 and 2.4 ns for the logarithm, which also asks each platform's logarithm for a bucket,
and 695 and 13.2 ns for the decimal grid, which answers thresholds of three digits exactly but costs
2.7 times the logarithm's buckets and 5.4 times its time. The bits keep 0.77 % where the logarithm keeps
1 %, which a third of their extra buckets pays for.

A group's sketch is made at its first value and grows with the buckets it meets, sorted pairs while
few, a dense window past 32, and the query's memory counts its arrays as they grow. Laid out in pages, it
is written as its buckets. A quantile of a decimal column is not taken yet.

### 5.7 States kept past a scan

A dataset keeps aggregates past a scan, for its runs and its tables, and merges them later
with the states of a query. What it keeps is the engine's own state, in its widest form: a count, an
integer sum as an `Int128`, a decimal sum in its 320 bits, a float sum as the wide indexed sum, which
takes some 35 trillion values, and an extreme with whether there is one. Each is a kind of the index
directory ([the kinds of persisted states](10-indexes.md#56-the-kinds-of-persisted-states)) stored as
the words the engine holds, so a state read back merges into a query's as if the query had folded the
rows itself, and the answer is the same bits whatever the cut between what was kept and what was read.

### 5.8 Parts of a question, merged

A question can run in parts, on several nodes, and merge to the bits the whole question gives. A part
is a range of the source's rows. `PartsAsync` takes the pieces a pass would hand its lanes: a dataset
cuts at its objects and inside a large one at its chunks, small objects that follow one another in one
piece up to a quarter of a lane's share (`ScanSource.PiecesAsync`), and a file at its chunks
(`AggregationEngine.Ranges`). It gathers them, in row order, into as many ranges as asked
at most, each about the same number of rows. The ranges follow one another from the start of the
question's rows to their end, so the rows no piece holds, which the question keeps none of, still lie
in a part.

A part runs as the same question over its range and gives its groups' states rather than their
answers. These are the states the counts of a dataset keep ([5.7](#57-states-kept-past-a-scan)),
written by the slot that holds them, the inverse of the fold of a batch of states (`ExportStates`
beside `StepStates`). Each group is a row: its keys as their functions gave them, then the rows a
count of rows folded, then each measure's words where `MeasureLayout` puts them, then a column of
sketches for each distribution and each approximate distinct count. The words are a count of values,
an exact sum as an `Int128` or a wide indexed sum, a least and a greatest. A part's rows of states are
the result's batches with these columns in place of the answers, so a part goes through every delivery
a question has, packet by packet and through the disk included. They are written to a Vortex file in
memory, which is the partial's bytes.

Two things differ from a question that answers. The file statistics settle nothing in a part, because
an answer they give, a mean or a least, is no state. The blocks a zone map settles still fold as
states. And a part leaves out the operators on groups and the window, which apply only at the merge.

The merge is the question over a source of the partials. That source keeps states, and answers the
pass that asks for them with each partial's batches. The engine folds those batches as it folds a
synopsis's states. A partial's keys are already computed, so the fold reads each one by its place
(`RecordBatch.KeysApplied`) rather than through the key's functions again. A key of a column read
through two functions is two keys, which a synopsis's states could not carry. A count of rows alone
is the sum of the partials' rows. Since the merge is a question, it can give a partial too, so the
merges can form a tree.

Only a question whose every aggregate a state answers whole takes parts, the questions
`StateRequest.Of` accepts, less the exact distinct count, whose states would be the values themselves.
The others throw `NotSupportedException`. A partial whose columns are not those of the question's
partials, other keys or measures, throws `InvalidDataException` when the merge opens it.

Tests (`DatasetPartsTests`): six objects of four hours, by region and hour, with counts, sums of
integers and of floats, a mean, extremes, a quantile and an approximate distinct count. Cut into four
parts, run apart, read back from their bytes and merged in reverse order, they give each of the 119
groups the whole question gives, every double the same bits. With a filter on groups, an order on a
sum and a window of five, the merge gives the same five groups. A merge of two partials, merged again
with the other two, gives the same answers, and so does a file cut at its chunks. Under a sixth of the
memory the whole question holds granted everything (`DatasetPartsBudgetTests`), each part and the merge
of 441 430 groups write pages to disk, with the same answers.

### 5.9 Estimates, then the exact answer

`EstimateAsync` answers a question tier after tier, each from a larger share of its rows, then exactly.
It is a stratified cluster sample whose clusters are ranges of rows, built on the parts of
[5.8](#58-parts-of-a-question-merged).

**The threshold.** Before any tier, the source prices the exact answer (`ScanSource.CostAsync`): a
dataset walks its entries and prices each object by the path its planner would take, its column's
counts, its blocks' statistics or its rows, in requests and bytes
([22-on-the-fly-and-synopses.md](22-on-the-fly-and-synopses.md#8-the-planner)), the time of which, cold
over a link of 1.25 GB/s with each request worth 293 KB, every tier announces (`ExactCost`). Under
`EstimateOptions.ExactUnder`, a second by default, the exact answer comes at once: the question runs as
one part over every row, through whatever its planner answers it by, and its states are the one tier. A
source that cannot price its reads, a single file's, draws the tiers. The same price is announced before
any tier or any read, `Aggregation.CostAsync`, so that an application chooses between the exact answer,
the estimates, or a threshold of its own before it asks.

**The ranges.** The source cuts the rows a pass reads (`ScanSource.StrataAsync`): a file's, and each
object of a dataset that the filter keeps by its summaries and its slices. The cuts fall where the
chunks of every column the pass reads end together (`SplitPlan.CommonStarts`, the cuts a lane's piece
takes). Consecutive cuts are gathered until a range holds `RangeBytes` of the narrowest column at its
mean bytes a row, 1 MiB by default. A range then reads whole chunks of each column. Drawn one block at a
time, 1 % of a month would cost as many requests as blocks, some 10⁵.

**The strata.** Objects that follow one another are gathered until a stratum holds the ranges the first
tier draws two of: `⌈2 / s₁⌉` ranges, `s₁` the first share. Objects follow the order of the
partition and the sort key, so a stratum holds neighbouring values. Each stratum draws its ranges in an order shuffled
once, with the seed given or one of the process's choosing. A tier of share `s` reads the first
`clamp(⌈s · M_h⌉, min(2, M_h), M_h)` of a stratum's `M_h` ranges, so the tiers are nested.

**A tier.** Each range drawn runs as a part of the question giving its states
(`AggregationQuery.Ranged`, through a plan of its own), as many at once as the session's lanes, or 16
over an object store whose reads are round trips. A partition folds the states, exactly, and gives
each row its group (`AggregationPartition.StateGroups`). Beside it, for each stratum and group, the
estimate sums what a total needs over the draws: the rows, the count of values and the sum of each
measure a sum or a mean reads, their squares, and the product of values and sum.

The ranges are not all the same size, and the rows of each stratum are known, so a total is a ratio
estimate. For a total `Y` of a group, with `n_h` ranges drawn of `M_h`, `L_h` rows in the stratum,
`ℓ_hi` rows in range `i` and `y_hi` the group's total there (0 where the range holds none of its rows):

- the estimate is `Ŷ = Σ_h L_h Σ_i y_hi / Σ_i ℓ_hi`;
- its variance is `V̂ = Σ_h M_h² (1 − n_h / M_h) s_h² / n_h · (L̄_h / ℓ̄_h)²`, where `s_h²` is the spread of
  the residuals `y_hi − r̂_h ℓ_hi` over the stratum's draws, `r̂_h` the ratio of the draws' totals to their
  rows, and `L̄_h / ℓ̄_h` the stratum's mean rows per range over the draws'. With ranges of one size,
  this is the plain expansion `(M_h / n_h) Σ_i y_hi`;
- a mean is the ratio `R̂ = Ŝ / X̂` of the sum's estimate over the count of values'. Its variance is that
  of the residuals `s_hi − R̂ x_hi`, estimated the same way, over `X̂²`;
- a margin is `t · √V̂`, where `t` is Student's 97.5 % quantile with `Σ_h (n_h − 1)` degrees of freedom
  over the strata not read whole. The quantile comes from a table up to ten degrees and from Fisher's
  expansion past them, within 10⁻³.

The answers of a tier are the question's own columns over states written for it. The sample's states
are written as rows of states, through `AggregationPartials.Columns` with an overlay that replaces the
rows, the counts of values and the sums by their estimates. Integer sums are rounded to an `Int128`,
and float sums are a wide indexed sum of the estimate over its count. The extremes and sketches stay
the sample's. A fresh partition folds those rows, and the question's columns read it, so each element
comes out typed as the question types it. The margins follow as `double` columns. The exact tier is
the sample partition itself, every range folded: its states merge exactly, so its answers are the
question's to the bits.

Not in it: a filter on groups, an order or a window, which an estimate cannot apply to groups it has
not all met; the aggregates the parts refuse; and margins for extremes, distributions and distinct
counts. A stratum draws two ranges at least, so over few ranges the first tier reads more than its
share. The planner (lot D) decides when a question is answered by estimates and announces the cost of
the exact answer.

Tests (`DatasetEstimateTests`): 140 groups of a region and a status, spread over 400 000 rows in eight
objects of a dozen ranges each, in two strata. Over 200 draws, the margins of the counts, sums and means
held the exact answer 94.80 % of the time at 5 %, with three ranges drawn per stratum and four degrees of
freedom, and 95.09 % at 20 %, each within a standard error of 0.09 %. The shortfall at the smallest
draws comes from the t interval over a finite population and shrinks as the draws grow. The test holds
the mean coverage of twenty draws to 95 % less three standard errors, which come from the spread between
draws: the groups of one draw share its ranges, so they are not independent trials. The plain
expansion estimator measured 94.76 % at 5 %. The exact tier gave the question's answers, every margin 0.
Over a store that counts its requests, the first tier made 32 requests for 6 ranges, the objects' 8
opens included, and the second 53 for 14 ranges of four columns: one request per range and column read
at most, where drawing the same rows block by block would cost one per block and column.

### 5.10 Points in order

`g.OrderedBy(x => o)` takes the group's points in the order of `o`, an integer column or an instant, a
date or a time stored as one, then in the order of their values. A point is a row whose order and value
both hold one; a float's NaN or infinity makes none, and its −0 is read as +0, one zero for both. Three
aggregates read it: `Increase(x => v)`, the growth of a counter, and `First(x => v)` and `Last(x => v)`,
the values of its first and last points.

```csharp
select (g.Key.Series, g.Key.Hour, g.OrderedBy(x => x.At).Increase(x => x.Requests), g.OrderedBy(x => x.At).Last(x => x.Requests))
```

The growth adds, for each point after the first, its rise from the point before it, or its whole value
where it fell, the counter having started again from zero: 100, 130, 160, 5, 20 grows 30 + 30 + 5 + 15
= 80. That is the last point less the first, plus each value a fall came from, which the state keeps as
an exact sum: the indexed sum of §5.1 for floats, 128 bits for integers, rounded once to the column's
type, `OverflowException` past it. Points of one order rise through their values, so a fall happens
only from one order to the next. The answer depends on the values alone, never on the rows' order or
cut, so it is the same bits at every degree and in every split, as §5.1's sums are. The first and last
points are each a point kept and compared by (order, value); the growth is null for a group of no point,
0 for one of one.

Each group keeps its runs of points. A run is the points of one piece of the source, the range a lane
took, read in order; it closes where a point comes before the last one or where the lane takes a piece
that does not follow the last, and keeps its first and last points and the rows it lies between.
After the pass each group's runs, in the order of their first points, fold into one when each ends at
or before the next starts: exactly, whatever was read between them, since a point between two runs
lies in a third one that crosses their fold. The pieces only keep apart runs that a point read on
another lane might fall between. A group whose runs cross is read again: the rows its runs lie between,
merged into ranges and read in order on one lane, with a table of keys of the read's own. A key's first
point in a range is the first point of one of its group's runs, so a sorted search of those rows names
the group, and no key is compared with the result's, which may come in parts. The points read again are
sorted and folded, held under the query's memory in shares when they do not fit it. Only the groups
read are settled: those the first operator that reads a growth is given, or else the result's window.
Past 256 runs a group keeps one span of rows and is read again, so rows in no order cost their points.

The state is 120 bytes a group for floats and 96 for integers, and 52 bytes a run closed beyond the
first, in the slot's own arrays, which go to pages and come back as every state does. A plan that holds a growth
waits for the end of its pass (no group streams), numbers its rows, and takes no parts and no estimate. Where a group's rows
come side by side, a range of them is folded a stretch at a time: the points that each come at or after
the one before them, order and value, found four a vector, move the run's last point and nothing else.

### 5.11 Prefixes of a list

`GroupByPrefixes(r => l, end)` is the first grouping set: a `ROLLUP` along a list. A row lies in every prefix of
its list, the empty one and the whole list included, counted from `ListEnd.First` or `ListEnd.Last`; a tuple of
lists, two or three, is walked together, an element of the path the tuple of their elements of one rank, and a row
whose lists differ in length throws `VortexSchemaException`. `g.Key` is the prefix, each list delivered in its own
order. The group's aggregates read the rows through the prefix, and `g.Ending`'s the rows whose lists end at it.
`RowFilter.Ending` marks those: no condition on a column but on where a list ends, which only this query reads, so
`AggregationPlan` refuses it anywhere else, and a filtered group takes no `Ending`.

The prefixes are a tree, a node each. A node is found by its parent and its element's bytes, in an open-addressing
table over a hash chained from the parent's, `XxHash3` of the element seeded with the parent's hash: the hash of a
node depends on its path alone, so two tables of the same paths hash their nodes alike and a merge finds a node
without rehashing its path. Every probe compares the parent and the bytes: no collision merges two prefixes. An
element's bytes, for each list of the key, are its validity, its length and its bytes, end to end in one block of
the pool. A node holds the rows through it and those that end at it, and the exact sums of each measure over both
in 128 bits; a measure is widened to 64 bits once a batch.

The scan is cut into parts at its chunks or objects, as an aggregation's ranges are; the parts are folded on the
session's lanes, a table a lane that takes the next part as it finishes one, and the tables merge into the first,
each one's nodes in the order it made them, a parent before its children, each found by its parent's node in the
merged table and its element. Every array is a block under the question's memory. The answer is the same at every
degree and under every budget: the sums are exact, and an order breaks its ties by depth, a prefix before what it starts, then by the
hash of the path, which depends on the path alone, then by the paths themselves for two of one hash. A tie is
settled in constant time: broken by the paths alone, the order of a tree of a million nodes, whose leaves' totals
often tie, walked each path to the root and took most of its question.

Before reading rows, the query asks its source for trees of paths (`IPathsCapability`): a dataset whose objects
keep the paths of the key's lists by emitter ([10-indexes.md](10-indexes.md#4101-vorticitypathcountsv1-the-paths-of-a-list-by-emitter))
answers, for each object its filter keeps whole and whose tree of the emitter is complete, with that tree, and
the query reads the rows of the other objects alone, cut around those. A tree folds in as a merge does: each node
found by its parent's and its element, its ending rows and sums where it ends, its total, its own, its others'
and its descendants', where the rows pass through it.

**The paths a budget does not hold go to disk.** A lane's table laid out in pages is a run: its nodes, a parent before
its children, siblings in the order of their elements, each with its depth and its element and not its path, which is
that of the nodes before it. The lane goes on in an empty table. The runs merge a node at a time: of the nodes they stand
on, the deepest comes first, then the one of the least element, and the rows and sums of a prefix that several runs hold
add up as it goes by. Runs too many for a page each within the memory merge into fewer first. What comes out is laid in
tables of a part of the budget (`PrefixPieces`), each one's first nodes the path that the one before it ended on, which
are no group of its own; and each table gives its groups, filtered and built, before the next is read. An order over them
goes through the external sort of every other query, by the aggregate, the depth and the hash of the path, the one order
a table held whole gives.

What follows the group by is the query's own: `Where` over its aggregates, one `OrderBy` or `OrderByDescending`
of an aggregate, then `Skip` and `Take`, in that order. The aggregates are counts and integer sums as a `long`; an
`OverflowException` reports a sum past it. The result is delivered a batch of 65 536 groups at a time, a node's
lists rebuilt by walking up its parents.

Not in it yet, and said so: parts and estimates of it (`PartsAsync`, `PartialAsync`, `EstimateAsync` throw
`NotSupportedException`), and an order by the key.

## 6. After the group by

### 6.1 Results: `Select`

`Select(g => r)` delivers an `Aggregation<T>`, one `T` per group: `select g.Count()`,
`select g.Key`. `Select(g => (r1, r2, …))`, with any number of elements, delivers an `Aggregation`,
one row of values per group, which a record reads ([`As<TRecord>`](#71-astrecord)). A single overload
takes the whole tuple, boxed once when the lambda runs, and the record gives the values their names
and types. The per-arity overloads of version 0.4, which stopped at eight and returned tuples whose
names the compiler drops (CS8123), are gone. An element is a key component, an aggregate, or a column
of a chosen row. A symbol of anything else, captured from outside the lambda, throws
`InvalidOperationException` when `Select` runs.

### 6.2 Groups kept: `Where`

`Where(g => p)` keeps the groups where `p` is true. `p` compares results (key components, aggregates,
chosen rows' columns) with a literal of their type or with one another, joined by `&&`, `||` and `!`.
It is a filter's language over results, three-valued, so a null average fails `> 30.0` and
`== null` tests it (see [three-valued logic](08-semantics.md#3-three-valued-logic)). An aggregate
named only in a `Where` is computed but not delivered.

A conjunct that only names key components, in a `Where` before any `OrderBy`, `Skip` or `Take`,
filters rows instead, which keeps the same groups. `where g.Key.City == "Paris"` becomes
`r.City == "Paris"` and prunes like a filter, and `where g.Key.Hour >= start` becomes
`r.At.Truncate(CalendarUnit.Hour) >= start` and prunes through its function ([value
expressions](#3-value-expressions)).

### 6.3 Order: `OrderBy`, `ThenBy`

`OrderBy` and `OrderByDescending`, then `ThenBy` and `ThenByDescending`, take a result. A result
orders as its type does: numbers by value, with −0.0 equal to +0.0 and NaN after +∞, text and binary
bytewise, `false` before `true`, temporal values in time, a uuid bytewise, and an enum by its
underlying value. Nulls come last in both directions, as rows in key order do (see [rows in key
order](12-index-reads.md#5-rows-in-key-order)). A result with no order, such as an aggregator's state,
throws `ArgumentException` when `OrderBy` runs. Ties past the last key are broken by the group's key,
so an ordered query delivers the same groups in the same order at every degree of parallelism and
under every split of its data, its float aggregates being the same bits there ([sums](#51-sums-exact-and-the-same-bits-whatever-the-cut)).

Without `OrderBy`, the order of the groups is unspecified. It follows the encodings met and the
degree, and a group by that streams delivers them in the order of its streaming component. Version 0.4
delivered key order when the key was a dictionary or sorted. An order now has to be asked for, and
`orderby g.Key` on a key that streams sorts nothing ([a group by that
streams](#23-a-group-by-that-streams)).

### 6.4 `Skip` and `Take`

These work as in LINQ: after an order, the groups past the first `Skip`, `Take` of them, and without
an order, some groups. Written before or after the `select`, the result is the same.

Under an order, the groups are ranked in a heap of `Skip + Take` on the order's results alone. The
others are compared but never delivered, at a cost of `G log k` and a memory of `k` groups. The groups
that tie with the last one kept are then ranked by their key, read from the groups' index where it
orders as the key's column would, so a top-k on a count that a million text keys share copies none of
them. Many groups for a few kept are ranked in chunks at once, as many chunks as the degree, each of
65 536 groups and at least sixteen times `k`: each chunk's first `k` on a task of its own, with the
results it orders by read into arrays the chunk's size, then those candidates once. Every group of
the overall first `k` is among the first `k` of its chunk, ties being broken by the key in both, so
the groups and their order are those of a single ranking. On a million text keys, fourteen chunks rank
in 0.68 ms against 2.6. A ranking that would build a column rather than read its results into arrays
(a text result, a key its index does not order) ranks at once. Under no order, or under an order a
streaming group by already delivers, a `Take` stops the read once it is served ([stopping
early](#24-stopping-early)).

Under no order, on a key that does not stream, the windows that open the operators reach `Skip + Take`
groups, without a promise about which ones. One lane keeps the first it meets alone, the others being
dropped once they pass one and a half times as many, and dropped again whenever their key comes back,
so the groups kept hold every one of their rows. Several lanes hold every group, since each would keep
groups the others drop.

An order on the key alone, with the windows right after it, does not need to hold the other groups at
all. Each lane of the pass keeps the `Skip + Take` best keys it has met, ranked as the result ranks
them, and trims back to them once they pass one and a half times as many. A trimmed key lies past the
worst a lane keeps, which only gets better, so it never comes back into the top, and the groups kept
hold all their rows. Once a lane has trimmed, a row whose integer key lies past the worst it keeps is
neither grouped nor folded. A filter on the groups before the window keeps every group, since it could
remove some of the top.

An order on an integer column's `Max` alone, from the largest, or its `Min`, from the smallest, with
the query reading nothing else of the groups but their key, keeps its top the same way. A trimmed
group held a value past the worst a lane keeps, which only gets better, so if it is made again it only
enters the top with a better value than every one it held, and the rows it lost change nothing. Once a
lane has trimmed, a row whose value falls short of the worst it keeps (by the order's 64-bit keys, ties
kept for the key to rank) is neither grouped nor folded: one pass, and no table of every group. On a
million keys over twenty million rows, `order by max take 100` takes a sixth of the time at one lane
and at fourteen. A float's extreme keeps every group, since its NaN comes first from the largest and
is passed over once a number comes, so a group's extreme would not only get better.

A dataset's partitions cut some questions with nothing to merge. When a key of the groups is the column the
partition reads, or the partition's own function of it, a group has all its rows in one partition: each partition,
or some small ones together, is folded by one lane into the table its groups are read from. It takes objects whose
summaries prove their one partition, and partitions even enough for the lanes: past a quarter more than a lane's
part of the rows, the largest is better shared, and the lanes fold every range as they come. On sixteen partitions
of 400,000 rows and three million groups by day and path, sixteen lanes took 280 ms rather than 330, and hold no
group twice.

What one lane keeps bounds what the others read. The worst of the groups a lane holds, once it has as many as
the question takes, goes into the filter of each range of rows about to begin, for an integer key or a signed
integer's extreme: the zones past it are left out, and in the others that column is judged first, so that a block
none of whose rows reach the top has no other column decoded. The rows are cut in ranges on one lane too. On a time
that climbs with the rows, the 25 first keys of 600,000 rows decode 16 blocks of 74 at one lane; several lanes each
read their first range before any bound is known.

An order on anything the groups hold keeps its top too where the key is one column of a file whose
statistics say it is sorted. A key's rows then lie together, so a group is whole once the next key
comes, but for the first and the last of each range of rows a lane reads, whose other rows a
neighbouring range may hold. Those, the group of null and the one being read stay until the merge.
Of the others, a lane judges those it met since it last did, once they are four times those it keeps
and 8 192 at least: the filters on the groups that come before the order drop some, the worst of the
`Skip + Take` any lane ranked drops most of the rest by one comparison of 64-bit keys, and what is
left is ranked past one and a half times `Skip + Take`. On four million keys of a row each, `order
by sum take 10` takes 16 ms against 66 on one lane and 5 against 85 on four, and allocates 0.1 MB
where the tables of every group took 200. The top is kept so up to 20 000 groups on several lanes
and 1 000 on one, past which moving the groups kept costs what it saves. An order or a filter that
reads a chosen row's columns, known only once the pass is over, and a query with a custom aggregate,
whose answer the caller's code gives once a group, hold every group.

The operators apply in the order written, as in LINQ, so a `Where` after a `Take` filters the groups
taken.

## 7. Results are scans

### 7.1 `As<TRecord>`

`As<TRecord>()`, on an aggregation or a projection of one value or several, returns a
`Scan<TRecord>` whose source is the query's result: the stream of batches described in [batches,
pulled](#21-batches-pulled), with columns named after the members of `TRecord`, an
`IVortexRecord<TRecord>` whose members, in declaration order, take the elements of the `select` in
order. It is how several values are read, and how one value becomes a scan too. A member's type must
be the element's or its nullable form. Otherwise `As` throws `VortexSchemaException` naming the
position and both types, and VX1010 flags what the compiler sees. Everything a scan does, a result's
scan does, and as a stream:

```csharp
await foreach (var (hour, city, readings, mean) in hourly)        // the Scan<CityHour> of the shape above: Columns<CityHour>, borrowed
{
    ReadOnlySpan<long> counts = readings.Values;                    // no copy, and text read as spans
}
```

| on a result's scan | what it does |
|---|---|
| `await foreach`, `ToBatchesAsync`, `ToRecordsAsync` | the result's batches, borrowed or owned, or its records |
| `Where`, `Select`, `GroupBy`, `AggregateAsync`, `CountAsync` and the single answers | the same operators over the result's batches: a filter evaluated on each, a projection, an aggregate of an aggregate (daily from hourly) |
| `OrderBy`, `OrderByDescending` | free when the result arrives in that order, from a group by that streams on that key or an `orderby` in its query. Otherwise the result is sorted, a blocking stage under the session's memory budget, in memory while it fits and in runs written to scratch and merged back past that ([memory](#95-memory)) |
| `Keys(r => …)` | the key cursor over the result's keys: its entries sorted, in pages that go to disk when the session's memory budget has no room for them, until the cursor is disposed |
| `Rows(range)`, `Rows(indices)` | positions in the order the result is delivered, read as a skip and a take of the stream |
| `With(options)` | the options of what runs on the result, while the query keeps its own |
| `ExplainAsync`, `Metrics` | the query's plan with the result's operators after it, and what the whole pipeline did |

A result has no zone maps and no indexes, so its filters evaluate every batch, and a filter on a key
is better written before the `select`, where it prunes ([groups kept](#62-groups-kept-where)). A
result's scan is single use, as every scan is ([concurrency](09-contracts.md#1-concurrency-and-thread-safety)),
and enumerating it runs its query.

### 7.2 Values and records

`await foreach` over an `Aggregation<T>` or a `Projection<T>` delivers one `T` per group or per row, a
view over the result's batches with a `string` per text value. Several values are read through
`As<TRecord>()`: as batches, the default, where nothing is allocated per group and text is read as
spans, or as records through `ToRecordsAsync()`, a path of rows priced accordingly (see [the
sinks](14-public-api.md#56-the-sinks)). Over a million groups keyed by text, rows cost 41 ms and
46 MiB, against 2 ms through the batches. The `ToListAsync` and `ToArrayAsync` of a query of one
value are its own, and fill the list from the batches without an `await` per element.

### 7.3 `Select` on a scan

`scan.Select(r => e)` delivers a `Projection<T>`, one value per row the scan keeps, in file order, or
in key order under the scan's `OrderBy`. `scan.Select(r => (e1, e2, …))` delivers a `Projection`,
several values per row, read through a record ([`As<TRecord>`](#71-astrecord)), so
`scan.Select(r => (r.At.Truncate(CalendarUnit.Day), r.City)).As<DayCity>()` is a scan of computed
columns. An element is a value expression ([value expressions](#3-value-expressions)), never an
aggregate. The scan reads the columns that its elements and its filter name, and computes each
function a batch at a time into a column of the result. In query syntax, `select r.City` is this,
while `select r` alone is no projection, and the query is the scan itself, delivering batches.
`Take(n)` stops reading after `n` rows ([stopping early](#24-stopping-early)).

### 7.4 `Distinct`

`projection.Distinct()` is a group by the projected values with no aggregate: one element per distinct
value, an `Aggregation<T>` for one value and an `Aggregation` read through a record for several,
unordered. It streams whatever the key, since a value with no aggregate is final the first time it is
met ([what each operator holds](#22-what-each-operator-holds-and-when-it-answers)).
`(from r in scan select r.City).Distinct()` groups a dictionary column by code.

Under a window, or on a component that streams, the values are given as they are met, in the order of the
rows, and the read ends as soon as the window has what it takes. Otherwise it is a group by like any other:
as many lanes as the pass has room for, the values given once the pass is done, in no order.

### 7.5 Writing a result

`writer.WriteAsync(scan)` writes the batches of any scan as they come: a file's, which copies it, or a
result's, which writes a rollup without building a record:

```csharp
var hourlyByEndpoint =
    from r in log.Scan<Request>()
    group r by (Hour: r.At.Truncate(CalendarUnit.Hour), r.Endpoint) into g
    select (g.Key.Hour, g.Key.Endpoint, g.Count(), g.Average(x => x.DurationMs));

await writer.WriteAsync(hourlyByEndpoint.As<EndpointHour>());
```

On a log sorted by time the groups stream ([a group by that streams](#23-a-group-by-that-streams)), so
the rollup of a year holds the endpoints of one hour, not of the year, and its averages are the same
bits however the log was split ([sums](#51-sums-exact-and-the-same-bits-whatever-the-cut)).

### 7.6 `TakeBy`

`scan.TakeBy(n, r => r.Key)` keeps the first `n` rows of each value of a key, in the scan's order, or in the
order of the file without one. A key of several columns is a tuple, and a null is a value like another. The
rows kept come in the scan's order too, ties to the earlier row, so the answer is the same at any degree. The
result is a `Scan<TRecord>`: a filter, a group by or a `Take` that follows applies to the rows kept.

The key, the order and the place of each row are read alone, each lane its own part of the rows
(`Scan/FirstRows.cs`). A lane sorts what it gathered as often as it doubles and keeps the first `n` rows of each
value, so a key of few values holds a few rows whatever the file does. When its first 65 536 rows leave more than
an eighth of them, the key has many values, and the lane gives its rows from then on to 128 parts, cut by the hash
of the key, which all the lanes add to: each is sorted in a core's cache, cut down in the same way, and the lanes
end the parts side by side. The other columns are then read at the places kept, those a question asks for alone.

The rows are sorted by a hash of their key, 96 bits under a seed drawn once a process, rather than by the key: they
have to lie together, in no order of the keys. A key that holds a decimal or a list is sorted by its own values. A
source that reads no row by its place, a query's result, is read once, its rows carried whole through the sort.
Everything held is a sort's ([memory](#95-memory)): it goes to the disk under a budget that has no room for it.

## 8. One row: the aggregates of the whole scan

`scan.AggregateAsync(a => e)` computes one answer, and
`scan.AggregateAsync<TResult>(a => (e1, e2, …))` computes as many as are written, in one pass, into
the record `TResult`, whose members take the answers in order the way `As` has them take a
`select`'s values, VX1010 included. The one type argument is all the call names:

```csharp
long readings = await scan.AggregateAsync(a => a.Count());
Summary s = await scan.AggregateAsync<Summary>(a => (a.Min(x => x.Celsius), a.Max(x => x.Celsius), a.Count()));
```

The answers come from the catalog of [aggregates](#5-aggregates), except the key, with a chosen row
taken in the order of the whole scan, and `a.Where(x => p)` filters them. A single answer also has its
own call: `CountAsync`, `AnyAsync`, `MinAsync`, `MaxAsync`, `SumAsync`, `AverageAsync`,
`CountDistinctAsync`, and `AggregateAsync<T, TAggregator, TState>` for [an aggregator of one's
own](#54-an-aggregator-of-ones-own). The file statistics answer a count, a minimum and a maximum
before any read, and the sum and the mean of an integer or a decimal column when they carry a sum
(this library's writer records none, but another writer may), and the `ValueTask` is then already
complete (see [answers without rows](12-index-reads.md#4-answers-without-rows)). A float column's sum
and mean are always computed, never read from the statistics, because the writer summed in an order of
its own, and an answer taken from there would change with the split of the data
([sums](#51-sums-exact-and-the-same-bits-whatever-the-cut)).

### 8.1 The most frequent values

`scan.MostFrequentAsync(r => r.Url, 10)` gives the ten values a column holds most often, their rows counted
exactly, in a memory that does not grow with the values (`Scan/Scan.MostFrequent.cs`). The rows are read twice:

1. Each lane groups its rows by the value, in a table it cuts down to 16 384 groups whenever it holds twice as
   many: what the first group past those has is taken off every count, and the groups nothing is left of are
   forgotten (J. Misra and D. Gries, *Finding repeated elements*, 1982). What a count lost is known, and is no
   more than a 16 384th of the rows, over all the lanes.
2. The values whose count, with what it may have lost, reaches the last of those asked for are counted again, by
   an `In` the file's structures prune by.

The answer is the same at any degree, although what each lane forgets is not: a column of at most 16 384 values
is counted whole at the first read, and of any other, a value is given only when it has more rows than a
16 384th of them, which no lane can have forgotten. `MostLeftOut` says how many rows a value left out may have.
A column whose values are all rarer gives none, and a group by with an order and a `Take` gives its first ones,
in a memory that grows with the values. A null is no value.

For each group, the counts of the pairs and [`TakeBy`](#76-takeby) give the most frequent values:

```csharp
scan.GroupBy(r => (r.Tenant, r.Url)).Select(g => (g.Key.Tenant, g.Key.Url, g.Count())).As<Visits>()
    .OrderByDescending(v => v.Count).TakeBy(10, v => v.Tenant)
```

## 9. Execution

Execution is one pass over the blocks the filter keeps, each in the form it arrives in, never handing
a batch to the caller's code. Keys are numbered as they are met, with one state per group per
aggregate.

### 9.1 Keys, block by block

| key block | groups | lookups |
|---|---|---|
| constant | one range | one for the block |
| run-end | one range per run | one per run |
| dictionary | by code, through a table from code to group kept while blocks view the same values | one per distinct code met |
| sorted by the statistics, canonical | runs detected, or a group per row where a block starts with runs of four rows or fewer. The groups of a key of a word or less are in no index while the values come ascending: a value greater than the last key is the next group, and 1 024 values each greater than the one before are as many groups at once, their keys copied. A value out of order, a range's read after a later one's, is found by bisection, and past 64 new ones every group goes to the index | none while the values ascend, else one per run |
| canonical, an integer whose statistics bound it within 2¹⁶ values, or within four times the rows | the value minus the least one numbers its group, in pages of 4 096 numbers allocated as values meet them, in front of the index. The pages are carved from slabs of one, two, four, up to sixteen pages. A batch's rows are found 4 096 at a time in two passes, each row's page read with no branch on the keys, then the rows left (values met for the first time) in their order, a chunk of new values sending the next one through the lookup alone | one per distinct value met |
| canonical, any other | per row, a row equal to the previous one reusing its group. A fixed-width key is hashed in two passes, each row's home slot probed as its hash is computed, the rows left looked up in their order. The slots start on a cache line, so a line of slots is one line, and the low bits that a sample of the keys all leave zero are left out of the homes, so keys at a power-of-two stride lie in a row. A short text of 12 bytes at most is grouped as a 16-byte word, its canonical view, homed by rapidhash (a CRC's homes are linear, which no seed separates), until a longer value turns the lane's table into bytes for good, each group keeping its number. A key wider than a word (a decimal, a UUID, a short text's word) past 4 096 groups keeps its hash and its group in its slot, eight slots to a line, at most four tenths full, its key read from the groups' keys where the hash agrees, every slot of a batch read before every candidate's key. A text key is handled 256 rows at a time: their hashes, then every row's home slot, then every candidate's bytes, no row waiting on another, the rows left looked up in their order | one per row |
| a list, canonical | each element numbered by its view, from the previous row's element at the same place or a table of the batch's views, by its bytes the first time the batch meets it ([keys](#4-keys)); a row whose numbers are the previous row's reusing its group, the others hashed from their elements' hashes and looked up in a table of numbers | one per distinct element a batch meets, and one per row whose list differs from the previous row's |
| composite of two to eight parts, every part constant, run-end or sorted | each part grouped by its own index, and the ranges cut at every part's boundaries | one per range |
| composite of two to four fixed-width parts whose values and nulls fit 64 or 128 bits, none sorted, with a product of spans past 2¹⁶ | the parts' values themselves packed into one word, hashed into a table whose 4-byte slot holds the group's number and the hash's bits below the home's, so a new tuple finds its free slot without reading a word, in one cache line. A window of 256 rows reads its home slots first, then the words of the groups whose bits agree, and the parts are written to the result a chunk at a time | one per row |
| composite of two to eight parts, any other | each part grouped by its own index, as above, and the parts' numbers packed into one word of 64, 128 or 256 bits: a table indexed by the numbers while the product of their counts is under 2¹⁶, and past that a hashed table of group numbers, each next to a byte holding seven bits of the hash, read first | one per tuple met through the table, and past it, one per row whose tuple differs from the previous row's |
| composite of nine parts or more | the tuple encoded into bytes, one hash | one per row |

A function of a column ([value expressions](#3-value-expressions)) groups as the column does,
evaluated per code, per run or per value. An aggregate takes a batch's ranges in one call. When they
are shorter than its batch has words of selection (1 024 for 65 536 rows), an aggregate for which a
range costs more than its rows folds them row by row, so a key of short runs costs what a per-row key
costs, never more. A count, and a sum, a minimum or a maximum of a run-end or constant column, take
the ranges whatever their length.

### 9.2 Aggregates, block by block

| block | count, minimum, maximum, sum, mean |
|---|---|
| constant | the value weighted by the rows |
| run-end | per run, weighted by its length |
| dictionary | over the distinct codes the rows name, when their ranges are long enough to repay it |
| frame of reference, bit-packing, delta | a vectorized unpack, with the base applied once |
| alp, zstd, fsst | the decode, then the plain kernel |

A float sum takes its parts ([sums](#51-sums-exact-and-the-same-bits-whatever-the-cut)) in the same
kernels, weighted values included, since a part times a count is still a multiple of its unit, exact
within the bounds. A filtered aggregate takes the filter's mask, evaluated once per batch and per
distinct filter, as its selection. A chosen row keeps its position and the value it is chosen by ([a
chosen row](#53-a-chosen-row)).

Rows grouped one by one, every row selected and none null, fold in plain loops, and a count rides on
the pass of the first fixed-size aggregate that shares its record, so the record is reached once for
both. Past 16 MiB of records, an aggregate whose state is larger than 16 bytes (an exact float sum or
a variance) does not carry the count, because its pass, reaching each record first, would hold few
rows in flight behind each cache miss. The count then folds first, alone, its short pass bringing the
records into cache for the heavy one. An integer's minimum or maximum stores its choice as a select
while the groups have seen fewer than 32 rows each on average, when a new extreme is as likely as not,
and branches after that, when the branch predicts well. A text's minimum or maximum compares a chunk
of rows against their groups' values before it offers any. The rows of a dictionary of texts are read
by their codes: once four rows for each of its values and one for each group were read under it, the
values are ranked, and a row whose rank does not beat the best its group was offered is passed over
without its text read. Past 262 144 groups, whose best ranks would take more than 1 MiB, those rows
are read like any others. The values' bytes are kept in pages of 128 KiB and written into the result's
column as they lie, and the answers of a batch of groups are read under one view of the records.

### 9.3 Statistics and zone maps

A whole-scan aggregate the file statistics settle reads nothing ([one
row](#8-one-row-the-aggregates-of-the-whole-scan)). A block whose key, through its function, maps its
zone's bounds to one value is one group. When the filter keeps the block whole, its `Count`, its `Min`
and `Max` where the bounds are exact, and its null counts come from the zone map, and the block is not
decoded when no other aggregate needs it. A zone map holds no sum (see [layouts](02-format.md#6-layouts-layoutfbs)),
so a sum or a mean decodes. On a column sorted by time, `group r by r.At.Truncate(CalendarUnit.Day)`
with counts and extremes reads the zone maps plus the blocks that straddle midnight, and nothing else.
The same bounds give the finality used by [a group by that streams](#23-a-group-by-that-streams) and
the centre `c` used by [sums](#51-sums-exact-and-the-same-bits-whatever-the-cut).

Only a key with a function asks the zone maps for this, since a column's own zone holds a single key
only when it holds a single value, which its encoding already folds as one. A block settles when the
filter's zone maps prove it keeps the block whole, no key column holds a null or a NaN in it, and
every aggregate is a count of the rows, a minimum or a maximum. It is folded in row order, as a block
of as many rows holding each column's minimum and, on its last row, its maximum, so a sorted key still
streams and the groups come in the order they would have. A dataset's objects do not settle, because
their files still count the rows a deletion removed.

A pass may also take states rather than rows from its source. When every aggregate is a count of the
rows, a sum, a minimum, a maximum or a mean of a number column or of a variant's integer or double path,
a quantile or a distribution of one, or a distinct count of a column, none of them filtered, and every
key is a column, a function of one or a variant's path read strictly, the pass asks its source for
states, a row per group of keys with the rows it stands for and each measure's states and sketch; a lane
gives each row its group through the same keys and functions as rows, and each aggregate folds the row's
state into it, an exact sum merged, an extreme compared and a sketch merged, to the bits the rows would
give. A path's states carry the path's text as their name. A dataset gives states where its objects'
counts or its rollups answer the pass, a question on one column and the measures whose other keys an
object holds constant, where its columns' statistics over an object's blocks answer a block, and rows
everywhere else
([22-on-the-fly-and-synopses.md](22-on-the-fly-and-synopses.md#8-the-planner)).
`ScanOptions.UseSynopses` chooses them, true by default; `ScanOptions.AlignWindow` moves a range on the
key's first column out to the bounds of the objects its ends fall in, so that they answer whole, and
the scan reports the range applied.

### 9.4 Parallelism and the merge

At a degree above one the rows are cut into ranges that end where a chunk does, so no chunk is read
twice, with more ranges than lanes and the last ones shrinking down to a chunk. Each lane takes ranges
from a queue, one after the other, into the one partition it holds, so a lane on a slower core takes
fewer, and none waits on the others while ranges are left. A lane's partition is a table of the groups
it met, its key's index ([keys, block by block](#91-keys-block-by-block)) and its states in records
([memory](#95-memory)), as a single lane would hold them, and a key every lane meets is held by every
lane until the merge.

#### The merge

The lanes' groups are joined at the end, in one of two ways.

* **One table takes the others'.** When nothing went to disk and the lanes hold few groups together
  (65 536 at most, the tables but the largest holding no more than 32 MiB and half of what the query is
  sure of), the largest table takes the groups of the others, in series, and is the result. So do the
  lanes of a top, which hold the best groups each, and the tables whose states have no form on disk, a
  caller's own aggregator.
* **Packets.** Otherwise the groups are cut in packets, a key in one packet whichever lane met it, and the
  packets are merged side by side, each into a table of its own.

The lanes' tables stay where they are when their pass ends, and each packet takes its groups out of them, so
that nothing is copied before it is merged. A table can still be laid out in pages meanwhile, when someone
lacks room: the packets left then find their groups there, and one that was halfway through the tables begins
again. A lane that ran out of memory during the pass has laid groups out in the same packets already.

What a packet is follows from the key and from what the groups hold:

| the groups | a packet |
|---|---|
| of an integer key, close together over a span every lane numbers by value | a run of 65 536 values, whose table numbers them the same way, with neither hash nor probe |
| of several columns, one of which has at least 256 values a packet | the groups whose value of that column hashes there: each value is looked up in one packet only |
| any others | those whose key hashes there: the top bits of a hash seeded once per process, independently of the tables' own seeds |
| few, with many distinct values to count | a share of the values of every group, by the values' hash |

A key of hundreds of thousands of values or more goes to its packets as the rows come, on several lanes. Once a
table is about to outgrow a core's cache, past 32 768 groups, and its rows say the key has many more, it is
laid out in 128 packets and starts again empty: a row then costs what it does in a small table, where one
table of all the lane's groups misses the caches at every row, and once more as the packets read it. The lane
keeps a block of each packet open from one time to the next, eight pages in all. A group met again later has
one entry more, so this stops while more than half of the budget is taken, or when anyone waits for memory.

A pass that never lacked memory cuts as many packets as make about 32 768 groups or 8 MiB each, 512 at most,
and one whose lanes went to disk on the way goes on with the ones it began. A packet that outgrows its memory
is cut in sixteen again, by the next bits of the hash.

The pages of the packets stay in memory while there is room: the merge is the same whether they went to
disk or not. A lane merges one packet at a time, builds its rows a batch at a time, and has one batch
ready at once. The reader is one of the lanes: with nothing ready it merges the next packet itself, so
that a result read on one core is computed on one core. A result with no order or window over its groups
is delivered packet by packet, its window cut across them, the first batch leaving once the first packet
is merged. An order over every packet goes through [the sort in runs](#the-sort-in-runs).

The distinct values of a few groups may weigh more than any cut of the groups could divide, those of an
aggregation without a key above all. Each packet then counts its share of the values of every group and
forgets them, and a group's count is the sum of its shares. A lane whose rows nearly all bring a new
(group, value) pair, past 65 536 of them, stops looking them up: it lays them by part of the value's hash,
in 128 parts, and each is made distinct once, as its share is counted, in a table a private cache holds.
Pairs that turn out to come back often go to a table again.

An integer key whose statistics bound a span its rows will mostly meet is numbered by its value less the
least, on each lane once its first rows say so, when no filter leaves rows out, every state lies in the
groups' records, and the lanes' spans together hold at most two groups a row: no key is hashed nor
looked up, and the numbers no row met are left out as the table is read or laid out. Past that, a table a
lane is memory written and merged for nothing, and the lanes fold into the same ones: a table for each run of
65 536 values, or a 128th of the span, which one lane has at a time. A lane cuts its batch by run, folds each
part where nobody is, and comes back to the others. Every group is then held once, and nothing is left to
merge. So it is, over a table for each 128th of the span, where an aggregate keeps a state apart for each
group, a quantile or an approximate count, and the lanes would merge more than one of them for 32 rows. What the
lanes had put in tables of their own by then joins those by pages. A group by that
streams on a key the statistics bound to at most 4 096 groups holds each group's values in a set of its
own, a value found at the first read. A distinct count with no key holds its values alone, each in its
slot, homed by the top bits of its hash. A chosen row and a tie keep the earlier range's.

On a dataset, a range is an object, and an object holding two shares of the rows or more is cut where
a chunk of every column the pass reads starts, so no chunk is read by two ranges: the columns of a
dataset's object are chunked apart, and their chunks end together at its groups of rows ([a dataset's
objects](11-write-strategy.md#9-a-datasets-objects)). Under a filter on the sort key's first
components, an object counts for the rows of the granules its sparse index keeps, and is cut between
their chunks alone. The objects that are cut are opened side by side to learn
where their chunks end, and the ranges then find them already open.
An object's blocks settle as a file's do ([statistics and zone maps](#93-statistics-and-zone-maps)), but
that the dataset settles each object as it reads it: a block that holds a row a delete marked, which its
file's statistics still count, is read as rows, and so is every block under a filter that reads another
column than the key's first, or that the object's summaries do not prove true over its every row; a
settled block comes in the object's batches, at its place among the dataset's rows, as a block of its
zones' bounds. A count by day, with its extremes, over an object of ten days and a million rows, five of
them deleted far apart, decodes 14 blocks, the five a delete marked and the nine a midnight cuts, where a
read without statistics decodes 123 (`DatasetSettlingTests`). A group by that streams runs as [in parallel, in
order](#25-in-parallel-in-order) describes, its ranges grouped side by side and followed in row order,
and a top-k on the key as [`Skip` and `Take`](#64-skip-and-take) describes. An integer key's groups are
numbered by value as over a file. The summaries of the version's roots bound its values over every
object, the roots being read before the pass the way its walk reads them first, and the rows of every
object, deleted ones counted, bound what the table may span. Over 1, 2 and 7
objects with rows deleted, before and after compaction, at one lane and at four, the answers are the
same bits.

### 9.5 Memory

A blocking group by holds, on each lane, a table of the groups the lane met: their keys, and their
states in records, each of the width the engine chooses for the sum
([sums](#51-sums-exact-and-the-same-bits-whatever-the-cut)). A group every lane meets is held by
every lane until the merge. Nothing is held per row read, and the output comes a batch at a time. A
streaming group by holds its open groups, in two tables that take turns: the groups a batch closes are
read from one while the other takes the rows to come. A top-k on the key holds one and a half times `k`
per lane, plus a batch ([`Skip` and `Take`](#64-skip-and-take)), and one on an aggregate holds every
group, like a blocking group by, unless the key is sorted. A projection holds its window, and a
`Distinct` the values it met.

A row of data touches one cache line of states, whatever its aggregates. A probe of a fixed-width key
reads its slot, a probe of a wider key past 4 096 groups reads its slot and the key of the group it
names, and a probe of a text reads its slot and its bytes. A UUID key with a count takes ≈ 39 bytes
per group at one lane on a million keys, where slots that held the key took ≈ 142. A group is
numbered by an `int`, and the tables double, so an open table holds at most 2²⁹ groups and a list
2³⁰, for a distinct count's pairs and values alike. Past that, a group by fails with a
`VortexUnsupportedException` that says so.

A lack of memory slows a query down, and does not fail it. One mechanism sees to it, for the queries, the
writers and the background jobs alike (`MemoryEngine`, in `src/Vorticity/Paging`): it alone knows who
holds what, who waits, and what goes to disk.

#### What goes to disk, and who decides

While there is room, everything stays in memory. The code that computes never writes anything to disk: it
declares what could go, and the engine has it go when someone lacks room.

A query, a writer or a job is a *work*, and what it holds is of three kinds:

| kind | what | when room is short |
|---|---|---|
| a state (`Workspace`) | a lane's table of groups, a set of distinct values, the rows of a sort | can be laid out in pages while its lane is not touching it |
| pages set aside (`Spool`) | a packet, a sorted run, rows that wait for their reader | written to disk as they are, and read back when they are wanted |
| a room (`Room`) | the segments a lane reads, the batch it decodes, the batch it hands over | cannot go: it is given back when the batch is done |

A page is the one size the memory is lent in: a 256th of the budget, between 64 KiB and 1 MiB. A state
rents its blocks from its workspace, whose bytes are counted by the page as they are taken, never ahead,
and never from an estimate of what a step will need.

A lane touches its state within a *step*, a piece of synchronous code that waits for nothing, which the
compiler checks (`Step` is a `ref struct`). A block there is no room for ends the step before anything
changed. The lane then waits, its state at rest, and goes on from the row it had reached. So whoever
waits for memory holds none that another could not have, and a lane that computes always gets to the end
of its step.

When a request finds no room, the engine looks for the least that makes some, in this order:

1. what is left over of the pages of states at rest, and the batches made ready ahead of a reader, which
   are made again when their turn comes
2. pages already set aside, the youngest works' first
3. a state at rest, laid out in pages: the largest of a younger work's, then of the one that asks
4. nothing: a step or a write is under way, and the request waits for it to end

Whoever asked carries the answer out, on its own flow: there is no thread, no timer and no delay in the
engine, which wakes when a request comes and when a step, a write or a work ends. The oldest work is
served first: it is the closest to its end, and gives everything back there.

The half of the budget that no work is sure of goes to the oldest first too. The oldest may take all of it,
the next one half of it, the one after a quarter. A younger work that would go past its part waits while a
lane of another computes, and its cores go to the older ones. Sixteen group bys that all grew at once would
each go to disk just before the end; in turn, none does. A work that has read its last row waits for
nobody: it only has its groups to join, and gives everything back soon.

It always gets on. A step waits for nothing, so it ends. A write waits for the disk alone. Laying a state
out needs a page to begin with, and one is kept free for that. Everything else is at rest, and whoever
needs the room can lay it out. Each work is sure of an equal part of half the budget. What cannot go, the
rooms of every lane, keeps to the other half together, and to all but a few pages when nobody else has
anything to give back.

A batch whose groups are all new may take more than the budget has. It is folded in parts then, each as
large as the room allows, and a decoded batch is cut to a quarter of the budget for all the lanes. What
is left to fail is one thing that nothing cuts, a value or a block of a file larger than the memory: the
query then fails with a `VortexMemoryException` that says how many bytes it takes, with everything it
held given back. An aggregator of the caller's own, whose states no byte holds, has no form on disk
either, and fails the same way when its states alone pass the budget.

A reader that stops between two batches keeps the batch it has in hand and nothing else: its query's
states and pages are the first to go, and it reads the same rows when it comes back.

The pages of a work go to one file, in `VortexSessionOptions.ScratchDirectory`, or the system's temporary
directory but never a `tmpfs`, made at the first page written and gone with the work. A host's
`VortexSessionOptions.ScratchBudget` bounds what all of them hold on disk; without one, the process keeps
a tenth of the free space. The pages of a session that seals its files are sealed, under a key drawn for
the file and held in memory alone.

#### The lanes

A budget has room for so many lanes. A pass takes one lane for eight pages of half its budget, and never
more than the session's degree. Over a source that copies what it reads (a store, or positional reads), a
lane reads splits ahead of its decode: its share of sixteen for the pass, two at least. Over an object
store, a round trip a read, the pass reads ahead together as many splits as hold 16 MiB, a link's
bandwidth times its latency with a margin, between sixteen and sixty-four: splits of 120 KB keep
sixty-four reads in flight, where sixteen left a store 5 ms away to bound a scan of rows by its latency.
What is read ahead keeps to a quarter of the budget, and a lane that finds no room for a split ahead reads
it in its turn. A mapping reads in place, its reads being views of it.

A lane that waits, for memory or for its reader, gives its core back meanwhile
([threads](../guide/threads.md)). A pass, a merge or a sort that began on fewer lanes than it may use takes
one more as another query gives it back, while it has work left to share and room in memory for one more.

#### The budgets

A query's memory is taken under a budget: the process's by default, or a `QueryMemoryBudget` the host
creates and gives to the sessions that share it, whose ceiling bounds their queries together, 4 MiB at
least. The budgets make a tree, the process's at its top: a request needs room under each, whatever the
sum of the ceilings the host sets, and only the works under the ceiling that lacks room make some. The
background jobs take theirs under `JobMemoryBudget`, half of the process's limit by default
([the memory of a job](15-compaction.md#the-memory-of-a-job)).

The process's ceiling is its limit, minus the rest of the process. The limit is the managed heap's,
`GC.GetGCMemoryInfo().TotalAvailableMemoryBytes`, minus an eighth for the garbage collector, and in a
container seven eighths of the container's when that is less, read again as the process runs. A limit the
host sets, `VortexMemory.SetLimit` or the `VORTICITY_MEMORY_LIMIT` variable, is taken as a container's of
that size would be. The rest is what the heap holds beyond the works' blocks and those the pools keep, the
free space between the arrays of the pinned heap, what was let go and not collected yet, and what the
container uses beside that heap, or the machine outside a container. A limit of 4 GB is not 4 GB for the
queries.

The rest is read whole from a full collection once it is done, and carried from there by two counts
(`ProcessHeap`): the bytes the library allocated in the heap since the process started, and those it let
go of to the collector. A block lent, given back and lent again moves neither, the heap holding it all the
while. What the library takes for a computation of a few lines, a decoder's or an encoder's scratch, is
under no budget, and lowers the process's ceiling while it is out.

What the pools keep is room: their blocks serve the next request where their sizes fit, and go to the heap
before a new block is allocated where they do not. When garbage stands between a request and the ceiling,
one collection takes it first. It does not compact: a collection that compacts took 30 ms where one that
only frees takes 3, and is asked only before what the collector holds committed may come within a sixteenth
of its own limit. Before it, the memory kept outside the pools is given up in a fixed order: the arenas and
contexts kept for the next scan, the segments a cache keeps, the objects a dataset keeps open, then its
pages.

In a container, the rest of the process is measured: what the container uses, less the file pages the
kernel reclaims first, past the memory the collector holds committed for the heap, read again every second
with the container's limit. Outside a container, the machine is read the same way (`MachineMemory`): what
it has left, whoever took the rest, is the most the process may still take. The other programs of the
machine then lower the ceiling as they grow, and the works wait or go to disk rather than send the machine
to its swap. A ceiling that falls under what is held grants nothing until enough came back.

#### The sort in runs

An order over the groups of several packets, or over the rows of a result's scan (`OrderBy`), goes through
one sort (`ExternalSort`). The rows (the order's results, the key's components that break ties, then the
result's columns) gather in memory while there is room, and are sorted there when they all fit. When the
engine asks for their room, those gathered so far are sorted and set aside in pages, a run, and the runs
are merged back a chunk of each at a time, the first run's rows first among equals. Each column ranks
across two runs as within one, with nulls last and NaN after +∞. Runs too many for a chunk each within the
memory are merged by levels first.

The operators on groups run over the packets in the order they are written. Each packet applies the filters
that come first to its own groups. What follows sees the rows of every packet, one batch at a time: a
window counts them across the batches, a filter reads the results it names from columns of the rows, and
each order after the first sorts what the one before it left. The columns of rows the groups chose, a first
or a last row, are read from the source once for every packet, in the order of their places.

The first groups of an order are kept alone as the rows come, a few of them. They go to disk like any
others when they must: a group dropped meanwhile had as many better ones as the query takes, which are in
the pages.

## 10. Plan and metrics

`ExplainAsync` on an aggregation returns the scan's `ScanPlan` with `Grouping`, a `GroupPlan`, which
is null without a group by. It states what costs, so the shape of LINQ does not hide it, from the
query and the statistics alone:

| member | says |
|---|---|
| `Keys` | per component, a `GroupKeyPlan`: its column, whether the statistics say it is sorted, and the values they bound an integer column to, which a table of its groups indexes directly |
| `Streaming`, `NotStreaming` | the component the groups stream on, or why none does ([a group by that streams](#23-a-group-by-that-streams)) |
| `Aggregates` | the aggregates the pass computes, once the selection's duplicates are merged |
| `RowFilter` | the conjuncts of a `Where` on keys moved to the rows ([groups kept](#62-groups-kept-where)) |
| `Order`, `Kept` | `GroupOrdering.None`, `Streamed` on the key the groups close in, `Top` with the groups a heap keeps for a window, or a `Sort` of every group |
| `ChosenRows` | the columns of chosen rows the result reads |
| `Degree` | the most lanes the pass may run on |
| `MostGroups` | the most groups the statistics allow, when they bound every component |

A key's form is only known once its block is read, so the plan says what is possible and the
metrics say what happened. Once the result is read, its `ScanMetrics` carry `Grouping`, a
`GroupMetrics` with:

* `Groups`, the groups the pass found before any operator on them, and `PeakGroups`, the most held at
  once, which a streaming group by keeps small, and which a result merged packet by packet limits to the
  packets being merged
* `PeakBytes`, the most it held of its memory budget, and `Lanes`
* `MergeParts`, the packets the lanes' groups were merged in, none when one table took the others'
  ([the merge](#the-merge))
* `SpilledBytes`, the bytes of the pages written to disk, zero while the budget has room
* the key blocks by how they were grouped: `KeyBlocksByRange` (constant, run-end), `KeyBlocksByCode`
  and `KeyBlocksHashed`
* `TimeToFirstBatch`, the time from the first `MoveNextAsync` to the first batch

Both are properties outside the records' constructors. None of this goes through the scan's own
counters, which every batch touches.

## 11. Errors, cancellation, disposal

| when | what |
|---|---|
| compile time | the table in [the shape](#1-the-shape), and VX1009, VX1010, VX1011 |
| the operator runs, and the lambda with it | a key component that is not a symbol (`ArgumentException`), a key or input type that does not group or aggregate (`VortexSchemaException`), a result that is not one or a chosen row's column used as an input (`InvalidOperationException`), an order on a result that has none (`ArgumentException`), a function's argument out of range (`ArgumentOutOfRangeException`), `As` or `AggregateAsync<TResult>` on a record that does not match (`VortexSchemaException`) |
| enumeration | a sum past its type (`OverflowException`), a query over its memory budget (`VortexMemoryException`), and the file's own errors (see [exceptions](14-public-api.md#7-options-plans-reports-diagnostics-exceptions)) |

Cancellation is checked at every batch boundary, and, in the work a blocking operator does after its
input (a merge, a sort, a top-k), at every part of it, since that may be long over millions of groups.
A query left early, by `break`, a `Take` or a cancellation, is disposed as [stopping
early](#24-stopping-early) describes.

## 12. Not in it, on purpose

| left out | why |
|---|---|
| a `(g, r)` lambda, `g.Average(r.Celsius)` | it puts the row's probe next to the group, so a column that is neither key nor aggregated would compile and fail when it runs |
| tuples of values as results, `await foreach (var (city, n) in …)` | an overload per arity, eight of them in three places, a cap at eight, and names the compiler drops (CS8123). A record names the values, reads them as batches by default, and has no cap |
| a lambda over values, `Select(g => new CityHour(g.Key.Hour, g.Count()))` | it needs a conversion from `Sym<T>` to `T`, which would let `Math.Abs(r.Celsius) > 1` compile in a filter. `As<CityHour>()` gives the record |
| expression trees, `IQueryable` | rule 3 of [14-public-api.md](14-public-api.md) |
| arithmetic on results, `g.Sum(…) / g.Count()` | C# computes with results after the sink. Filtering or ordering by a ratio is LINQ to objects over the delivered groups, or a query over the result's scan |
| joins, `let`, a query over a group's rows | one table, no binding per row |
| a synchronous twin, `ToList()` | async only where there is I/O, and no synchronous twin of an asynchronous call (see [the founding constraints](03-architecture.md#1-founding-constraints)) |
| an implicit order of groups | it used to change with the writer's encodings, so an order is asked for ([order](#63-order-orderby-thenby)). Without one, the order is not defined: that of the largest lane's groups, then the others' as they merged in, or packet by packet, in whatever order the packets are ready. The repository's tests run with an internal switch that shuffles it, the same way for a process, so no test relies on it |
| the same bits for a custom aggregator whose merge is not associative | every native aggregate gives the same bits whatever the order its states merge in and whatever went to disk ([how it is tested](#13-how-it-is-tested)). A merge that is not associative depends on that order, as it already depends on the order of the merges at more than one lane |
| a switch to plain float sums | the reproducible sum costs nothing measurable on a pass over runs or a sorted key, a fifth more on a group by keyed row by row, and a third more at a million groups, whose 32 bytes per group leave the cache. It is more accurate, and a second semantics would be a second test matrix |
| grouping sets | later, as operators of the same pipeline; the first is a `ROLLUP` along a list ([5.11](#511-prefixes-of-a-list)) |
| parts of an exact distinct count | its states are the values themselves, as many as the rows at worst; an approximate distinct count takes parts ([5.8](#58-parts-of-a-question-merged)) |

## 13. How it is tested

| promise | gate |
|---|---|
| the two syntaxes build one plan | the guide's queries, written both ways, compared plan for plan |
| the compile-time boundary of [the shape](#1-the-shape) | `tests/MustNotCompile`, with exactly the expected diagnostics |
| every answer is right | each key form of [keys, block by block](#91-keys-block-by-block) × each [aggregate](#5-aggregates) × degree 1 and the machine's, against LINQ to objects over `ToRecordsAsync`, on the conformance corpus and the type matrix |
| answers do not depend on the degree or the split | every answer except the order-bound ones, float sums included, is the same bits at degrees 1 to the machine's, over a file written in two row orders, and over a dataset split into 1, 2 and 7 objects, before and after compaction, and under budgets ten times too small |
| a query ends whatever memory it has | `NeverRefusedTests`, `ScarceMemoryTests`, `GroupSpillTests`: every key form, aggregate and order, exact, under a half and a tenth of what it holds granted everything, and under 4 MiB |
| a refusal costs nothing but time | `InjectedRefusalTests`: requests refused at random, in the middle of batches, merges and sorts, and the answers of the query that was refused none |
| a budget is never passed | the peak each of those tests reads, at most the ceiling; nothing held and no file left at the end |
| queries that share a budget all end | `MemoryWallTests`, `SharedBudgetTests`: many queries at once under one budget, readers that stopped among them, queries inside queries, and jobs beside them |
| the memory does not grow with the rows | ten times the rows, and the same peak |
| the engine decides right | `MemoryEngineTests`, `RoomTests`, `SpoolTests`: who is served, who goes to disk and who waits, state by state, and thousands of steps drawn at random |
| the round trips stay where they are | the requests and the dependent steps of a group by over a source with latency, as ratchets in `GroupRoundTripTests` |
| a `Where` on keys prunes like a filter | `LiveBlocks` equals that of the equivalent `Where` on rows |
| the first batch only waits for the first split | the time to first batch of a scan, a projection, a `Distinct` and a group by that streams, on two files sixteen times apart in size, locally and over the HTTP source with latency (`tests/Vorticity.Tests/IO/HttpRangeSegmentSource.cs`) |
| memory is the window plus the open state | `LiveMemoryTests`: a streaming group by's peak stays flat as its groups grow a hundredfold, and a high-cardinality group by's follows its groups, not the degree times its groups. `KeyTopTests`: a top-k on the key holds its groups within the degree times one and a half `k` plus a batch, at degrees 1 and 4, and on an integer's extreme the same at 1, 4 and 14, ties ranked by the key as LINQ ranks them. `ClosedTopTests`: a top-k on any aggregate of a sorted key is LINQ's at degrees 1, 4 and 14, holds its groups within a bound of `k`, and answers under a budget that every group exceeds |
| a `Take` reads what it uses | `Requests` and `BlocksDecoded` of a `Take(n)` bounded by the splits that hold `n` results and the window |
| nothing is allocated per batch, nor per group as batches | `ScanAllocationTests` extended to the result stream, `As` and the projection |
| a short range costs its rows | a complexity probe whose time per row stays flat as runs shorten |
| the operator is no slower than the hand-written loop | the throughput gate, a group by per key form, with the hand-written loops of [encoded-forms.md](../guide/encoded-forms.md) as the floor |
| a dictionary, run-end or settled key decodes no key block | `BlocksDecoded` counts only the inputs' blocks |
| the naming rule, and no I/O in a builder | `PublicSurfaceTests`: a member that returns an awaitable or a terminal stream ends in `Async`, and a builder does not, and a builder over a source that counts its reads reads nothing |

The figures this document quotes come from measurements made while it was written, on a 14-core
arm64 machine: a million groups delivered as rows with a string key in 41 ms and 46 MiB, and as
batches in 2 ms. For the indexed sum against a plain one, a count and a mean of a million rows grouped
by a run-end key took 12.3 ms against 13.5, by a dictionary key 4.0 against 3.2, and over a million
groups 46 against 34 ms and 103 against 77 MiB, with one bit pattern over every split of sixteen
million values where the plain sum gave seven, and the exact sum where the plain one was
1.7 × 10⁻¹⁴ off. A pass costs 4.4 ns per row for a fold over a column and 32 ns for a composite group
by, which is what the sum's overhead is set against. The query bench turns each one into a gate, and
`WorkCounterTests` holds the work of a group by, counted at one lane.

## 14. Migrating from 0.4

| 0.4 | now |
|---|---|
| `GroupBy(…).AggAsync(g => …)` | `GroupBy(…).Select(g => …)` |
| `await foreach (var (city, n) in ….AggAsync(g => (g.Key, g.Count())))`, a tuple per group | `….Select(g => (g.Key, g.Count())).As<CityCount>()`, read as batches or with `ToRecordsAsync()` |
| `var (min, max) = await scan.AggAsync(a => (…, …))` | `MinMax m = await scan.AggregateAsync<MinMax>(a => (…, …))` |
| `scan.AggAsync(a => e)` | `scan.AggregateAsync(a => e)` |
| `scan.Statistics`, `ScanStatistics`, `GroupStatistics` | `scan.Metrics`, `ScanMetrics`, `GroupMetrics` |
| at most eight values in a selection | as many as the record has members |
| `GroupBy(r => (r.City, r.Day))`, then `g.Key.Item1` | `g.Key.City` |
| `Avg`, `AvgAsync` | `Average`, `AverageAsync` |
| `OrderBy(r => r.Day, descending: true)` | `OrderByDescending(r => r.Day)` |
| groups in key order for a dictionary or sorted key | `orderby g.Key`, free on a key that streams |
| the groups at the end of the pass | as soon as they are final, on a key that streams |
| `Sum` of an `int` as an `int`, throwing past it | as a `long` |
| `Sum` of a `float` as a `float` | as a `double` |
| a float sum whose last bits depended on the degree | the same bits whatever the degree and the split, and closer to the exact sum |
| `g.Aggregate<double, Welford<double>, WelfordState>(r => r.Celsius)` | the same, or `g.Welford(x => x.Celsius)` through the aggregator's extension |

The other members renamed since are listed in [the public API design](14-public-api.md#renamed).
