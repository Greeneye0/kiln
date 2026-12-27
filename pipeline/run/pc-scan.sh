#!/usr/bin/env bash
# check-scan.sh with the release's real secrets, which only the PC that signs has. Nothing says what they are, here or in what this prints.
# usage: pc-scan.sh FILE | FOLDER | rest     as check-scan.sh
# KILN_SECRET_FILES: the files that hold them, separated by colons. All must be there: a search for nothing finds nothing.
# KILN_SECRET_SET: a name for what is in them, new when that changes, so that a file is searched again (tools/release/lib/remote-early.sh).
set -euo pipefail
unsure() {
  echo "$1"
  printf '{"verdict": "UNSURE", "message": "%s"}\n' "$1" >"$PIPE_REPORT"
  exit 1
}
IFS=: read -ra secrets <<<"${KILN_SECRET_FILES:-}"
((${#secrets[@]})) && [[ -n ${KILN_SECRET_SET:-} ]] || unsure "no secrets to look for: remote-early.sh gives KILN_SECRET_FILES and KILN_SECRET_SET"
for f in "${secrets[@]}"; do [[ -s $f ]] || unsure "a file with the release's secrets is not there any more"; done
exec pipeline/run/check-scan.sh "$1"
