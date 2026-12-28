# Sourced by release.sh: the checks a release folder must pass. Each check's output goes to the release log; the
# summary is PASS/FAIL per check. Everything runs in $work/checks with its own HOME, data dir, Wine prefix, NuGet
# cache and dbus session, on a private X display: nothing reaches the desktop or the user's own setup.
# The Nexus Mods build (nexus/) gets the same --selftest runs as the direct one (in their own folders and Wine prefix),
# and both must say which distribution they are: direct (updates itself) or nexus (no self-update at all).

ck=""
ck_display() { # starts Xvfb on a free display; prints the display number
  local n=94
  while [[ -e /tmp/.X11-unix/X$n || -e /tmp/.X$n-lock ]]; do n=$((n + 1)); done
  Xvfb ":$n" -screen 0 1280x800x24 -nolisten tcp >/dev/null 2>&1 &
  echo "$n $!"
}

# A --selftest report must match the version, the distribution and the Nexus capability/registration of this release. The
# version: a program holds it in its main only (kiln_stamp::version!()), so one that was linked for another number shows here.
ck_report() { # report.json distribution version
  python3 -c 'import json,os,re,sys
flag = os.environ.get("KILN_NEXUS_ENABLED")
if flag not in (None, "1", "0"):
    sys.exit("KILN_NEXUS_ENABLED must be 0 or 1.")
enabled = flag != "0"
client_id = os.environ.get("KILN_NEXUS_OAUTH_CLIENT_ID") if enabled else None
redirect_uri = os.environ.get("KILN_NEXUS_OAUTH_REDIRECT_URI") if enabled else None
if enabled:
    # Keep the public registration shape in sync with nexus/oauth/registration.rs.
    callback = re.fullmatch(r"http://127\.0\.0\.1:([1-9][0-9]{0,4})/([A-Za-z0-9_./-]{1,128})", redirect_uri or "")
    if not (re.fullmatch(r"[A-Za-z0-9_.-]{1,128}", client_id or "") and callback
            and int(callback[1]) <= 65535 and all(p not in ("", ".", "..") for p in callback[2].split("/"))):
        sys.exit("Enabled release requires valid expected Nexus OAuth public registration.")
r = json.load(open(sys.argv[1]))
print("\n".join(("PASS " if c["ok"] else "FAIL ") + c["name"] + ": " + c["detail"] for c in r["checks"]))
print("Kiln:", r.get("kiln"), "(expected " + sys.argv[3] + ")")
print("distribution:", r.get("distribution"), "(expected " + sys.argv[2] + ")")
oauth = r.get("nexusOAuth")
if not isinstance(oauth, dict):
    oauth = {}
print("Nexus enabled:", oauth.get("enabled"), "(expected", enabled, ") configured:", oauth.get("configured") is True)
valid_oauth = ({"enabled", "configured", "clientId", "redirectUri"} <= oauth.keys()
    and oauth["enabled"] is enabled and oauth["configured"] is enabled
    and oauth["clientId"] == client_id and oauth["redirectUri"] == redirect_uri)
if not valid_oauth:
    print("Nexus capability/registration does not match the release environment.", file=sys.stderr)
marker = "KILN-LAUNCHER-DISTRIBUTION:" + sys.argv[2] + ":self-update=" + ("1" if sys.argv[2] == "direct" else "0")
sys.exit(0 if r["ok"] is True and all(c["ok"] is True for c in r["checks"])
    and sys.argv[2] in ("direct", "nexus") and r.get("distribution") == sys.argv[2] and r.get("buildMarker") == marker
    and r.get("runtimeMarker") == "KILN-LAUNCHER-RUNTIME:" + ("fetch" if sys.argv[2] == "direct" else "carried")
    and sys.argv[3] != "" and r.get("kiln") == sys.argv[3]
    and r.get("releaseBuild") is True and valid_oauth else 1)' "$1" "$2" "${3?ck_report: which version?}"
}

check_appimage() { # [AppImage folder-name distribution]: default the direct build
  local app=${1:-$out/linux/$A} name=${2:-appimage} dist=${3:-direct} n xvfb code
  read -r n xvfb < <(ck_display)
  sleep 1
  mkdir -p "$ck/$name"/{home,data,tmp}
  set +e
  env -i PATH=/usr/bin:/bin HOME="$ck/$name/home" TMPDIR="$ck/$name/tmp" XDG_RUNTIME_DIR="$ck/$name/tmp" DISPLAY=":$n" \
    KILN_DATA_DIR="$ck/$name/data" KILN_STEAM_ROOTS="$ck/$name/steam" \
    dbus-run-session -- "$app" --selftest --out "$ck/$name/selftest.json"
  code=$?
  set -e
  kill "$xvfb" 2>/dev/null || true
  ck_report "$ck/$name/selftest.json" "$dist" "$version" && ((code == 0))
}

