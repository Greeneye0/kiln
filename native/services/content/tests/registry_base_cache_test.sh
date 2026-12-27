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
    shutil.copyfile(src, dst)  # the text alone: the sources may be read only, and this copy is changed below

# Copy all required inputs into temp mirror.
sys.path.insert(0, os.path.dirname(fp_script))
import base_fingerprint
for rel in base_fingerprint.required_inputs(repo):
    copy_rel(rel)
copy_rel("VERSION")

def run_fp(root=tmp):
    return subprocess.check_output([sys.executable, "-I", fp_script, "--print", root], text=True).strip()

base = run_fp()
assert len(base) == 64 and all(c in "0123456789abcdef" for c in base), f"bad base fp: {base}"

# Changing VERSION alone must NOT change the decoder fingerprint.
with open(os.path.join(tmp, "VERSION"), "a", encoding="utf-8") as f:
    f.write("\n")
assert run_fp() == base, "VERSION must not change decoder fingerprint"

# Reproducibility: different checkout path, CRLF line endings, and different file mtimes MUST give identical fingerprint.
tmp_crlf = tmp + "_other_checkout_crlf"
if os.path.exists(tmp_crlf):
    shutil.rmtree(tmp_crlf)
shutil.copytree(tmp, tmp_crlf)
for root_dir, _, files in os.walk(tmp_crlf):
    for fn in files:
        p = os.path.join(root_dir, fn)
        data = open(p, "rb").read().replace(b"\r\n", b"\n").replace(b"\n", b"\r\n")
        open(p, "wb").write(data)
        os.utime(p, (1700000000, 1700000000))
assert run_fp(tmp_crlf) == base, "different checkout path / CRLF / mtime changed fingerprint"
shutil.rmtree(tmp_crlf)

