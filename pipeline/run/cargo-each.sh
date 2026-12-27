#!/usr/bin/env bash
# One cargo command for several packages, each with its own features: cargo-each.sh check --locked -- '-p a --lib' '-p b'
# All of them run, and each that is red is named. What follows a -- in one of them is for its tests: '-p a -- --skip that_test'.
# Tests run in a writable copy of the sources (they copy files and change the copies), with every crate of the lock file on the
# disk (some ask cargo about them, offline).
set -uo pipefail
[[ -n ${KILN_CARGO_HELD:-} ]] || exec pipeline/run/cargo.sh "$0" "$@"   # one build folder for all of them
words=()
while [[ $1 != -- ]]; do words+=("$1"); shift; done
shift
infra() { echo "{\"verdict\": \"INFRA\", \"message\": \"$1\"}" >"$PIPE_REPORT"; exit 1; }
if [[ ${words[0]} == test ]]; then
  { cp -r . "$TMPDIR/tree" && chmod -R u+w "$TMPDIR/tree" && cd "$TMPDIR/tree"; } || infra "the sources could not be copied"
  for args in "$@"; do
    [[ $args =~ --manifest-path\ ([^ ]+) ]] && of=("${BASH_REMATCH[@]}") || of=()
    pipeline/run/cargo.sh cargo fetch --locked ${of:+--manifest-path "${of[1]}"} 2>&1 | tee "$TMPDIR/fetch"
    ((PIPESTATUS[0])) && ! grep -q "lock file" "$TMPDIR/fetch" && infra "the crates could not be fetched"
  done
fi
bad=() said=()
for args in "$@"; do
  read -ra argv <<<"$args"
  echo "== cargo ${words[0]} $args"
  said+=("$TMPDIR/said.${#said[@]}")
  pipeline/run/cargo.sh cargo "${words[@]}" "${argv[@]}" 2>&1 | tee "${said[-1]}"
  ((PIPESTATUS[0])) && bad+=("cargo ${words[*]} $args")
done
# What was red stands above what the later commands say: the names go into the report, and the tests' own words come once more at the end
python3 -IS - "$PIPE_REPORT" "${#bad[@]}" "${bad[@]}" "${said[@]}" <<'PY'
import collections, json, re, sys
report, n = sys.argv[1], int(sys.argv[2])
bad, text = sys.argv[3:3 + n], "".join(open(f, encoding="utf-8", errors="replace").read() for f in sys.argv[3 + n:])
red = list(dict.fromkeys(x for names in re.findall(r"^failures:\n((?:    \S.*\n)+)", text, re.M) for x in re.findall(r"^    (.+)$", names, re.M)))
counts = [sum(map(int, x)) for x in zip(*re.findall(r"^test result: \S+ (\d+) passed; (\d+) failed; (\d+) ignored;", text, re.M))]
out = {"findings": [{"test": x, "message": f"red: {x}"} for x in red] + [{"message": x} for x in bad]}
if counts:
    why = collections.Counter(x or "ignored, no reason given" for x in re.findall(r"^test .+ \.\.\. ignored(?:, (.+))?$", text, re.M))
    out["tests"] = {"run": counts[0] + counts[1], "skipped": counts[2], **({"why": why} if why else {})}
if bad:
    out["message"] = f"red: {', '.join(red[:8])}{f' and {len(red) - 8} more' if len(red) > 8 else ''}" if red else f"red: {'; '.join(bad)}"
    for x in re.findall(r"^failures:\n\n(---- .*?)^failures:$", text, re.M | re.S):
        print(x[-6000:])
json.dump(out, open(report, "w", encoding="utf-8"))
PY
((${#bad[@]} == 0))
