# Contributing

## What a fresh clone can run, and what it needs first

A clone with nothing installed but the SDK that `global.json` asks for can build, test and publish. The conformance corpus is committed (894 files and their sidecars), so `dotnet test` runs on a bare clone with no toolchain beyond .NET.

```
dotnet build Vorticity.slnx -c Release
dotnet test Vorticity.slnx -c Release
bash tests/runs-alone.sh                             # the tests that measure, which dotnet test leaves out
dotnet publish tools/vxdump -c Release -r <rid>      # Native AOT, ~5 MB, no trim warning
```

The tests that measure what anything beside them would move, allocations, peaks, finalizers, a shared pool, carry the
trait `Category=RunsAlone`. A plain `dotnet test` leaves them out, so that the suite run between two changes stays the
unit tests. `tests/runs-alone.sh` runs them, `bench/gate.sh` runs the ratchets among them, and CI runs them on a runner
of their own. `-p:Measure=true` brings them back into any `dotnet test`.

Two things are deliberately not in the repository, and each one, when missing, fails with the
command that produces it rather than with a stack trace.

The first is the Rust shim, needed for anything that compares against the reference. `--ffi-check` and
`--ratio-check` load a cdylib built from `tools/vxbench-rs`, which means `bench/gate.sh` is red on a
fresh clone until you build it, and so is `--throughput --check` in any of its forms. The gates judge
only under the build their tables were set under, found by its fingerprint in
`~/.local/share/vorticity/vxbench/`: a build of your own measures, and gates only on the machine
that set the tables (see "A new reference binary is carried over" in `bench/README.md`). A move of
the `vortex` pin calls for a carry of the tables, in a pull request of its own.

```
cd tools/vxbench-rs && cargo build --release
```

`bench/crosscheck.sh` needs `cargo` too, and builds a different crate: it has the .NET side write the
corpus out and has Vortex Rust read every file back.

The second is the throughput inputs, about half a gigabyte for 61 files, generated rather than
committed, since a git history is not the place for data a script reproduces.

```
bench/gen-throughput.sh                              # once, or point VORTICITY_THROUGHPUT_CORPUS
                                                     # at a directory that already holds them
```

The Parquet tests also read the standard's own test files, from a clone of apache/parquet-testing that `VORTICITY_PARQUET_DATA` names. Without it they skip, locally. CI fetches the commit `PARQUET_TESTING_COMMIT` pins in `.github/workflows/build.yml`, and the same commit runs them on a machine:

```
git init parquet-testing && cd parquet-testing
git fetch --depth 1 https://github.com/apache/parquet-testing.git <the commit build.yml pins>
git checkout FETCH_HEAD
export VORTICITY_PARQUET_DATA=$PWD
```

In CI a test that skips a case fails the run unless `tests/skips-allowed.txt` names its class or its method, with the reason it may skip there: a platform, a child process, data or a tool the repository does not hold. A class whose other cases must run names only the method that may skip. A skip added without its line there is a check nobody makes.

## Hooks

betterleaks, which looks for secrets in what is about to be committed, and zizmor, which reads the
GitHub workflows, run before each commit once prek has installed them:

```
prek install
```

CI runs them again on every pull request, betterleaks over every commit the pull request brings, so
a hook skipped on a machine is caught there. `.betterleaks.toml` lists what betterleaks mistakes for
a secret in this repository, each entry with the reason it is none.

## What to run before a change is done

The chain runs when a change is finished, not at every commit. Between two, the suite is enough. Pick
the row that matches what moved. Doing more is always allowed, doing less is not.

| what moved | run |
|---|---|
| a decoder, a canonical form, the scan, the filter | the suite, `tests/scalar-pass.sh`, `bench/gate.sh`, `--throughput --check` |
| a kernel's vector paths | the suite, `tests/scalar-pass.sh` with `PASS=avx2` and `PASS=vector128` as well as without, `bench/gate.sh` |
| the compressor, a plan, the blob, the writer, with no intent to change a byte | the same, plus `bench/crosscheck.sh` and `--throughput --write --check` |
| bytes on disk, deliberately | the same, plus the corpus byte count before and after in the commit message |
| indexes, keys, the dataset | the suite, `tests/scalar-pass.sh`, `bench/gate.sh` |
| what a path allocates or holds, a pool, a finalizer | the suite, `tests/runs-alone.sh` |
| what a 32-bit process does otherwise, a codec, a mapping, a call to the system | the suite; `tests/process32.sh` where such a process runs, CI on Windows elsewhere |
| a public signature, a visibility, an XML summary | the suite, a Release build with no warning, and the public surface record updated in the same commit |
| the bench or the tools | `bench/gate.sh`, and the command you touched, once |
| documents and comments only | a Release build, so the `<see cref>` links still resolve |

