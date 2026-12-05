#!/usr/bin/env bash
# Every file we write, read back by Vortex Rust and compared scalar by scalar.
#
#   bench/crosscheck.sh
#
# Two steps that were only ever run by hand, which is how three documents came to claim a green
# cross-check while it was red: the .NET side writes the whole corpus out, the Rust side reads each
# file and compares it against the reference's own. Exit is non-zero when a file disagrees.
#
# A file the REFERENCE cannot read on its own side is skipped and named, not failed: the corpus
# deliberately carries one written with editions off, and the verifier deliberately pins editions.
#
# Then the type and encoding matrix: one table of every .NET type a record maps, written under every
# encoding hint, each file compared against its canonical twin. The corpus holds the reference's
# files, so it cannot show an encoding the reference never writes; the matrix does.
#
# Then the objects a dataset's jobs write, its columns against object dictionaries and chunked apart,
# its synopses beside them, each read by the reference and compared as a multiset of rows with its twin
# written plainly, then filtered on each column, its zone maps pruning as those of a file the reference
# writes of the same rows do; and the partial of a question over them, read whole.
#
# Last, the shredded variants we write, fuzzed documents under random shreddings and the objects a
# job shreds by its cost model, each read by the reference and compared row by row with its twin
# written whole, integers widened and null fields left out on both sides.
#
# Needs cargo. About eight minutes on a warm build, three of them writing and five the reference
# reading everything back, which is why it is not in bench/gate.sh by default --
# `bench/gate.sh --crosscheck` adds it when you want it.
set -uo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
# dotnet test takes its runner from the global.json of the directory it starts in: from anywhere else
# it falls back to VSTest, which knows no --filter-class and stops on MSB1001.
cd "$root"
out="${VORTICITY_WRITE_CORPUS:-${TMPDIR:-/tmp}/vorticity-crosscheck}"
matrix="${VORTICITY_WRITE_MATRIX:-${TMPDIR:-/tmp}/vorticity-crosscheck-matrix}"
objects="${VORTICITY_WRITE_OBJECTS:-${TMPDIR:-/tmp}/vorticity-crosscheck-objects}"
shredded="${VORTICITY_WRITE_SHREDDED:-${TMPDIR:-/tmp}/vorticity-crosscheck-shredded}"

echo "writing the corpus to $out, the matrix to $matrix, a dataset's objects to $objects and shredded variants to $shredded"
rm -rf "$out" "$matrix" "$objects" "$shredded"
VORTICITY_WRITE_CORPUS="$out" dotnet test "$root/Vorticity.slnx" -c Release \
    --filter-method '*WritesTheCorpusOutForTheRustCrossCheck*' > "${out}.log" 2>&1 || {
    echo "the corpus could not be written:" >&2; tail -20 "${out}.log" >&2; exit 1; }
VORTICITY_WRITE_MATRIX="$matrix" dotnet test "$root/Vorticity.slnx" -c Release \
    --filter-class '*TypeEncodingMatrixTests*' > "${matrix}.log" 2>&1 || {
    echo "the matrix could not be written:" >&2; tail -20 "${matrix}.log" >&2; exit 1; }
VORTICITY_WRITE_OBJECTS="$objects" dotnet test "$root/Vorticity.slnx" -c Release \
    --filter-method '*WritesDatasetObjectsOutForTheRustCrossCheck*' > "${objects}.log" 2>&1 || {
    echo "the dataset's objects could not be written:" >&2; tail -20 "${objects}.log" >&2; exit 1; }
VORTICITY_WRITE_SHREDDED="$shredded" dotnet test "$root/Vorticity.slnx" -c Release \
    --filter-method '*WritesShreddedVariantsOutForTheRustCrossCheck*' \
    --filter-method '*WritesJobObjectsOutForTheRustCrossCheck*' > "${shredded}.log" 2>&1 || {
    echo "the shredded variants could not be written:" >&2; tail -20 "${shredded}.log" >&2; exit 1; }

cd "$root/tools/conformance-gen"
cargo run --release --example verify_written -- "$root/tests/Vorticity.Conformance/corpus" "$out" || exit 1
cargo run --release --example verify_objects -- "$objects" || exit 1
cargo run --release --example scan_files -- "$objects/partials" || exit 1
cargo run --release --example verify_shredded -- "$shredded" || exit 1

status=0
for variant in "$matrix"/*/; do
    name="$(basename "$variant")"
    [ "$name" = reference ] && continue
    echo "matrix, $name:"
    cargo run --quiet --release --example verify_written -- "$matrix/reference" "$variant" || status=1
done

exit $status
