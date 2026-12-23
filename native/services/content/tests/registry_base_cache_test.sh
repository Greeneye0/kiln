#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.content registry stage: B2 per-resource base cache, build-time decoder fingerprint, KBC1 binary
# integrity guards, and multi-process / OS failure tests on the host (ASan/UBSan).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/../../../.." && pwd)
: "${KILN_OUT:?set KILN_OUT to the build directory}"
out=$KILN_OUT/content-tests
mkdir -p "$out"

echo "== base-fingerprint-script-test (host)"
python3 -I - "$repo" "$out/fp-test-repo" <<'PY'
import os, shutil, subprocess, sys

repo, tmp = sys.argv[1], sys.argv[2]
if os.path.exists(tmp):
    shutil.rmtree(tmp)
os.makedirs(tmp)

fp_script = os.path.join(repo, "native/cmake/base_fingerprint.py")

def copy_rel(rel):
    src = os.path.join(repo, rel)
    dst = os.path.join(tmp, rel)
    os.makedirs(os.path.dirname(dst), exist_ok=True)
    shutil.copy2(src, dst)

# Copy all required files into temp mirror.
sys.path.insert(0, os.path.dirname(fp_script))
import base_fingerprint
for rel in base_fingerprint.EXPLICIT_FILES:
    copy_rel(rel)
for name in os.listdir(os.path.join(repo, "regmap/common")):
    if name.endswith(".json"):
        copy_rel(os.path.join("regmap/common", name))
copy_rel("VERSION")

def run_fp():
    return subprocess.check_output([sys.executable, "-I", fp_script, "--print", tmp], text=True).strip()

base = run_fp()
assert len(base) == 64 and all(c in "0123456789abcdef" for c in base), f"bad base fp: {base}"

# Changing VERSION alone must NOT change the decoder fingerprint.
with open(os.path.join(tmp, "VERSION"), "a", encoding="utf-8") as f:
    f.write("\n")
assert run_fp() == base, "VERSION must not change decoder fingerprint"

# Each required category MUST change the fingerprint.
for label, rel in [
    ("decoder source", "native/services/content/registry/model.cpp"),
    ("ids.lock.json", "schema/registry/ids.lock.json"),
    ("schema.g.h", "native/services/content/registry/schema.g.h"),
    ("regmap/common file", "regmap/common/items.json"),
]:
    p = os.path.join(tmp, rel)
    orig = open(p, "rb").read()
    open(p, "wb").write(orig + b"\n")
    changed = run_fp()
    assert changed != base, f"mutating {label} ({rel}) did not change fingerprint"
    open(p, "wb").write(orig)
    assert run_fp() == base, f"restoring {label} did not restore fingerprint"

# Adding a new regmap/common/*.json MUST change the fingerprint.
extra = os.path.join(tmp, "regmap/common/zzz_extra_test.json")
open(extra, "wb").write(b"{}\n")
assert run_fp() != base, "adding regmap/common file did not change fingerprint"
os.remove(extra)
assert run_fp() == base, "removing extra regmap/common file did not restore fingerprint"

shutil.rmtree(tmp)
print("base-fingerprint-script-test: 7 checks passed")
PY

. "$here/regmap_fixture.sh"
regmap=$(regmap_fixture "$out")
echo "== registry-base-cache-test (host, ASan/UBSan)"
r=$here/../registry
python3 -I "$repo/native/cmake/base_fingerprint.py" "$repo" "$out/generated/kiln_base_fingerprint.h"
mkdir -p "$out/objs-b2"
cflags=(-std=c++20 -pthread -O1 -g -Wall -Wextra -Wno-unused-function -Wno-missing-field-initializers -D__fastcall=
        -ffunction-sections -fdata-sections -fsanitize=address,undefined -fno-sanitize-recover=undefined
        -I"$out/generated" -I"$here/host" -I"$here/../../../core/abi" -I"$here/../../../third_party")
srcs=("$here/registry_base_cache_test.cpp" "$here/registry_model_fakes.cpp" "$r/stage.cpp" "$r/base_parts.cpp" "$r/base_early.cpp"
      "$r/declared.cpp" "$r/plan_cache.cpp" "$r/archive_journal.cpp" "$r/replay.cpp" "$r/boot_bridge.cpp"
      "$r/model.cpp" "$r/regmap.cpp" "$r/ir.cpp" "$r/compose.cpp" "$r/saves.cpp" "$r/report.cpp"
      "$r/formulas.cpp" "$here/../gear.cpp")
objs=()
pids=()
for src in "${srcs[@]}"; do
  obj="$out/objs-b2/$(basename "$src" .cpp).o"
  objs+=("$obj")
  while (( $(jobs -rp | wc -l) >= 4 )); do wait -n; done
  g++ "${cflags[@]}" -c "$src" -o "$obj" &
  pids+=($!)
done
for p in "${pids[@]}"; do wait "$p"; done
g++ -pthread -fsanitize=address,undefined -Wl,--gc-sections "${objs[@]}" -o "$out/registry-base-cache-test"
ASAN_OPTIONS=detect_leaks=0 "$out/registry-base-cache-test" "$regmap"