What each command costs, so you can choose knowingly:

```
dotnet test Vorticity.slnx -c Release                                           ~1.5 min
bash tests/runs-alone.sh                                                           ~1 min
bash tests/scalar-pass.sh                                                          ~10 s
bash bench/gate.sh                                                                  ~70 s
bash bench/crosscheck.sh                                                            ~80 s
dotnet run -c Release --project bench/Vorticity.Benchmarks -- --throughput --check  ~55 s
                                                          -- --throughput --take --check   ~90 s
                                                          -- --throughput --write --check  ~9 min
```

`bench/gate.sh` is the short answer to "is this safe to push": the ten deterministic ratchets, a
row-count agreement with the reference through FFI, and every ratio against it. The ratios come after
a canary that says whether the machine is in the state their references were set in: a step that
exits 3 measured on a machine that was not, and is run again once it is quiet (see the canary in
`bench/README.md`). It is a command with an exit code, so a hook can run it:

```
ln -s ../../bench/gate.sh .git/hooks/pre-push
```

The two intrinsic modes only apply to the suite. Without intrinsics our side loses the SIMD the
reference keeps, so the ratio gates are red by construction and mean nothing there.

`bench/crosscheck.sh` is the only oracle that catches a fault our reader and our writer share. It
writes the corpus with this library and has Vortex Rust read it back, scalar by scalar. It needs
`cargo`.

## Tests run side by side

Every test runs alongside every other one, and each row of a theory is a test of its own:
`tests/xunit.runner.json` sets xunit's `parallelMode` to `all` and pre-enumerates theories, for the
three test projects. A test therefore owns what it writes (a temporary file of its own, or a file of
`SharedFiles`, which a run writes once and its tests only read) and changes nothing another test
reads.

A test that measures the process rather than its own work (its allocations, the blocks finalized
anywhere, its live memory, a JIT that has settled, the memory pressure on the query budget) joins one
of the collections that run alone, one test at a time: `AllocationCollection`, `FinalizerCollection`,
`AdviceCollection` and `CorePressureCollection`.

## The ratchet rule

Ten test classes hold a number rather than a behaviour (`PathAllocationTests`, `ScanAllocationTests`,
`WriteAllocationTests`, `WrittenSizeTests`, `FlatLayoutDecodeCountTests`, `RoundTripCountTests`,
`LiveMemoryTests`, `CorpusCoverageTests`, `DatasetBudgetTests`, `WorkCounterTests`), and the
benchmark harness holds a reference ratio per axis. They exist to fail on a regression nobody was
watching for. `WorkCounterTests` counts the work of a group by at one lane (the rows, groups, arrays
and bytes its tables took), which a clock on a shared machine cannot resolve, so a change that moves
one of its lines writes the line again in the same commit, with the reason.

A ratchet comes down, and never goes up to make something pass. That is the whole rule, and it
decides whether any of these numbers is still worth having: a reference that stops following the
code stops guarding it, and a reference raised to accommodate a change guards nothing at all.

Three things follow:

* Lower a ratchet whenever the measurement allows it, in the commit that earned the gain. A ratchet
  left far above its axis is slack, not safety.
* Replay a red ratio before believing it. Several axes are noisier between processes than the 15 %
  margin, and the harness names them when it prints one. Run it again in a second process, and if it
  is still red, it is real.
* Raising a ratchet is a deliberate, dated and justified edit, with the measurement written at the
  site and a reason a reader can check. `--recalibrate` refuses to loosen on its own, by design.

One ceiling is not portable, and it is worth knowing before you go looking for a regression.
`PathAllocationTests` measures a whole read path from a corpus file's absolute path, so the figure
includes that path's string, two bytes per character. The ceilings were set where this repository
lives, so a clone thirty characters deeper is red by a couple of hundred bytes on every axis at once,
in lockstep. Several axes moving together by the same amount is the signature, so compare the two
clone paths before believing the code moved.

## Exceptions, warnings, waits

