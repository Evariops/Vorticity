# The bench, in one page

Every command below is run from the repository root. `PROJ` stands for
`--project bench/Vorticity.Benchmarks`. Always add `-c Release`, because a Debug benchmark measures
the JIT's unoptimized output and is worth nothing. If you forget it, every mode refuses with exit 2
rather than printing a table.

```
dotnet run -c Release PROJ -- <arguments>
```

The bench publishes speedups and gates on ratios. Every table of the benchmark page, and `--report`
and BenchmarkDotNet on the console, give the other side's time over the measured side's (the
reference's over ours, a kernel's baseline's over its own), so above 1.00x the measured side took
less. The gates and `ab.sh` hold and print the inverse, the measured side's time or bytes over the
side it is compared with (ours over the reference's, the later build's over the earlier one's), so
under 1.00 the measured side took less, and a ceiling bounds it from above.

Every timed read reads the values it is given, on both sides. Our scenarios, gates and classes hand
each batch to `Consume` (`bench/Vorticity.Benchmarks.Scenarios/Consume.cs`), and the reference's
harness hands each array to `consume` (`tools/vxbench-rs/src/lib.rs`). Both read the same bytes: a
string's view and the bytes it names, a list's offsets and sizes and the elements its rows name, a
dictionary's code and value for each row, and every other column's values and validity. A scan that
only counted rows would time a reader whose values nobody reads: a column stored plain would be a
mapping whose pages are never touched, or a copy, and a decoded column would be written and never
read again. The runner and `vxbench` print the sum as `read_sum=`, and on a file both readers deliver
alike, such as a primitive column, a struct of them or a plain string column, the two sums are equal.
A count stays a count (`CountAsync`, the count axis), a write reads through its writer, and an
aggregation reads its input and every group it returns, or, against DuckDB, the columns DuckDB's
outer query sums (`GroupScenarios.Checksum`).

Every figure it publishes is on one page, [docs/guide/benchmarks.md](../docs/guide/benchmarks.md).
With `--out docs/guide/benchmarks.md`, the report, `--ratio-check`, `--throughput --take`,
`--throughput --write`, `--tradeoffs`, `--tradeoffs --advise` and a BenchmarkDotNet run each write
their own sections of it, dated and signed with the machine and the commit, and leave the others
alone. A run narrowed to some axes, files or columns writes nothing, and a BenchmarkDotNet run writes
the classes it ran. The head of the page lists the command behind each section. On an x64 machine
the same runs take `--out docs/guide/benchmarks-x64.md`, which holds the same sections measured
there. Publish the Native AOT runner first, since the report times the one it finds.

## The loop: what you changed, what you run

| you changed | you run | it costs | what it answers |
|---|---|---|---|
| a kernel | `-- fastlanes` (its class) | 1–8 s | whether the kernel moved, against the ported arm on the same clock |
| anything, and you want a direction | no argument at all | 1 min | the four default classes, 17 benchmarks, fast profile |
| a number about to be written down | `-- --full fastlanes` | 1–4 min | the reference profile, on the one class concerned |
| a read path | `-- --ratio-check [axis…]` | 56 s, or 5 s for one axis | the twenty-four axes against Rust, interleaved, each held to a ceiling |
| whether your change moved anything | `bench/compare.sh --record before <filter>`, then `--record after`, then `bench/compare.sh before after` | 2x the class | Mann-Whitney per case: Faster, Same or Slower |
| a decoder | `-- --throughput <family>` | ~30 s | ns per value per encoding at a million rows, against Rust. It reports and never gates, since a run of one file reads +32 % on our side, the JIT not being finished with it |
| the writer, or a decoder | `-- --throughput --check` | 54 s | the same, as a gate over the whole per-encoding corpus |
| a selective decode (`DecodeSelected`) | `-- --throughput --take --check` | 90 s | 64 rows spread over each file of the corpus, against Rust |
| a lane, or the degree of parallelism | `-- LanesBench` (`--full` walks 1, 2, 4, 8) | 15 s | ours at n lanes against the reference on a Tokio runtime of n workers, with threads pinned on both sides |
| the compressor's decision | `-- CompressorBench` | 12 s | `Choose` and one arm per candidate, and `--full` adds the utf8 and f64 columns |
| an index's pruner, or an `IN` of many values | `-- --explore BloomPruneBenchmarks --case Blocks=4096`, `-- --explore BloomProbeBenchmarks`, `-- --explore KeyIndexPruneBenchmarks` | 3 min, 40 s, 2 min | the Bloom filters' pruning alone, at 1 to 131 072 values and rates of 1 % and 0.01 %, asking while the filters pay (`rule`) or every one (`always`), the setup printing the blocks left live, and `Unpruned`, the scan of the whole file with the indexes off, which is what never asking costs. Then a probe and a key's hash, the two prices the rule weighs against a scanned row. Then a sorted run's pruning at 1 to 65 536 values, where the last case is the steady state of a dataset whose objects share the filter |
| sealing, or its frame size | `-- --explore SealedScan`, `-- --explore SealedScratch` | 80 s, 20 s | a sealed file's scan, filter, open and point read against the plain file mapped and read positionally, at frames of 4 KiB to 1 MiB; and a spill's scratch written and read back, sealed and plain |
| the writer, per encoding | `-- --throughput --write --check` | ~2 min | each file read back out to a discarding sink on both sides, against Rust, both writers given the rows as our reader delivers them, and the page prints each writer's bytes next to its time. It is a gate. Three files are noisier than the ×1.15 margin (`onpair`, `sparse`, `constant`), so run again before believing a red. Only `parquet_variant` produces no ratio, because the reference refuses to write it |
| a Parquet read or write | `-- --format-cost [--file <x.parquet>]` | 1 to 4 min | the report's actions on the same rows as Parquet and as Vortex, through the same scan, on one thread and on all of them, or at the degrees `--degrees` lists, with `--actions` to narrow them: time, ratio and allocations. `--vortex <x.vortex>` keeps the Vortex rewrite of a given file there and reads it again rather than writing it at every run, and `--batch-rows N` caps a scan's batches. `--zstd-level N` and `--column-chunk-bytes N` set the Vortex writes' zstd level and every column's chunk target, the rewrite of a given file included, and the action `take:N` takes N rows spread over the file. `--loop <format> <action> [seconds]` times one action alone, for a profiler or an A/B of two builds, after `--warm <seconds>` of it untimed, and prints its mean and median call |
| a Parquet codec | `-- --page-codecs <x.parquet>` | 10 s | every compressed page of a file decompressed by the package, and by .NET's `GZipStream` where the file is GZIP's, the outputs compared: GB/s for the file and its largest columns |
| every file we write, read by Rust | `bench/crosscheck.sh` | 80 s | 854 files compared scalar by scalar, 2 538 751 rows. Needs cargo, and `gate.sh --crosscheck` folds it in |
| anything, before you push | `bench/gate.sh` | 68 s | the eleven ratchets, `--ffi-check` and `--ratio-check`, exiting 1 if one is red. `--throughput` adds the full axis (92 s) |
| a change to compaction or to the write path, the short loop of the throughput work | `bench/speed.sh --only logs,metrics,runs --degree 14,1 [--base REF] [--again] [--same-bytes] [--profile] --note TEXT` | 1 to 2 min a bench and degree | one job of each bench under 2 GiB, two rounds in one process, the warm one kept in a ledger (`~/.cache/vorticity/speed/ledger.tsv`) keyed by the hash of the `src` tree, with the passes, the processor and lane seconds, the occupancy, the inputs, the block peak, the full collections, the machine's load and a digest of the bytes written, then compared with the base's rows. A base measured at another load says little: run it again in a worktree beside the tree, one after the other. `--same-bytes` refuses to note a run whose bytes differ from its base's, for a change that must write what it wrote; `--memory 16g` runs the jobs with the memory left free, under a mode of its own |
| where a job's cores go, and when they idle | `bench/speed.sh --only metrics --degree 14 --profile --again` (macOS, Xcode) | 1 min a bench | the last round sampled by Instruments' CPU Profiler at its high frequency, a sample every 25–30 µs of each running thread weighed in cycles, its JIT frames named by the runtime's perf map (`bench/profile/jitcycles.py`): the cores the cycles fill at the cores' top clocks, the ledger's `cores`, and how many threads ran millisecond by millisecond, which counts a thread that ran a few microseconds of a millisecond whole and overstates the cores (11 threads seen for 5.5 cores of cycles), each role's share and cores, the functions by self and inclusive cycles, the threads and who spins, in the run's `.cycles` directory beside its log, with `timeline.tsv` (each millisecond's cores by role) and `folded.txt.gz` for speedscope. It slows the round by about a quarter. EventPipe's sampler is not the tool for this: it stops the runtime at every sample (a job at 10 kHz, `DOTNET_EventPipeThreadSamplingRate=100000`, takes 3.4 times as long, and 20 % more at its default 1 kHz) and charges a thread that waits to the frame it waits in |
| what a job allocates and holds, and when | `bench/speed.sh --only metrics --degree 14 --allocations --again` | 1 min a bench | `dotnet-trace` on the last round with the runtime's allocation sampling (an allocation drawn every 100 KB on average, with its stack, at no measurable cost), folded by `bench/Vorticity.Benchmarks.Traces` into the bytes by type and by the frames of ours that allocated them, with the collections; and the bench's timeline of what the process and the library hold every 10 ms (`--memory-timeline`: resident, blocks, the pool, the slabs, the heap beside them, the governor's reservations), in the run's `.allocations` directory |
| a change too big for a ported arm | `bench/ab.sh <commit> [--after <commit>] <file> [scenario…]` | 7 s | two builds of the library in one process, interleaved, with a ratio per round |
| a change a BenchmarkDotNet class measures, or the gain a bench's comment claims | `bench/bdn-ab.sh <commit> '<filter>' [rounds] [--copy <bench file>]… [-- <bench args>…]` | 2 builds, then 2x the class a round | the class at `<commit>`, built in a worktree, and in the working tree, run in turn for each round, each side's summary rows printed: most benches carry no baseline of their own, so a change is judged against its own parent. `--copy` brings a bench added or changed since into the worktree, `-- --case …` narrows the parameters |
| a dataset's write path, its compaction policy, anything a long-lived dataset pays for | `dotnet run -c Release --project bench/Vorticity.Benchmarks.Churn -- --rows 1000000 --ops 2000` | 30 s on a million rows and ten thousand commits (2026-12-06), 3 min on ten million | a dataset loaded, then thousands of small commits (appends, updates and deletes of ten rows, with `--mix` and `--batch` to change them), with the caller's compaction and vacuum in between. Per window of commits it reports each kind's latency, requests, bytes written and allocated, and the compaction it made due. Per checkpoint it runs eleven reads, from a point lookup and seeks both ways to a full scan, with their requests, and reports the heap after a full collection beside what the registry of kept memory says each holder keeps: the handle and, of that, its open objects, the session's segment cache, and the pool's free blocks. A heap that grows where none of these does is held by something nothing counts. A cost that grows with the commits shows as a slope. `--compact none` shows what a caller who never compacts pays, `--keys tail` gives a time series, `--marks off` a dataset that rewrites every object a delete or an update touches, `--purge off` one whose compaction leaves marks to the deletes, `--moves off` one whose compaction rewrites an object it could move up whole (`--mix 1:0:0 --keys tail --batch 2000` writes keys in order, where the moves halve what compaction writes), `--probe-rounds 5` keeps each probe's fastest round on a machine that runs other work, and `--readers 4` has four readers ask the writer's own handle the checkpoint's questions throughout the commits, reads begun before a commit and ended after it |
| the FFI harness, or before trusting any ratio | `-- --ffi-check` | < 1 s | both readers return the same rows on the same files |
| what a user would see, for the published page | `-- --report` | ~2 min | see [the report](#the-report) |
| a hot path you want to profile | `-- --profile <scenario> [seconds]` | as asked | a bare loop for `dotnet-trace`, with no harness in the profile |
| where a report scenario spends its cycles, line by line | `bench/profile.sh cycles <scenario> <file> <rows>` (macOS, Xcode) | 15 s | the Native AOT runner sampled every 25–30 µs by Instruments' CPU Profiler, weighed in cycles: self time per function and per source line, inlined code included, every sample charged to the innermost line of this repository. It runs from the command line, with no Instruments window |
| what a report scenario allocates, and where | `bench/profile.sh allocations <scenario> <file> <rows>` (macOS) | 15 s–5 min | every allocation of three rounds of the Native AOT runner, stopped on under lldb: type, size, stack down to the line, managed and native (the C allocator and `mmap`). It is not sampled, and the managed totals per round equal the runner's own `allocated_bytes` |
| every allocation site over many scenarios, and whether it grows with the rows | `python3 bench/profile/inventory.py . <out.md> <allocation output directories…>` | seconds | one table of sites (library line and its source, allocating line, type), with cold and warm counts per trace. A scenario traced at two sizes (`scan-1048576`, `scan-10485760`) shows which sites are paid per batch or chunk rather than per scan |
| every branch a scenario takes | `bench/profile.sh trace <scenario> <file> <rows>` | 30 s | Processor Trace, for Instruments to open. It needs an M4 or later, with Processor Trace allowed in System Settings → Privacy & Security → Developer Tools |
| who ran, and on what, when a scenario has lanes | `bench/profile.sh cycles <scenario> <file> <rows> --threads all` | 20 s | the cycles above, on as many lanes as the report's all-core rows, plus `threads.md` from `bench/profile/threads.py`: each thread's share, how many threads ran in each millisecond, and the hottest functions of the caller's thread and of the pool's workers. The profiler records fewer of each thread's cycles as more threads run, so take shares from it, and the process's processor time from the runner's `cpu_ms` |
| where a group by spends its cycles | `bench/profile.sh cycles group-total-k6+core ~/.cache/vorticity/queries/spread-random-4000000.vortex 0 --threads 14` | 30 s | the cycles above for a group by of the high-cardinality bench (`group-<aggregates>-<key>`, with the plan's switches after `+`, see `GroupScenarios.cs` in the runner), over the spread files `vortex-queries --matrix small` writes. The runner prints the engine's counts, the core's included. The bench compiles as it goes, and Instruments names no frame of a method compiled at run time |
| a change to the engine, against the last change to the same part | `bench/runners.sh keep <commit>` once, then `bench/runners.sh alt <kept> HEAD --threads 1,14 [--warm] group-<aggregates>-<key>[@file] …` | 1 min for three scenarios at one lane | see [runners](#comparing-two-runners) |
| our group bys against DuckDB's | `bench/duckdb.sh [--set hc\|db\|all] [--only <rows>] [--rows N] [--threads 1,14] [--bases both\|warm\|cold]`, then `bench/duckdb.sh --publish <session> <session>` | 15 to 25 min per session for both sets at 1 and 14 threads, files included, or 30 s for `--only db-q4,db-q10 --threads 14` | see [the DuckDB page](../docs/guide/benchmarks-duckdb.md), which describes the method. Everything is kept under `bench/.runs/duckdb-<date>/`, and `--publish` builds the page's tables from two sessions taken at different hours, a row being published when they agree within 10 %. `hc` is the high-cardinality table (keys of 10³ to 10⁷ values) and `db` db-benchmark's group by. `--only db-q4,total-k7` keeps the rows named by the runner's scenario without `group-`. It needs `duckdb` and its vortex extension, and informs without gating anything |
| the runner, its file kept mapped, and what a round cost | `VORTICITY_RUNNER_WARM=1 Vorticity.Benchmarks.Runner --scenario … --repeat N` | | by default each round maps its file anew, as the reference maps it at each call. `VORTICITY_RUNNER_WARM=1` keeps the session's default of 64 mappings, with the file already in memory, which is what a comparison against a table loaded beforehand needs. Each round line carries `cpu_us`, `instructions` and `cycles`, the process's on every thread, read with `proc_pid_rusage` as a user (macOS, zero elsewhere), so a time that moves while the cycles do not was moved by the machine |
| a ratchet | `dotnet test Vorticity.slnx -c Release -p:Measure=true` | ~2 min | the suite plus the eleven allocation, count, budget and work ratchets, the measuring ones included, which a plain `dotnet test` leaves out; `bench/gate.sh` runs the ratchets alone |
| a change, and only the tests it can affect | `dotnet run -c Release --project tools/testimpact -- run` (after `-- map` once) | seconds | the test classes that ran a method the working tree changed against `HEAD` (`--base REF` for another), from a map of what each class runs, built by running every class in a process of its own with inlining off and recording the JIT's list of compiled methods (35 s). A constant, a build file or the source generator runs everything, a new class runs, and a comment or a `using` runs nothing |

### The report

`-- --report` runs eight high-level scenarios at 2^20 rows and ten times that, each side in its own
process, on one core and on all of them, on the file our writer makes and on the one the reference's
writer makes from the same rows. It reports the action's time with its spread, its throughput over
the plain size of the rows returned (`PlainSize.cs`), what our side allocates per call once warm (the
median of six calls after two), the peak resident memory, the rows rendered, and each file's chunks
and encodings per column. Then it scans every file of the per-encoding corpus with both sides, twelve
times in each of three processes per side, and keeps the median of the last ten: the decoders once
warm, which `--no-kernels` leaves out.

Our side runs as the Native AOT runner built for the machine's instruction set (`dotnet publish -c
Release bench/Vorticity.Benchmarks.Runner`), whose time is the divisor in the speedup, as on every
table of the page, and on one core also as this framework-dependent host on the JIT. The reference is
the `vxbench` binary (`cargo build --release` in `tools/vxbench-rs`), built the way upstream builds
its benchmarks: mimalloc, `target-cpu=native`, one codegen unit, no LTO. On all cores, `--threads all`
gives our scans a lane per processor and the reference a Tokio worker per processor. Build both
first. `--markdown --out docs/guide/benchmarks.md` writes its two sections of the benchmark page, and
the fixtures are written again on every run.

### Comparing two runners

`bench/runners.sh keep <commit>` publishes the Native AOT runner of a commit once and keeps it under
`~/.cache/vorticity/runners/<sha>`. Without a commit, `keep` publishes the working tree's tracked
changes. `bench/runners.sh alt` then runs two kept runners in turns, one process each, in pairs whose
order alternates: three pairs, then more while the 95 % interval of the median ratio is wider than
±3 % (eight at most), taking the median of the rounds after the first. That gives the ratio of the two
binaries, which a loaded machine moves less than it moves a number of milliseconds measured on
another day.

Two canary runs before and after each scenario, compared with the session's first, catch what other
processes did meanwhile, and a scenario framed by a canary 5 % off, or during which swap grew, runs
again once. The table prints the interval, the pairs, the ratio of the fastest rounds (a gap of 10 %
from the median marks the scenario noisy), the ratio of the rounds' cycles, the load and the
processes that were busy. `--warm` keeps each side's file mapped (`VORTICITY_RUNNER_WARM=1`). Every
run is kept with its time of day in `bench/.ab/runners-<date>/runs.tsv`.

A fast-profile figure is a direction, not a number. Anything under about 5 % on a kernel, and every
figure that gets recorded, is confirmed with `--full` on the one class concerned. `BenchmarkConfig.cs`
explains why, and what the fast profile costs in fidelity.

Never run the whole BenchmarkDotNet suite to decide one change. Run the class, before and after, on
the same build. The gates are the other instrument: they are commands, deliberately not `dotnet test`
cases, so CI calls them and a red one never silently stops the suite from running.

## Selecting

Three mechanisms, finest first:

| form | means |
|---|---|
| `-- fsst` | a bare word becomes `--filter '*fsst*'`, since the shell would eat the stars |
| `-- --filter '*Fsst*.Library'` | BenchmarkDotNet's own glob, over `Class.Method` |
| `-- --anyCategories kernel` | by category: every class is `kernel`, `path` or `explore` |
| `-- --list flat` | what exists under the current selection |

`-- --help` lists every mode, its flags and what each costs. `--full`, `--explore` and `--inprocess`
are ours and are consumed before BenchmarkDotNet sees the rest, so `-- --full fastlanes` works as
written. Everything else is forwarded.

`--full` runs out of process, and the fast profile does not. BenchmarkDotNet 0.16.0-preview.1, the
first version that can build a `net11.0` host, gives the reference profile process isolation per
case, GC and runtime jobs, and `--disasm`. It costs the host's build: `--full` on a two-case class
takes 2 min 10 s rather than 7 s, which is why the fast profile stays in this process.
`--full --inprocess` is the escape hatch.

## Asking what our own writer costs to read back

```sh
# Write the file out with our writer, keeping the bytes. A third argument is a target edition,
# which excludes the encodings that came later: Core20250500 has no vortex.zstd.
dotnet run -c Release --project bench/Vorticity.Benchmarks -- \
    --rewrite tests/Vorticity.Conformance/corpus/containers/zoned_many_zones_nulls.vortex \
    /tmp/pair/ours.vortex

# The two block knobs decide the file's chunking, and a zone IS a chunk, so they decide what a
# selective scan costs and how much per-chunk fixed cost the file pays. `off` disables the
# 1 MiB coalescing, which leaves chunks of exactly one row block.
dotnet run -c Release --project bench/Vorticity.Benchmarks -- \
    --rewrite in.vortex out.vortex --row-block 8192 --data-block-bytes off

# Then measure any directory of files, both readers, one clock.
VORTICITY_THROUGHPUT_CORPUS=/tmp/pair \
    dotnet run -c Release --project bench/Vorticity.Benchmarks -- --throughput
```

That pair locates a slow read of our own rewrite: the same file rewritten with and without zstd, read
by both readers, says whether the frames are the cost. `vxdump --encodings` cannot say which column
holds them, because the reference interns all 37 encodings of the registry whatever the file uses, so
only our own dictionary is informative. What does answer it is `vxdump --layout`, whose `encoding=`
column names the array encoding of every terminal node:

```sh
dotnet run -c Release --project tools/vxdump -- /tmp/pair/ours.vortex --layout |
    grep -o 'encoding=.*' | sort | uniq -c | sort -rn
```

The `vortex.zstd` nodes it counts, and the columns they sit on, put the slowdown on a column rather
than leaving it to be inferred from a target edition.

## Reading the assembly a kernel actually got

There are two routes, and they answer slightly different questions.

```sh
# The whole class, through BenchmarkDotNet. Needs --full, because the disassembler needs the
# out-of-process toolchain. Writes <Class>-asm.md under the artifacts directory.
dotnet run -c Release --project bench/Vorticity.Benchmarks -- \
    --full --filter '*FastLanesKernelBenchmarks.Vector64*' --disasm

# One named method, no harness, no benchmark. Seconds, and it works in any run of anything.
DOTNET_TieredCompilation=0 \
DOTNET_JitDisasm='*UnpackBlocks*' \
DOTNET_JitStdOutFile=/tmp/jit.asm \
    dotnet run -c Release --project bench/Vorticity.Benchmarks -- FastLanesKernel
```

`DOTNET_TieredCompilation=0` is required if you want the code that runs in steady state. With tiering
on, the listing's header says `Tier0-FullOpts ... optimized using Synthesized PGO`, which is the first
full-opts compilation and not necessarily the last. With it off, the header says `FullOpts` and there
is one listing per generic instantiation.

Hardware counters do not work here. `[HardwareCounters]` needs `BenchmarkDotNet.Diagnostics.Windows`
and ETW. On macOS the run prints `Unable to resolve IHardwareCountersDiagnoser diagnoser using dynamic
assembly loading` and then completes without counters and without failing, so a table that looks
normal is simply missing the columns you asked for. Branch mispredictions and cache misses need a
Windows machine.

No argument means all of them, not a prompt. Without one, BenchmarkDotNet asks the console which
class to run, which would make the default run do nothing under a script or in CI, so `Program.cs`
supplies `--filter *` when nothing else has said what to run.

## The classes

There are ten, and `-- --list flat` is what answers this question for real: four in the default run,
and six more behind `--explore`.

| class | in the default run |
|---|---|
| `FastLanesKernelBenchmarks` | yes, at 17 bits, and `--full` adds 10 and 33 |
| `RunEndKernelBenchmarks` | yes, on runs of 4 to 12 rows and of 200 to 1 000, and `--full` adds 1 to 8 and 16 to 64 |
| `RowEncodingBenchmarks` | yes |
| `CompressorBenchmarks` | yes |
| `LanesBenchmarks` | yes |
| `RandomAccessBenchmarks` | no, `--explore` |
| `FilterSelectivityBenchmarks` | no, `--explore` |
| `ConstantFormBenchmarks` | no, `--explore` |
| `VarBinFormBenchmarks` | no, `--explore` |
| `ComplexityProbes` | no, `--explore` |
| `MergeProbes` | no, `--explore` |

`explore` holds the curves (a selectivity sweep, a take sweep, a complexity probe), which answered
their question once and do not guard against anything. They stay runnable but out of the default run,
and the 17 benchmarks become 39 with `--explore`.

A class is deleted rather than demoted when another instrument measures the same thing with a better
estimator. Our own bytes read by both readers, for instance, are the four `rewritten` axes of
`--ratio-check`.

## Many clients at once

```sh
# The ratio gate's filtered scan of a 1 % band, from 32 clients at once for 10 seconds after a
# warm-up of 10: the scans a second, and the bytes a scan allocates.
dotnet run -c Release --project bench/Vorticity.Benchmarks -- --clients 32 10
```

A scan of a band suspends on its reads, and each suspension takes a frame its async methods keep for
the process from a stack of the frame's type, under that stack's lock (`SpareSlots<T>`), and gives it
back. One client never meets
that lock; 32 meet it on every core. No gate runs this, so run it, at 1 and at the machine's cores,
before and after a change to how frames are kept (`KeptAsyncMethodBuilder`, `SpareSlots`) or to what
a scan of a band suspends on: a rate that falls with the clients where it held, or bytes a scan that
grow, is what the change cost.

## The gates, and their ceilings

### `--ratio-check`

Twenty-four axes compare ours against Rust, interleaved against one clock so that drift is common to
both arms. Eight run on the dataset (full scan, projected, first batch, footer only,
read-and-write-back, filtered 1 %, filtered half, scattered take). Four `rewritten` axes read a file our writer produced next to the reference's, the only place
our own encoding choices are measured at all. Three are on key order, one of them held to a take of
rows whose positions the reference is given, and one is the exact count. Six are predicates pushed
into a string or a packed column (equality and prefix over `fsst` and over `dict`, a band over
`runend` and over `bitpacked`). The last two read generated tables, one of a million rows and six
columns and one of fifty columns. Each has a ceiling in `RatioCheck.cs`, and going over it gives a
non-zero exit. It takes 56 s.

A bare word narrows it to the axes whose name contains it (`-- --ratio-check write`,
`-- --ratio-check rewritten`, `-- --ratio-check string`), which is the difference between checking
one change and waiting for twenty-four axes.

Do not pin tiered compilation for this gate. `DOTNET_TieredCompilation=0` costs our side dynamic
profile-guided optimization, while the reference, being native, loses nothing, so the same command
that is green unpinned reports several axes over their ceiling with the pin, `full scan` among them.
`bench/ab.sh` pins on purpose and says why: both of its sides are the same runtime, and the pin
removes a JIT difference between them. A ratio against native code is the opposite case.

### The canary, and the register of runs

A gate cannot tell a regression from a machine that slows our side alone. After a restart on 2026-12-05, 43 of 61 take
lines and 16 of 24 ratio axes read over their references, on encodings no change had touched, and the tree from before
the change suspected read its references again a few hours later. A machine slower as a whole slows both readers and
leaves the ratios as they were, so timing the reference alone would not have seen it.

The canary is the gate's own binary as it stood at one commit (`Canary.Commit`), published once with its runtime into
`~/.local/share/vorticity/canary/<commit>/` by `bench/canary.sh build`. It times the `full scan` axis against the
reference, as a recalibration pass does, and its ratio is held to a standard recorded under each reference binary
(`Canary.Standards`). It does not change with the code under test, and it runs on the machine as it is.

A reading also names the busiest other process, and one past half a core marks the machine busy, as `bench/duckdb.sh`
does. A ratio does not see a machine shared: with builds running beside a gate at a load of 15 to 21, the canary read
within 0.7 % of its standard while one axis went 22 % over its ceiling and others 16 % under (2026-12-06).

Every gate that judges reads it before timing anything, and once more after when its verdict is red. `--recalibrate` and
`--rebase-from` read it before and after their passes. A reading past its tolerance, or a busy machine, prints `MACHINE NOT IN STATE`:
a check still prints its verdicts and exits 3, and a recalibration prints no table. With no kept binary or no standard
under the running reference binary, the canary says so and the gate judges as before.

The standard is measured, not chosen: `-- --canary 10` reads the canary ten times, one process each, and prints the
median and the largest share by which a reading strayed from it, to record with the date and the load. Readings taken at
different hours of a quiet day give a tolerance a gate will meet; one sitting gives a narrower one. A new reference
binary takes a new standard, measured in the same sitting as its carry, and the kept binary is published again only when
`tools/vxbench-rs/src` changes.

Each run of a gate adds a line to `~/.cache/vorticity/gates/runs.tsv`: the time, the gate and its mode, the exit, the
commit and the tree of `src/` measured, the reference binary, the load, the canary before and after, and every line's
ratio. A number read once is read again there rather than measured again.

### `--throughput [family…] [--check]`

This reads the per-encoding corpus at a million rows per file, where the fixed open-and-walk cost is
under a percent instead of most of the measurement. The generator writes 61 files today, and a corpus
generated before the four `pco` shapes were added holds 57. `--check` makes it a gate. Its inputs are
about half a gigabyte and are not committed: run `bench/gen-throughput.sh` once, and the bench finds
them in `~/.cache/vorticity/throughput-1M` by itself (`VORTICITY_THROUGHPUT_CORPUS` overrides it).
`--check` refuses a corpus with no `manifest.json`, one generated at another row count, or one whose
files do not match their recorded sha256, since ratchets against bytes that live outside the
repository need to know which bytes.

`--take` asks the same files for 64 rows spread evenly over each (one every 15 625), against
`vxbench_take`, with its own ratchet table. The two axes do not move together, and that is the point:
a decoder without a `DecodeSelected` override decodes the whole chunk a taken row falls in, once for
the take, while one with it only decodes the taken rows, and `zstd` only inflates the frames that hold
them. The benchmark page's table says what each encoding makes of it. `--ratio-check`'s single
`scattered take` axis says none of this, because it reads one file whose encodings all have the
override.

`--write` reads each file back out into a sink that keeps nothing, against `vxbench_write`, which
gives the reference's writer the rows as our reader gives ours (decoded, with a constant kept as one
value) and hands its bytes to a sink that keeps nothing too. The read is inside the measurement on
both sides, so subtract the scan axis before reading the quotient as a statement about writers. With
`--out`, the page prints each writer's bytes next to its time, because a writer can be fast by
compressing less. It has its own ratchet table, and it reports an encoding it cannot write rather
than dying on it. That only happens with `parquet_variant`, and it is the reference that declines,
because its variant, once decoded, keeps a lazy slice its writer cannot serialize.

`--quick` (23 s instead of 70) shortens the warm-up and the per-file budget, which gives a direction,
not a gate. `--recalibrate N` prints a replacement reference table, as it does for `--ratio-check`.

A bare family name narrows the report but does not give the gate's ratio, because a file measured on
its own reads higher than in the full run, on the same bytes, the JIT not being finished with it. Use
the narrow form to see a direction, and confirm with the full run before believing a red.

### Ceilings

A ceiling only ever comes down, and only behind a real improvement. Raising one to make a run pass is
the one thing this directory forbids outright.

Both gates decide on an interval, not a point. Each round times both sides microseconds apart, so
the rounds are paired and a per-round ratio is a sample. The median of those ratios is what is held,
with a 95 % bootstrap interval around it. A ratio is `OVER` only when the whole interval is above the
ceiling, `STALE` only when all of it is under 0.85 × reference, and `noisy` when the median is over
but the interval straddles the ceiling, which a single run cannot decide. Rounds keep coming until
half the interval is within 5 % of the median, and a call shorter than the timer's noise floor is
repeated inside one timed round (the `k` column). The `mde` column is the smallest change that axis
can currently detect.

An interval is computed within one run, and the variance between runs is 2–3× larger. Measured over
twenty processes per axis, a 95 % interval contains the grand median 11–12 times out of 20 rather than
19. So a ratio can read 1.30 [1.28; 1.31] in eight runs and 1.71 [1.65; 1.77] in the ninth, narrow and
wrong. A narrow interval does not mean a reproducible one, which is why `--recalibrate` runs each pass
in its own process, and why the replay rule below still stands for a single red.

When the code outruns a ceiling, `--ratio-check` says `STALE` (more than 15 % under its reference),
because a ratchet that is never lowered defends nothing: a reference left far above its axis leaves
room for a regression of that size to pass. Lower them with:

```
dotnet run -c Release PROJ -- --ratio-check --recalibrate 3     # ~90 s, prints a table to paste
```

It runs N passes in N separate processes (variance between runs is the larger part, and passes inside
one process cannot sample it), takes the maximum of the per-pass medians, and prints the
`RatioCheck.References` table ready to paste. `--throughput --recalibrate N` does the same for the
per-encoding table. An axis that measures above its reference is printed back unchanged and flagged
`HELD`, since the command lowers ratchets and never raises one. If such an axis is a real regression,
plain `--ratio-check` says `OVER`, and the answer is the code, not the number.

`--rebase` is the one exception, and it is deliberately awkward. It lets a reference rise, but only
on an axis whose `k` moved, because grouping calls into a round changes what is being measured (k
calls in a row are a warm path where a single timed call was cache-cold), or under a reference binary
other than the one the table records. Use it when the harness changed, never when the number did, and
say which change in the commit message.

A new reference binary is carried over, not recalibrated. Both gates record the fingerprint of the
`vxbench` build their tables were set under (`CalibratedShim`) and refuse to gate under another one,
since a ratio through a different denominator is a number about the rebuild. Another machine builds
another binary, and its ratios are its own: there, `--ratio-check --out` and `--throughput --take
--out` (or `--write`) measure every axis or file for that machine's page and hold none to a
reference.

The gate finds its binary without help. It takes the one `VORTICITY_VXBENCH` names; else the one the tables name, kept by
its fingerprint in `~/.local/share/vorticity/vxbench/<fingerprint>/`, then in `~/.cache/vorticity/vxbench/<fingerprint>/`;
else the one built in the tree. So a tree whose build moved on to another `vortex` is still judged under the binary of
its tables, and says that a carry is due: the tables record the version of Vortex they were set on (`CalibratedVortex`),
and a gate prints a line when `tools/vxbench-rs` pins another one. A copy outside the cache is the one that counts: the
build is not reproducible to the byte, and a lost binary leaves only a recalibration, which loses every line's history.

After rebuilding `tools/vxbench-rs` (a new `vortex` pin, a new toolchain, a changed entry point), copy the new build into
both kept directories under its fingerprint, then carry the tables over, the new build named in `VORTICITY_VXBENCH` so
that it is the one running:

```
VORTICITY_VXBENCH=<new libvxbench.dylib> dotnet run -c Release PROJ -- --ratio-check --recalibrate 3 --rebase-from <previous libvxbench.dylib>
VORTICITY_VXBENCH=<new libvxbench.dylib> dotnet run -c Release PROJ -- --throughput [--take|--write] --recalibrate 3 --rebase-from <previous libvxbench.dylib>
```

When Renovate moves the `vortex` pin, the carry is a pull request of its own, after Renovate's. No check in CI asks for
it: the gates run only on a machine of ours, and a pin skipped is caught up at the next carry, as long as the binary of
the current tables is kept.

Each pass is a pair of processes, one under each binary, and each reference moves by as much as the
new binary moved its ratio. Our side is the same build under both, so an axis the table held over its
ceiling, or stale under it, is still over or stale after the carry, where a plain `--rebase` to the
new measurement would have absorbed it. Paste the tables and the `CalibratedShim` and `CalibratedVortex` lines they
print together, the three throughput tables before the fingerprint.

A red gate is not believed on the first run. The spread from run to run reaches a fifth on some axes,
and a run can come out red with no byte changed. Replay it three times: two reds out of three is a
regression, and anything else is noise.

## The benches of partitioned datasets

The query bench (`bench/Vorticity.Benchmarks.Queries`, the `vortex-queries` runner) holds the benches
that measure a dataset partitioned by hour or by day, on generated data at a fraction of the design's reference
table ([22-on-the-fly-and-synopses.md](../docs/design/22-on-the-fly-and-synopses.md#12-the-reference-table)).
Each counts requests, round trips and rows rather than relying on time alone, since the counts are what
holds from one machine to another. Run each with `DOTNET_TieredCompilation=0`. `--help` lists every
`--micro` the runner knows, and a name it does not know is refused rather than taken for the query
matrix. The benches that ask a question by the synopses and by the rows read the rows both times until
the per-column synopses come, since `ScanOptions.UseSynopses` and `ScanOptions.AlignWindow` change
nothing before them, and the plans they print list no state.

| mode | what it measures | a run |
|---|---|---|
| `--micro generator` | a minute of generated requests, and the runs each column holds in the rows sorted by status, region, method, service, version, endpoint and host, against the figures they were drawn for | seconds |
| `--micro qp-dashboard --tsv FILE [--label TEXT]` | the client's questions of a `--micro paths --qp` run's TSV, a Markdown table: a line a question, path and degree, the medians of the label's runs (the last label by default, or the one given and its `-N` rounds) of its first result, cold and warm, each marked against the review's target, met or missed, and its requests, steps, bytes and rows read cold | under a second |
| `--micro logs [--rows 10000000] [--seed 37]` | the client's log records (`LogGeneratorV2`) spread over a day: their sources, tens of them, their attributes' keys, 10³ to 10⁵ of them with the keys that are data (users, flags, headers, cache keys), and the keys whose type changes from a source to the next; exits 1 when they miss | about 30 seconds |
| `--micro spans [--rows 10000000] [--seed 31]` | the client's spans (`SpanGeneratorV2`) spread over a day, and the values each column holds against the client's figures for a day at the design's rate, within half of them: three statuses, five kinds and environments, eight methods, sixty HTTP statuses, 300 hosts, 600 services, a thousand peers, 1 500 versions, 10⁴ pods, 2 × 10⁴ query fingerprints, 3 × 10⁴ routes, and about ten spans a trace; exits 1 when a column misses | about 12 seconds |
| `--micro questions [--hours 24] [--rate 20] [--latency 30] [--budget 100] [--only TEXT] [--sealed]` | the design's example questions over generated requests and logs, cold and warm, by the synopses and by the rows, with each one's plan; `--only` asks the questions whose name holds the text, and `--sealed` seals the datasets, whose caches then keep sealed bytes | about 10 minutes at the defaults, nearly all of it waiting for the rows; about a minute for `--only window` |
| `--micro hits [--rows 20000000] [--rounds 5] [--situations 1:1:1,4:1:4,16:1:16,4:16:16] [--budget SIZE] [WORD...]` | nineteen questions of an analytic host over one file of hits, written once: the greatest groups by texts, integers and pairs, distinct counts, a quantile, few groups, texts searched, filtered sums. Each alone on one lane, on four and on sixteen, then sixteen of it at once at four lanes each in a session of sixteen; `--situations` replaces them, each `degree:together:session`. A line each: the best time, the 95th percentile, the cores used (the processor time over the time that went by), the most lanes held and the peak of the memory reserved, under `--budget` when given. Exits 1 when a question answers differently from one situation to the next. Words keep the questions whose name holds one of them | a few minutes, on a machine that does nothing else |
| `--micro columns [--hours 4] [--rate 50] [--only A\|B] [--trace FILE]` | the battery "any column": for each column of the reference requests, a count by value and hour, then a filter on its most frequent and its rarest value grouped by each other column, 91 questions asked in arrival order and sorted by service; each question's path, the requests and bytes its planner priced before reading, those a cold handle read, those the rows take, and whether its answer is the rows'; the totals by layout and by column, and the longest window a second reads on the fly at the design's rate. `--only` asks the questions whose name holds one of the texts, `--trace` writes down each question's plan and every read | about two minutes |
| `--micro layout [--minutes 20] [--rate 5000] [--store DIR]` | the bytes a row of each column takes, the reference requests in arrival order and sorted by emitter, each compacted to its last level | a minute |
| `--micro facets` | the worst case of many facets, spans with a dozen repeating columns and a route under them | under a minute |
| `--micro lifecycle [--partition hour\|day\|off] [--fanout F] [--writers 4] [--late on\|off] [--deletes N\|off] [--neighbours on\|off] [--max-object-mib N] [--pick largest\|roundrobin] [--trace-overlaps N]` | the rows and bytes each row's jobs rewrite, the jobs abandoned, the most bytes a job wrote for each byte it read (the constant of the bound a rewrite announces to the store), the objects a window covers and each level's objects at the end; `--max-object-mib` sets the size the layout's objects aim at (1 GiB by default) and `--fanout` the levels' fan-out and the tiers' merges (10 and 8), the leveled knobs turn off the merges of neighbours and choose the object a full level gives up, and the trace prints the first jobs that rewrite rather than move, with what the other levels hold inside their range | 15 seconds to two minutes |
| `--micro s3profile` | what the store of `--profile s3` makes a request wait, drawn without waiting: the quantiles of 200 000 waits against the law's, 30 ms at the median and 120 at the 99th percentile, and the turns of 11 000 reads of one prefix sent at once, the last two seconds later at 5 500 a second; exits 1 when a figure misses | under a second |
| `--micro cachetrace` | the regions a run of questions asks of the synopsis cache, replayed through three eviction policies, then the reads a question sends to the store at several capacities | about 25 seconds |
| `--micro peercache [--objects 16] [--rows 200000] [--rounds 5]` | a question warm from the synopsis cache with a quota for data, every data segment from the disk: the median time of a question when the data lies in the cache's own directory, and when it lies in another's of the same root, with the store's requests and the cache's hits | a few seconds |
| `--micro sparsecost [--rows 1000000]` | a column of integers, of doubles and of short texts, nulls at random places on half to 99 % of the rows, written sparse, dense and as the writer chooses: each one's bytes and decode time a row, which put the price of nine nulls in ten at about a third of a nanosecond of decode for each byte sparse saves | about a minute |
| `--micro sheets [--rows 3000000] [--rounds 3]` | what a sheet of each column costs the writer: a minute of the design's requests, eleven columns, written on one thread with and without sheets, the difference a column a row against the 6 ns the design allows, then each column's builder alone over the batches read back; exits 1 past 6 ns | about 20 seconds |
| `--micro counts [--rows 3000000] [--hours 4] [--rounds 3]` | what each column's counts by hour cost the writer and weigh: the design's requests over some hours, written on one thread with sheets and with the counts besides, the difference a counted column a row against the 10 ns the plan allows, each column's values, entries, bytes and sketches' bytes, then the plan and each column's counts alone over the batches read back; exits 1 past 10 ns | about 30 seconds |
| `--micro splitplan --file F` | the plan of splits a filtered scan of a file's every row draws before its first read, of every column and of one: microseconds and bytes a plan; 285 us for the eleven columns of an hour of the design's requests, 5 494 chunks each | a second |
| `--micro jobs [--minutes 10] [--hours 1] [--day] [--rate 50000] [--part-minutes 10] [--ceiling 2] [--write-degree N] [--budget 100] [--no-late] [--store DIR]` | what a dataset's jobs cost: the first `--minutes` minutes of each of `--hours` hours of requests at `--rate` a second, appended in parts of `--part-minutes` into a fresh store under `--store` (`~/.cache/vorticity/jobs`, or under `VORTICITY_BENCH_STORES`), the jobs due between two hours run as a dataset fed by its appends runs them, the objects cut at every hour, or at every midnight with `--day`. Each job then due, under `--ceiling` objects in level 0, with its passes' times and the private bytes the process held when it started and at most while it ran, of which the native blocks, those parked in the shared pool and the collector's; then each object's slices and order. At the defaults the one part stays under the ceiling and no job is due: `--ceiling 1` writes the hour | 20 seconds to append at the defaults |
| `--micro backlog [--appends 300] [--rows 30000] [--bytes SIZE] [--series 20000] [--memory-limit SIZE] [--compact-only] [--build-only] [--scans N] [--latency 0] [--degree N] [--digest] [--store DIR] [--object-bytes SIZE] [--calm] [--object-sizes] [--takes-variants]` | a maintainer back to a backlog: `--appends` appends of `--rows` gauge points, each spanning every one of `--series` series as an ingestion's flushes do, none compacted, into `--store` (`~/.cache/vorticity/backlog`), then the maintainer's loop on a copy of it until no job is due, the process held to `--memory-limit` (`2g`, `4g`) as a container would hold it (`VortexMemory.SetLimit`). Each job with its inputs, its rows, what its blocks held at most and the process's peaks: resident, blocks, those the pool keeps, the heap beside them; and every ten seconds what the process holds. `--compact-only` compacts the backlog an earlier run left, `--build-only` builds it and stops, `--bytes SIZE` (`25g`) appends until the backlog weighs that much, and `--scans N` reads it with N scans while it is built, for what an append holds beside readers. `--degree N` sets the lanes the session lends a job, one a core without it, and each job's line gives the processor time beside its time, how many cores it held. `--digest` reads the compacted rows back and prints their count and an order-free hash of them, which two runs that wrote the same rows share. `--bytes-digest` prints instead an order-free hash of the segments each object's footer lists, read decrypted, the footer left out since it holds an identity drawn at each write: two runs that wrote the same bytes share it, whatever their degree, in a fraction of the rows' digest's time. `--logs` builds and compacts log records instead of gauge points, `--repeat N` runs the same jobs N times in one process, each round on a fresh copy of the backlog, and `--quick-exit` leaves as soon as the last round ends, for a profiler. `--memory-timeline FILE` writes to FILE, when the bench ends, what the process and the library held every 10 ms, with each row's round, and the rest of its memory as the process counts it, part by part: what lived at the last full collection, what a younger collection saw past it, what the collector keeps committed, what the work let go since, what a container measures, beside what the work measures, the fewest it measured since the rest was last read, and what it measured when the collector last ran. `--segments FILE`, with `--bytes-digest`, writes each segment's place in the layout, its length and its hash, so that two runs whose digests differ are told apart segment by segment (`diff` of the two files). `--object-bytes SIZE` (`64m`) builds the backlog with objects that aim at that size of data rather than 1 GiB, the dataset's from then on, and `--calm` runs the maintainer two hours ahead, every partition then calm and consolidated. `--object-sizes` adds a line to each job: the data its objects aim at, and of each object it wrote, in the order of their rows, its data, their share of the aim and its bytes in all, its indexes and footer counted. Each job's line counts the ends of groups of rows the job asked its writers for, each a reading of what an object held. `--takes-variants` has a job's inputs hand its writers what they took of a variant column's rows. The last line gives the refusals, the bytes the jobs read and wrote, and the amplification, the bytes written over the backlog's | a few minutes at the defaults; for `--bytes 25g`, half an hour to build and an hour or more a limit |
| `--micro maintainer [--datasets 7] [--minutes 20] [--rate 100] [--flush 2] [--latency 20] [--idle 10] [--memory-limit SIZE]` | a maintainer's memory by sort: sealed datasets appended every `--flush` seconds of a simulated `--minutes`, each compacted in turn through handles of its own, then idle; at each checkpoint the resident memory, the heap, and the library's report by holder, and at the end the jobs, the time and the store's requests | about a minute at `--minutes 2` |
| `--micro reader [--tables 8] [--retentions 5] [--rows 40000] [--latency 20] [--file-rows N] [--memory-limit SIZE]` | a reader's memory by sort: a handle on each dataset of tables kept under several retentions, a question by service over each table as a set, three rounds with two turns of the slow timer before the last, each round's requests; with `--file-rows`, a file of so many log records read through the segment cache the same way | under a minute |
| `--micro host [--datasets 4] [--objects 6] [--object-rows 100000] [--minutes 6] [--period 5] [--clients 3] [--latency 5] [--garbage 64] [--sample 30] [--memory-limit SIZE]`, or `bench/host.sh [--modes workstation,server,fixed] [--limit 3g]` | the library inside a host answering for a while: sealed datasets of log records with variant attributes, a follower reading every row every `--period` seconds, page clients asking counts by service without a pause, and the host's own work, pinned blocks of 4 KiB in waves and `--garbage` MiB a second of short-lived objects; every `--sample` seconds the pinned heap and its free space, the library's slabs and the slabs made, the full collections and the time paused, the ceiling, the rest, the reads done and refused, and at the end the pinned heap's free space in each half of the run. `bench/host.sh` runs it under the workstation collector, the server one adapting its heaps, and the server one on two heaps | the run's `--minutes` and a minute of writes, a mode |
| `--micro poolrent [--rounds 9]` | what a question's rents of the pool cost: 448 blocks of 4 to 256 KiB parked, cut from a slab kept and from new slabs, and 448 typed blocks of 16 bytes to 64 KiB kept and allocated; what the pools' floors spare | seconds |
| `--micro hashedend [--rows 10000000] [--store DIR]` | what the end of a file's hashed postings holds when its writer knows no bound on its rows: `--rows` random identifiers written to a file of one column that hashed postings index, flushed past 64 MiB, then completed, where the one bucket every pair went to is cut again and sorted part by part; the private bytes the process held at most while it wrote and while it completed, each above its start, of which the native blocks and the collector's, and what the completion allocated | 2 seconds at the defaults, 12 for `--rows 100000000` |
| `--micro logwrite [--hours 2] [--rate 5000] [--part-minutes 10] [--write-degree N] [--budget 100] [--store DIR]` | what building the client's log records costs (`LogGeneratorV2`), built as `--micro paths --qp` builds them: objects of `--part-minutes` minutes, four hours written at once, appended and compacted hour after hour, partitioned by day, each job shredding their attributes, into a fresh store under `--store` (`~/.cache/vorticity/logwrite`); the time, the processors' time and what a row cost them, the peak and the bytes allocated | 160 seconds at the defaults (36 M rows) |
| `--micro paths [--store DIR] [--hours 24] [--rate 1000] [--design] [--random-ids] [--qp [--qp-hours 30] [--qp-rate 5000]] [--latency 5] [--gbps 10] [--mbps N] [--profile s3] [--latency-p99 MS] [--prefix-reads N] [--degrees 1,N] [--only A\|B] [--paths synopses\|rows] [--temperatures cold\|warm] [--verify] [--tsv FILE] [--trace-reads FILE] [--loop S] [--loop-cold S] [--no-digest] [--max-reads N] [--keep-handles] [--warm 3] [--explain] [--build-only] [--declared] [--segment-cache-mb N] [--no-synopsis-cache] [--entries] [--alloc-types]` | every query path of datasets partitioned by hour or by day at scale, over a store on the local disk that answers each request 5 ms after it is sent and carries the reads' bytes over one link of 10 Gb/s: requests and log records written once under `--store` (`VORTICITY_PATHS_STORE`, or `~/.cache/vorticity/paths` by default, under `VORTICITY_BENCH_STORES` when set) and kept, each under a name that says `-clustered`, `--design` at the design's own rate and slices (5 × 10⁴ rows a second, 240 hours, over a terabyte), appended and compacted hour by hour; `--random-ids` draws the requests' ids as 32 hexadecimal digits of a hash of their numbers, which no order keeps, where they count up, `req-` and twelve digits, and names the dataset `-rid`. `--qp` asks the client's questions instead, QP-1 to QP-10 but QP-8, as its review writes them, over the requests and over its spans and log records (`SpanGeneratorV2`, `LogGeneratorV2`), `--qp-hours` of them at `--qp-rate` rows a second, appended and compacted as a client's ingestion does, partitioned by day. Each of the client's aggregations then gets a `first` line too, its first result as the review defines it: cold, the time the first part of `AskByValuesAsync` over its window took to arrive, its other figures the whole asking's and its groups the parts. Each question by the synopses and by the rows, cold and warm, at each degree: time, processor time, bytes allocated, requests, dependent round trips, bytes, states and rows; `--verify` holds each answer by the synopses to the rows' digest, and the synopsis cache sits on the same disk without the wait. `--profile s3` answers as S3 does: waits drawn from a log-normal law of 30 ms at the median and 120 ms at the 99th percentile, from a seed, 90 MB/s a read, and 5 500 reads a second a prefix of keys, a read past them waiting its turn; `--latency-p99` and `--prefix-reads` set the spread and the limit on their own. `--trace-reads FILE` writes down the store's reads of the cold round and of the first warm one; `--loop S` asks each question warm for S seconds, and `--loop-cold S` cold, by a handle and an empty cache of its own each time, for a profiler, and prints the mean; the warm loop first prints `loop: begins, process N`, the line a profiler that attaches to the process waits for; `--no-digest` takes the batches without a digest, which otherwise runs while the scan decodes its next split; `--max-reads N` lets each session keep N reads in flight rather than its default of 128; `--warm S` asks each question untimed for S seconds before its cold round, each time by a handle of its own, then waits for the JIT's recompilations to end, and for S seconds again before its warm rounds (3 by default), so that they time its code compiled past the JIT's first tier; a question that takes more than a tenth of a second on one lane is asked too few times in S seconds for every method to pass that tier, and its cold round may still share a recompilation, which `DOTNET_TieredCompilation=0` rules out; `--keep-handles` keeps each object the store reads open, a read then a positional read of its handle, where the store opens and closes its file on the reading thread at every read; `--explain` lists what each object's synopses answer; `--declared` builds and reads the log records with the keys the client's questions read declared, `http.response.status_code` and `feature.flag.new-cart` shredded at each append too, into stores named `-declared`; `--segment-cache-mb N` gives each session a segment cache of N MiB, 0 none, where by default they share the process's, which a cold round empties first and the warm rounds then read from; `--no-synopsis-cache` asks every question with no synopsis cache, for what the cache costs warm; `--alloc-types` samples what each warm ask allocates, by type, over twenty asks more, from the runtime's allocation ticks; `--entries` lists each store's objects and the bytes of their entries and tables of contents, and asks no question | a few minutes once written; the 48 hours of the default take 11 minutes to write |

## Choosing the synopsis cache's eviction policy

The synopsis cache keeps on the local disk the regions a question reads of a dataset's objects without
their data. Which of them it drops past its capacity was chosen by replaying what questions ask of it:

```
DOTNET_TieredCompilation=0 dotnet run -c Release --project bench/Vorticity.Benchmarks.Queries -- \
    --micro cachetrace [--hours 48] [--rate 20] [--questions 2000] [--seed 29]
```

It writes 48 hours of generated requests partitioned by hour, then asks
2 000 questions of six kinds, the first asked most, over windows that end at a "now" moving through the
data: a quarter of an hour, an hour, six hours, a day, and one time in twenty everything up to now, a
sweep. The cache records each region it is asked for, held or not, and the replay sends that trace
through SIEVE, S3-FIFO and Window TinyLFU, each counting bytes, at capacities from a hundredth of what
the distinct regions weigh to half of it. A run takes about 25 seconds.

The share of the bytes asked that each served from what it held, averaged over seeds 29, 7 and 101:

| capacity | SIEVE | S3-FIFO | Window TinyLFU |
|---|---|---|---|
| 5 % | 10.6 % | 14.5 % | 14.3 % |
| 10 % | 19.4 % | 26.7 % | 24.0 % |
| 20 % | 43.9 % | 48.9 % | 40.0 % |
| 50 % | 82.5 % | 83.3 % | 76.1 % |

S3-FIFO is ahead or level at every capacity, and varies least from seed to seed: at half the bytes,
SIEVE ranged from 72 % to 89 %. The cache uses it since 2026-10-19. Its one constant, the small
queue's share of the capacity, is swept too: a twentieth serves 0.1 to 1.4 points more than a tenth,
a fifth up to 2 points less, so the cache keeps the tenth S3-FIFO's authors chose. The trace is small, about 230
distinct regions, since the bench's hours kept a dozen tables each; replay it on a larger dataset
before reading a gap under two points as a difference.

The same run then asks its questions again through the cache itself, at no cache, a twentieth, a fifth
and all of the regions' bytes, over a store that counts, and prints the reads each question sends to
the store and the questions a second that keep a bucket under its limit: 5 500 reads a second per
prefix on S3, 900 per bucket on OVHcloud. On seed 29, 9.7 reads a question without the cache (569 and
93 questions a second), 7.5 at a twentieth, 6.9 at a fifth, 5.7 with every region held (972 and 159).
The reads left are data, which the cache never holds.

Both runs date from 2026-10-19, when each object still held the synopsis tables of the time, most of
the regions the questions asked. The cache now holds the objects' directories alone, so the replay is
to be run again once the per-column synopses come.

## Where the figures live

The figures are on [the benchmark page](../docs/guide/benchmarks.md), each section dated and signed
with the machine and the commit it was measured on. Parquet's are on [their own
page](../docs/guide/benchmarks-parquet-x64.md), from `--format-cost` and `--page-codecs`, which
write no page: the page says which arguments gave each table.
