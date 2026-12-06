#!/usr/bin/env bash
# Everything that can say no, before you push.
#
# A ritual kept in prose is done from memory or not at all. Here it is a command with an exit
# code, so a hook can run it:
#
#   ln -s ../../bench/gate.sh .git/hooks/pre-push
#
# WHAT IT RUNS, and why in this order: the cheap deterministic things first, so a broken build or a
# blown allocation ceiling costs four seconds rather than forty.
#
#   1. the eleven ratchet tests  counts and ceilings, deterministic, ~12 s; the ninth is the
#                                dataset's read budget, asserted through a counting store, its
#                                million objects in a class of their own, the
#                                tenth the work of a group by, counted at one lane, the eleventh
#                                the requests, bytes and allocations of each query path of a
#                                dataset of periods
#   2. --ffi-check               ours and the reference agree on row counts, < 1 s
#   3. --ratio-check             every ratio against the reference, key order included, ~45 s,
#                                after a canary that says whether the machine is in the state the
#                                tables were set in (bench/Vorticity.Benchmarks/Canary.cs); out of
#                                it, the verdicts are printed and the step exits 3
#
# All three run on one build made first, with no build server left running.
#
# WHAT IT DOES NOT RUN, and these are decisions rather than omissions:
#
# * `--throughput <touched families>`, the obvious candidate. That narrow form measures +29% on
#   `fsst` against the full run -- a stable bias, not dispersion -- which puts it OVER its ceiling
#   on a healthy repository. A gate that cries wolf gets disabled. `gate.sh --throughput` runs the
#   FULL axis (54 s) for when the corpus is present and you want it.
# * The BenchmarkDotNet classes. They are a direction, not a gate, and 59 seconds of them
#   would double this script for a number nobody can fail on.
# * `--throughput --write --check`, about 90 s with its second-process confirmation; it has its
#   own reference table, and the checks a change passes before it commits run it apart.
# * The Rust cross-check, which needs cargo and a minute: `gate.sh --crosscheck` adds it, and
#   `bench/crosscheck.sh` runs it alone.
#
# A RED RATIO IS NOT BELIEVED THE FIRST TIME while the axes are this close to their margins: the
# script says so and tells you to replay. Two reds out of three is a regression; one is noise, and
# either way it is data.
set -uo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
# dotnet test takes its runner from the global.json of the directory it starts in, not from the
# solution it is handed: started anywhere else it falls back to VSTest, which knows no
# --filter-class and stops on MSB1001, a red ratchet step with nothing broken.
cd "$root"
project="$root/bench/Vorticity.Benchmarks"
throughput=0
crosscheck=0
for flag in "$@"; do
    [ "$flag" = "--throughput" ] && throughput=1
    [ "$flag" = "--crosscheck" ] && crosscheck=1
done

ratchets=(PathAllocationTests ScanAllocationTests WriteAllocationTests WrittenSizeTests
          FlatLayoutDecodeCountTests RoundTripCountTests LiveMemoryTests CorpusCoverageTests
          DatasetBudgetTests DatasetScaleBudgetTests WorkCounterTests QueryPathBudgetTests)

failed=()
step() {
    local name="$1"; shift
    local start elapsed
    start=$SECONDS
    if "$@" > "/tmp/gate-$$.log" 2>&1; then
        elapsed=$((SECONDS - start))
        printf '  ok   %-28s %3ds\n' "$name" "$elapsed"
    else
        elapsed=$((SECONDS - start))
        printf '  FAIL %-28s %3ds\n' "$name" "$elapsed"
        sed 's/^/       /' "/tmp/gate-$$.log" | tail -25
        failed+=("$name")
    fi
    rm -f "/tmp/gate-$$.log"
}

echo "gate: $(git -C "$root" rev-parse --short HEAD)$(git -C "$root" diff --quiet || echo ' (dirty)')"

# ONE BUILD, THEN NO BUILD SERVER. Every step after it runs with --no-build, and the compiler server
# and the MSBuild nodes a build leaves behind are shut down first: left running, they kept the load at
# 9 through the gate that followed (2026-12-05). -p:Measure=true is the ratchets' (half of them
# measure allocations, which a plain `dotnet test` leaves out); it changes nothing else it builds.
step "build" dotnet build "$root/Vorticity.slnx" -c Release -p:Measure=true -v q --nologo
dotnet build-server shutdown > /dev/null 2>&1
if [ ${#failed[@]} -gt 0 ]; then
    echo "gate: the build is red, nothing else ran."
    exit 1
fi

# One `--filter-class` per class: the flag repeats, and a comma-separated list matches nothing at
# all (exit 5, "zero tests ran") rather than erroring, which is exactly how a gate silently stops
# gating.
filter=()
for class in "${ratchets[@]}"; do filter+=(--filter-class "*$class"); done
step "ratchets (${#ratchets[@]} classes)" \
    dotnet test "$root/Vorticity.slnx" -c Release -p:Measure=true --no-build "${filter[@]}"
step "--ffi-check" dotnet run --no-build -c Release --project "$project" -- --ffi-check
step "--ratio-check" dotnet run --no-build -c Release --project "$project" -- --ratio-check
[ "$throughput" = 1 ] && step "--throughput --check" \
    dotnet run --no-build -c Release --project "$project" -- --throughput --check
[ "$crosscheck" = 1 ] && step "cross-check (cargo)" "$root/bench/crosscheck.sh"

if [ ${#failed[@]} -eq 0 ]; then
    echo "gate: green in ${SECONDS}s."
    exit 0
fi

echo "gate: ${#failed[@]} red (${failed[*]}) in ${SECONDS}s."
case " ${failed[*]} " in
    *--ratio-check*|*--throughput*)
        echo "A ratio gate is red. If its canary said MACHINE NOT IN STATE, run it again on a quiet" \
             "machine. Otherwise replay it twice before believing it: two of three is a regression," \
             "one of three is noise." ;;
esac
exit 1
