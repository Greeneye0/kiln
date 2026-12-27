#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.content (the Gate, DESIGN 3.5, risk R2): the store with its stack band against the store before the Gate ("fold_legacy":
# c97f27ca, the reviewed J3c with its stand-in band, whose store has no change of the Gate's; review of G2: before, 0e2e1cf4, which
# had no stand-in band to compare): 10,000 generated generation-0 layer sets through both must give the same trace, byte for byte
# (memory, folds, conflicts, skipped writes). The old store gets today's two changes to re-evaluation first (below). Its files
# are fixtures/before/ (a test sees no history of the repository); STORE_FOLD_LEGACY=<commit> takes another one's, with git. Needs python3. Host, ASan/UBSan.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:?set KILN_OUT to the build directory}"
out=$KILN_OUT/content-tests/store-fold-legacy
mkdir -p "$out/legacy"
echo "== store-fold-legacy-test (host)"
legacy=${STORE_FOLD_LEGACY:-c97f27ca}
for f in store.cpp content.h; do
  kept=$here/fixtures/before/${f%.*}.$legacy.txt
  if [[ -f $kept ]]; then cat "$kept" > "$out/legacy/$f"; else git -C "$here" show "$legacy:native/services/content/$f" > "$out/legacy/$f"; fi
done
# The reference with today's two deliberate changes to when an entry's formulas are evaluated again (737955b05, 18c29f480), and
# nothing else, so everything else is still compared byte for byte:
#  - a bug fix: c97f27ca's put_layer reads l->eval after std::sort has moved the layers, so when the put layer sorts below one
#    already there it looks at another layer. A registry formula put under a code layer went unindexed (the entry's later puts
#    never evaluated it again), and a pack put under a formula was taken for a formula (the entry's formulas were not evaluated
#    again). Today's store decides on the put itself.
#  - a slot whose formula layers are all gone is no longer flushed again with its entry's formulas (737955b05: the index holds
#    the slots that have one). Its bytes are the same either way; the extra flush only noticed another writer's bytes there
#    (a skipped write) before the slot's own next flush does.
python3 -I - "$out/legacy/store.cpp" "$legacy" <<'PY'
import sys
path, legacy = sys.argv[1], sys.argv[2]
s = open(path).read()
fixes = {
    "put_layer decides on the put, not on the layer the sort left at its place": [
        ("    l->eval = std::move(eval);\n", "    const bool put_eval = static_cast<bool>(eval);\n    l->eval = std::move(eval);\n"),
        ("    if (l->eval) g_evals[{s.kind, s.id}].insert(addr);\n    else mark_entry_evals(s.kind, s.id, addr);\n",
         "    if (put_eval) g_evals[{s.kind, s.id}].insert(addr);\n    else mark_entry_evals(s.kind, s.id, addr);\n")],
    "an entry's formulas flush only the slots that still hold one": [
        ("        if (s != g_slots.end()) mark(a, s->second);\n",
         "        if (s != g_slots.end() && std::any_of(s->second.layers.begin(), s->second.layers.end(),\n"
         "                                              [](const Layer& l) { return static_cast<bool>(l.eval); }))\n"
         "            mark(a, s->second);\n")],
}
for what, edits in fixes.items():
    if all(s.count(old) == 1 for old, _ in edits):
        for old, new in edits:
            s = s.replace(old, new)
        print(f"reference: {what}")
    elif legacy == "c97f27ca":
        sys.exit(f"store-fold-legacy-test: FAIL: c97f27ca's store.cpp no longer takes the fix ({what})")
    else:
        print(f"reference: as committed ({what}: nothing to change)")
open(path, "w").write(s)
PY
for v in legacy new; do
  if [[ $v == legacy ]]; then hdr=$out/legacy/content.h src=$out/legacy/store.cpp; else hdr=$here/../content.h src=$here/../store.cpp; fi
  g++ -std=c++20 -O1 -g -w -D__fastcall= -ffunction-sections -fdata-sections -fsanitize=address,undefined -fno-sanitize-recover=all \
      -I"$here/host" -I"$here/../../../core/abi" -I"$here/../../../third_party" -DSTORE_HEADER="\"$hdr\"" -DSTORE_SRC="\"$src\"" \
      "$here/store_fold_legacy_test.cpp" -Wl,--gc-sections -o "$out/fold-$v"
  "$out/fold-$v" "${STORE_FOLD_SETS:-10000}" > "$out/trace-$v.txt"
done
sets=$(grep -c '^reset' "$out/trace-new.txt" || true)
flushes=$(grep -c '^flush' "$out/trace-new.txt" || true)
skipped=$(grep -c '<' "$out/trace-new.txt" || true)
((sets && flushes)) || { echo "store-fold-legacy-test: FAIL: the traces hold no set, so nothing was compared"; exit 1; }
if ! cmp -s "$out/trace-legacy.txt" "$out/trace-new.txt"; then
  diff "$out/trace-legacy.txt" "$out/trace-new.txt" | head -20 || true  # head ends diff early (SIGPIPE): the verdict is the line below
  echo "store-fold-legacy-test: FAIL: the new store folds a generation-0 set differently from $legacy's"; exit 1
fi
standins=$(grep -c '^standin' "$out/trace-new.txt" || true)
echo "store-fold-legacy-test: $sets sets ($flushes flushes, $standins stand-in layers, $skipped observations with skipped writes), the same trace as $legacy's (with today's two re-evaluation changes): 1 checks passed"