ck_pfx=wine-pfx
ck_wine() { # wine in the check prefix ($ck/$ck_pfx), on the private display $ck_n
  env WINEPREFIX="$ck/$ck_pfx" WINEDEBUG=-all WINEDLLOVERRIDES="mscoree,mshtml=;winemenubuilder.exe=d" DISPLAY=":$ck_n" \
    HOME="$ck/wine-home" wine "$@"
}

check_nsis() { # [setup prefix-name distribution]: default the direct build in $ck/wine-pfx
  local setup_exe=${1:-$out/windows/$S} dist=${3:-direct} xvfb exe report code
  ck_pfx=${2:-wine-pfx}
  read -r ck_n xvfb < <(ck_display)
  sleep 1
  mkdir -p "$ck/$ck_pfx" "$ck/wine-home"
  ck_wine wineboot -i >/dev/null 2>&1
  # tell the installer WebView2 is there, so it downloads nothing (the selftest does not use it). It looks under HKLM first and then here; under
  # HKLM the key would sit where a 32-bit reg (Ubuntu's Wine) and the 32-bit setup do not agree
  ck_wine reg add 'HKCU\SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}' /v pv /t REG_SZ /d 120.0.0.0 /f >/dev/null 2>&1
  ck_wine "$setup_exe" /S
  env WINEPREFIX="$ck/$ck_pfx" wineserver -w
  exe=$(find "$ck/$ck_pfx/drive_c" -iname kiln-launcher.exe -path '*Kiln*' | head -1)
  [[ -n $exe ]] || { echo "the setup installed no kiln-launcher.exe"; kill "$xvfb"; ck_pfx=wine-pfx; return 1; }
  echo "installed: ${exe#"$ck"/}"
  report=$ck/selftest-windows-$dist.json
  set +e
  ck_wine "$exe" --selftest --out "$(env WINEPREFIX="$ck/$ck_pfx" winepath -w "$report")"
  code=$?
  set -e
  env WINEPREFIX="$ck/$ck_pfx" wineserver -w
  kill "$xvfb" 2>/dev/null || true
  ck_pfx=wine-pfx
  ck_report "$report" "$dist" "$version" && ((code == 0))
}

# The Nexus Mods build has none of the self-update: no update feed, no updater key, no updater plugin in its AppImage
# (unpacked), its deb, the exe inside its setup and the exe the setup installed under Wine; no .sig in nexus/. It
# carries this release's runtime and nothing that downloads one. The direct build has all of it (the same scan, the
# other way round): it holds this release's runtime pin and no runtime.
check_nexus_updater() {
  local files=("$out/nexus/linux/$A" "$out/nexus/linux/$D") installed
  [[ -n $nexus_setup ]] && files+=("$out/nexus/windows/$S")
  installed=$(find "$ck/wine-pfx-nexus/drive_c" -iname kiln-launcher.exe -path '*Kiln*' 2>/dev/null | head -1)
  [[ -n $installed ]] && files+=("$installed")
  [[ -z $nexus_setup || -n $installed ]] || { echo "no installed Nexus kiln-launcher.exe (the Wine install check failed)"; return 1; }
  python3 "$lib/release.py" updater --absent --pubkey "$ck/embedded.pub" --runtime "$out/runtime/kiln-runtime-$version.zip" \
    --no-sig "$out/nexus" --tmp "$ck" "${files[@]}"
}

check_direct_updater() {
  local files=("$out/linux/$A" "$out/linux/$D")
  [[ -n $setup ]] && files+=("$out/windows/$S")
  [[ -n $rpm ]] && files+=("$out/linux/$R")
  python3 "$lib/release.py" updater --present --pubkey "$ck/embedded.pub" --runtime-pin "$runtime_pin" --tmp "$ck" "${files[@]}"
}

