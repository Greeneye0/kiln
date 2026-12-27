#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Renders the Kiln mod manager to PNGs without the game (tools/ui-preview/README.md).
#   tools/ui-preview/preview.sh [--font TTF] [--no-game-font] [--scene NAME] [--size WxH --scale S]
#                               [--language TAG --locales DIR]  (Kiln's texts in that language, e.g. zh-CN with a stub
#                               translation in DIR; the game's own fonts are read with game_fonts.py, outside the
#                               tree: the default group's (Cyrillic, Thai) and a Chinese, Japanese or Korean group's)
#   tools/ui-preview/preview.sh --plates [--plate ID] [--no-game] [--report-only] [--require OWNER]
#                               the visual gate (README.md "Plates"): one scene per plate of the approved design, drawn
#                               with kiln.ui.theme / kiln.ui.widgets over the render harness's game data (or its
#                               placeholders), scored against the plates by compare.py: $KILN_OUT/preview/plates/report.md
#                               (--require C2: a region plates.json gives to C2 that the scene leaves not implemented fails)
#   --glyphs keyboard|xbox|playstation|switch   the input the widgets see (default: keyboard and mouse; with --plates, each
#                               plate's plates.json "input", e.g. plate 12 is drawn with an Xbox pad)
#   --check-nav                 test keyboard and gamepad focus in the real shell, with placeholder assets and no game
#   --build-only                build the shim and the preview app (a missing symbol stops the link with its name), no render
#   tools/ui-preview/preview.sh --shell-scene NAME[,NAME...]|all [--no-game] [--size WxH]
#                               a scene of the redesign's Kiln shell that is no plate (Kiln.Ui.Preview/ShellScenes.cs: a
#                               mod's own menu sections, ...), drawn like the plates and not scored: $KILN_OUT/preview/shell/
# (--no-game-font also leaves the game's colours out: the game look is then its neutral stand-in)
# Output: $KILN_OUT/preview/*.png (KILN_OUT default: <repo>/.out). Builds the shim and the preview app first; one run at a
# time per KILN_OUT (a second one waits).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/../.." && pwd)
: "${KILN_OUT:=$repo/.out}"
export LP_NUM_THREADS=${LP_NUM_THREADS:-4}  # a software renderer's threads (Mesa's llvmpipe), 4 unless set: a shared PC
out=$KILN_OUT/preview
mkdir -p "$out" "$KILN_OUT/ui-preview"
if command -v flock >/dev/null; then  # the objects, the app and the plates' outputs are shared by runs on this KILN_OUT
  exec 9>>"$KILN_OUT/ui-preview/.lock"
  flock -n 9 || { echo "preview: another preview run uses $KILN_OUT; waiting for it" >&2; flock 9; }
fi
font="" scene="" size="" scale=1 gamefont=1 checkz=0 checktext=0 language="" locales="" plates=0 plate="" reportonly=0 require=() glyphs="" buildonly=0
shellscene= checknav=0
while (($#)); do
  case $1 in
    --font) font=$2; shift 2 ;;
    --no-game-font) gamefont=0; shift ;;
    --scene) scene=$2; shift 2 ;;
    --size) size=$2; shift 2 ;;
    --scale) scale=$2; shift 2 ;;
    --check-nav) checknav=1; gamefont=0; shift ;;
    --check-z) checkz=1; shift ;;
    --check-text) checktext=1; shift ;;
    --language) language=$2; shift 2 ;;
    --locales) locales=$2; shift 2 ;;
    --plates) plates=1; shift ;;
    --plate) plates=1; plate=$2; shift 2 ;;
    --no-game) gamefont=0; shift ;;
    --report-only) reportonly=1; shift ;;
    --require) require+=(--require "$2"); shift 2 ;;
    --glyphs) glyphs=$2; shift 2
      [[ $glyphs =~ ^(keyboard|xbox|playstation|switch)$ ]] || { echo "--glyphs: keyboard, xbox, playstation or switch" >&2; exit 2; } ;;
    --build-only) buildonly=1; shift ;;
    --shell-scene) shellscene=$2; shift 2 ;;
    *) echo "unknown argument $1" >&2; exit 2 ;;
  esac
done
if ((checknav && (buildonly || plates || checkz || checktext))) || [[ $checknav == 1 && -n $shellscene$scene ]]; then
  echo "preview: --check-nav runs on its own" >&2
  exit 2
