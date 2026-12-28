#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Boot the production plugin and the Lua host DLL under Wine, with a fake core and no game.
# Build kiln-emf, emf-lua and emf-bundled-lua-test into KILN_OUT first. KILN_EMF_LUA_DIR defaults to
# $KILN_OUT/cmake/bin/emf-lua; set KILN_EMF_LUA_ARCHIVE to stage the deprecated pinned ZIP instead.
set -euo pipefail
repo=$(cd "$(dirname "$0")/../../../.." && pwd)
: "${KILN_OUT:?set KILN_OUT to the build directory}"
bin=$KILN_OUT/cmake/bin
work=$(mktemp -d "$KILN_OUT/emf-lua-test.XXXXXX")
trap 'echo "EMF Lua fixture files: $work"' EXIT
export WINEPREFIX=$work/wine WINEDEBUG=-all
if [[ -n ${KILN_EMF_LUA_ARCHIVE:-} && -z ${KILN_EMF_LUA_DIR:-} ]]; then
  python3 -I "$repo/tools/package/stage-emf-lua.py" "$work/payload"
else
  lua_dir=${KILN_EMF_LUA_DIR:-$bin/emf-lua}
  [[ -s $lua_dir/lua.dll && -s $lua_dir/mod.json ]] || { echo "missing $lua_dir/lua.dll or mod.json (build emf-lua first)" >&2; exit 1; }
  mkdir -p "$work/payload"
  cp "$lua_dir/lua.dll" "$lua_dir/mod.json" "$work/payload/"
fi
# The bundled host's own version: a separate copy with it is neither older nor newer (unknown-separate).
KILN_TEST_LUA_VERSION=$(python3 -I -c 'import json, sys; print(json.load(open(sys.argv[1]))["version"])' "$work/payload/mod.json")
export KILN_TEST_LUA_VERSION

# Build realistic test DLLs from the real compiled lua.dll:
# - old-lua.dll: kTypes[PlayerState].size patched 104 -> 96 (pre-update EMF 0.6.22)
# - unknown-lua.dll: all 4 kTypes[] anchor hashes masked (developer's custom DLL with no embedded kTypes[] table)
python3 -I - "$work/payload/lua.dll" "$work/old-lua.dll" "$work/unknown-lua.dll" <<'PY'
import struct, sys
from pathlib import Path

orig = Path(sys.argv[1]).read_bytes()
def fnv(s: bytes) -> int:
    h = 0x811c9dc5
    for b in s:
        h = ((h ^ b) * 0x01000193) & 0xFFFFFFFF
    return h

old = bytearray(orig)
needle = struct.pack("<II", fnv(b"keen::ecs::PlayerState"), 104)
patched = 0
pos = 0
while True:
    idx = old.find(needle, pos)
    if idx < 0:
        break
    if idx >= 16 and idx + 24 <= len(old):
        flags, pad = struct.unpack_from("<II", old, idx + 16)
        if flags == 1 and pad == 0:
            struct.pack_into("<I", old, idx + 4, 96)
            patched += 1
    pos = idx + 4
assert patched == 1, f"expected 1 kTypes[PlayerState] entry in lua.dll, patched {patched}"
Path(sys.argv[2]).write_bytes(old)

# Mask the 4 kTypes anchor hashes so inspect_dll_bytes cannot read kTypes[] (unknown build; DLL still runs Lua scripts).
unk = bytearray(orig)
for name in (b"keen::ecs::PlayerState", b"keen::ecs::CurrentTransform", b"keen::ecs::PlayerInput", b"keen::ecs::HitEvent"):
    hbytes = struct.pack("<I", fnv(name))
    pos = 0
    while True:
        idx = unk.find(hbytes, pos)
        if idx < 0:
            break
        if idx >= 16 and idx + 24 <= len(unk):
            flags, pad = struct.unpack_from("<II", unk, idx + 16)
            if flags in (1, 2) and pad == 0:
                struct.pack_into("<I", unk, idx, fnv(name) ^ 0xDEAD0001)
        pos = idx + 4
Path(sys.argv[3]).write_bytes(unk)
PY

