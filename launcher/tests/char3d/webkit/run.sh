#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# The character view in WebKitGTK 4.1 (the launcher's Linux webview) over the real art, on displays of its own: headless
# sway on each GPU's render node (WebKit takes the compositor's GPU) and Xvfb. Never the user's desktop: DISPLAY and
# WAYLAND_DISPLAY are dropped, every display and the session bus are private, in a runtime dir of the job's own.
# PC only (the real art never leaves the PC; the pictures stay in OUT):
#   tools/run exec <wt> --need local-fs -- bash launcher/tests/char3d/webkit/run.sh ART DRAWS OUT [CHROMIUM_DIR] [presets]
#   ART: lane char3d-art's character-assets; DRAWS: real/draws.ts's draws.json; CHROMIUM_DIR: char3d-real.spec's pictures
#   of the same art (compare.py); WEBKIT_DISPLAYS (default "sway-nvidia sway-amd xvfb xvfb-soft"), WEBKIT_MODES ("auto fallback");
#   WEBKIT_TILES: the game's preset tiles (the editor art's looks/preset): each display's pictures are scored against them
#   with the fidelity test's code, <tag>-fidelity.json.
set -euo pipefail
art=$(realpath "$1") draws=$(realpath "$2") out=$3 chromium=${4:-} presets=${5:-1-25}
here=$(cd "$(dirname "$0")" && pwd)
cd "$here/../../.."  # launcher
mkdir -p "$out"; out=$(realpath "$out")
bun install --frozen-lockfile >/dev/null 2>&1
work=$(mktemp -d)
pids=()
stop() { for p in "${pids[@]}"; do kill "$p" 2>/dev/null || true; done; for p in "${pids[@]}"; do wait "$p" 2>/dev/null || true; done; pids=(); }
trap 'stop; rm -rf "$work"' EXIT
bun build tests/char3d/webkit/entry.js --minify --target browser --outdir "$work/bundle" >/dev/null
cp tests/char3d/webkit/harness.html "$work/bundle/"
unset DISPLAY WAYLAND_DISPLAY SWAYSOCK I3SOCK XDG_SESSION_TYPE DBUS_SESSION_BUS_ADDRESS
export NO_AT_BRIDGE=1 GTK_A11Y=none
rt="$work/rt"; mkdir -m 700 "$rt"
export XDG_RUNTIME_DIR=$rt
node_of() { for n in /sys/class/drm/renderD*; do [ "$(cat "$n/device/vendor")" = "$1" ] && { echo "/dev/dri/$(basename "$n")"; return; }; done; }
status=0
harness() {  # tag mode [env...]
  local tag=$1 mode=$2; shift 2
  env "$@" dbus-run-session -- python3 -I "$here/harness.py" --bundle "$work/bundle" --art "$art" --draws "$draws" --out "$out" \
    --tag "$tag" --mode "$mode" --presets "$presets" ${WEBKIT_TILES:+--tiles "$WEBKIT_TILES"} > "$out/$tag.log" 2>&1 || { echo "$tag: harness rc=$?"; status=1; }
  grep -E "^\[$tag\]" "$out/$tag.log" | grep -v "\] preset " | tail -5 || true
}
tags=()
for disp in ${WEBKIT_DISPLAYS:-sway-nvidia sway-amd xvfb xvfb-soft}; do
  case $disp in
    sway-*)
      vendor=$([ "$disp" = sway-nvidia ] && echo 0x10de || echo 0x1002)
      node=$(node_of "$vendor"); [ -n "$node" ] || { echo "$disp: no render node for $vendor"; continue; }
      printf 'output HEADLESS-1 resolution 1600x1200\n' > "$work/sway.conf"
      WLR_BACKENDS=headless WLR_LIBINPUT_NO_DEVICES=1 WLR_RENDER_DRM_DEVICE=$node sway -c "$work/sway.conf" > "$out/$disp-sway.log" 2>&1 &
      pids+=($!)
      sock=""
      for _ in $(seq 100); do sock=$(cd "$rt" && ls wayland-* 2>/dev/null | grep -v lock | head -1) && [ -n "$sock" ] && break; sleep 0.1; done
      [ -n "$sock" ] || { echo "$disp: sway did not start (see $disp-sway.log)"; stop; status=1; continue; }
      echo "$disp: sway on $node, $sock"
      for mode in ${WEBKIT_MODES:-auto fallback}; do harness "$disp-$mode" "$mode" GDK_BACKEND=wayland WAYLAND_DISPLAY="$sock" WLR_RENDER_DRM_DEVICE="$node"; tags+=("$disp-$mode"); done
      stop
      rm -f "$rt"/wayland-* "$rt"/sway-ipc.* ;;
    xvfb|xvfb-soft)
      # xvfb: WebKit still draws on a GPU it finds (its EGL device); xvfb-soft: Mesa's software rasteriser only (llvmpipe:
      # a machine without a usable GPU)
      soft=(); [ "$disp" = xvfb-soft ] && soft=(LIBGL_ALWAYS_SOFTWARE=1 GALLIUM_DRIVER=llvmpipe __EGL_VENDOR_LIBRARY_FILENAMES=/usr/share/glvnd/egl_vendor.d/50_mesa.json)
      rm -f "$work/xdisp"
      Xvfb -displayfd 5 -screen 0 1600x1200x24 -nolisten tcp 5>"$work/xdisp" > "$out/$disp.log" 2>&1 &
      pids+=($!)
      for _ in $(seq 100); do [ -s "$work/xdisp" ] && break; sleep 0.1; done
      d=":$(head -1 "$work/xdisp")"
      echo "$disp: $d"
      for mode in ${WEBKIT_MODES:-auto fallback}; do harness "$disp-$mode" "$mode" GDK_BACKEND=x11 DISPLAY="$d" "${soft[@]}"; tags+=("$disp-$mode"); done
      stop ;;
  esac
done
[ -n "$chromium" ] && [ ${#tags[@]} -gt 0 ] && python3 -I "$here/compare.py" "$out" "$chromium" "${tags[@]}"
exit $status
