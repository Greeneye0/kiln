#!/usr/bin/env bash
# Lays Kiln out in a dedicated-server folder (the folder with enshrouded_server.exe):
#   <server>/dinput8.dll            Kiln proxy (entry gate)
#   <server>/kiln/kiln-core.dll     native core
#   <server>/kiln/sigdb/            symbol definitions + verified build records + engine/server profiles
#   <server>/kiln/regmap/           Kiln's registries mapped onto the game (common rows + the server build records)
#   <server>/kiln/dotnet/           private .NET runtime (win-x64)
#   <server>/kiln/host/             Kiln.Host + Kiln.Api (+ the services, Kiln.Game, and game/<side>-<sha12>/Kiln.Game.dll
#                                   per verified game build: tools/typegen/build-game.sh)
#   <server>/kiln/mods/<id>/        managed mods (--samples: hello; --loader-samples: mods/samples/build.sh set;
#                                   plus every folder with a kiln.mod.json under $KILN_OUT/mods)
#   <server>/kiln/plugins/          native plugins (--samples: kiln-native-hello)
#   <server>/kiln/kiln.json         created if missing (--policy sets it; --cooked sets "cooked", below)
#   <server>/kiln/compat-rules.json Kiln's shipped compat rules (native/core/compat-rules.json), replaced every deploy
#   <server>/kiln/locales/          Kiln's own in-game texts (runtime/locales/*.json), replaced every deploy
# The server must be stopped first; this script does not restart it.
#   tools/deploy-server.sh <server dir> [--policy ask|any|verified-only] [--cooked local|warn|any] [--samples] [--loader-samples] [--no-build]
# --cooked local|warn|any: what kiln.assets does with a mod's cooked file (assets/cooked) no cook of this server made (a
# receipt in kiln/state/cook-receipts: kiln cook <mod> --game <server>; docs/kiln/modding/cooking.md): refuse it, load it
# with a warning (Kiln's default), or load it. Without --cooked the server's kiln.json keeps what it says.
# KILN_OUT (default <repo>/native/build) holds all build output; parallel builds each use their own.
# KILN_BUILD_FROM=pipe: this script compiles nothing itself. `pipe get runtime` puts the build of exactly this tree into $KILN_OUT, which must
# not hold a build made another way: out of this machine's store, or built once however many deploys wait for it. Needs Docker and
# Python 3.12 (tools/pipe/README.md). Without it everything is built here, as always.
set -euo pipefail
repo=$(cd "$(dirname "$0")/.." && pwd)
server=${1:?usage: $0 <server dir> [--policy ask|any|verified-only] [--cooked local|warn|any] [--samples] [--loader-samples] [--no-build]}
shift
policy="" cooked="" samples=0 build=1 loader_samples=0
while (($#)); do
  case $1 in
    --policy) policy=$2; shift ;;
    --cooked) cooked=$2; shift; [[ $cooked == any || $cooked == local || $cooked == warn ]] || { echo "--cooked is local, warn or any" >&2; exit 2; } ;;
    --samples) samples=1 ;;
    --loader-samples) loader_samples=1 ;;  # dependency/exports/IMC/testing samples + resolver fixtures (mods/samples)
    --no-build) build=0 ;;
    *) echo "unknown option $1" >&2; exit 2 ;;
  esac
  shift
