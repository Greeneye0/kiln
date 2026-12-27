#!/usr/bin/env bash
# One native host suite, a shell or Python script: native-suite.sh PATH. It gets g++ 16 with a cache of objects, and an empty $KILN_OUT.
# Exit 77 means that the suite skipped itself; the report says so. Lines that name a part it left out are in the report too, in the words that
# the suites have for it: "SKIP …", "name: SKIP …", "…: skipped", "… checks skipped", "… is not checked".
set -uo pipefail
. pipeline/run/host-compilers.sh

same_names "$1" || exit 1

# The sources are read only here, and a person's are not: a suite may change what it copies out of them with cp.
cat >"$TMPDIR/bin/cp" <<EOF
#!/bin/sh
$(command -v cp) "\$@" || exit
for to; do :; done
case \$(realpath -- "\$to") in
  "$(realpath "$PIPE_SRC")"/*) ;;
  *) chmod -R u+w -- "\$to" ;;
esac
EOF
chmod +x "$TMPDIR/bin/cp"

# As these suites have always run on the build machines: no search for leaks at the end, and addresses that ThreadSanitizer can live with
export ASAN_OPTIONS=detect_leaks=0
calm=(setarch "$(uname -m)" -R)
"${calm[@]}" true 2>/dev/null || calm=()
case $1 in *.py) by=python3 ;; *) by=bash ;; esac
TMPDIR=$room/tmp "${calm[@]}" "$by" "$room/src/$1" 2>&1 | tee "$TMPDIR/said"
rc=${PIPESTATUS[0]}
python3 - "$TMPDIR/said" "$rc" "$(compiler_facts)" >"$PIPE_REPORT" <<'PY'
import json, re, sys
LEFT = re.compile(r"SKIP(PED)?\b|\S+: SKIP\b|(?!PASS|FAIL|ok\b|--|\[|(.*\D)?0 skipped$).*(: skipped\b|\(skipped |\bskipped\)?\.?$|\b(is|are|was|were) not (checked|run)\b|: not checked\b)")
said = [x.strip() for x in open(sys.argv[1], encoding="utf-8", errors="replace") if x.strip()]
report = {"facts": {"compiler": json.loads(sys.argv[3])}}
left = [x.removeprefix("SKIP").lstrip(" :")[:300] for x in said if LEFT.match(x)]
if left:
    report["facts"]["left_out"] = left[:20]
    if sys.argv[2] == "0":
        report["message"] = f"left out: {left[0]}" + (f" and {len(left) - 1} more" if left[1:] else "")
if sys.argv[2] == "77":
    why = (said or ["it said nothing"])[-1][:300]
    report |= {"verdict": "PASS", "message": f"skipped itself: {why}", "tests": {"run": 0, "skipped": 1, "why": {why: 1}}}
elif sys.argv[2] != "0":
    report["message"] = f"exit {sys.argv[2]}: {(said or ['it said nothing'])[-1][:300]}"
json.dump(report, sys.stdout)
PY
((rc == 77)) && exit 0
exit "$rc"