Six rules keep failures visible, frames and time out of the library's way. Five are held by a ratchet of `ShapeTests` or by a ban of `BannedSymbols.txt`, so that breaking one turns the build or the suite red rather than waiting for a review. The one on outcomes is held by review alone.

A `catch` has a body that acts: it counts what it lets go (`VortexTelemetry.LetGo`, or `Leftovers` for a file the system keeps), it changes what the failure left, or it rethrows. A task awaited only to learn that it ended is awaited without throwing (`ConfigureAwaitOptions.SuppressThrowing`) and its end read, rather than caught. `ShapeTests` counts the empty catches of every area, all at zero.

A method that has another path to offer its caller returns an outcome rather than throwing for the caller to catch, as `JobRun` and `TryColumnChunks` do. An exception says a real failure, one that crosses many frames: a refusal of memory, a broken format, a store that failed.

A task the library starts has an owner that awaits it, or a channel that carries its end. Reads begun ahead go through one window, `Ahead`, which hands them back in the order begun and calls off, awaits and counts those nobody took, and a fan-out goes through `Execution.Waits.ForAsync`. `ShapeTests` names every file where a task is dropped with `_ =`, each with what owns it, and counts the collections of tasks a flow keeps.

A warning is fixed rather than turned off. No rule is turned off in `.editorconfig`, and a `#pragma` stands only where the rule cannot read what the code does and no rewrite makes what it checks true. Four lines are such today, all `VSTHRD003`: a handover, where one flow starts a task for another to await, which is what the rule forbids and there the mechanism meant (`ObjectOpener`, twice, `PipeSegmentSink`, `Upload`). Each carries its reason on its line, and `ShapeTests` names the file of every pragma, so that a new one is a deliberate edit there. Copying a task into a local to quiet the rule is a suppression without its name: the analyzer does not follow a local, and nothing changed about what is awaited.

An `async` method on a path that runs often keeps its frame for the process. When it waits, it takes its frame from `Execution.KeptAsyncMethodBuilder`, a stack per method that any thread gives back to. The runtime's `PoolingAsyncValueTaskMethodBuilder` keeps a frame on the thread that gives it back, so a method that resumes on another thread allocates a new frame on some calls and not on others. `BannedSymbols.txt` refuses it. A method that does not wait takes no frame: return a value task already completed rather than awaiting what is ready. A kept frame that resumes on the pool is the pool's work item itself, as the runtime's own frames are, after `Lanes.Leave` and after a `LaneSignal`. A method of the runtime's builder, one that returns a task, leaves with `Lanes.LeaveFromTask` instead. Any other wait that resumes a kept frame on the pool, such as a task completed elsewhere or one of the framework's own sources, wraps the frame in a work item of 32 to 40 bytes.

Time does not pass by itself in the library. A pause waits on a clock a test can advance, the `TimeProvider` of its options, or `TimeProvider.System` named where the code has no clock to take, and a thread that must wait for another waits on a signal, never on a spin: `BannedSymbols.txt` refuses `Task.Delay` without a clock, `Thread.Sleep` and `SpinWait`. A test waits on what changes, a task, a progress, a counter it listens to, or the requests it holds in rounds, and reads a condition again only through `Eventually`. `ShapeTests` names the few test files still allowed a delay, each with why.

## References in comments

A comment stands on its own. It does not cite documents that are not in this repository (private
notes, plans, audits), finding ids or commit hashes, because a reader cannot open them. If a comment
needs such a document to be understood, it has not been written yet. Say what the measurement or the
constraint is, in the comment itself.

## Commit messages

English, Conventional Commits, and the body carries the argument.

```
<type>(<scope>): <summary>

<why, in sentences that stand on their own>

BREAKING CHANGE: <what a caller has to change>
```

The type is one of `feat`, `fix`, `perf`, `refactor`, `test`, `docs`, `build`, `ci`, `chore` and
`bench`. The scope is optional and names the part that moved: `reader`, `writer`, `scan`, `filter`,
`index`, `dataset`, `rowenc`, `bench`, `tools`, `docs`. A change that breaks a caller takes a `!` after
the scope and a `BREAKING CHANGE:` trailer saying what they have to do.

The summary is an instruction, not a report: `fix the budget`, never `fixed the budget`. Aim for 72
characters and do not pass 80, since a summary that needs more is usually two commits. Leave out the
full stop, since it is a title.

The body says why, and the numbers belong in it: before and after, measured, with the unit. That is
what makes a commit worth reading a year later. What the diff already shows does not need saying
twice.