done
[[ -f $server/enshrouded_server.exe ]] || { echo "$server has no enshrouded_server.exe" >&2; exit 1; }
server_pid() {
  # the lowest PID of a server running from folder $1, found by its exact process name in /proc (no process-search or
  # kill-by-name tools: the owner's guard blocks them); a process that exits mid-scan is skipped
  local want d c p best=
  want=$(readlink -f "$1")
  for d in /proc/[0-9]*; do
    { IFS= read -r c < "$d/comm"; } 2>/dev/null || continue
    [[ $c == enshrouded_serv ]] || continue
    p=${d#/proc/}
    [[ -z $best ]] || ((p < best)) || continue
    [[ $(readlink -f "$d/cwd" 2>/dev/null) == "$want" ]] && best=$p
  done
  [[ -z $best ]] || echo "$best"
  return 0
}
p=$(server_pid "$server")
[[ -z $p ]] || { echo "server in $server is running (pid $p); stop it first" >&2; exit 1; }

# kiln/dotnet/ is copied from .cache/dotnet-win-x64/root (tools/package/fetch-dotnet.sh), which is not in git: a fresh
# worktree has none, and the copy at the end of the deploy would stop with rsync rc 23 after the whole build. Checked
# first, with or without --no-build; fetch-dotnet.sh uses a cached pinned zip as is and downloads only a missing one.
if ! "$repo/tools/package/fetch-dotnet.sh" --check >/dev/null 2>&1; then
  echo "deploy: no usable private .NET runtime in $repo/.cache/dotnet-win-x64 (a fresh worktree has none): fetching it with tools/package/fetch-dotnet.sh" >&2
  "$repo/tools/package/fetch-dotnet.sh" >&2 \
    || { echo "deploy: tools/package/fetch-dotnet.sh failed; kiln/dotnet/ cannot be laid out without the pinned .NET runtime (needs network once, then it is cached)" >&2; exit 1; }
fi

out=${KILN_OUT:-$repo/native/build}
export KILN_OUT=$out
warn() { echo "deploy: WARNING: $*" >&2; }
if ((build)) && [[ ${KILN_BUILD_FROM:-} == pipe ]]; then
  (to=$(realpath -m -- "$out") && cd "$repo" && tools/pipe/pipe get runtime --to "$to") || { echo "deploy: pipe get runtime failed (see above); without KILN_BUILD_FROM=pipe the build is made here" >&2; exit 1; }
  if ((loader_samples)); then "$repo/mods/samples/build.sh" >/dev/null || warn "loader samples failed to build"; fi
elif ((build)); then
  # Core targets must build; each service and mod builds on its own, so one broken service only drops
  # that service from this deploy.
  "$repo/native/build.sh" kiln-core kiln-proxy kiln-native-hello >/dev/null
  for dir in "$repo"/native/services/*/; do
    svc=$(basename "$dir"); [[ -f $dir/CMakeLists.txt ]] || continue
    "$repo/native/build.sh" "kiln-$svc" >/dev/null 2>&1 || warn "native service $svc failed to build; skipped"
  done
  for dir in "$repo"/native/plugins/*/; do
    plg=$(basename "$dir"); [[ -f $dir/CMakeLists.txt ]] || continue
    if [[ $plg == shroudforge ]]; then
      "$repo/native/build.sh" "kiln-$plg" || { echo "deploy: ShroudForge adapter build failed" >&2; exit 1; }
    else
      "$repo/native/build.sh" "kiln-$plg" >/dev/null 2>&1 || warn "native plugin $plg failed to build; skipped"
    fi
  done
  if [[ -f $repo/native/plugins/emf/lua/CMakeLists.txt ]]; then
    "$repo/native/build.sh" emf-lua >/dev/null 2>&1 || warn "EMF Lua host failed to build; skipped"
  fi
  # The managed parts: all of them as one solution (tools/package/one_solution.py); when that fails (or with
  # KILN_ONE_SOLUTION=0) each project builds alone, as before, so one broken service only drops that service.
  if ! python3 -I "$repo/tools/package/one_solution.py" deploy \
      --to "$out/host" "$repo/managed/Kiln.Host/Kiln.Host.csproj" "$repo"/managed/services/*/*.csproj "$repo/managed/Kiln.Game/Kiln.Game.csproj" \
      --to "$out/mods/hello" "$repo/mods/samples/Hello/Hello.csproj" >/dev/null; then
    echo "deploy: building each managed project alone" >&2
    dotnet build "$repo/managed/Kiln.Host/Kiln.Host.csproj" -c Release -o "$out/host" --artifacts-path "$out/dotnet" -v q -nologo >/dev/null
    for proj in "$repo"/managed/services/*/*.csproj; do  # service assemblies live next to Kiln.Api (shared by every mod)
      [[ -f $proj ]] || continue
      if [[ $(basename "$proj") == Kiln.Eml.csproj ]]; then
        dotnet build "$proj" -c Release -o "$out/host" --artifacts-path "$out/dotnet" -v q -nologo \
          || { echo "deploy: Kiln.Eml build failed" >&2; exit 1; }
      else
        dotnet build "$proj" -c Release -o "$out/host" --artifacts-path "$out/dotnet" -v q -nologo >/dev/null 2>&1 \
          || warn "managed service $(basename "$proj" .csproj) failed to build; skipped"
      fi
    done
    # generated game types (tools/typegen), shared like the services; the build needs python3. A missing Kiln.Game would
    # leave every mod that uses it unloadable, so a failed build stops the deploy, with its error lines.
    game_log=$out/deploy-kiln-game.log
    if ! dotnet build "$repo/managed/Kiln.Game/Kiln.Game.csproj" -c Release -o "$out/host" --artifacts-path "$out/dotnet" -v q -nologo >"$game_log" 2>&1; then
      { grep -E '(^|: )error' "$game_log" | sort -u || tail -25 "$game_log"; } >&2
      echo "deploy: Kiln.Game failed to build (log: $game_log)" >&2
      exit 1
    fi
    dotnet build "$repo/mods/samples/Hello/Hello.csproj" -c Release -o "$out/mods/hello" --artifacts-path "$out/dotnet" -v q -nologo >/dev/null \
      || warn "Hello sample failed to build"
  fi
  # one Kiln.Game per verified game build: host/game/<side>-<sha12>/ (Kiln.Host picks the running exe's)
  "$repo/tools/typegen/build-game.sh" "$out/host" >/dev/null || { echo "deploy: tools/typegen/build-game.sh failed" >&2; exit 1; }
  if ((loader_samples)); then "$repo/mods/samples/build.sh" >/dev/null || warn "loader samples failed to build"; fi
  # kiln-eml, the GPL-3 EML plugin (gpl/kiln-eml, docs/kiln/eml.md): into bin/plugins like Kiln's own plugins
  if [[ -x $repo/gpl/kiln-eml/build.sh ]]; then "$repo/gpl/kiln-eml/build.sh" || { echo "deploy: kiln-eml build failed" >&2; exit 1; }; fi
fi
if ((!build)) && grep -qs '"done": false' "$out/.pipe-get.json"; then
  echo "deploy: a pipe get into $out was cut off, so what lies there is of two builds: start it again (KILN_BUILD_FROM=pipe, without --no-build)" >&2; exit 1
fi
sfb=$out/shroudforge-build/shroudforge
if [[ -d $sfb ]]; then
  for required in shroudforge-runtime.dll kfc-runtime.dll NOTICE.txt SOURCE.txt version.json LICENSES/kfc-parser-GPL-3.0.txt LICENSES/ShroudForge-MIT.txt; do
    [[ -s $sfb/$required ]] || { echo "deploy: incomplete ShroudForge component: $required" >&2; exit 1; }
  done
fi
bin=$out/cmake/bin
k=$server/kiln
mkdir -p "$k"/{sigdb/builds/server,host,mods,plugins,services,logs,control,data}
# Lab-only parts: kiln-labbot (bot players, native/services/labbot), labbot-test (their control channel) and tools-test
# (the bot's terrain strokes, mods/tests/tools-test) go to a lab only: a server whose kiln.json policy is "any" (the rule
# kiln.labbot reads: the top level, then the "server" section's). Any other server (tools/live/live.sh deploys the live
# server with the default ask) never gets them, and an earlier deploy's copy is removed. Release bundles never
# carry them (tools/package/stage.sh).
lab_only_services=(kiln-labbot) lab_only_mods=(labbot-test lab-agent hit-listener tools-test aitarget-lab damage-lab atkspeed-test modattr-lab carried-lab-test routines-travel-test tool-materials-test)
effective_policy=$(python3 - "$k/kiln.json" "$policy" <<'PY'
import json, sys
path, given = sys.argv[1:]
try:
    cfg = json.load(open(path))
except FileNotFoundError:
    cfg = {}  # this deploy writes it: the policy given, else ask
except (OSError, ValueError):
    cfg = None
if not isinstance(cfg, dict):
    print("unreadable")
else:
    top = given or cfg.get("policy") or "ask"
    if not given and top == "verified-only":
        top = "ask"
    server = cfg.get("server")
    if given:
        print(given)
    elif isinstance(server, dict) and isinstance(server.get("policy"), str):
        print(server["policy"])
    else:
        print(top)
PY
)
lab=0
[[ $effective_policy == any ]] && lab=1
install -m 644 "$bin/dinput8.dll" "$server/dinput8.dll"
install -m 644 "$bin/kiln-core.dll" "$bin/kiln-core.pdb" "$k/"
lab_only_out=()
if ((!lab)); then for s in "${lab_only_services[@]}"; do lab_only_out+=(--exclude="$s.*"); done; fi
rsync -a --delete "${lab_only_out[@]}" --include='*.dll' --include='*.pdb' --exclude='*' "$bin/services/" "$k/services/" 2>/dev/null || true
if ((!lab)); then
  for s in "${lab_only_services[@]}"; do rm -f "$k/services/$s.dll" "$k/services/$s.pdb"; done
  for m in "${lab_only_mods[@]}"; do rm -rf "${k:?}/mods/$m"; done
  for s in "${lab_only_services[@]}"; do
    if [[ -f $bin/services/$s.dll ]]; then echo "deploy: not a lab (policy $effective_policy): $s and the lab-only mods left out"; fi
  done
fi
# Kiln's own plugins (native/plugins/*, e.g. kiln-emf.dll); other plugins already in kiln/plugins stay.
[[ -d $bin/plugins ]] && rsync -a --include='*.dll' --include='*.pdb' --exclude='*' "$bin/plugins/" "$k/plugins/"
# Deploy the source-built EMF Lua host and notices with kiln-emf, matching the runtime bundle's emf component.
if [[ -s $bin/plugins/kiln-emf.dll && -s $bin/emf-lua/lua.dll && -s $bin/emf-lua/mod.json ]]; then
  el=$k/plugins/emf-lua
  install -d "$el"
  install -m 644 "$bin/emf-lua/lua.dll" "$bin/emf-lua/mod.json" "$el/"
  install -m 644 "$repo/licenses/EMF-LICENSE.txt" "$el/EMF-LICENSE.txt"
  install -m 644 "$repo/native/plugins/emf/lua/third_party/lua/LICENSE.txt" "$el/Lua-LICENSE.txt"
  cat > "$el/SOURCE.txt" <<'EOF'
EMF's Lua host 1.45.0 (MIT), built from source in Kiln (native/plugins/emf/lua): 1.43.0 and Kiln's own additions.
Upstream origin: https://github.com/matenm/emf-enshrouded/tree/v0.6.23/mods/lua and src/lua_host (commit 32f0ac9).
Lua 5.4.9 (MIT): native/plugins/emf/lua/third_party/lua.
EOF
  chmod 644 "$el/SOURCE.txt"
fi
# kiln-eml ships with its GPL-3 licence and notice (as the runtime bundle's eml component does)
if [[ -f $k/plugins/kiln-eml.dll ]]; then
  install -m 644 "$repo/gpl/kiln-eml/LICENSE" "$k/plugins/kiln-eml.LICENSE.txt"
  install -m 644 "$repo/gpl/kiln-eml/NOTICE.txt" "$k/plugins/kiln-eml.NOTICE.txt"
fi
# ShroudForge's runtime (GPL-3 component) when it was built: third_party/shroudforge/kiln/build.sh $KILN_OUT/shroudforge-build
if [[ -d $sfb ]]; then
  rsync -a --delete "$sfb/" "$k/plugins/shroudforge/"
  [[ -s $out/prepass/win/bin/kiln-prepass.exe ]] && install -m 644 "$out/prepass/win/bin/kiln-prepass.exe" "$k/plugins/shroudforge/kiln-prepass.exe"
fi
# Enshwick's loader (MIT) for kiln-enshwick when it was built (native/plugins/enshwick/tools/build-runtime.sh, default
# $KILN_OUT/enshwick-runtime), laid out as the runtime bundle's enshwick component
ewb=$out/enshwick-runtime
if [[ -s $ewb/enshwick.dll && -s $ewb/LICENSE ]]; then
  mkdir -p "$k/plugins/enshwick"
  install -m 644 "$ewb/enshwick.dll" "$ewb/enshwick.tag" "$k/plugins/enshwick/"
  install -m 644 "$ewb/LICENSE" "$k/plugins/enshwick/LICENSE.txt"
fi

install -m 644 "$repo/native/core/compat-rules.json" "$k/compat-rules.json"  # Kiln's shipped compat rules, as the bundle's core
rm -rf "$k/locales" && mkdir -p "$k/locales" && install -m 644 "$repo"/runtime/locales/*.json "$k/locales/"  # Kiln's texts, as the bundle's core
python3 -I "$repo/tools/package/stage-cooktools.py" "$repo" "$k/cooktools" >/dev/null  # server cook tools (matches bundle component cooktools)
install -m 644 "$repo/sigdb/symbols/server.json" "$k/sigdb/server.json"
rm -rf "$k/sigdb/server.d" && mkdir -p "$k/sigdb/server.d"
cp "$repo"/sigdb/symbols/server.d/*.json "$k/sigdb/server.d/" 2>/dev/null || true
python3 "$repo/tools/sigport/sides.py" parts "$k/sigdb/server.d" >/dev/null  # the .d files the core loads (sides.py)
cp "$repo"/sigdb/builds/server/*.json "$k/sigdb/builds/server/" 2>/dev/null || true
rm -rf "$k/sigdb/mods/server"
for override in "$repo/sigdb/mods/server/"*.json; do
  [[ -f "$override" ]] || continue
  install -D -m 644 "$override" "$k/sigdb/mods/server/${override##*/}"
