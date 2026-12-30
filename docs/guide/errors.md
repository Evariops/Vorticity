# Errors

The exceptions this library throws, what each one means, and which ones are your fault.

```csharp
await Show("512 zero bytes", async () =>
{
    string broken = Demo.Path("broken.vortex");
    await System.IO.File.WriteAllBytesAsync(broken, new byte[512]);
    await using VortexFile opened = await VortexFile.OpenAsync(broken);
});

await Show("a record member the file has no column for", async () =>
    await file.Scan<Humidity>().CountAsync());

await Show("a key cursor over a column nothing orders", async () =>
{
    await using KeyCursor<double?> cursor = await file.Scan<Reading>().Keys(r => r.Celsius).OpenAsync();
});
```

```
512 zero bytes -> VortexFormatException: Malformed file: the EOF marker's magic is 0x00000000, expected 'VTXF'.
a record member the file has no column for -> VortexSchemaException: Member 'Percent' of Humidity has no column; the columns are 'Day', 'Celsius', 'City'.
a key cursor over a column nothing orders -> VortexUnsupportedException (Index, vorticity.sorted.runs.v1): Unsupported Vortex component: index 'vorticity.sorted.runs.v1'. 'Celsius' has no key source (SortedColumn: the file statistics say the column is not sorted; SortedRuns: the file carries no index directory; …). A cursor over an unindexed column would have to hold the column to sort it, which this library refuses. Write the file with IndexPolicy.SortedRuns for that column, …
```

`Show` runs the call and prints the exception's type and message. The sample runs sixteen cases this
way.

## The hierarchy

Every exception the library throws on purpose derives from `VortexException`:

| | means | whose fault |
|---|---|---|
| `VortexFormatException` | the bytes are not what they claim to be, or a limit says no | the file's, or yours for pointing at the wrong bytes. Never worth retrying |
| `VortexUnsupportedException` | the input is well formed but asks for something this build does not do | nobody's: it needs a newer library, another edition, or an index the file lacks |
| `VortexSchemaException` | a record, a builder, a column request or a literal does not fit the schema | yours, and the message says what to change |
| `VortexMemoryException` | a query needs more memory than the process can give it and nothing it holds can spill, or takes at once more than its `QueryMemoryBudget` grants, or more scratch than its `ScratchBudget` or the disk allows | the workload's: raise the budget, lower the degree, or narrow the query |

A `VortexMemoryException` names the operator, its groups and the bytes it asked for, and the rest of the process by part: what lives, what grew since the last full collection, the free space between the arrays of the pinned heap, which no collection gives back, what was let go and not yet collected, and what the container or the machine uses beside the heap. The query has already given back everything it held, scratch files included ([threads.md](threads.md) covers the budgets). Questions that share a budget too small for them all take turns rather than fail, the first to begin first: one that has no room to start, to group its next rows, to sort them or to read back what it spilled, writes what it can to the scratch, waits for the memory the others give back, and goes past the budget only when none of them would give any back, one at a time. A lack of memory then shows in how long they take. What still fails is a question the process could not hold by itself, and the few steps that need all their memory at once: the values of exact distinct counts merged in memory, and a window or a filter over groups that spilled. Read a result to its end, or dispose its enumerator, to give back what it holds. A writer whose policy requires an index that could not be built throws a plain `VortexException` naming the index and the reason, before the file is completed ([indexes.md](indexes.md)).

Everything else is plain .NET. An argument out of range is an `ArgumentException`, misuse is an
`InvalidOperationException` and a missing file is a `FileNotFoundException`.

`Vorticity.Dataset` adds five exceptions of its own, all derived from `VortexException`:

| | means |
|---|---|
| `ObjectStoreException` | the object store refused or failed a request ([object-store.md](object-store.md)) |
| `ObjectNotFoundException` | a key is not in the store, often because a handle outlived the retention window and should refresh |
| `TornCommitException` | a writer died mid-commit on a `FileObjectStore` over a file system that can neither rename exclusively nor link files, and `VortexDataset.RemoveTornCommitAsync` clears it ([dataset-maintenance.md](dataset-maintenance.md)) |
| `DatasetIntegrityException` | a safety check found that a change would lose rows, double them or break their order, so nothing was committed. Running the same change again will hit it again. One check is about time: a commit refuses objects whose first put began half the retention window ago or more, which vacuum may have deleted, and the rows commit once written again in less time ([dataset-maintenance.md](dataset-maintenance.md)). Another is about keys: on an encrypted dataset, a commit refuses objects begun before the dataset was rekeyed, and the rows written again go under the new key |
| `SourceOffsetConflictException` | a commit declared a source range that does not start where the dataset counts the source up to, so it would leave a gap or overlap a range another writer counted. Nothing was committed, `Recorded` names the offsets, and the handle reads the version that decided it: take up from there ([concurrent-writers.md](concurrent-writers.md)) |

## `VortexFormatException`