Every sentence stands on its own, with no document name, no section mark, no numbered step, no
finding id and no commit hash. Those point at things a reader of this repository cannot open, and a
hash does not survive a rewrite. It is the same reasoning as for [references in
comments](#references-in-comments).

## Style

* No file headers, and no `Copyright` lines, since `LICENSE` and `NOTICE` carry that.
* No capitals for emphasis, and no history in a comment. Say what the code does now and why it is
  this way, not what it used to be.
* A comment earns its place by saying something the code cannot: a measurement, a constraint from the
  format, a road not taken and the reason.

## A pull request's packages

The label `build-packages` on a pull request publishes its five packages to GitHub Packages as a pre-release, so that a project can try the change before it ships. Every push to the branch publishes again while the label stays. The version is the patch after the last release, then the pull request's number and the run's: `0.14.1-pr.180.42`. It sorts above the release, so a package that asks for at least `0.14.0` accepts it, and `0.14.1-pr.180.*` follows the pull request's last push. The run's summary gives the version and the references to paste.

The versions of a pull request are deleted when the label comes off or when the pull request is closed, merged or not. A weekly run deletes whatever a failed cleanup left behind. Deleting the last version of a package deletes the package, so a package exists on GitHub Packages only while a labelled pull request has published it, and it comes back private. Releases go to nuget.org only, so the two registries never hold the same version: nuget.org signs what it receives, and two copies of one version would differ in bytes, which fails a lock file's hash check.

Only someone who can write to the repository can publish. Applying a label takes the triage role. The workflow runs on `pull_request`, so a fork's code gets a read-only token whatever its labels, and it publishes only a branch of this repository, which only a writer can push to. [pr-packages.yml](.github/workflows/pr-packages.yml) holds the details.

The registry asks for a token even for a public package. On a workstation, it is a personal access token (classic) with the `read:packages` scope, and an owner of the organization reads the private packages with it. In another repository's workflow, it is that run's `github.token` with `packages: read`, once each package grants the repository read access under "Manage Actions access" in its settings, a grant to make again whenever the package comes back. This `nuget.config` looks for the Vorticity packages in both registries, the releases being on nuget.org and the pre-releases on GitHub Packages, and for everything else on nuget.org:

```xml
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
    <add key="github" value="https://nuget.pkg.github.com/Evariops/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="nuget.org">
      <package pattern="*" />
      <package pattern="Vorticity" />
      <package pattern="Vorticity.*" />
    </packageSource>
    <packageSource key="github">
      <package pattern="Vorticity" />
      <package pattern="Vorticity.*" />
    </packageSource>
  </packageSourceMapping>
  <packageSourceCredentials>
    <github>
      <add key="Username" value="%GITHUB_PACKAGES_USER%" />
      <add key="ClearTextPassword" value="%GITHUB_PACKAGES_TOKEN%" />
    </github>
  </packageSourceCredentials>
</configuration>
```

The user is your GitHub login, or `github.actor` in a workflow. Every restore then asks both registries for the Vorticity packages, so it needs the token even for a release: drop the `github` source once the project is back on a release.

## Releasing

Every merge to `main` updates a draft release on GitHub. [.github/release-drafter.yml](.github/release-drafter.yml) files its notes from the pull requests' titles and raises its version by the most one of them asks: the minor for a feature or, below 1.0, a breaking change, the patch otherwise. Publishing the draft creates the tag, and the release run of [build.yml](.github/workflows/build.yml) runs every check again on that tag before it pushes the packages to nuget.org, where a version cannot be taken back, only unlisted.

The packages are built from the tag, so a last pull request brings what they carry up to the release before the draft is published:

* the version in the quick start of `README.md` and of [getting-started.md](docs/guide/getting-started.md). `README.md` is the readme of every package, the page nuget.org shows for it.
* the analyzer rules, when one was added, changed or removed since the last release: the entries of [AnalyzerReleases.Unshipped.md](src/Vorticity.Generators/AnalyzerReleases.Unshipped.md) move to [AnalyzerReleases.Shipped.md](src/Vorticity.Generators/AnalyzerReleases.Shipped.md), under `## Release <version>`. The build then holds a shipped rule to its category and its severity, and changing either asks for an entry of its own.

The notes are edited last, once nothing more will be merged, since every merge writes the draft anew. A breaking change gets a paragraph at their head, taken from its pull request, that says what a caller has to change.
