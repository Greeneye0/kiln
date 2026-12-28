#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
# Computes the build-time fingerprint of Kiln's registry base decoder and writes
# <out>/kiln_base_fingerprint.h (only when changed, so unchanged builds recompile nothing).
#
# Automatically covers:
#   - every decoder translation unit (model, model_bytes, regmap, formulas, gear, ir,
#     declared, base_parts, gamedata_walk, gamedata_types, game);
#   - every local header transitively #included by those units (excluding only non-decoder
#     host/ABI headers), so newly included headers are hashed automatically;
#   - schema/registry/ids.lock.json (values and order), regmap/common/*.json, and
#     sigdb reflection layout constants (content/type.*, content/field.*, content/enum.*).
#
# Fails loudly if:
#   - a new .cpp is added to KILN_CONTENT_REGISTRY in native/services/content/CMakeLists.txt
#     without being classified in DECODER_SOURCES or NON_DECODER_REGISTRY_SOURCES;
#   - a decoder header has an unclassified sibling .cpp under native/services/content/;
#   - any local #include "..." in the decoder closure cannot be resolved;
#   - required reflection constants or regmap/common files are missing.
#
# Usage:
#   python3 -I native/cmake/base_fingerprint.py <repo> <header-path>
#   python3 -I native/cmake/base_fingerprint.py --print <repo>
import glob
import hashlib
import json
import os
import re
import sys

DECODER_SOURCES = [
    "native/services/content/game.cpp",
    "native/services/content/gamedata_types.cpp",
    "native/services/content/gamedata_walk.cpp",
    "native/services/content/gear.cpp",
    "native/services/content/registry/base_parts.cpp",
    "native/services/content/registry/declared.cpp",
    "native/services/content/registry/formulas.cpp",
    "native/services/content/registry/ir.cpp",
    "native/services/content/registry/model.cpp",
    "native/services/content/registry/model_bytes.cpp",
    "native/services/content/registry/regmap.cpp",
]

# Non-decoder files in KILN_CONTENT_REGISTRY (native/services/content/CMakeLists.txt).
# Adding a new .cpp to KILN_CONTENT_REGISTRY without classifying it here or in DECODER_SOURCES fails the build.
NON_DECODER_REGISTRY_SOURCES = {
    "native/services/content/fog_live.cpp",
    "native/services/content/registry/altar_ui_guard.cpp",
    "native/services/content/registry/archive_journal.cpp",
    "native/services/content/registry/base_early.cpp",
    "native/services/content/registry/boot_bridge.cpp",
    "native/services/content/registry/claims.cpp",
    "native/services/content/registry/compose.cpp",
    "native/services/content/registry/declared_service.cpp",
    "native/services/content/registry/declared_table.cpp",
    "native/services/content/registry/entry_compat.cpp",
    "native/services/content/registry/fog_render.cpp",
    "native/services/content/registry/limits.cpp",
    "native/services/content/registry/live_table.cpp",
    "native/services/content/registry/plan_cache.cpp",
    "native/services/content/registry/proof.cpp",
    "native/services/content/registry/replay.cpp",
    "native/services/content/registry/report.cpp",
    "native/services/content/registry/saves.cpp",
    "native/services/content/registry/scene_views.cpp",
    "native/services/content/registry/stage.cpp",
    "native/services/content/registry/stage_service.cpp",
    "native/services/content/registry/view_service.cpp",
    "native/services/content/registry/view_table.cpp",
    "native/services/content/registry/view_types.cpp",
    "native/services/content/registry/views.cpp",
    "native/services/content/registry/visibility.cpp",
    "native/services/content/registry_entries.cpp",
    "native/services/content/registry_live.cpp",
    "native/services/content/stationmenus_registry.cpp",
}

# Headers pulled in only for host/ABI/hooks plumbing that cannot alter decoded registry base values.
NON_DECODER_HEADERS = {
    "native/core/abi/game_functions/common.g.h",
    "native/core/abi/game_functions/content.g.h",
    "native/core/abi/kiln_api.h",
    "native/core/abi/services/kiln_capacity.h",
    "native/core/abi/services/kiln_content.h",
    "native/core/abi/services/kiln_gamedata.h",
    "native/core/abi/services/kiln_gate_functions.h",
    "native/core/abi/services/kiln_hooks.h",
    "native/core/abi/services/kiln_world.h",
    "native/core/src/hooks_protect_internal.h",
    "native/services/content/guard_code.h",
    "native/services/content/nearmem.h",
    "native/services/content/nearwin.h",
    "native/services/content/registry/base_progress.h",
}

# Existing sibling .cpp files of discovered headers that are host glue rather than decoder logic.
NON_DECODER_SIBLINGS = {
    "native/services/content/content.cpp",
    "native/services/content/nearmem.cpp",
    "native/services/content/registry/compose.cpp",
    "native/services/content/resource_rules.cpp",
}