done
# Exact engine profiles, as the runtime bundle's sigdb-server has them: kiln.engine reads kiln/sigdb/engine/server at
# start and has no compiled fallback (0.2.0-dev.32.15), so a server without them runs with every engine feature off.
# The bundled ShroudForge runtime gets the same files over its catalog, both sides, as stage.sh overlays them.
rm -rf "$k/sigdb/engine" && mkdir -p "$k/sigdb/engine/server"
install -m 644 "$repo"/sigdb/engine/server/*.json "$k/sigdb/engine/server/"
if [[ -d $sfb ]]; then
  for side in server client; do
    mkdir -p "$k/plugins/shroudforge/profiles/enshrouded/$side"
    install -m 644 "$repo"/sigdb/engine/"$side"/*.json "$k/plugins/shroudforge/profiles/enshrouded/$side/"
  done
fi
rm -rf "$k/regmap" && mkdir -p "$k/regmap/common" "$k/regmap/server"
install -m 644 "$repo"/regmap/common/*.json "$k/regmap/common/"
install -m 644 "$repo/regmap/notread.json" "$k/regmap/notread.json"
if [ -f "$repo/regmap/views.json" ]; then install -m 644 "$repo/regmap/views.json" "$k/regmap/views.json"; fi
cp "$repo"/regmap/server/*.json "$k/regmap/server/" 2>/dev/null || true
rsync -a --delete "$repo/.cache/dotnet-win-x64/root/" "$k/dotnet/"
rsync -a --delete --include='Kiln.*' --include='game/***' --exclude='*' "$out/host/" "$k/host/"
if ((samples)); then
  hello=$out/mods/hello
  mkdir -p "$k/mods/hello"
  install -m 644 "$hello/Hello.dll" "$hello/Hello.pdb" "$hello/kiln.mod.json" "$k/mods/hello/"
  install -m 644 "$bin/kiln-native-hello.dll" "$k/plugins/"
fi
# Every other mod folder (with kiln.mod.json) under $KILN_OUT/mods: the mod's own files, without the shared
# assemblies kiln/host provides (Kiln.Api, Kiln.<Service>, Kiln.Testing) and build leftovers. The entry assembly and the
# manifest's exports are always shipped, even when named Kiln.* (e.g. Kiln.Admin.dll). A manifest-only folder (resolver
# fixtures) is copied as is: the loader reports why it does not load.
for extra in "$out"/mods/*/; do
  [[ -d $extra ]] || continue
  id=$(basename "$extra"); [[ $id == hello || ! -f $extra/kiln.mod.json ]] && continue
  if ((!lab)) && [[ " ${lab_only_mods[*]} " == *" $id "* ]]; then continue; fi  # lab-only (above)
  mapfile -t keep < <(python3 - "$extra/kiln.mod.json" <<'PY' 2>/dev/null || true
import json, re, sys
text = re.sub(r"^\s*//.*$", "", open(sys.argv[1]).read(), flags=re.M)  # kiln.mod.json allows // comments
m = json.loads(re.sub(r",(\s*[}\]])", r"\1", text))                   # and trailing commas
for f in [m.get("entryAssembly", "")] + list(m.get("exports", [])):
    if f and "/" not in f and "\\" not in f: print(f)
PY
)
  mkdir -p "$k/mods/$id" && rsync -a --delete --delete-excluded --exclude='Kiln.*' --exclude='*.deps.json' --exclude='*.runtimeconfig.json' "$extra" "$k/mods/$id/"
  for f in "${keep[@]}"; do
    [[ -f $extra/$f ]] && cp "$extra/$f" "$k/mods/$id/"
    [[ -f $extra/${f%.dll}.pdb ]] && cp "$extra/${f%.dll}.pdb" "$k/mods/$id/"
  done
