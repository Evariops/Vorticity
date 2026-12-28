# Vendored upstream schemas

Verbatim copies of the files that define the Vortex wire format, taken from the
[upstream repository](https://github.com/vortex-data/vortex). They are the authoritative
source for every tag number, field order and wire type in this implementation: transcribe from
these files, never from documentation prose and never from memory.

They are Apache-2.0 licensed and remain the copyright of the Vortex contributors — see
[NOTICE](../NOTICE).

Pinned to tag **`0.99.0`**, the version that wrote the conformance corpus, which `CorpusPinTests` holds it to: moving one means moving both. The corpus's version is the one its generator pins in [`tools/conformance-gen/Cargo.toml`](../tools/conformance-gen/Cargo.toml), and CI fails a pull request that moves that pin without writing the corpus again.

| Vendored path | Upstream path up to `0.86.1` | Upstream path from `0.90.0` (`0.99.0` too), and on `develop` |
|---|---|---|
| `flatbuffers/dtype.fbs` | `vortex-flatbuffers/flatbuffers/vortex-dtype/dtype.fbs` | `vortex-array/flatbuffers/vortex-dtype/dtype.fbs` |
| `flatbuffers/array.fbs` | `vortex-flatbuffers/flatbuffers/vortex-array/array.fbs` | `vortex-array/flatbuffers/vortex-array/array.fbs` |
| `flatbuffers/layout.fbs` | `vortex-flatbuffers/flatbuffers/vortex-layout/layout.fbs` | `vortex-layout/flatbuffers/vortex-layout/layout.fbs` |
| `flatbuffers/footer.fbs` | `vortex-flatbuffers/flatbuffers/vortex-file/footer.fbs` | `vortex-file/flatbuffers/vortex-file/footer.fbs` |
| `proto/dtype.proto` | `vortex-proto/proto/dtype.proto` | `vortex-array/proto/dtype.proto` |
| `proto/scalar.proto` | `vortex-proto/proto/scalar.proto` | `vortex-array/proto/scalar.proto` |
| `proto/expr.proto` | `vortex-proto/proto/expr.proto` | `vortex-array/proto/expr.proto` |

Upstream relocated these after 0.86.1. The **contents are byte-identical across the move** (verified by diffing both refs), so this is a path change and not a format change. `refresh.sh` tries the pinned layout and falls back to the newer one, which is what lets `./refresh.sh develop` still work as a drift check.

From 0.86.1 to 0.90.0, the one change is in `proto/expr.proto`, which adds the options of three expressions (`uncompressed_size_in_bytes`, `list_contains`, `replace_time_zone`) that this library does not read. The flatbuffers schemas and the editions are unchanged.

From 0.90.0 to 0.93.0, `footer.fbs` appends four fields to `FileStatistics` after `field_stats`: `aggregate_specs`, `aggregate_sets`, `entry_sets` and `partials`, the aggregates of every field in post-order, nested structs included, which a writer adds only when asked. `expr.proto` drops `UncompressedSizeInBytesOpts` again, and `editions/family.toml` rewords its description, since a new core object is now tried first in the `UNSTABLE` draft edition 0.93.0 adds. The frozen core editions are unchanged. This library reads `field_stats`, which 0.93.0 still writes, and skips the appended fields as a flatbuffers reader skips any field it does not know.

From 0.93.0 to 0.95.0, `footer.fbs` changes in one comment, the postscript's ceiling stated as 65527 bytes, the figure the code has always enforced. `expr.proto` splits the options of `vortex.binary` into those of `vortex.compare`, `vortex.boolean` and `vortex.numeric`, keeps `BinaryOpts` for the expressions written before, and adds the options of `vortex.change_time_unit` and `vortex.convert_time_zone`. This library reads no serialized expression. The editions are unchanged: 0.95.0 adds the `preview2026.11.0` edition and moves `fastlanes.delta` into `preview2026.08.0`, and neither is a frozen core edition, so neither is vendored.

From 0.95.0 to 0.99.0, `dtype.fbs` and `dtype.proto` add a dtype, `FixedSizeBinary`, which no core edition holds and this library does not read. `expr.proto` adds the order a comparison takes (`CompareMode`) and the options of `vortex.is_compound_sorted` and `vortex.variant_pack`, among expressions this library does not read. `editions/core2025.06.0.toml` states 0.42.0 as the first library to read that edition, where it stated 0.40.0, and its members are unchanged. The two rolling editions lose their dates, `preview` and `unstable`, and neither is vendored.

## Not verbatim, but derived

| File | What it is |
|---|---|
| [`METADATA.md`](METADATA.md) | The per-encoding metadata messages, **transcribed**. They are not `.proto` files upstream — they are `prost` derive structs declared next to each encoding — so there is nothing to copy verbatim. Each message records the upstream Rust path it came from. The tag numbers are the contract. |
| [`editions/`](editions/) | The seven frozen `core` edition manifests, verbatim TOML. These are the authoritative scope list: which array / layout / dtype / aggregate ids are legal in which edition, and the minimum upstream library version that can read each. The writer derives its candidate scheme list from these *before* sampling ([docs/design/90-registry.md](../docs/design/90-registry.md)). |

What the transcription establishes for this library is summed up at the end of `METADATA.md`.

## Refreshing

```sh
./refresh.sh                 # the pinned tag - reproduces exactly what is checked in
./refresh.sh develop         # upstream tip, as a drift check
git diff -- spec/            # a non-empty diff is upstream format drift: read it before merging
```

A change here is a format change. It must be reviewed against
[docs/design/90-registry.md](../docs/design/90-registry.md) and the conformance corpus regenerated
([docs/design/04-conformance.md](../docs/design/04-conformance.md) §3), not merged on the grounds that the build
still passes.

Pinned to tag `0.99.0` (commit `f2139052d2`), the ref `editions/` comes from too. `METADATA.md` was derived at `0.86.1` and holds at `0.99.0`, which adds one field to it, `logical_stats` of `vortex.zoned`: every array metadata payload of the corpus regenerated with `0.99.0` parses and serializes back byte for byte.