GENERATED_INCLUDES = {"kiln_base_fingerprint.h"}

INCLUDE_DIRS = [
    "native/services/content",
    "native/core/abi",
    "native/third_party",
    "native/core/src",
]

EXTRA_INPUTS = [
    "native/cmake/base_fingerprint.py",
    "native/services/content/registry/schema_ir.h",
    "schema/registry/ids.lock.json",
]

REFL_CONSTANT_PREFIXES = ("content/type.", "content/field.", "content/enum.")

INCLUDE_RE = re.compile(r'^\s*#\s*include\s*"([^"]+)"', re.MULTILINE)
REGISTRY_CMAKE_RE = re.compile(r'set\(\s*KILN_CONTENT_REGISTRY\s+([^)]+)\)', re.DOTALL)


def _norm_rel(path: str) -> str:
    return os.path.normpath(path).replace(os.sep, "/")


def _verify_cmake_registry_list(repo: str) -> None:
    cm_rel = "native/services/content/CMakeLists.txt"
    cm_full = os.path.join(repo, cm_rel)
    if not os.path.isfile(cm_full):
        raise RuntimeError(f"base_fingerprint.py: required file missing: {cm_rel}")
    with open(cm_full, "r", encoding="utf-8") as f:
        text = f.read()
    m = REGISTRY_CMAKE_RE.search(text)
    if not m:
        raise RuntimeError(f"base_fingerprint.py: could not parse KILN_CONTENT_REGISTRY in {cm_rel}")
    known = set(DECODER_SOURCES) | NON_DECODER_REGISTRY_SOURCES
    unknown = []
    for tok in m.group(1).split():
        if tok.startswith("#"):
            continue
        rel = _norm_rel(os.path.join("native/services/content", tok))
        if rel.endswith(".cpp") and rel not in known:
            unknown.append(rel)
    if unknown:
        raise RuntimeError(
            "base_fingerprint.py: unclassified .cpp in KILN_CONTENT_REGISTRY "
            "(add to DECODER_SOURCES or NON_DECODER_REGISTRY_SOURCES in native/cmake/base_fingerprint.py): "
            + ", ".join(sorted(unknown))
        )


def _discover_closure(repo: str) -> list[str]:
    decoder_set = set(DECODER_SOURCES)
    visited: set[str] = set()
    queue = list(DECODER_SOURCES)
    while queue:
        rel = queue.pop(0)
        if rel in visited:
            continue
        full = os.path.join(repo, rel)
        if not os.path.isfile(full):
            raise RuntimeError(f"base_fingerprint.py: required input missing: {rel}")
        visited.add(rel)
        if rel in NON_DECODER_HEADERS:
            continue
        with open(full, "r", encoding="utf-8", errors="replace") as f:
            text = f.read()
        d = os.path.dirname(rel)
        for m in INCLUDE_RE.finditer(text):
            inc = m.group(1)
            if inc in GENERATED_INCLUDES:
                continue
            cand = _norm_rel(os.path.join(d, inc))
            if os.path.isfile(os.path.join(repo, cand)):
                queue.append(cand)
                continue
            found = None
            for base in INCLUDE_DIRS:
                c2 = _norm_rel(os.path.join(base, inc))
                if os.path.isfile(os.path.join(repo, c2)):
                    found = c2
                    break
            if not found:
                raise RuntimeError(f"base_fingerprint.py: unresolved local include \"{inc}\" in {rel}")
            queue.append(found)

    # Check that no discovered content header has an unclassified sibling .cpp file.
    unclassified_siblings = []
    for rel in visited:
        if rel in NON_DECODER_HEADERS:
            continue
        if rel.startswith("native/services/content/") and rel.endswith(".h"):
            sib = rel[:-2] + ".cpp"
            if os.path.isfile(os.path.join(repo, sib)):
                if sib not in decoder_set and sib not in NON_DECODER_SIBLINGS and sib not in NON_DECODER_REGISTRY_SOURCES:
                    unclassified_siblings.append(sib)
    if unclassified_siblings:
        raise RuntimeError(
            "base_fingerprint.py: unclassified sibling .cpp of decoder header "
            "(add to DECODER_SOURCES or NON_DECODER_SIBLINGS in native/cmake/base_fingerprint.py): "
            + ", ".join(sorted(unclassified_siblings))
        )

    return sorted(f for f in visited if f not in NON_DECODER_HEADERS)


