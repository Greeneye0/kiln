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

# Build a realistic pre-update lua.dll copy from the real compiled DLL by patching kTypes[PlayerState].size 104 -> 96.
python3 -I - "$work/payload/lua.dll" "$work/old-lua.dll" <<'PY'
import struct, sys
from pathlib import Path

data = bytearray(Path(sys.argv[1]).read_bytes())
fnv = 0x811c9dc5
for b in b"keen::ecs::PlayerState":
    fnv = ((fnv ^ b) * 0x01000193) & 0xFFFFFFFF
needle = struct.pack("<II", fnv, 104)
patched = 0
pos = 0
while True:
    idx = data.find(needle, pos)
    if idx < 0:
        break
    # Verify kTypes entry tail padding (offset +20 from hash is pad=0) and flags (offset +16 from hash is 1)
    if idx >= 16 and idx + 24 <= len(data):
        flags, pad = struct.unpack_from("<II", data, idx + 16)
        if flags == 1 and pad == 0:
            struct.pack_into("<I", data, idx + 4, 96)
            patched += 1
    pos = idx + 4
assert patched == 1, f"expected 1 kTypes[PlayerState] entry in lua.dll, patched {patched}"
Path(sys.argv[2]).write_bytes(data)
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
      printf '{"id":"lua","name":"Lua Scripts","version":"1.44.0","emf":20}\n' > "$root/lib-lua/mod.json" ;;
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
fixture newer-separate profile-newer-separate separate-runs  # newer separate 1.44.0 fitting game -> separate runs & logs
fixture bundle-off legacy ignored
fixture invalid-bundle legacy ignored
fixture missing legacy ignored
fixture api-too-high legacy ignored 50
fixture version-too-new legacy ignored 14 '>=1.44'
fixture client-only dedicated ignored 14 '>=1.25' client
