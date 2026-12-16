#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Run the shipping command over exactly the documents produced for mod authors.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
cd "$here/../../.."
out=${1:?"usage: local-selections.sh <new absolute directory> [--authored|--rehearse]"}
[[ $# == 1 || ( $# == 2 && ( ${2:-} == --authored || ${2:-} == --rehearse ) ) ]] || exit 2
[[ "$out" == /* && ! -e "$out" ]] || { echo "Choose a fresh output directory" >&2; exit 2; }
mkdir -p "$out"
scratch=$(mktemp -d "${KILN_OUT:-${TMPDIR:-/tmp}}/selection.XXXXXXXX")
trap 'rm -rf -- "$scratch"' EXIT
export CARGO_BUILD_JOBS=3 CARGO_PROFILE_DEV_DEBUG=0 CARGO_INCREMENTAL=0
cargo build --locked -p kiln-cli --bin kiln --message-format=json-render-diagnostics > "$scratch/build.jsonl"
python3 -I - "$scratch" <<'PY'
import json, pathlib, shutil, sys
tools = pathlib.Path(sys.argv[1])
with (tools / "build.jsonl").open() as stream:
    built, = (row["executable"] for row in map(json.loads, stream)
              if row.get("executable") and row["target"]["name"] == "kiln")
shutil.copy2(built, tools / "kiln")
PY
bash tools/package/library-check.sh stage "$scratch" --skip-windows --no-zip --artifacts "$scratch/artifacts"
"$scratch/kiln" library checker --verify-bundle
if [[ $# == 2 ]]; then
    KILN_LIBRARY_TEST_CLI="$scratch/kiln" bash "$here/local-authoring.sh" "$out/authoring"
    python3 -I "$here/local-selections.py" "$scratch" "$out"
    if [[ $2 == --rehearse ]]; then
        bash "$here/rehearse-authoring.sh" "$scratch" "$out/authoring"
    fi
    (cd "$out/authoring" && sha256sum -c checksums.sha256)
    exit 0
fi
for group in pack data weather orchard; do
    bash "mods/samples/Community/Local/$group.sh" "$out/$group"
done
bash mods/samples/Community/Local/pack-blocks.sh "$out/blocks"
python3 -I "$here/local-selections.py" "$scratch" "$out"
for group in pack data weather orchard blocks; do
    (cd "$out/$group" && sha256sum -c checksums.sha256)
done
