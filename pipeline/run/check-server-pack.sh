#!/usr/bin/env bash
# The server pack holds only the components that a server gets, no .exe (rented hosts block them), each file the runtime zip's bytes at its
# manifest path, safe names, sorted, one time, and a second build of it has the same bytes; the systemd units beside it are the source's.
set -euo pipefail
source pipeline/run/runtime-version.sh
source pipeline/run/release-time.sh
runtime=$PIPE_IN/release/runtime
cp "$runtime/kiln-server-$version.zip" "$TMPDIR"/   # the second build is made beside it
python3 tools/release/lib/serverpack.py check "$TMPDIR/kiln-server-$version.zip" --runtime "$runtime/kiln-runtime-$version.zip" \
  --readme tools/release/templates/KILN-SERVER-README.txt --version "$version" --epoch "$SOURCE_DATE_EPOCH"
# serverpack.py compares the two zips. Also require the pinned archive even if both left it out.
pin=$(sed -n 's/^SHA256=//p' tools/package/fetch-python.sh)
[[ $(unzip -p "$TMPDIR/kiln-server-$version.zip" kiln/cooktools/python.zip | sha256sum | cut -d' ' -f1) == "$pin" ]] \
  || { echo "server pack lacks the pinned Python archive" >&2; exit 1; }
for u in kiln@.service kiln-backup@.service kiln-backup@.timer kiln-control@.service; do
  cmp "runner/systemd/$u" "$runtime/$u" || { echo "runtime/$u missing or not the source's"; exit 1; }
done
echo "systemd units: OK"
