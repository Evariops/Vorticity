# Open a file

You can open a file from a path, from a mapping, through positional reads, or from bytes you already
hold. These differ in who holds the bytes. The open itself reads the same thing whichever you choose.

## From a path

```csharp
await using (VortexFile file = await VortexFile.OpenAsync(path))
{
    Console.WriteLine(file.Schema);
    Console.WriteLine($"{file.RowCount} rows, {file.Length} bytes, edition {file.Edition}");
    Console.WriteLine($"identity {file.Identity}, metadata keys [{string.Join(", ", file.Metadata.Keys)}]");
}
```

```
struct{Day: i32, Celsius: f64?, City: utf8}
1000000 rows, 1508316 bytes, edition Core20260800
identity 0fb569a5-6900-41ba-a069-ed5ca7110ead, metadata keys []
```

`VortexFile.OpenAsync(path)` opens the file in `VortexSession.Default`. It reads the end of the file,
and the first scan that reads data maps the file into memory, which every later read goes through.
An open that only asks for the schema, the statistics, or a count they answer maps nothing and costs
about a fifth less. This is the call to use unless you have a reason not to.

Before any scan, the file tells you:

| member | what it is |
|---|---|
| `Schema` | the columns and their types, a `VortexSchema` you can index, enumerate and print |
| `RowCount`, `Length` | the number of rows, and the bytes on disk |
| `Edition` | the oldest edition whose readers can open this file, worked out from the components it declares ([editions.md](editions.md)) |
| `Identity` | a `Guid` drawn by every write and every append of this library, `Guid.Empty` for a file another writer produced |
| `Metadata` | the user metadata by key, where `ReadAsync(key)` returns a copy of a value |
| `Statistics` | per column, the null count, the order flags, and the bounds of a numeric column ([statistics-and-pruning.md](statistics-and-pruning.md)) |
| `TornTail` | not null when the file was opened at its version before a torn append ([append-and-repair.md](append-and-repair.md)) |

The identity is stored as metadata of the library's own, which `Metadata.Keys` leaves out. The keys
it lists are the ones the writer received through `VortexWriteOptions.Metadata`.

## In a session, from a source

```csharp
await using VortexSession session = VortexSession.Create(options => options.MaxConcurrentReads = 8);
byte[] bytes = await System.IO.File.ReadAllBytesAsync(path);

await TimeAsync("a path", await session.OpenAsync(path));
await TimeAsync("a mapped source", await session.OpenAsync(new MemoryMappedSegmentSource(path)));
await TimeAsync("positional reads", await session.OpenAsync(new FileSegmentSource(path)));
await TimeAsync("bytes in memory", await session.OpenAsync(new MemorySegmentSource(bytes)));
```

`TimeAsync` scans the whole file three times and prints the best time:

```
a path            a full scan in 2.2 ms
a mapped source   a full scan in 2.3 ms
positional reads  a full scan in 2.2 ms
bytes in memory   a full scan in 2.2 ms
```

A session owns the memory pool, the segment cache, the limit on reads in flight and the degree of
parallelism of every file opened through it ([threads.md](threads.md)). `OpenAsync(path)` on a
session reads a path the same way the static call does. `OpenAsync(ISegmentSource)` accepts any
source, and the file then owns it: disposing the file disposes the source. `Vorticity.IO` provides
three sources:

| source | reads through | use it when |
|---|---|---|
| `MemoryMappedSegmentSource` | pointers into one mapping of the whole file, made at open | you want the file mapped before its first scan (a path gives you the same once a scan reads data) |
| `FileSegmentSource` | positional `RandomAccess` reads on one handle | the file is too large to map, or the host forbids mappings |
| `MemorySegmentSource` | views into bytes you hold, or into one aligned copy of them | the file came over the network, out of a cache, or from a test |

A `MemorySegmentSource` keeps its bytes on a 64-byte boundary, the widest alignment a segment can
declare, so every read is a view a decoder can use as it is. Bytes that already sit on such a
boundary are read where they lie. Bytes that do not, which is the usual case for a `byte[]`, are
copied once into memory the source owns, when the source is created. To avoid that copy, read the
file into memory that starts on such a boundary, a slice of a pinned array at its first 64-byte
aligned byte, say.

For a file on an object store, implement `ISegmentSource` for your service: a length and two read
methods ([object-store.md](object-store.md)). The demonstration file fits in the page cache, so the
four sources scan it within a millisecond of each other. The choice is about who holds the bytes,
not about speed on a warm disk.

## What an open reads

The sample wraps a `FileSegmentSource` in `CountingSource`, a thirty-line `ISegmentSource` at the end
of the sample that counts what it is asked for and forwards every call:

```csharp
CountingSource counting = new CountingSource(new FileSegmentSource(path));
await using (VortexFile file = await session.OpenAsync(counting))
{
    Console.WriteLine($"the open: {counting.Requests} request, {counting.Bytes} bytes");
    long rows = await file.Scan<Reading>().CountAsync();
    double? hottest = await file.Scan<Reading>().MaxAsync(r => r.Celsius);
    Console.WriteLine($"CountAsync {rows}, MaxAsync {hottest}: still {counting.Requests} request");
```

```
the open: 1 request, 65564 bytes
CountAsync 1000000, MaxAsync 49.9: still 1 request
```