# What the direct launchers download (kiln_runtime_fetch::runtime_pack): the pin baked into them names this folder's zip and
# .tar.zst and where they are published, and the .tar.zst gives the zip back byte for byte. Checked by the tool that
# made it and, knowing nothing of it, by lib/runtimepack.py.
check_runtime_pack() {
  local f=$out/runtime/kiln-runtime-$version
  "$linux_bin/runtime-pack" check --pin "$runtime_pin" --zip "$f.zip" --pack "$f.tar.zst" || return
  python3 -I "$lib/runtimepack.py" check --pin "$runtime_pin" --zip "$f.zip" --pack "$f.tar.zst" --release "$name" --version "$version"
}

check_wine_cli() {
  local xvfb v1 v2
  read -r ck_n xvfb < <(ck_display)
  mkdir -p "$ck/wine-pfx" "$ck/wine-home"
  v1=$(ck_wine "$out/runtime/kilnctl.exe" --version | tr -d '\r')
  v2=$(ck_wine "$out/sdk/kiln.exe" --version | tr -d '\r')
  env WINEPREFIX="$ck/wine-pfx" wineserver -w
  kill "$xvfb" 2>/dev/null || true
  echo "kilnctl.exe: $v1; kiln.exe: $v2"
  [[ $v1 == "kilnctl $version" && $v2 == "kiln $version" ]]
}

check_rpm() {
  python3 -I - "$lib/release.py" "$out/linux/$R" "$ck" <<'PY'
import importlib.util, os, sys, tempfile
spec = importlib.util.spec_from_file_location("release", sys.argv[1])
r = importlib.util.module_from_spec(spec)
spec.loader.exec_module(r)
with tempfile.TemporaryDirectory(dir=sys.argv[3]) as d:
    r.extract("rpm", sys.argv[2], d)
    if not any(os.path.isfile(os.path.join(base, "kiln-launcher")) and base.endswith("/usr/bin")
               for base, _, _ in os.walk(d)):
        sys.exit("rpm has no usr/bin/kiln-launcher")
PY
}

# the server pack: only the components kilnctl deploy --bundle installs on a server, no .exe file (rented hosts block them),
# every file the runtime zip's bytes at its manifest path, safe names, sorted, one time, and a second build
# byte-identical; the systemd units beside it
check_server_pack() {
  python3 "$lib/serverpack.py" check "$out/runtime/kiln-server-$version.zip" --runtime "$out/runtime/kiln-runtime-$version.zip" \
    --readme "$here/templates/KILN-SERVER-README.txt" --version "$version" --epoch "$SOURCE_DATE_EPOCH" || return
  local u
  # A missing component would otherwise make two equally incomplete archives compare equal.
  for u in kiln-runtime kiln-server; do
    unzip -p "$out/runtime/$u-$version.zip" kiln/cooktools/python.zip | cmp - "$src/.cache/python-win-x64/python.zip" \
      || { echo "$u lacks the verified server Python archive"; return 1; }
  done
  for u in kiln@.service kiln-backup@.service kiln-backup@.timer kiln-control@.service; do
    cmp "$src/runner/systemd/$u" "$out/runtime/$u" || { echo "runtime/$u missing or not the source's"; return 1; }
  done
  echo "systemd units: OK"
}