done
if [[ -n $policy && -f $k/kiln.json ]]; then  # change only the policy key, keep other edits
  python3 - "$k/kiln.json" "$policy" <<'PY'
import json, sys
path, policy = sys.argv[1:]
cfg = json.load(open(path))
server = cfg.get("server")
if policy == "verified-only" or (isinstance(server, dict) and "policy" in server):
    if not isinstance(server, dict):
        server = cfg["server"] = {}
    server["policy"] = policy
else:
    cfg["policy"] = policy
json.dump(cfg, open(path, "w"), indent=2)
PY
elif [[ $policy == verified-only ]]; then
  printf '{\n  "clr": true,\n  "plugins": true,\n  "log_level": "info",\n  "policy": "ask",\n  "server": { "policy": "verified-only" }\n}\n' > "$k/kiln.json"
elif [[ -n $policy ]]; then
  printf '{\n  "clr": true,\n  "plugins": true,\n  "log_level": "info",\n  "policy": "%s"\n}\n' "$policy" > "$k/kiln.json"
elif [[ ! -f $k/kiln.json ]]; then
  printf '{\n  "clr": true,\n  "plugins": true,\n  "log_level": "info",\n  "policy": "ask"\n}\n' > "$k/kiln.json"
fi
if [[ -n $cooked ]]; then
  python3 - "$k/kiln.json" "$cooked" <<'PY'  # "cooked": change only that key, keep other edits