This is a file that does not parse: bad offsets, a truncation, a field out of range, nesting deeper
than a cap allows, or a block that would decode to more than `MaxDecompressedBytes`. It is half of
the library's promise about hostile input: a malformed file produces this exception or a
`VortexUnsupportedException`, never an out-of-bounds read, an unbounded allocation or a hang.
[limits.md](limits.md) lists the caps and shows a thousand damaged files producing nothing else.

A torn append raises it too, if you ask. By default an open falls back to the last whole version of
the file, and `VortexTornTailPolicy.Refuse` makes it throw instead. See
[append-and-repair.md](append-and-repair.md).

## `VortexUnsupportedException`

The file, or the request, needs a component this build does not implement. The exception names it
in two parts, which together tell you which edition introduced it:

```csharp
catch (VortexUnsupportedException e)
{
    Console.WriteLine($"{what} -> {e.GetType().Name} ({e.Kind}, {e.ComponentId}): {First(e.Message)}");
}
```

```
a uuid column written to an edition older than uuid -> VortexUnsupportedException (DType, vortex.uuid): Unsupported Vortex component: dtype 'vortex.uuid'. The write targets edition core2025.05.0, which does not contain it; it was introduced in core2026.08.3.
```

`Kind` is a `ComponentKind`: `Array` or `Layout` for an encoding, `DType` for a column type,
`Aggregate` for a zone-map statistic, `Compression` or `Encryption` for a segment scheme, `Index` for
an index kind or an index a request needs, and `Feature` for something the library does not offer on
this input, such as an append over a layout it cannot resume. `ComponentId` is the id as the file
spells it. `VortexEditions.IntroducedIn(kind, id)` answers the edition question in code, and
[editions.md](editions.md) explains how to write for older readers.

An unknown encoding does not stop a file from opening. The refusal comes from the first block that
needs it, so a scan that does not read that column still succeeds. [limits.md](limits.md) shows an
example.

## `VortexSchemaException`

The schema is a contract checked in one place, where a record or a builder meets a file, and the
message names the member, the column and both types:

```
a non-nullable member over a nullable column -> VortexSchemaException: Member 'Celsius' of RequiredCelsius is not nullable and its column 'Celsius' is (f64?); declare the member nullable.
a text literal against an integer column -> VortexSchemaException: Column 'Day' is a column of i32, which string does not map to: a string reads a utf8 column.
a column the file does not have, by name -> VortexSchemaException: The file has no column 'nope'; its schema is struct{Day: i32, Celsius: f64?, City: utf8}.
a nullable builder over a non-nullable column -> VortexSchemaException: Column 'Day' is i32, which is not nullable; ask for a builder of int instead of int?.
```

On the typed path most of these cannot even be written: a literal of the wrong type does not
compile, and a record binds once, at the first sink of a scan. On the tool path, where names and
literals are data, the check happens when `Where` is called or the column is requested, before
anything is read. [records.md](records.md#binding-a-record-to-a-file) explains how members find
their columns.

## The .NET ones

```
a filter that does not parse -> FormatException: The filter ends where a literal or a column after the operator was expected.
a missing file -> FileNotFoundException: Could not find file '…/no-such-file.vortex'.
a row index past the end -> ArgumentOutOfRangeException: The file has 1000000 rows. (Parameter 'rows')
a scan used twice -> InvalidOperationException: A scan is single-use: build another one for another sink.
an owned batch read after it is disposed -> ObjectDisposedException: This RecordBatch has been disposed; every span borrowed from it is invalid.
a session disposed while one of its files is open -> InvalidOperationException: The session still has '…/readings.vortex' open; dispose every file before the session.
```

| | when |
|---|---|
| `FormatException` | a filter string for the tool path (`VortexExpr.Parse`) does not parse |
| `FileNotFoundException`, `IOException` | there is no file at the path, or the operating system will not open it |
| `ArgumentOutOfRangeException` | a row index below zero or past the last row, or a negative option |
| `InvalidOperationException` | a scan run twice, `Rows` by range and by indices on one scan, a key cursor on a filtered scan, a session disposed before its files, an option set after `VortexSession.Create` returned |
| `ObjectDisposedException` | an owned batch used after `Dispose`, or a disposed file asked for something it no longer holds |
| `OperationCanceledException` | a token you passed was cancelled (see [cancel-work.md](cancel-work.md)) |

## Watch out

* A row range past the end is clamped, but a row index past the end throws.
  `Rows(new RowRange(0, rows + 10))` counts 1 000 000 rows on the demonstration file, without an
  exception.
* A disposed `VortexFile` still answers what its open captured and refuses the rest. `RowCount`,
  `Schema` and `Statistics` keep answering, while `Identity` and `SegmentMap` throw
  `ObjectDisposedException` because they read the tail buffer the file returned to the pool.
  `Scan<T>()` still builds a scan, which throws `ObjectDisposedException` at its first read. Treat a
  disposed file as gone.
* Each scan is single-use. Build a new one per question, since building one costs nothing worth
  caching.
* The analyzers VX1003 and VX1004 catch some of these at compile time (see
  [diagnostics.md](diagnostics.md)).

## Run it

```
dotnet run -c Release --project samples/Vorticity.Samples -- errors
```