# kiln carries the cook tools: with no checkout (a release build knows none) it unpacks its own copy and cooks a
# made-up game (tools/modelcook/tests/fakegame.py: nothing of the real game) with this machine's python3. Also:
# soundcook's helper is in the copy, runs, and needs no newer glibc than the other Linux files.
check_cook_shipped() {
  local d=$ck/cook
  rm -rf "$d" && mkdir -p "$d/data" "$d/out" "$d/glibc" || return
  python3 "$src/tools/modelcook/tests/fakegame.py" "$d/client" --side client --mod "$d/mod" --kiln-out "$d/out" || return
  # KILN_OUT: the made-up game's exe is no PE file; its type table is the cache fakegame.py wrote there
  env -u KILN_REPO -u KILN_GAME -u KILN_PYTHON KILN_DATA_DIR="$d/data" KILN_OUT="$d/out" "$out/sdk/kiln" cook "$d/mod" --game "$d/client" || return
  [[ -d $d/mod/assets/cooked ]] || { echo "no assets/cooked after the cook"; return 1; }
  local copy helper
  copy=$(find "$d/data/cooktools" -mindepth 1 -maxdepth 1 -type d | head -1)
  [[ -f $copy/tools/modelcook/modelcook.py && -f $copy/.complete ]] || { echo "the tools were not unpacked under $d/data/cooktools"; return 1; }
  [[ ! -e $copy/tools/modelcook/tests ]] || { echo "the shipped tools hold tests"; return 1; }
  helper=$copy/bin/kiln-soundcook
  [[ -x $helper ]] || { echo "soundcook's helper is not in the shipped copy"; return 1; }
  python3 "$lib/release.py" glibc "$copy/bin" --max "${glibc_max:-2.35}" --tmp "$d/glibc" || return
  # the helper works: it says its version, and cooks a made-up 44.1 kHz stereo WAV, which only it can (the tools'
  # own Python path takes 48 kHz only): decoded, resampled to 48 kHz, encoded
  "$helper" version || return
  python3 -I -c 'import math, struct, sys, wave
w = wave.open(sys.argv[1], "wb"); w.setnchannels(2); w.setsampwidth(2); w.setframerate(44100)
w.writeframes(b"".join(struct.pack("<hh", int(12000 * math.sin(i / 20)), int(12000 * math.sin(i / 31))) for i in range(8820))); w.close()' "$d/tone.wav" || return
  "$helper" cook "$d/tone.wav" --pcm "$d/tone.pcm" --qoa "$d/tone.qoa" || return
  [[ -s $d/tone.pcm && -s $d/tone.qoa ]] || { echo "the helper cooked nothing"; return 1; }
  env -u KILN_REPO -u KILN_GAME -u KILN_PYTHON KILN_DATA_DIR="$d/data" KILN_OUT="$d/out" "$out/sdk/kiln" cook "$d/mod" --game "$d/client" --check
}

# Both say this release's version (until 33.34 `kiln --version` printed its crate's, 0.2.0-dev). That kiln was built for this
# release shows in check_library_check too: it takes a companion of its own version only.
check_cli_versions() {
  local a b
  a=$("$out/runtime/kilnctl" --version) || return
  b=$("$out/sdk/kiln" --version) || return
  echo "kilnctl: $a; kiln: $b"
  [[ $a == "kilnctl $version" && $b == "kiln $version" ]]
}

check_start_ubuntu() { # the Linux files on a clean Ubuntu 22.04 (start-test.sh: a throwaway container, needs network)
  local dist=${1:-direct} suffix=""
  [[ $dist == direct ]] || suffix=-nexus
  "$here/linux-build/start-test.sh" "$out" --distro ubuntu22 --distribution "$dist" --kiln-version "$version" \
    --out "$ck/start-ubuntu22$suffix" --wait 5
}

# The tripwire tests of a build with Nexus off return at once in a build with Nexus on, so a plain cargo test checks
# nothing of them. A release built with KILN_NEXUS_ENABLED=0 runs them compiled that way (own target folders under
# the release's cargo folder). A release with Nexus on has no disabled build to test.
check_disabled_nexus_tests() {
  if [[ ${KILN_NEXUS_ENABLED:-1} != 0 ]]; then
    echo "Nexus is on in this release: the disabled-build tests do not apply"
    return 0
  fi
  # a test build's beta identity (KILN_LAUNCHER_CHANNEL/BETA/BASE_RELEASE) is for the shipped launcher only: the
  # tripwire test binaries compile from the export, whose version is still X.Y.Z-dev, and build.rs refuses a beta base
  # release that does not precede it (0.2.0-dev.29.19 beta 1's check failed so; the shipped launcher was fine)
  (cd "$src" && KILN_LAUNCHER_CHANNEL= KILN_LAUNCHER_BETA= KILN_LAUNCHER_BASE_RELEASE= linux "$src/tools/test-nexus-disabled.sh")
}

