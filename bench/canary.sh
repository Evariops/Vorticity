#!/usr/bin/env bash
# Publishes the canary the ratio gates read the machine's state with: the gate's own binary as it stood at one commit,
# with its runtime, kept outside the tree in ~/.local/share/vorticity/canary/<commit>/. See bench/Vorticity.Benchmarks/Canary.cs.
#
#   bench/canary.sh build             the commit Canary.Commit names
#   bench/canary.sh build <commit>    another, before Canary.Commit is moved to it
#
# The build runs in a worktree under bench/.ab/, removed on the way out. Once the binary is published, the standard is
# measured with `dotnet run -c Release --project bench/Vorticity.Benchmarks -- --canary 10`, on a quiet machine, at
# different hours, under the reference binary the tables name.
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$root"

case "${1:-}" in
    build) ;;
    *) echo "usage: bench/canary.sh build [commit]" >&2; exit 2 ;;
esac

commit="${2:-$(sed -n 's/.*const string Commit = "\([0-9a-f]*\)".*/\1/p' bench/Vorticity.Benchmarks/Canary.cs)}"
if [ -z "$commit" ]; then
    echo "No commit given and none found in Canary.cs." >&2
    exit 2
fi

target="$HOME/.local/share/vorticity/canary/$commit"
if [ -x "$target/Vorticity.Benchmarks" ]; then
    echo "already published: $target"
    exit 0
fi

rid="$(dotnet --info | sed -n 's/^ *RID: *//p' | head -1)"
tree="$root/bench/.ab/canary-$commit"
# Published beside the target, then moved into place whole: a publish cut short leaves no executable at the target that
# the check above, and a gate, would take for a complete one.
partial="$target.partial"
rm -rf "$partial"
git worktree add --detach "$tree" "$commit" > /dev/null
trap 'git worktree remove --force "$tree"; rm -rf "$partial"' EXIT

# Self-contained: a binary that took the runtime installed would move with a patch of the SDK.
dotnet publish "$tree/bench/Vorticity.Benchmarks" -c Release -r "$rid" --self-contained -v q --nologo -o "$partial"
rm -rf "$target"
mv "$partial" "$target"
echo "published: $target ($rid)"