The open makes one read of the last 64 KiB, starting at the 64-byte boundary just before them so that
the segments inside keep their alignment, which here adds 28 bytes. That read covers the postscript,
and through it the schema, the layout, the footer and the file statistics. When one of them starts
before that window, a second read fetches the whole gap. Metadata values are read on demand, from
the bytes the open already holds when they lie there. Neither the row count nor `MaxAsync` on a
column the statistics cover asks for anything more.

`VortexOpenOptions` shapes the open:

```csharp
CountingSource told = new CountingSource(new FileSegmentSource(path));
VortexOpenOptions wide = new VortexOpenOptions { Length = bytes.Length, InitialReadBytes = 256 * 1024 };
await using (VortexFile file = await session.OpenAsync(told, wide))
```

```
InitialReadBytes 256 KiB: 1 request, 262172 bytes
```

| option | default | what it changes |
|---|---|---|
| `InitialReadBytes` | 65 536 | the size of the tail read. Raise it for a file with a large footer so the open stays one request, or to fetch a small file whole from a remote source |
| `Length` | probed | skips asking the source for its length |
| `Schema` | the file's | a schema for a file written without one, or to skip reading the embedded one |
| `TornTail` | `ReadPrevious` | `Refuse` throws on a torn tail instead of opening the version before it |
| `VerifyStatistics`, `MaxDecompressedBytes` | off, 256 MiB | how far the open trusts the bytes ([limits.md](limits.md)) |
| `IndexFragments` | none | indexes built for this file elsewhere ([indexes.md](indexes.md)) |

## What a scan then reads

```csharp
await using VortexSession cached = VortexSession.Create(options => options.SegmentCache = new SegmentCache(64L * 1024 * 1024));
```

```
a full scan: the plan names 45 segments, 1465556 bytes; the source served 45 requests, 1465556 bytes
with a segment cache, scan 1: the source served 45 requests, 1465556 bytes; 0 cache hits
with a segment cache, scan 2: the source served 0 requests, 0 bytes; 45 cache hits
```

The plan of a full scan names 45 segments, 1.47 MB of the file's 1.51 MB, and the source serves
exactly that. The file's data lies in 51 segments, and the six that fall inside the window the open
read are served from it. A file shorter than that window is read entirely by its open. A scan reads
each segment once, and a segment that spans several batches is shared by them rather than read
again. A `SegmentCache` works across scans: the first scan of the session reads the 45 segments and
finds none in the cache, and a second scan of the same file reads nothing because all 45 come from
the cache. A session given none shares the process's, `SegmentCache.Shared`, which has no budget of
its own: it keeps what the work leaves, and gives back what it holds above a floor when the work needs
the room or no scan read it of late. Give the session one to bound what it keeps, or one of 0 bytes to
keep nothing. When every read is a request to a remote service, the cache is what spares a question
asked again its round trips.

What a repeated question on a text spends next is the decompression. With `KeepDecompressedText` on the
session, the same cache keeps the texts zstd compressed as they come out of it, from the second time one
is read, for a mapped file as well: over 20 million rows, on one core, a count of the URLs that contain a
word goes from 358 ms to 113. The cache then holds several times the bytes these texts take in the file.

## Watch out

* A source handed to `OpenAsync` belongs to the file. Keep the bytes of a `MemorySegmentSource`
  alive until the file is disposed.
* `session.OpenAsync(path)` may be blocked on, `GetAwaiter().GetResult()`, by a caller that cannot
  await, such as a console's entry. The value tasks the library returns elsewhere, a scan's
  enumerators or a store's reads, keep their frames for the process: they are awaited once, as a
  `ValueTask` asks, and blocking on one before it ends throws `InvalidOperationException`. A caller
  that must block on one takes `AsTask()` first.
* Dispose the files before the session. Disposing a session while one of its files is open throws
  `InvalidOperationException`, naming the file.
* Two files opened over the same path are two independent readers. Opened from a path in the same
  session, they share one mapping, which the session keeps after both are closed for the next open
  of that file (`MappedFileCacheCount`). An open file is immutable and safe to scan from several
  threads at once.
* A file deleted after it was closed keeps its disk space for as long as its session keeps it
  mapped, which is up to 64 files by default. A process that deletes the files it has read should
  call `ReleaseMappedFiles()` on their session (`VortexSession.Default` for files opened with
  `VortexFile.OpenAsync(path)`), or create its session with `MappedFileCacheCount = 0`.
* On macOS, a positional read of a local file waits on a thread of the pool: the system serves no
  read without waiting, where Linux serves what its page cache holds on the caller's thread. What a
  scan reads before its file is mapped, the tail and the structures its plan reads before it
  decides, pays that hop, and so does every read of a session created with `MapFiles = false`. On
  the benchmark machine, a filtered scan of 1 % of the rows took 13 % longer for it, and a rewrite
  of a column of many distinct values 20 % longer. Up to version 0.15, those reads were made on the
  caller's thread.
* A mapped file must not be truncated during a scan. On Linux and macOS, if another process cuts a
  file short while a scan reads it through its mapping, the access to the missing pages faults and
  kills the process. A writer of this library cannot do that while the file is open. A service that
  reads files other processes may truncate should create its session with `MapFiles = false`: every
  read is then positional, and a truncated file throws `VortexFormatException` instead.

The figures come from one run of the sample on the demonstration file of a million rows.

## Run it

```
dotnet run -c Release --project samples/Vorticity.Samples -- open-a-file
```
