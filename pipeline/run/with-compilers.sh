#!/usr/bin/env bash
# Runs a test that compiles for this machine: with-compilers.sh PROGRAM ARG... TEST. It gets the compilers of host-compilers.sh and their cache
# of objects, and what they did is in the step's report beside the test's own words.
set -uo pipefail
. pipeline/run/host-compilers.sh
same_names "${!#}" || exit 1
TMPDIR=$room/tmp "$@"
rc=$?
python3 - "$PIPE_REPORT" "$(compiler_facts)" <<'PY'
import json, os, sys
report = json.load(open(sys.argv[1], encoding="utf-8")) if os.path.exists(sys.argv[1]) and os.path.getsize(sys.argv[1]) else {}
report.setdefault("facts", {})["compiler"] = json.loads(sys.argv[2])
with open(sys.argv[1], "w", encoding="utf-8") as f:
    json.dump(report, f)
PY
exit "$rc"