fixture() { # name mode expected [script API min] [host range] [script side]
  local name=$1 mode=$2 expected=$3 api=${4:-14} range=${5:->=1.25} side=${6:-server}
  local root=$work/$name
  mkdir -p "$root/kiln/"{plugins,config/emf,logs,state}
  cp "$bin/emf-test/emf-bundled-lua-test.exe" "$root/"
  cp "$bin/plugins/kiln-emf.dll" "$root/kiln/plugins/"
  if [[ $name != missing ]]; then cp -a "$work/payload" "$root/kiln/plugins/emf-lua"; fi
  if [[ $name != unused ]]; then
    mkdir -p "$root/emf/mods/lua-smoke"
    printf '{"id":"lua-smoke","version":"1.0.0","main":"main.lua","emf":%s,"side":"%s","depends":{"lua":"%s"}}\n' \
      "$api" "$side" "$range" > "$root/emf/mods/lua-smoke/mod.json"
    printf 'emf.log("bundled-lua-smoke-ran")\n' > "$root/emf/mods/lua-smoke/main.lua"
  fi
  case $name in
    explicit-off)
      mkdir -p "$root/emf/mods/lua"
      cp "$work/old-lua.dll" "$root/emf/mods/lua/lua.dll"
      printf '{"id":"lua","name":"Lua Scripts","version":"1.43.0","emf":20,"enabled":false}\n' > "$root/emf/mods/lua/mod.json" ;;
    explicit-off-forced)
      mkdir -p "$root/emf/mods/lua"
      cp "$work/old-lua.dll" "$root/emf/mods/lua/lua.dll"
      printf '{"id":"lua","name":"Lua Scripts","version":"1.43.0","emf":20,"enabled":false}\n' > "$root/emf/mods/lua/mod.json"
      printf '{"emf":{"luaHost":"separate"}}\n' > "$root/kiln/kiln.json" ;;
    old-separate)
      mkdir -p "$root/lib-lua"
      cp "$work/old-lua.dll" "$root/lib-lua/lua.dll"
      printf '{"id":"lua","name":"Lua Scripts","version":"1.43.0","emf":20}\n' > "$root/lib-lua/mod.json" ;;
    old-separate-forced)
      mkdir -p "$root/lib-lua"
      cp "$work/old-lua.dll" "$root/lib-lua/lua.dll"
      printf '{"id":"lua","name":"Lua Scripts","version":"1.43.0","emf":20}\n' > "$root/lib-lua/mod.json"
      printf '{"emf":{"luaHost":"separate"}}\n' > "$root/kiln/kiln.json" ;;
    newer-separate)
      mkdir -p "$root/lib-lua"
      cp "$work/payload/lua.dll" "$root/lib-lua/lua.dll"
      printf '{"id":"lua","name":"Lua Scripts","version":"1.99.0","emf":20}\n' > "$root/lib-lua/mod.json" ;;
    older-separate-dep-ok)
      mkdir -p "$root/lib-lua"
      cp "$work/old-lua.dll" "$root/lib-lua/lua.dll"
      printf '{"id":"lua","name":"Lua Scripts","version":"1.33.0","emf":20}\n' > "$root/lib-lua/mod.json" ;;
    broken-newer-dep-rejected)
      mkdir -p "$root/lib-lua"
      cp "$work/old-lua.dll" "$root/lib-lua/lua.dll"
      printf '{"id":"lua","name":"Lua Scripts","version":"1.99.0","emf":20}\n' > "$root/lib-lua/mod.json" ;;
    unknown-separate)
      mkdir -p "$root/lib-lua"
      cp "$work/unknown-lua.dll" "$root/lib-lua/lua.dll"
      printf '{"id":"lua","name":"Custom Lua","version":"%s","emf":20}\n' "$KILN_TEST_LUA_VERSION" > "$root/lib-lua/mod.json" ;;
    mismatched-profile-and-dropin)
      mkdir -p "$root/lib-lua" "$root/emf/mods/lua"
      printf '{"id":"other","name":"Other","version":"1.0.0","emf":20,"dll":"missing.dll"}\n' > "$root/lib-lua/mod.json"
      cp "$work/old-lua.dll" "$root/emf/mods/lua/lua.dll"
      printf '{"id":"lua","name":"Lua Scripts","version":"1.43.0","emf":20}\n' > "$root/emf/mods/lua/mod.json" ;;
    case-folder-dropin)
      mkdir -p "$root/emf/mods/Lua"
      cp "$work/old-lua.dll" "$root/emf/mods/Lua/lua.dll"
      printf '{"id":"lua","name":"Lua Scripts","version":"1.43.0","emf":20}\n' > "$root/emf/mods/Lua/mod.json" ;;
    dedicated-old-separate)
      mkdir -p "$root/lib-lua"
      cp "$work/old-lua.dll" "$root/lib-lua/lua.dll"
      printf '{"id":"lua","name":"Lua Scripts","version":"1.43.0","emf":20}\n' > "$root/lib-lua/mod.json" ;;
    profile-off-separate)
      mkdir -p "$root/lib-lua"
      cp "$work/old-lua.dll" "$root/lib-lua/lua.dll"
      printf '{"id":"lua","name":"Lua Scripts","version":"1.43.0","emf":20}\n' > "$root/lib-lua/mod.json" ;;
    bundle-off)
      printf '[lua]\nenabled=0\n' > "$root/kiln/config/emf/lua.ini" ;;
    invalid-bundle)
      printf '{"id":"lua","version":"1.43.0","emf":20,"dll":"wrong.dll"}\n' > "$root/kiln/plugins/emf-lua/mod.json" ;;
    own-emf)
      cp "$bin/plugins/kiln-emf.dll" "$root/emf_core.dll" ;; # mapped marker only; no EMF engine or code executed
  esac
  if ! timeout 90s wine "$root/emf-bundled-lua-test.exe" "$mode" "$expected" > "$root/run.log" 2>&1; then
    cat "$root/run.log" >&2
    return 1
  fi
  printf 'PASS: %s\n' "$name"
}