# Each required category MUST change the fingerprint.
for label, rel in [
    ("decoder source", "native/services/content/registry/model.cpp"),
    ("gear formula solver", "native/services/content/gear.cpp"),
    ("ir schema builder", "native/services/content/registry/ir.cpp"),
    ("gamedata header", "native/services/content/gamedata.h"),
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

# Reordering keys in ids.lock.json MUST change the fingerprint.
import json
ids_p = os.path.join(tmp, "schema/registry/ids.lock.json")
ids_orig = open(ids_p, "rb").read()
ids_obj = json.loads(ids_orig.decode("utf-8"))
rev_obj = {k: ids_obj[k] for k in reversed(list(ids_obj.keys()))}
open(ids_p, "wb").write(json.dumps(rev_obj, indent=2).encode("utf-8"))
assert run_fp() != base, "reordering ids.lock.json did not change fingerprint"
open(ids_p, "wb").write(ids_orig)
assert run_fp() == base, "restoring ids.lock.json did not restore fingerprint"

# Changing a sigdb reflection layout offset MUST change the fingerprint; an unrelated sigdb symbol must NOT.
sig_p = os.path.join(tmp, "sigdb/symbols/server.d/content.json")
sig_orig = open(sig_p, "rb").read()
sig_doc = json.loads(sig_orig.decode("utf-8"))
sig_doc["constants"]["content/type.hash"]["value"] = 999
open(sig_p, "wb").write(json.dumps(sig_doc).encode("utf-8"))
assert run_fp() != base, "mutating sigdb reflection constant did not change fingerprint"
sig_doc = json.loads(sig_orig.decode("utf-8"))
sig_doc["constants"]["unrelated/hook.offset"] = {"value": 123}
open(sig_p, "wb").write(json.dumps(sig_doc).encode("utf-8"))
assert run_fp() == base, "unrelated sigdb constant unexpectedly changed fingerprint"
open(sig_p, "wb").write(sig_orig)
assert run_fp() == base, "restoring sigdb reflection constant did not restore fingerprint"

# Adding a new regmap/common/*.json MUST change the fingerprint.
extra = os.path.join(tmp, "regmap/common/zzz_extra_test.json")
open(extra, "wb").write(b"{}\n")
assert run_fp() != base, "adding regmap/common file did not change fingerprint"
os.remove(extra)
assert run_fp() == base, "removing extra regmap/common file did not restore fingerprint"

# Adding a new #include in a decoder source automatically tracks the header, and an unclassified sibling .cpp FAILS LOUDLY!
mod_p = os.path.join(tmp, "native/services/content/registry/model.cpp")
mod_orig = open(mod_p, "rb").read()
extra_h = os.path.join(tmp, "native/services/content/registry/zzz_helper_test.h")
extra_cpp = os.path.join(tmp, "native/services/content/registry/zzz_helper_test.cpp")
open(extra_h, "wb").write(b"#pragma once\n")
open(mod_p, "wb").write(b'#include "zzz_helper_test.h"\n' + mod_orig)
assert run_fp() != base, "adding new included header did not change fingerprint"
open(extra_cpp, "wb").write(b"// unclassified sibling\n")
r_sib = subprocess.run([sys.executable, "-I", fp_script, "--print", tmp], capture_output=True, text=True)
assert r_sib.returncode != 0 and "unclassified sibling" in r_sib.stderr, f"expected loud fail for sibling .cpp: {r_sib.stderr}"
os.remove(extra_cpp)
os.remove(extra_h)
open(mod_p, "wb").write(mod_orig)
assert run_fp() == base, "restoring model.cpp did not restore fingerprint"

# Adding a new .cpp to KILN_CONTENT_REGISTRY in CMakeLists.txt without classifying it MUST FAIL LOUDLY!
cm_p = os.path.join(tmp, "native/services/content/CMakeLists.txt")
cm_orig = open(cm_p, "r", encoding="utf-8").read()
open(cm_p, "w", encoding="utf-8").write(cm_orig.replace("registry/model.cpp", "registry/model.cpp registry/unclassified_new.cpp"))
r_cm = subprocess.run([sys.executable, "-I", fp_script, "--print", tmp], capture_output=True, text=True)
assert r_cm.returncode != 0 and "KILN_CONTENT_REGISTRY" in r_cm.stderr, f"expected loud fail for CMakeLists.txt: {r_cm.stderr}"
open(cm_p, "w", encoding="utf-8").write(cm_orig)
assert run_fp() == base, "restoring CMakeLists.txt did not restore fingerprint"

shutil.rmtree(tmp)
print("base-fingerprint-script-test: 17 checks passed")
PY

. "$here/regmap_fixture.sh"
regmap=$(regmap_fixture "$out")
echo "== registry-base-cache-test (host, ASan/UBSan)"
r=$here/../registry
python3 -I "$repo/native/cmake/base_fingerprint.py" "$repo" "$out/generated/kiln_base_fingerprint.h"
mkdir -p "$out/objs-b2"
cflags=(-std=c++20 -pthread -O1 -g -Wall -Wextra -Wno-unused-function -Wno-missing-field-initializers -D__fastcall=
        -ffunction-sections -fdata-sections -fsanitize=address,undefined -fno-sanitize-recover=undefined
        -I"$here/host" -I"$here/../../../core/abi" -I"$here/../../../third_party")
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
  gen=()  # base_parts.cpp alone reads the generated header, whose folder differs from run to run: the rest is shared
  [[ $src != */base_parts.cpp ]] || gen=(-I"$out/generated")
  g++ "${gen[@]}" "${cflags[@]}" -c "$src" -o "$obj" &
  pids+=($!)
done
for p in "${pids[@]}"; do wait "$p"; done
g++ -pthread -fsanitize=address,undefined -Wl,--gc-sections "${objs[@]}" -o "$out/registry-base-cache-test"
ASAN_OPTIONS=detect_leaks=0 "$out/registry-base-cache-test" "$regmap"