import json, sys
path, cooked = sys.argv[1:]
cfg = json.load(open(path))
cfg["cooked"] = cooked
json.dump(cfg, open(path, "w"), indent=2)
PY
fi
# The game data Mod.OnBoot reads (tools/bootsnap, docs/kiln/modding/boot-snapshot.md): made once per game build into
# kiln/data/boot-gamedata (about a minute and about 300 MB the first time, under a second after), before the server's
# first start lets EML patch the archive (it reads EML's backup pair after that), and only when an enabled profile mod
# or an allowed, unlisted drop-in in kiln/mods asks
# for the boot phase (--if-needed: "no mod needs the boot snapshot" otherwise, and nothing is touched). A failure is a
# warning: the server starts without it and kiln.boot says why. KILN_NO_BOOT_SNAPSHOT=1 skips the step altogether.
if [[ ${KILN_NO_BOOT_SNAPSHOT:-} != 1 ]] && ! python3 -I "$repo/tools/bootsnap/bootsnap.py" make --game "$server" --if-needed; then
  warn "the game data for OnBoot mods was not made (see above): the server starts without it"
fi
shown=$(grep -o '"cooked": "[^"]*"' "$k/kiln.json" | cut -d'"' -f4 || true)
echo "Kiln deployed to $server (policy: $effective_policy, cooked: ${shown:-warn, the default})"