def _sigdb_refl_constants(repo: str) -> tuple[list[str], dict[str, dict]]:
    candidates: list[str] = []
    for rel in ("sigdb/symbols/client.json", "sigdb/symbols/server.json"):
        if os.path.isfile(os.path.join(repo, rel)):
            candidates.append(rel)
    for sub in ("sigdb/symbols/client.d", "sigdb/symbols/server.d"):
        full_dir = os.path.join(repo, sub)
        if os.path.isdir(full_dir):
            for p in sorted(glob.glob(os.path.join(full_dir, "*.json"))):
                if os.path.isfile(p):
                    candidates.append(_norm_rel(os.path.relpath(p, repo)))
    extracted: dict[str, dict] = {}
    used_files: list[str] = []
    total_keys = 0
    for rel in sorted(set(candidates)):
        with open(os.path.join(repo, rel), "r", encoding="utf-8") as f:
            doc = json.load(f)
        csts = doc.get("constants")
        if not isinstance(csts, dict):
            continue
        matched = {k: csts[k] for k in sorted(csts) if k.startswith(REFL_CONSTANT_PREFIXES)}
        if matched:
            extracted[rel] = matched
            used_files.append(rel)
            total_keys += len(matched)
    if total_keys < 13:
        raise RuntimeError(
            f"base_fingerprint.py: expected at least 13 reflection layout constants in sigdb/symbols/, found {total_keys}"
        )
    return used_files, extracted


def required_inputs(repo: str) -> list[str]:
    """Return every repo-relative file read by compute_fingerprint (useful for test mirrors)."""
    _verify_cmake_registry_list(repo)
    closure = _discover_closure(repo)
    regmap_dir = os.path.join(repo, "regmap", "common")
    common_files = sorted(
        _norm_rel(os.path.relpath(p, repo))
        for p in glob.glob(os.path.join(regmap_dir, "*.json"))
        if os.path.isfile(p)
    )
    sigdb_files, _ = _sigdb_refl_constants(repo)
    non_dec_present = [h for h in sorted(NON_DECODER_HEADERS) if os.path.isfile(os.path.join(repo, h))]
    return sorted(
        set(closure)
        | set(non_dec_present)
        | set(EXTRA_INPUTS)
        | set(common_files)
        | set(sigdb_files)
        | {"native/services/content/CMakeLists.txt"}
    )


def compute_fingerprint(repo: str) -> str:
    _verify_cmake_registry_list(repo)
    closure = _discover_closure(repo)

    regmap_dir = os.path.join(repo, "regmap", "common")
    common_files = sorted(
        _norm_rel(os.path.relpath(p, repo))
        for p in glob.glob(os.path.join(regmap_dir, "*.json"))
        if os.path.isfile(p)
    )
    if not common_files:
        raise RuntimeError(f"base_fingerprint.py: no regmap/common/*.json files under {repo}")

    _, refl_csts = _sigdb_refl_constants(repo)

    all_files = sorted(set(closure) | set(EXTRA_INPUTS) | set(common_files))
    h = hashlib.sha256()
    h.update(b"kiln-base-decoder-fingerprint 2\n")
    for rel in all_files:
        full = os.path.join(repo, rel)
        if not os.path.isfile(full):
            raise RuntimeError(f"base_fingerprint.py: required input missing: {rel}")
        with open(full, "rb") as f:
            data = f.read()
        # Normalize CRLF -> LF so Windows, Linux, and release builds produce the identical fingerprint.
        data = data.replace(b"\r\n", b"\n")
        h.update(rel.encode("utf-8"))
        h.update(b"\0")
        h.update(str(len(data)).encode("ascii"))
        h.update(b"\0")
        h.update(data)
        h.update(b"\n")
    sigdb_blob = json.dumps(refl_csts, sort_keys=True, separators=(",", ":")).encode("utf-8")
    h.update(b"sigdb-refl-constants\0")
    h.update(str(len(sigdb_blob)).encode("ascii"))
    h.update(b"\0")
    h.update(sigdb_blob)
    h.update(b"\n")
    return h.hexdigest()


def write_if_changed(path: str, digest: str) -> None:
    os.makedirs(os.path.dirname(os.path.abspath(path)), exist_ok=True)
    text = (
        "// Generated by native/cmake/base_fingerprint.py. Do not edit.\n"
        "#pragma once\n"
        f"#define KILN_BASE_DECODER_FINGERPRINT \"{digest}\"\n"
    )
    if os.path.isfile(path):
        with open(path, "r", encoding="utf-8") as f:
            if f.read() == text:
                return
    tmp = f"{path}.tmp.{os.getpid()}"
    with open(tmp, "w", encoding="utf-8", newline="\n") as f:
        f.write(text)
    os.replace(tmp, path)


def main() -> int:
    if len(sys.argv) == 3 and sys.argv[1] == "--print":
        print(compute_fingerprint(sys.argv[2]))
        return 0
    if len(sys.argv) == 3:
        digest = compute_fingerprint(sys.argv[1])
        write_if_changed(sys.argv[2], digest)
        return 0
    sys.stderr.write("usage: base_fingerprint.py [--print] <repo> [<header-path>]\n")
    return 2


if __name__ == "__main__":
    raise SystemExit(main())