fi
userfont=$font
if [[ -n $size ]]; then sizes=("$size $scale"); else sizes=("1920x1080 1" "2560x1440 1" "1920x1080 1.5" "3440x1440 1" "1920x1200 1"); fi

# the shim: Dear ImGui + kiln.ui's drawing slots and looks (the game's code) + the rasteriser
imgui=$repo/native/third_party/imgui
b=$KILN_OUT/ui-preview
# Bound compiler memory, including the third-party sources. Wait exactly once for each process and
# stop before linking if any failed, even when an object from a previous preview is still present.
parallel=4
if [[ ${KILN_CHECK_JOBS:-} =~ ^[1-3]$ ]]; then parallel=$KILN_CHECK_JOBS; fi
pids=() objs=() failed=0
compile() {
  local src=$1 obj=$2
  shift 2
  objs+=("$obj")
  if ((${#pids[@]} >= parallel)); then
    wait "${pids[0]}" || failed=1
    pids=("${pids[@]:1}")
  fi
  g++ -std=c++20 -O2 -fPIC -c "$src" -o "$obj" "$@" &
  pids+=($!)
}
for f in imgui imgui_draw imgui_tables imgui_widgets; do
  if [[ $b/$f.o -nt $imgui/$f.cpp && $b/$f.o -nt $imgui/imgui.h && $b/$f.o -nt $imgui/imgui_internal.h ]]; then
    objs+=("$b/$f.o")
  else
    compile "$imgui/$f.cpp" "$b/$f.o" -w -I"$imgui"
  fi
done
for f in bc7decomp rgbcx; do  # texture decoding for the render harness's fake_game.h
  src=$repo/native/third_party/bc7enc/$f
  if [[ $b/$f.o -nt $src.cpp && $b/$f.o -nt $src.h ]]; then
    objs+=("$b/$f.o")
  else
    compile "$src.cpp" "$b/$f.o" -w
  fi
done
harness=$repo/native/services/ui/tests/render_harness
inc=(-I"$repo/native/services/ui/tests/stubs" -I"$repo/native/services/ui" -I"$repo/native/core/abi" -I"$imgui"
     -I"$imgui/vulkan-headers/include" -I"$repo/native/third_party" -I"$repo/native/services" -I"$harness")
defs=(-DVK_NO_PROTOTYPES)
# kiln.ui's drawn UI units, linked whole (no Vulkan/Win32/game-hook archive sweep):
# - style (looks, fonts, images), theme (kiln.ui.theme), window_skin (kiln.ui.chrome), game_art, ui_scale,
#   render (for styled_text; its non-UI Vulkan/hook table slots use typed offline stand-ins in theme_shim.cpp),
#   and the widget set (every widgets*.cpp).
# The link uses -Wl,--no-undefined: any missing symbol stops the build with its exact name.
ui=$repo/native/services/ui
drawn=(style theme game_art ui_scale render)
[[ -f $ui/window_skin.cpp ]] && drawn+=(window_skin)
widgets=()
for f in "$ui"/widgets*.cpp; do [[ -f $f ]] && widgets+=("$(basename "$f" .cpp)"); done
drawn+=("${widgets[@]}")
for f in shim theme_shim; do
  compile "$here/$f.cpp" "$b/$f.o" -Wall -Wextra -Wno-unused-parameter -Wno-unused-function "${defs[@]}" "${inc[@]}"
done
for f in "${drawn[@]}"; do
  compile "$ui/$f.cpp" "$b/ui-$f.o" -w "${defs[@]}" "${inc[@]}"
done
for p in "${pids[@]}"; do wait "$p" || failed=1; done
((failed == 0)) || { echo "preview: the shim did not build (above)" >&2; exit 1; }
if ! g++ -shared -pthread -Wl,--no-undefined "${objs[@]}" -lz -o "$b/libkiln_ui_preview.so"; then
  echo "preview: the shim did not link: kiln.ui's drawn code needs the symbols above, which nothing in the preview defines." >&2
  echo "  Add a typed offline stand-in in tools/ui-preview/theme_shim.cpp (never generate untyped symbols)." >&2
  exit 1
fi
# theme_shim.cpp asks for kui::widgets_table() and kui::chrome_table() weakly: verify the real tables were linked in
# (nm's whole output read first: grep -q would close the pipe early and pipefail would read nm's SIGPIPE as "absent")
syms=$(nm -D --defined-only "$b/libkiln_ui_preview.so")
if ((${#widgets[@]} > 0)) && [[ $'\n'$syms$'\n' != *" _ZN3kui13widgets_tableEv"$'\n'* ]]; then
  echo "preview: the tree has ${widgets[*]} but none defines kui::widgets_table() (kiln.ui.widgets would read as absent)" >&2
  exit 1
fi
if [[ -f $ui/window_skin.cpp ]] && [[ $'\n'$syms$'\n' != *" _ZN3kui12chrome_tableEv"$'\n'* ]]; then
  echo "preview: window_skin.cpp was linked but kui::chrome_table() is absent (kiln.ui.chrome would read as absent)" >&2
  exit 1
fi
needed=$(readelf -d "$b/libkiln_ui_preview.so")
if [[ $needed == *libvulkan* ]]; then
  echo "preview: libkiln_ui_preview.so must not depend on a Vulkan runtime library" >&2
  exit 1
fi

pgame=$gamefont
if ((plates)) || [[ -n $shellscene ]]; then gamefont=0; fi  # the plates take the theme's game data instead (below)
# the game's UI font, read from the local game at run time (never copied into the tree)
if [[ -z $font && $gamefont == 1 ]]; then
  font=$(python3 -I "$here/game_font.py" "$KILN_OUT/ui-preview/game-ui-font.ttf" 2>/dev/null || true)
  [[ -n $font ]] || echo "game font not found: the preview uses a system font" >&2
fi
# the game's UI colours (its UI bundle and the layout of the fields kiln.ui reads), the same way; else the neutral stand-in
colors=()
if [[ $gamefont == 1 ]]; then
  mapfile -t colors < <(python3 -I "$here/game_colors.py" "$KILN_OUT/ui-preview/game-ui-bundle" 2>/dev/null || true)
  ((${#colors[@]} == 2)) || { colors=(); echo "game colours not found: the game look is its neutral stand-in" >&2; }
fi

# the game's font resource and the files kiln.ui reads from it, as in game: the default group's (its Latin source and bold,
# Cyrillic, Thai) for every language, and a Chinese, Japanese or Korean language's own group
fontres=()
case ${language,,} in
  zh-tw|zh-hk|zh-mo|zh-hant*) lid=21 ;;
  zh*) lid=20 ;;
  ja*) lid=11 ;;
  ko*) lid=13 ;;
  *) lid=0 ;;
esac
if [[ $gamefont == 1 && ( -z $userfont || $lid != 0 ) ]]; then
  res=$(python3 -I "$here/game_fonts.py" "$KILN_OUT/ui-preview/game-fonts" --language "$lid" 2>/dev/null || true)
  if [[ -n $res ]]; then fontres=(--font-resource "$res" --font-blobs "$KILN_OUT/ui-preview/game-fonts"); font=""
  else echo "the game's fonts were not found: a CJK or Cyrillic language's texts stay English in the preview" >&2; fi
fi

gamefont=$pgame
# a failed build stops here: the previous build's app (and Kiln.Ui) must never draw this tree's plates. No shared build
# servers (they run outside the caller's slot and priority, and would hold the run lock: 9>&-), at most 4 nodes.
blog=$KILN_OUT/ui-preview/dotnet-build.log
if ! dotnet build "$here/Kiln.Ui.Preview/Kiln.Ui.Preview.csproj" --artifacts-path "$KILN_OUT/dotnet" -v q -nologo \
    -m:"$parallel" -p:UseSharedCompilation=false --disable-build-servers >"$blog" 2>&1 9>&-; then
  grep -E "error" "$blog" | sort -u >&2 || cat "$blog" >&2
  echo "preview: the preview app did not build (log: $blog)" >&2
  exit 1
fi
warnings=$({ grep -E ": warning " "$blog" || true; } | sort -u | wc -l)  # (no match: grep's 1 would end the script)
((warnings == 0)) || echo "preview: the preview app built with $warnings warnings (log: $blog)" >&2
app=$KILN_OUT/dotnet/bin/Kiln.Ui.Preview/debug/Kiln.Ui.Preview.dll
if ((buildonly)); then echo "preview: built $b/libkiln_ui_preview.so and $app"; exit 0; fi
if ((checknav)); then
  # Separate processes and scratch folders keep the shell, focus history and log state independent.
  navdir=$(mktemp -d "$out/nav.XXXXXXXX")
  trap 'rm -rf -- "$navdir"' EXIT
  failed=0
  for device in keyboard xbox; do
    dotnet "$app" --shim "$b/libkiln_ui_preview.so" --out "$navdir/$device" --size 1920x1080 --check-nav "$device" 9>&- || failed=1
  done
  exit "$failed"
fi
input=()
[[ -n $glyphs ]] && input=(--glyphs "$glyphs")

# the theme's game data as the render harness reads it (game_ui_data.py, outside the tree), else its placeholders: data=()
theme_data() {
  data=()
  if ((gamefont)) && [[ -f $harness/game_ui_data.py ]]; then
    python3 -c 'import ctypes, sys; sys.exit(ctypes.CDLL(sys.argv[1]).kiln_preview_theme_paths(sys.argv[2].encode()))' \
      "$b/libkiln_ui_preview.so" "$b/theme-paths.txt"
    if dir=$(python3 -I "$harness/game_ui_data.py" "$KILN_OUT/ui-preview/game" "$b/theme-paths.txt" 2>/dev/null) && [[ -n $dir ]]; then
      data=(--theme-data "$dir")
    fi
  fi
  ((${#data[@]})) || echo "plates: the game's UI data is not read here (no game, or --no-game): the render harness's placeholders" >&2
  return 0
}

if [[ -n $shellscene ]]; then
  theme_data
  sout=$out/shell
  mkdir -p "$sout"
  # Give each named still the same empty font atlas and ImGui state as a standalone render.
  # The order in which earlier scenes added glyphs must not change a pixel comparison.
  IFS=, read -r -a names <<< "$shellscene"
  for name in "${names[@]}"; do
    dotnet "$app" --shim "$b/libkiln_ui_preview.so" --out "$sout" --size "${size:-1920x1080}" --shell-scenes "$name" \
      "${data[@]}" "${input[@]}" 9>&-
  done
  exit 0
fi

if ((plates)); then
  pout=$out/plates
  mkdir -p "$pout"
  theme_data
  # one run per plate size (the shim's window has one size per process)
  sel=()
  [[ -n $plate ]] && sel=(--only "$plate")
  mapfile -t psizes < <(python3 -I "$here/compare.py" --plates "$here/plates.json" --sizes "${sel[@]}")
  ((${#psizes[@]})) || { echo "plates: no plate $plate in plates.json (or plates.json is not valid)" >&2; exit 2; }
  # this run's id goes into every status.json: a picture an earlier run left (a scene that crashed this time) fails
  run="$(date +%s%N)-$$"
  for s in "${psizes[@]}"; do
    args=(--shim "$b/libkiln_ui_preview.so" --out "$pout" --size "$s" --plates "$here/plates.json" --run-id "$run" "${data[@]}" "${input[@]}")
    [[ -n $plate ]] && args+=(--scene "$plate")
    dotnet "$app" "${args[@]}" 9>&- || echo "plates: the $s run ended with $? (its plates count as not rendered)" >&2
  done
  cmp=(python3 -I "$here/compare.py" --plates "$here/plates.json" --renders "$pout" --run-id "$run")
  cmp+=("${sel[@]}" "${require[@]}")
  ((reportonly)) && cmp+=(--report-only)
  exec "${cmp[@]}"
fi
if ((checkz)); then exec dotnet "$app" --shim "$b/libkiln_ui_preview.so" --out "$out" --size 1920x1080 --check-z; fi
if ((checktext)); then exec dotnet "$app" --shim "$b/libkiln_ui_preview.so" --out "$out" --size 1920x1080 --check-text; fi
for s in "${sizes[@]}"; do
  read -r size scale <<<"$s"
  args=(--shim "$b/libkiln_ui_preview.so" --out "$out" --size "$size" --scale "$scale")
  [[ -n $font ]] && args+=(--font "$font")
  bold=${font%.ttf}-bold.ttf  # game_font.py writes the game's bold face next to the regular one
  [[ -n $font && -f $bold ]] && args+=(--bold-font "$bold")
  ((${#colors[@]} == 2)) && args+=(--game-colors "${colors[0]}" --game-layout "${colors[1]}")
  [[ -n $scene ]] && args+=(--scene "$scene")
  [[ -n $language ]] && args+=(--language "$language")
  [[ -n $locales ]] && args+=(--locales "$locales")
  ((${#input[@]})) && args+=("${input[@]}")
  ((${#fontres[@]})) && args+=("${fontres[@]}")
  dotnet "$app" "${args[@]}"
done
