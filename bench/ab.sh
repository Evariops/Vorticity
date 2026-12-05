#!/usr/bin/env bash
# One process, one clock, two builds of the library.
#
#   bench/ab.sh <before-commit> [--after <commit>] <file> [scenario…]
#
# Builds the OTHER side in a git worktree of <commit>, then runs both against one clock with the
# rounds interleaved and the ratio taken per round, exactly as --ratio-check does against Rust.
#
#   bench/ab.sh HEAD~1 --after HEAD tests/.../utf8_nonnull_r8193.vortex fullscan
#
# Without --after the other side is the working build, which answers "how much faster are we now" --
# every commit since, not the one being judged. A perf change is judged against its own parent, so
# --after, with that parent as <before-commit>, is the form that actually judges a change.
#
# THE SCENARIO PROJECT IS COPIED INTO THE WORKTREE, and that is the load-bearing trick: a commit
# from before it existed has no such assembly, and asking every past commit to have carried one
# would make the tool useless on exactly the history it is for. Today's scenarios, that commit's
# library. If a scenario stops compiling against an old library, that is the answer: the API moved,
# and the two builds are not measuring the same thing anyway.
#
# The worktree lands under bench/.ab/ (git-ignored) and is removed on exit.
set -uo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
[ $# -ge 2 ] || {
    echo "usage: bench/ab.sh <before-commit> [--after <commit>] <file> [scenario…]" >&2; exit 2; }
before_commit="$1"; shift
after_commit=""
if [ "${1:-}" = "--after" ]; then after_commit="$2"; shift 2; fi
[ $# -ge 1 ] || { echo "usage: bench/ab.sh <before-commit> [--after <commit>] <file> …" >&2; exit 2; }
file="$1"; shift

project="Vorticity.Benchmarks.Scenarios"
trees=()
# A worktree stays REGISTERED after its directory is deleted, so `rm -rf` alone makes the next run
# fail with "already exists" and leaves the entry `prunable` forever. Remove then prune, both here
# and before creating one.
cleanup() {
    for t in "${trees[@]:-}"; do
        [ -n "$t" ] && git -C "$root" worktree remove --force "$t" > /dev/null 2>&1
    done
    git -C "$root" worktree prune > /dev/null 2>&1
}
trap cleanup EXIT
source "$root/bench/leftover-trees.sh"
say_leftover_trees "$root"

# Builds <commit> in a throwaway worktree with TODAY'S scenario project copied in, and sets
# `side_dir` to the output directory.
#
# IT SETS A VARIABLE RATHER THAN ECHOING ONE, because `$(build_side …)` would run it in a subshell
# and the list of worktrees to remove would die with that subshell -- which is how the first version
# of this script left three of them registered behind it.
side_dir=""
build_side() {
    local commit="$1" label="$2" sha tree
    sha="$(git -C "$root" rev-parse --short "$commit")" || return 1
    tree="$root/bench/.ab/$label-$sha"
    echo "$label: $sha $(git -C "$root" log -1 --format=%s "$sha")"
    git -C "$root" worktree remove --force "$tree" > /dev/null 2>&1
    rm -rf "$tree"
    git -C "$root" worktree prune > /dev/null 2>&1
    git -C "$root" worktree add --detach "$tree" "$sha" > /dev/null 2>&1 || {
        echo "could not create a worktree at $tree" >&2; return 1; }
    trees+=("$tree")
    # THE DESTINATION IS CLEARED FIRST. `cp -R src dst` copies INTO
    # dst when dst already exists, and every commit since the scenario project was created carries
    # one -- so the copy produced bench/Vorticity.Benchmarks.Scenarios/Vorticity.Benchmarks.
    # Scenarios/, both source trees compiled together, and the build died on 29 errors: five CS0579
    # for duplicated assembly attributes, then CS0101 and CS0111 on every member of ScenarioSet.
    # The script then blamed "the scenario project does not build against <sha>", which is the
    # wrong cause -- the project builds fine, the copy doubled. Replacing rather than merging is
    # also what the trick means: TODAY'S scenarios, that commit's library, with nothing of that
    # commit's own copy left behind.
    rm -rf "$tree/bench/$project"
    cp -R "$root/bench/$project" "$tree/bench/$project"
    rm -rf "$tree/bench/$project/bin" "$tree/bench/$project/obj"
    dotnet build "$tree/bench/$project" -c Release -v q --nologo > "$tree/build.log" 2>&1 || {
        echo "the scenario project does not build against $sha:" >&2
        tail -20 "$tree/build.log" >&2
        return 1; }
    side_dir="$tree/bench/$project/bin/Release/net11.0"
}

echo "building the other side(s)..."
build_side "$before_commit" before || exit 2
before_dir="$side_dir"
after_args=()
if [ -n "$after_commit" ]; then
    build_side "$after_commit" after || exit 2
    after_args=(--after "$side_dir")
fi

# `"${after_args[@]}"` ON AN EMPTY ARRAY IS AN UNBOUND VARIABLE under `set -u` in bash 3.2, which is
# what /bin/bash is on macOS -- so the form WITHOUT --after, the one the header documents first,
# died on "after_args[@]: unbound variable" even once the doubled copy was fixed. The `+` expansion
# is the portable spelling: expand to nothing when unset, to the words when set. Same shape as the
# `"${trees[@]:-}"` in cleanup, and for the same reason.
# TIERING IS PINNED OFF: without it this tool does not measure the code, it measures
# which side the JIT happened to promote. Null controls -- the SAME commit on both sides, library
# identical to the byte -- read 3.177 and 0.294 depending only on how the other side was loaded, one
# side at ~740 us and the other at ~2450. The slow side was WORSE than the scalar fallback (980 us
# with DOTNET_EnableHWIntrinsic=0), which is the signature of vectorised code left at tier-0. With
# tiering pinned the same control reads 1.009 [1.003; 1.017], both sides at 781 and 789 us.
#
# It is also what this tool is FOR: an A/B of two builds wants their steady, fully-optimised code,
# not the tier-0 to tier-1 transition. The cost is a slower first call on both sides, paid equally.
DOTNET_TieredCompilation=0 \
dotnet run -c Release --project "$root/bench/Vorticity.Benchmarks" -- \
    --ab "$before_dir" "$root/$file" "$@" ${after_args[@]+"${after_args[@]}"}