# A subshell: its package cache and dotnet home never reach the release's own shell, also when a step fails half-way.
check_template() (
  local d=$ck/template
  rm -rf "$d" && mkdir -p "$d" || return
  # a scratch package cache: the user's ~/.nuget/packages never sees these test packages
  export NUGET_PACKAGES=$d/packages DOTNET_CLI_HOME=$d/home
  dotnet new install "$out/sdk/Kiln.Templates.$sdk_version.nupkg" --debug:custom-hive "$d/hive" || return
  (cd "$d" && dotnet new kiln-mod -n CheckMod --feed "$out/sdk" --debug:custom-hive "$d/hive") || return
  # the new project names this release's Kiln.Sdk, so it restores this release's packages and no cached older ones
  grep -q "Sdk=\"Kiln.Sdk/$sdk_version\"" "$d/CheckMod/CheckMod.csproj" || { echo "CheckMod.csproj does not name Kiln.Sdk/$sdk_version"; return 1; }
  (cd "$d/CheckMod" && dotnet build -c Release -nologo -v q) || return
  local m; m=$(find "$d/CheckMod" -path '*/bin/*' -name kiln.mod.json | head -1)
  [[ -n $m ]] || { echo "no kiln.mod.json in the build output"; return 1; }
  echo "built: ${m#"$d"/}"; cat "$m"
  (cd "$d" && dotnet new kiln-library -n CheckLibrary --feed "$out/sdk" --debug:custom-hive "$d/hive") || return
  grep -Fq "Sdk=\"Kiln.Sdk/$sdk_version\"" "$d/CheckLibrary/CheckLibrary.csproj" || return 1
  (cd "$d/CheckLibrary" && dotnet build -c Release -nologo -v q -t:KilnPack -p:KilnPackageOutputPath="$d/packs") || return
  [[ -s $d/packs/check-library-0.1.0.kiln &&
     -s $d/CheckLibrary/obj/Release/net10.0/check-library.contract.json &&
     -s $d/CheckLibrary/obj/Release/net10.0/check-library.api.md ]] || return 1
  python3 -I "$src/mods/samples/Community/Local/export.py" "$out/sdk/Kiln.Sdk.$sdk_version.nupkg" "$d/examples.zip" || return
  cmp "$d/examples.zip" "$out/sdk/kiln-library-examples-$version.zip" || return
  check_template_boot "$d"
)

# The boot case: a template mod with <KilnBoot>true</KilnBoot> and an OnBoot that reads its settings (Config.Register and
# Value work there), no kiln.mod.json of its own. It builds only when the packed analyzers see KilnBoot (else KILN034,
# an error) and allow the settings read in boot code (KILN035, a warning, made an error here); its kiln.mod.json says
# "boot": true.
check_template_boot() { # template dir (check_template's: its package cache and template hive)
  local d=$1 p=$1/BootCheck
  (cd "$d" && dotnet new kiln-mod -n BootCheck --feed "$out/sdk" --debug:custom-hive "$d/hive") || return
  [[ -f $p/BootCheck.csproj && -f $p/BootCheckMod.cs && ! -e $p/kiln.mod.json ]] \
    || { echo "dotnet new kiln-mod -n BootCheck: not the expected project (BootCheck.csproj, BootCheckMod.cs, no kiln.mod.json)"; return 1; }
  python3 - "$p" <<'PY' || return
import pathlib, sys
p = pathlib.Path(sys.argv[1])
proj = p / "BootCheck.csproj"
text = proj.read_text(encoding="utf-8")
if text.count("</PropertyGroup>") < 1:
    sys.exit("BootCheck.csproj has no PropertyGroup")
text = text.replace("</PropertyGroup>", "  <KilnBoot>true</KilnBoot>\n    <WarningsAsErrors>$(WarningsAsErrors);KILN035</WarningsAsErrors>\n  </PropertyGroup>", 1)
proj.write_text(text, encoding="utf-8")
mod = p / "BootCheckMod.cs"
text = mod.read_text(encoding="utf-8")
anchor = "    public override void OnLoad()"
if anchor not in text:
    sys.exit("BootCheckMod.cs has no OnLoad override to put OnBoot before")
text = text.replace(anchor, "    public override void OnBoot(BootContext boot)\n    {\n"
                    "        if (!Config.Register<BootCheckSettings>().Value.Enabled) return;\n    }\n\n" + anchor, 1)
text += "\npublic sealed class BootCheckSettings\n{\n    public bool Enabled { get; set; } = true;\n}\n"
mod.write_text(text, encoding="utf-8")
PY
  (cd "$p" && dotnet build -c Release -nologo -v q) || { echo "the boot mod (KilnBoot, OnBoot) did not build against the packed SDK"; return 1; }
  local m; m=$(find "$p" -path '*/bin/*' -name kiln.mod.json | head -1)
  [[ -n $m ]] || { echo "no kiln.mod.json in the boot mod's build output"; return 1; }
  python3 -c 'import json,sys; m=json.load(open(sys.argv[1])); sys.exit(0 if m.get("boot") is True else "kiln.mod.json of the KilnBoot mod has no \"boot\": true")' "$m" \
    || { cat "$m"; return 1; }
  echo "built (KilnBoot): ${m#"$d"/}"
}