fixture unused legacy ignored
fixture drop-in legacy runs
fixture no-stop no-stop runs
fixture profile profile runs
fixture dedicated dedicated runs
fixture no-mods no-mods ignored
fixture invalid-profile invalid ignored
fixture own-emf own-emf runs  # Kiln hosts EMF mods even with EMF in the process (plugin.cpp, 17479e56)
fixture explicit-off legacy runs  # switched-off separate copy does not block Kiln's bundled host
fixture explicit-off-forced legacy ignored  # kiln.json emf.luaHost="separate" respects disabled separate copy
fixture profile-off-separate profile-off-separate runs  # report's profile with old Lua Scripts off -> bundled runs cleanly
fixture old-separate profile-old-separate bundled-skips  # report's profile with old 1.43.0 on -> bundled wins & warns
fixture old-separate-forced profile-old-separate separate-forced  # owner rule: player can keep old copy via kiln.json
fixture newer-separate profile-newer-separate separate-runs  # a newer separate one (1.99.0) fitting the game -> separate runs & logs
fixture older-separate-dep-ok profile-older-separate bundled-skips 14 '>=1.36'  # dependent sees bundled 1.43.0, not skipped 1.33.0
fixture broken-newer-dep-rejected profile-newer-separate bundled-skips-rejects 14 '>=1.99'  # the dependent sees the bundled version, not the broken newer one
fixture unknown-separate profile-unknown-separate separate-kept  # unjudgeable custom DLL stays in use with notice
fixture mismatched-profile-and-dropin profile-mismatch-with-dropin bundled-skips  # never loads two lua.dll copies
fixture case-folder-dropin legacy bundled-skips  # mixed-case emf/mods/Lua folder handled cleanly
fixture dedicated-old-separate dedicated-old-separate bundled-skips  # dedicated server applies the exact same rule
fixture bundle-off legacy ignored
fixture invalid-bundle legacy ignored
fixture missing legacy ignored
fixture api-too-high legacy ignored 50
fixture version-too-new legacy ignored 14 '>=1.99'
fixture client-only dedicated ignored 14 '>=1.25' client
# a green run leaves nothing: the Wine folder and the fixtures' DLL copies are about 570 MB, and every run makes its own
trap - EXIT
timeout 60s wineserver -k || true
rm -rf "$work"
