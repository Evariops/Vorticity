#!/usr/bin/env bash
# Runs the classes of Vorticity.Tests that do not run alone in 32-bit processes, whose heaps hold 2 GiB at the most. In
# one, the rows the tests share and those of the tests beside them leave a test that takes hundreds of megabytes no room,
# and the collector little time for anything else: 47 tests were refused memory, in 25 minutes where two 64-bit processes
# take 6. So the namespaces go to processes side by side, two tests at a time in each, and the classes that take the
# most memory to one that runs one test at a time. The classes that hold a question to a few megabytes, which it answers
# from the disk, take four fifths of the engine's time: they go to two processes of their own. The last process takes what
# the others do not name, so a class or a namespace added later is never left out. CI runs the six two and two, on three
# runners: name the ones to run, or all. The engine's took 18 to 24 minutes on one, and past 30 on a slow one.
# The tests are built first, for the runtime given, whose own host each process then starts by:
#
#   dotnet build tests/Vorticity.Tests -c Release --runtime win-x86 --self-contained
#   bash tests/process32.sh win-x86 all
#   bash tests/process32.sh win-x86 large,engine
#
# Each line of output carries the name of its process. The arguments past those two go to each dotnet test. With
# --report-xunit-xml, each process writes its own report, named after it.
set -euo pipefail

runtime=${1:?the runtime to run the tests on, win-x86 say}
processes=${2:?the processes to run: all, or some of large,engine,wall,scarce,datasets,others}
shift 2
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
# dotnet test takes its runner from the global.json of the directory it starts in.
cd "$root"

report=false
for arg in "$@"; do
  if [[ $arg == --report-xunit-xml ]]; then report=true; fi
done

# The classes whose tests hold hundreds of megabytes each.
large=(
  Aggregation.DistinctLanesTests
  Aggregation.FanTests
  Aggregation.GroupCoreTests
  Aggregation.GrowthTests
  Aggregation.LaidPairsTests
  Aggregation.SpreadTurnTests
  Aggregation.WideKeyTableTests
  Dataset.DatasetGranuleReadsTests
  Dataset.DatasetPrefixRunsTests
  Dataset.DatasetTwoPhaseTests
  Dataset.DatasetVariantGranulesTests
  Dataset.DatasetWhereTests
  Dataset.JobReserveTests
  Dataset.JobScratchTests
  Dataset.SpanReaderTests
  Types.Variants.ShreddedVariantBlockTests
)

# The classes that hold a question to a few megabytes.
wall=(Aggregation.MemoryWallTests Aggregation.NeverRefusedTests)
scarce=(Aggregation.InjectedRefusalTests Aggregation.PrefixSpillTests Aggregation.ScarceMemoryTests)
engine=(Aggregation)
datasets=(Dataset Indexes Keys ObjectStorage Sealing)

only_large=() not_large=() only_wall=() only_scarce=() not_held=() only_engine=() not_engine=() only_datasets=() not_datasets=()
for class in "${large[@]}"; do
  only_large+=(--filter-class "Vorticity.Tests.$class")
  not_large+=(--filter-not-class "Vorticity.Tests.$class")
done
for class in "${wall[@]}"; do
  only_wall+=(--filter-class "Vorticity.Tests.$class")
  not_held+=(--filter-not-class "Vorticity.Tests.$class")
done
for class in "${scarce[@]}"; do
  only_scarce+=(--filter-class "Vorticity.Tests.$class")
  not_held+=(--filter-not-class "Vorticity.Tests.$class")
done
for namespace in "${engine[@]}"; do
  only_engine+=(--filter-namespace "Vorticity.Tests.$namespace*")
  not_engine+=(--filter-not-namespace "Vorticity.Tests.$namespace*")
done
for namespace in "${datasets[@]}"; do
  only_datasets+=(--filter-namespace "Vorticity.Tests.$namespace*")
  not_datasets+=(--filter-not-namespace "Vorticity.Tests.$namespace*")
done

# One process, its output prefixed with its name: its tests at a time, then its filters. With pipefail, a failing
# dotnet test fails the run.
arguments=("$@")
run() {
  local name=$1 threads=$2
  shift 2
  local named=()
  if $report; then
    named=(--report-xunit-xml-filename "process32-$name.xunit.xml")
  fi
  dotnet test --project tests/Vorticity.Tests --no-build -c Release --runtime "$runtime" --max-threads "$threads" \
    --filter-not-trait Category=RunsAlone "$@" ${arguments[@]+"${arguments[@]}"} ${named[@]+"${named[@]}"} 2>&1 |
    awk -v prefix="[$name] " '{ print prefix $0; fflush() }'
}

if [[ $processes == all ]]; then processes=large,engine,wall,scarce,datasets,others; fi
pids=()
for process in ${processes//,/ }; do
  case "$process" in
    large) run large 1 "${only_large[@]}" & ;;
    engine) run engine 2 "${only_engine[@]}" "${not_large[@]}" "${not_held[@]}" & ;;
    wall) run wall 2 "${only_wall[@]}" & ;;
    scarce) run scarce 2 "${only_scarce[@]}" & ;;
    datasets) run datasets 2 "${only_datasets[@]}" "${not_large[@]}" & ;;
    others) run others 2 "${not_engine[@]}" "${not_datasets[@]}" "${not_large[@]}" & ;;
    *)
      echo "no process of that name: $process" >&2
      exit 2
      ;;
  esac
  pids+=($!)
done

status=0
for pid in "${pids[@]}"; do
  wait "$pid" || status=1
done
exit $status