check_vsix() {
  local v; v=$(ls "$out"/sdk/*.vsix)
  unzip -l "$v"
  # the listing first: `unzip -l | grep -q` can end unzip with SIGPIPE, which pipefail takes for a failed check
  local listing; listing=$(unzip -l "$v") || return
  grep -q 'extension/package.json' <<<"$listing" && grep -q 'extension/dist/extension.js' <<<"$listing"
}

# Every one of our programs is looked at: in the folder, in the setups, in the runtime zip. One that cannot be unpacked is red.
check_authenticode() {
  local d f; d=$(mktemp -d -p "$ck") || return
  local files=("$out/runtime/kilnctl.exe" "$out/sdk/kiln.exe")
  if [[ -d $out/sdk/library-check ]]; then
    mapfile -t lc_signed < <(find "$out/sdk/library-check" -maxdepth 1 -type f \( -iname '*.dll' -o -iname '*.exe' \) | sort)
    files+=("${lc_signed[@]}")
  fi
  [[ -n $setup ]] && files+=("$out/windows/$S")
  [[ -n $nexus_setup ]] && files+=("$out/nexus/windows/$S")
  for f in ${setup:+windows} ${nexus_setup:+nexus/windows}; do
    { mkdir -p "$d/$f" && 7z x -y "-o$d/$f" "$out/$f/$S" >"$d/7z.txt" 2>&1 && [[ -f $d/$f/kiln-launcher.exe ]]; } ||
      { tail -5 "$d/7z.txt"; echo "no kiln-launcher.exe came out of the setup in $f/: not all of it can be checked"; return 1; }
  done
  mapfile -t inner < <(find "$d" -type f \( -iname '*.dll' -o -iname '*.exe' \) -not -iname '*webview*' | sort)
  unzip -q "$out/runtime/kiln-runtime-$version.zip" -d "$d/rt" || return
  mapfile -t rt < <(find "$d/rt" -type f \( -iname '*.dll' -o -iname '*.exe' \) -not -path '*/kiln/dotnet/*' | sort)
  ((${#rt[@]})) || { echo "no program in the runtime zip: nothing of it was checked"; return 1; }
  "$here/authenticode.sh" verify "${files[@]}" "${inner[@]}" "${rt[@]}"
}

# A test build's folder (release.sh --beta N): no nexus/, only the beta channel's manifests, each naming the build id
check_beta_folder() {
  [[ ! -e $out/nexus ]] || { echo "a test build has a nexus/ folder"; return 1; }
  local f
  for f in "$out"/updates/frostdev.io/*/latest.json; do
    [[ $f == "$out/updates/frostdev.io/beta/latest.json" ]] || { echo "a test build must not write $f"; return 1; }
  done
  python3 - "$out/updates/frostdev.io/beta/latest.json" "$out/updates/github/latest.json" "$build_id" "$beta" <<'PY'
import json, sys
for p in sys.argv[1:3]:
    m = json.load(open(p))
    k = m.get("kiln", {})
    assert m["version"] == sys.argv[3], (p, m["version"])
    assert k.get("channel") == "beta" and k.get("beta") == int(sys.argv[4]), (p, k)
print("beta manifests:", sys.argv[3])
PY
}

# The MCP data bundle (docs/kiln/modding/mcp.md): the shipped kiln loads the shipped bundle offline and answers from it.
check_mcp_bundle() {
  local z="$out/sdk/kiln-mcp-data-${name:-$version}.zip" t
  [[ -f $z ]] || { echo "no $z"; return 1; }
  t=$(env -u KILN_REPO -u KILN_MCP_DATA "$out/sdk/kiln" mcp --offline --data "$z" call kiln_versions) || return
  grep -q "Kiln ${name:-$version}" <<<"$t" || { echo "kiln_versions does not name ${name:-$version}: $t"; return 1; }
  env -u KILN_REPO -u KILN_MCP_DATA "$out/sdk/kiln" mcp --offline --data "$z" call kiln_api '{"name": "Mod"}' >/dev/null
}

# The offline trusted library checker (tools/package/library-check.sh): sdk/library-check/ and
# sdk/kiln-library-check-<version>.zip match, pass binary/glibc/hash audits, and pair cleanly with sdk/kiln
# both in-place and unpacked beside a standalone copy of kiln.
check_library_check() {
  local plats=linux-x86_64
  if [[ -n ${setup:-} || -f $out/sdk/kiln.exe ]]; then plats=linux-x86_64,windows-x86_64; fi
  "$src/tools/package/library-check.sh" check "$out/sdk" "$version" --platforms "$plats" --max-glibc "${glibc_max:-2.35}" || return
  "$out/sdk/kiln" library checker --verify-bundle || return
  local d=$ck/library-check-standalone
  rm -rf "$d" && mkdir -p "$d" || return
  install -m 755 "$out/sdk/kiln" "$d/kiln" || return
  if "$d/kiln" library checker --verify-bundle >/dev/null 2>&1; then
    echo "standalone kiln without library-check unexpectedly passed" >&2
    return 1
  fi
  python3 -I -c 'import os, stat, sys, zipfile
zpath, dest = sys.argv[1], sys.argv[2]
with zipfile.ZipFile(zpath) as z:
    for info in z.infolist():
        target = os.path.join(dest, info.filename)
        os.makedirs(os.path.dirname(target), exist_ok=True)
        with open(target, "wb") as f: f.write(z.read(info))
        mode = (info.external_attr >> 16) & 0o777
        if mode: os.chmod(target, mode)
' "$out/sdk/kiln-library-check-$version.zip" "$d" || return
  "$d/kiln" library checker --verify-bundle
}

run_checks() {
  ck=$work/checks
  rm -rf "$ck" && mkdir -p "$ck"
  check "SHA256SUMS matches the folder" python3 "$lib/release.py" sums "$out" --check
  python3 -c 'import json,sys; print(json.load(open(sys.argv[1]))["plugins"]["updater"]["pubkey"])' \
    "$src/launcher/src-tauri/tauri.conf.json" >"$ck/embedded.pub"
  # a test build's files are signed for its build id (X.Y.Z-dev.N+beta.B), a release's for its version
  check "updater signatures verify against the launcher's built-in key, signed for ${build_id:-$version}" \
    python3 "$lib/release.py" verify --pubkey "$ck/embedded.pub" --version "${build_id:-$version}" "${updater_files[@]}"
  check "AppImage --selftest on a private display (distribution direct)" check_appimage
  # a test build has no Nexus Mods build (release.sh nexus_build)
  if ((${nexus_build:-1})); then
    check "Nexus AppImage --selftest on a private display (distribution nexus)" check_appimage "$out/nexus/linux/$A" appimage-nexus nexus
  fi
  if [[ -n $setup ]]; then
    check "NSIS setup installs silently under Wine and passes --selftest (distribution direct)" check_nsis
    check "kilnctl.exe and kiln.exe --version under Wine" check_wine_cli
    check "sdk/kiln finds its debug-inspect helper (tools/debug-inspect next to it, the manifest's SHA-256)" \
      "$out/sdk/kiln" debug-inspect --verify-bundle
  fi
  if [[ -n $nexus_setup ]]; then
    check "Nexus NSIS setup installs silently under Wine and passes --selftest (distribution nexus)" \
      check_nsis "$out/nexus/windows/$S" wine-pfx-nexus nexus
  fi
  check "deb control and files (dpkg-deb -I/-c equivalent)" python3 "$lib/release.py" deb "$out/linux/$D" --version "$version" --need usr/bin/kiln-launcher
  if ((${nexus_build:-1})); then
    check "Nexus deb control and files" python3 "$lib/release.py" deb "$out/nexus/linux/$D" --version "$version" --need usr/bin/kiln-launcher
    check "the Nexus builds carry the runtime and hold none of the self-update or the runtime's download (update feeds, updater key, updater plugin; no .sig; no pin): AppImage, deb, setup, installed exe" \
      check_nexus_updater
  else
    check "a test build has no Nexus Mods build and no dev or stable manifest" check_beta_folder
  fi
  # a test build with an SDK of its own (release.sh): nothing takes the release's number. The private words are
  # publish.sh's to refuse (the beta can still go out without its sdk/), so here a hit warns
  if [[ -n ${beta_sdk:-} ]] && ((!${launcher_only:-0})); then
    check "the test build's SDK and runtime are ${name} (packages, templates, examples, build stamps; lib/beta_sdk.py)" \
      python3 -I "$lib/beta_sdk.py" versions "$out" --name "$name"
    if python3 -I "$lib/beta_sdk.py" words "$out" --repo "$repo" >>"$log" 2>&1; then
      results+=("PASS  the test build's SDK holds no word of the private list")
    else
      results+=("WARN  the private list: publish.sh --sdk-site will refuse this SDK (see $log)")
    fi
  fi
  check "the direct builds hold their self-update (feeds, updater key, plugin) and this release's runtime pin, and no runtime" check_direct_updater
  check "the runtime's download (.tar.zst) is the pinned one and gives the runtime zip back, byte for byte" check_runtime_pack
  [[ -n $rpm ]] && check "rpm contains usr/bin/kiln-launcher" check_rpm
  check "kilnctl bundle verify on the runtime zip" "$out/runtime/kilnctl" bundle verify "$out/runtime/kiln-runtime-$version.zip"
  check "the runtime manifest lists every plugin DLL (native/plugins/*, kiln-eml, ShroudForge runtime, Enshwick loader), default on both sides" \
    python3 -I "$lib/plugins.py" check --src "$src" "$out/runtime/kiln-runtime-$version.zip"
  if [[ -f $src/tools/sfi/sfi_stage.py && -d $work/stage/sfi ]]; then
    check "component sfi (kiln-sfi.dll) and kiln-eml's archive inspector for Linux and Windows: complete, each version.json naming the helper as it ships" \
      python3 -I "$src/tools/sfi/sfi_stage.py" check "$src" "$work/stage"
  fi
  check "kilnctl and kiln --version (Linux)" check_cli_versions
  if [[ -d $out/sdk ]]; then
    check "sdk/kiln finds and verifies its library-check companion (in sdk/ and unpacked from kiln-library-check-$version.zip)" check_library_check
  fi
  check "sdk/kiln-mcp-data loads in kiln mcp and answers kiln_api ActionSpeed and kiln_versions (no network)" check_mcp_bundle
  check "kiln cooks a made-up game with the cook tools it carries (no checkout), soundcook's helper included" check_cook_shipped
  check "server pack: only the server components, the runtime's files, no .exe, rebuilt byte-identically; systemd units" \
    check_server_pack
  # every Linux ELF (the AppImage's own files, the deb's, the rpm's, kilnctl, kiln) must run on glibc $glibc_max: the
  # Steam Deck and Ubuntu 22.04 (release.sh builds them in the Ubuntu 22.04 container; --host-build fails here)
  check "every Linux ELF needs glibc ${glibc_max:-2.35} at most (objdump -p requirements, archives unpacked)" \
    python3 "$lib/release.py" glibc "$out" --max "${glibc_max:-2.35}" --tmp "$ck"
  check "kilnctl, kiln and the AppImage start on a clean Ubuntu 22.04 (--selftest, the launcher's window; screenshot in checks/start-ubuntu22)" \
    check_start_ubuntu
  if ((${nexus_build:-1})); then
    check "Nexus AppImage starts on a clean Ubuntu 22.04 (distribution nexus; screenshot in checks/start-ubuntu22-nexus)" \
      check_start_ubuntu nexus
  fi
  check "the disabled-Nexus tripwire tests run with KILN_NEXUS_ENABLED=0 and pass (skipped when the release has Nexus on)" \
    check_disabled_nexus_tests
  check "dotnet new kiln-mod from the packed templates builds against the packed SDK (local feed)" check_template
  check "the vsix lists its files" check_vsix
  # sdk/api/ only when the export had tools/docs-site/build.sh (release.sh 7.)
  if [[ -d $out/sdk/api ]]; then
    check "the API reference is in sdk/api (index.html)" test -s "$out/sdk/api/index.html"
  fi
  check "the NuGet feed in sdk/feed: its index.json at $feed_url, each package's versions and files are the nupkgs in sdk/" \
    python3 -I "$lib/feed.py" check "$out/sdk/feed" --nupkgs "$out/sdk" --base-url "$feed_url"
  if ((signing)); then check "Authenticode signatures verify" check_authenticode; fi
  check "no game data, home paths, keys, passwords or tokens in any file or archive" \
    python3 "$lib/release.py" scan "$out" --tmp "$ck" --secret-file "$key.password" --secret-file "$key" \
    --secret-file "${KILN_AUTHENTICODE_ENV:-$HOME/.config/kiln-release/authenticode.env}" \
    --secret-file "$HOME/.config/kiln-release/nexus.env"
  check "another loader's walk through the import tables of Kiln's .NET DLLs ends in the DLL, at any load address" \
    python3 -I "$src/tools/package/import_tables.py" "$out/runtime/kiln-runtime-$version.zip"
}
