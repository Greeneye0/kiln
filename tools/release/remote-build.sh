#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# A whole release build on a rented machine (hz2), signed here: docs/kiln/launcher/releasing.md, "Building on a rented machine".
#   tools/release/remote-build.sh VERSION --commit REV --out DIR --work DIR --notes FILE [--resume] [--preflight-only]
# The same options and environment as release.sh on this PC (KILN_GLIBC_DIR, KILN_API_BASELINE, KILN_SITE_DIR and
# KILN_NEXUS_ENABLED are needed). REV has to be this checkout's HEAD, or an ancestor of it.
#   1. checks here (keys, notes, roadmap, versions); one short job there puts the toolchain in place (once per machine)
#   2. sends what the build reads: this PC's NSIS, cargo-xwin, MSVC CRT/SDK, Linux build image, Tauri's tools, the game
#      catalog, the SPDX texts, the notes, the API baseline, the site's wiki pages. Never a key, a password or an env file.
#   3. release.sh there (lib/remote-vm.sh), as a whole-machine job of tools/run; meanwhile lib/sign_relay.py signs here
#   4. pulls the folder into --out, the native symbols into <work>/symbols, the logs and stamps into <work>/remote/
#   5. checks here: SHA256SUMS, the updater signatures, that every signed file is one this run signed, and the scan for
#      secrets with the real secrets; then release.sh's closing steps (API record and index, Nexus dry run)
# This PC only copies, signs and reads. The script holds every slot of the machine until it ends; jobs that run there
# already are waited for, never stopped. When it stops half-way: the same command with --resume, as long as the machine lives
# (about an hour without a job). Exit 0: built and all checks passed; 1: a check failed or the build stopped.
# KILN_REMOTE: hz2. KILN_REMOTE_SIGN_NEW: runtime files (their paths in the runtime zip) that the last release did not have.
# For a comparison build of an old release only, with keys made for the test: KILN_REMOTE_TEST=DIR (DIR/sign signs PE files,
# DIR/updater.key), KILN_REMOTE_WORK=DIR (the --work path there), KILN_REMOTE_SITE_REV (the site's commit). Such a folder has
# a TEST-SIGNED file beside it and no closing step runs.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/../.." && pwd)
lib=$here/lib
die() { echo "remote-build: $*" >&2; exit 1; }
say() { printf '\n== %s (%s)\n' "$*" "$(date '+%-I:%M:%S %p')"; }
version="" commit="" out="" work="" notes="" resume=0 preflight=0
while (($#)); do
  case $1 in
    --commit) commit=$2; shift 2 ;;
    --out) out=$(realpath -m "$2"); shift 2 ;;
    --work) work=$(realpath -m "$2"); shift 2 ;;
    --notes) notes=$(realpath -e "$2"); shift 2 ;;
    --resume) resume=1; shift ;;
    --preflight-only) preflight=1; shift ;;
    -h|--help) sed -n '3,/^set -euo/p' "$0" | sed '$d; s/^# \{0,1\}//'; exit 0 ;;
    -*) die "unknown option $1" ;;
    *) [[ -z $version ]] || die "one version only"; version=$1; shift ;;
  esac
done
[[ -n $version && -n $commit && -n $out && -n $work && -s $notes ]] || die "VERSION, --commit, --out, --work and --notes are needed"
[[ $version =~ ^[0-9]+\.[0-9]+\.[0-9]+(-dev\.[0-9.]+)?$ ]] || die "a release version, not '$version' (a test build for the beta channel: release.sh here)"
for v in KILN_GLIBC_DIR KILN_API_BASELINE KILN_SITE_DIR KILN_NEXUS_ENABLED; do [[ -n ${!v:-} ]] || die "$v is not set"; done
runner=${KILN_REMOTE:-hz2} tools=/mnt/Dongus/kiln-wave/tools test=${KILN_REMOTE_TEST:-}
[[ $runner =~ ^hz[1-5]$ && -x $tools/$runner ]] || die "no runner $runner"
for d in "$out" "$work" "$KILN_GLIBC_DIR"; do [[ $d == /mnt/?*/?* ]] || die "$d: --out, --work and KILN_GLIBC_DIR have to be under /mnt/"; done
full=$(git -C "$repo" rev-parse --verify "$commit^{commit}")
git -C "$repo" merge-base --is-ancestor "$full" HEAD || die "$commit is not in this checkout's HEAD"
[[ -z $(git -C "$repo" status --porcelain) ]] || die "the checkout has uncommitted or untracked files (git status): commit them first"
((preflight || resume)) || [[ ! -e $out || -z $(ls -A "$out") ]] || die "$out is not empty"
key=$HOME/.config/kiln-release/updater.key signer=("$here/authenticode.sh" sign)
if [[ -n $test ]]; then key=$test/updater.key signer=("$test/sign"); fi
[[ -f $key && -f $key.password ]] || die "no updater key at $key (+ .password)"
[[ -n $test ]] || "$here/authenticode.sh" available || die "no authenticode.env: a release's Windows files are signed"
python3 -I "$here/roadmap.py" check "$version" >/dev/null 2>&1 || die "the roadmap has no entry for $version (roadmap.py check $version)"
tauri=""
for d in "$repo" "$HOME/Work/kiln"; do
  if [[ -z $tauri && -x $d/launcher/node_modules/.bin/tauri ]]; then tauri=$d/launcher/node_modules/.bin/tauri; fi
done
want=$(sed -n 's/.*"@tauri-apps\/cli": \["@tauri-apps\/cli@\([0-9.]*\)".*/\1/p' "$repo/launcher/bun.lock")
[[ -n $tauri && $("$tauri" --version) == "tauri-cli $want" ]] || die "no Tauri CLI $want here (bun install in launcher/)"
# the toolchain there is this PC's, version for version
read -r v_llvm v_dotnet v_cmake v_rust < <(bash "$lib/remote-vm.sh" prepare "$USER" --versions)
is() { [[ $2 == "$3" ]] || die "this PC has $1 '$2', lib/remote-vm.sh installs $3: change it there, with its sum"; }
is clang-cl "$(clang-cl --version | sed -n '1s/.*version \([0-9.]*\).*/\1/p')" "$v_llvm"
is dotnet "$(dotnet --version)" "$v_dotnet"
is cmake "$(cmake --version | sed -n '1s/^cmake version //p')" "$v_cmake"
is rustc "$(rustc --version | cut -d' ' -f2)" "$v_rust"
nsis=$(dirname "$(dirname "$(readlink -f "$(command -v makensis)")")")
xwin=$HOME/.cache/cargo-xwin/xwin
[[ $nsis == "$HOME"/* && -d $nsis/share/nsis/Plugins/x86-unicode && -f $xwin/DONE ]] || die "no NSIS ($nsis) or MSVC CRT/SDK ($xwin) here"
last=$(dirname "$(dirname "$(realpath -e "$KILN_API_BASELINE")")")  # the last release's folder
last_runtime=$(ls "$last"/runtime/kiln-runtime-*.zip) && last_setup=$(ls "$last"/windows/*-setup.exe) \
  || die "KILN_API_BASELINE is not in a release folder: that folder's runtime and setup name the files to sign"

mkdir -p "$work/remote"
source "$lib/run-locks.sh"
release_lock "$work" "another release runs in $work" "remote release $version, since $(date '+%F %T')" || exit 1
r=$work/remote
base=/srv/kiln-release name=$version
[[ -z $test ]] || name=$version-test
rin=$base/$name/in
vm_work=${KILN_REMOTE_WORK:-$work}
job="" relay="" ssh=()
cleanup() { # (the relay ends with the job)
  [[ -z $job ]] || kill -TERM -- "-$job" 2>/dev/null || true   # its own group: tools/run ends the job on the machine
  ((${#ssh[@]} == 0)) || "${ssh[@]}" -O exit "$host" 2>/dev/null || true
}
trap cleanup EXIT
trap 'exit 130' INT TERM HUP

# ---------------------------------------------------------------- 1, 2: the machine, and what the build reads
say "the toolchain on $runner"
"$tools/run" exec "$repo" --only "$runner" --need py314 --need docker -- \
  bash tools/release/lib/remote-vm.sh prepare "$USER" >"$r/prepare.log" 2>&1 || { tail -15 "$r/prepare.log" >&2; die "the toolchain is not ready ($r/prepare.log)"; }
grep -oE 'remote-vm: .*' "$r/prepare.log" || true
mapfile -t line < <("$tools/$runner" sshcmd)
((${#line[@]} == 2)) || die "no SSH command for $runner"
eval "ssh=(${line[0]})"
host=${line[1]}
ssh+=(-o ControlMaster=auto -o "ControlPath=${XDG_RUNTIME_DIR:-/tmp}/kiln-remote-$$" -o ControlPersist=900 -o ServerAliveInterval=15 -o LogLevel=ERROR)
on() { "${ssh[@]}" "$host" "$@"; }
rsh=$(printf '%q ' "${ssh[@]}")
send() { rsync -a --no-o --no-g -z --compress-choice=zstd -e "$rsh" "$@" || die "cannot send to $runner"; }
say "sending what the build reads"
on "mkdir -p '$rin' && find '$rin' -mindepth 1 -delete && mkdir -p '$rin/site'"
(cd "$HOME" && send -R --exclude='aarch64/' --exclude='arm64/' ./.cache/cargo-xwin/xwin "./${nsis#"$HOME"/}" ./.local/share/kiln/catalog \
  ./.local/bin/osslsigncode "$host:/home/$USER/") & p1=$!
send -L "$(command -v cargo-xwin)" "$host:$base/cargo-xwin" & p2=$!
send "$notes" "$host:$rin/notes.md"
send "$KILN_API_BASELINE" "$host:$rin/"
send --rsync-path="sudo mkdir -p /usr/share/licenses && sudo rsync" /usr/share/licenses/spdx "$host:/usr/share/licenses/"
if [[ -d $KILN_GLIBC_DIR/home/.cache/tauri ]]; then send "$KILN_GLIBC_DIR/home/.cache/tauri" "$host:$rin/"; fi
git -C "$KILN_SITE_DIR" archive "${KILN_REMOTE_SITE_REV:-HEAD}" astro.config.mjs src/lib/kilnRoadmap.ts src/content/kiln-wiki public/kiln/known-issues.json | on "tar -x -C '$rin/site'"
image=$("$here/linux-build/image.sh")
for i in "$image" kiln-osslsigncode:1; do
  if ! grep -qF "have image $i" "$r/prepare.log"; then
    docker save "$i" | zstd -q -3 -T2 | on "zstd -dc | docker load -q" >/dev/null || die "cannot send the image $i"
  fi
done
wait "$p1" || die "cannot send this PC's tools"
wait "$p2" || die "cannot send cargo-xwin"
on "ln -sfn '$nsis/bin/makensis' /home/$USER/.local/bin/makensis && install -m 755 $base/cargo-xwin /home/$USER/.local/bin/cargo-xwin \
  && HOME=/home/$USER /home/$USER/.local/bin/makensis -VERSION && /home/$USER/.local/bin/cargo-xwin --version" || die "makensis or cargo-xwin does not run on $runner"
args=("$version" --commit "$full" --notes "$rin/notes.md")
((resume)) && args+=(--resume)
((preflight)) && args+=(--preflight-only)
((resume || preflight)) || args+=(--force)
printf '%s\n' "${args[@]}" | on "cat >'$rin/args'"
build_dir=${CARGO_BUILD_BUILD_DIR:-$(sed -n 's/^build-dir *= *"\(.*\)"/\1/p' "${CARGO_HOME:-$HOME/.cargo}/config.toml" 2>/dev/null || true)}
{
  printf '%s\n' "KILN_VM_WORK=$vm_work" "KILN_GLIBC_DIR=$KILN_GLIBC_DIR" ${build_dir:+"CARGO_BUILD_BUILD_DIR=$build_dir"} \
    "KILN_API_BASELINE=$rin/$(basename "$KILN_API_BASELINE")" "KILN_SITE_DIR=$rin/site" "KILN_NEXUS_ENABLED=$KILN_NEXUS_ENABLED" \
    "KILN_DOCS_STRICT=1" "LANG=${LANG:-C.UTF-8}" "TZ=$(timedatectl show -p Timezone --value)" "KILN_SIGN_RELAY_AUTHENTICODE=1"
  # which signing settings this run has, for --resume: a fingerprint, never a setting
  if [[ -n $test ]]; then echo "KILN_SIGN_RELAY_IDENTITY=test"
  else echo "KILN_SIGN_RELAY_IDENTITY=$(python3 -I "$lib/resume.py" digest "$(realpath -e "${KILN_AUTHENTICODE_ENV:-$HOME/.config/kiln-release/authenticode.env}")")"; fi
  for v in KILN_NEXUS_OAUTH_CLIENT_ID KILN_NEXUS_OAUTH_REDIRECT_URI KILN_FEED_URL; do [[ ! -v $v ]] || printf '%s=%s\n' "$v" "${!v}"; done
} | on "cat >'$rin/env'"

# ---------------------------------------------------------------- 3: the build there, the signatures here
say "release.sh $version on $runner (log $r/build.log)"
mkdir -p "$r/tmp" "$r/last"
((resume)) || : >"$r/signed.jsonl"
(cd "$r/last" && 7z x -y -bso0 -bsp0 "$last_setup" '$PLUGINSDIR/*.dll') || die "cannot read the last setup's plugins"
export "${runner^^}_JOB_TIMEOUT=18000"
whole=(--whole-machine "Kiln $version, the release build")
((preflight)) && whole=()   # it signs nothing and is short: an ordinary job
setsid "$tools/run" exec "$repo" "${whole[@]}" --only "$runner" --need py314 --need docker -- \
  bash tools/release/lib/remote-vm.sh build "$USER" "$name" >"$r/build.log" 2>&1 &
job=$!
py=$(sed -n 's/^VERSION=\(.*\)$/\1/p' "$repo/tools/package/fetch-python.sh")
python3 -I - "$r/relay.json" "${#ssh[@]}" "${ssh[@]}" "${signer[@]}" <<PY
import json, os, sys
n = int(sys.argv[2])
json.dump({"ssh": sys.argv[3:3 + n], "signer": sys.argv[3 + n:], "host": "$host", "runner": "$runner", "tools": "$tools",
  "relay": "$base/$name/relay", "vm_work": "$vm_work", "vm_out": "$base/$name/out", "out": "$out", "version": "$version",
  "tmp": "$r/tmp", "log": "$r/signed.jsonl", "pid": $job, "last_runtime": "$last_runtime",
  "allow_new": "${KILN_REMOTE_SIGN_NEW:-}".split(),
  "foreign_zips": [os.path.expanduser("~/.cache/kiln-release/python-$py-embed-amd64.zip")],
  "foreign_dirs": ["$nsis/share/nsis/Plugins/x86-unicode", "$r/last"], "key": "$key", "tauri": ["$tauri"]},
  open(sys.argv[1], "w"), indent=1)
PY
if ((preflight)); then
  rc=0; wait "$job" || rc=$?
  job=""
  grep -E 'release: |preflight' "$r/build.log" | tail -20 || true
  ((rc == 0)) || { tail -25 "$r/build.log" >&2; die "the preflight failed ($r/build.log)"; }
  say "preflight passed"; exit 0
fi
# a relay that broke ends the build: it would wait an hour for each signature
{ python3 -I "$lib/sign_relay.py" serve "$r/relay.json" || { e=$?; kill -TERM -- "-$job" 2>/dev/null || true; exit "$e"; }; } \
  > >(tee -a "$r/relay.log") 2>&1 & relay=$!
rc=0 rrc=0
wait "$job" || rc=$?
job=""
wait "$relay" || rrc=$?
relay=""
grep -E '(PASS|FAIL)  |[]] == ' "$r/build.log" | sed 's/^\[[^]]*\] //' || true

# ---------------------------------------------------------------- 4: back
say "pulling the results"
pull() { rsync -a -e "$rsh" "$@"; }
pull "$host:$vm_work/stamps" "$r/" || true
for f in release.log sdk.log launcher-windows.log; do pull "$host:$vm_work/$f" "$r/" 2>/dev/null || true; done
if [[ ! -f $r/stamps/folder.json ]] || ! on "test -s '$base/$name/out/SHA256SUMS'"; then
  grep -E 'release: |remote-vm: |error' "$r/build.log" | tail -15 >&2 || true
  die "the build stopped on $runner (exit $rc; $r/build.log, $r/release.log). The same command with --resume goes on there"
fi
mkdir -p "$out" "$work/symbols" "$work/api-index-xml"
pull --delete "$host:$base/$name/out/" "$out/"
pull --delete "$host:$vm_work/symbols/" "$work/symbols/"
pull "$host:$vm_work/checks/start-ubuntu22" "$r/" 2>/dev/null || true
pull --prune-empty-dirs --include='*/' --include='*.xml' --exclude='*' "$host:$vm_work/api-index/artifacts/bin/" "$work/api-index-xml/" 2>/dev/null || true

# ---------------------------------------------------------------- 5: checks and closing steps here
say "checks on this PC"
bad=0
check() { local t=$1; shift; if "$@" >>"$r/local-checks.log" 2>&1; then echo "PASS  $t"; else echo "FAIL  $t ($r/local-checks.log)"; bad=1; fi; }
: >"$r/local-checks.log"
[[ -z $test ]] || echo "signed with keys made for a test ($test): never publish $out" >"$out.TEST-SIGNED"
low=(nice -n 19 ionice -c 3)
check "SHA256SUMS matches the folder" "${low[@]}" python3 -I "$lib/release.py" sums "$out" --check
check "every signed file is one this run signed" "${low[@]}" python3 -I "$lib/sign_relay.py" audit "$out" "$r/signed.jsonl"
if [[ -n $test ]]; then cp "$test/updater.key.pub" "$r/embedded.pub"
else python3 -I -c 'import json,sys; print(json.load(open(sys.argv[1]))["plugins"]["updater"]["pubkey"])' "$repo/launcher/src-tauri/tauri.conf.json" >"$r/embedded.pub"; fi
check "updater signatures verify against the launcher's key" python3 -I "$lib/release.py" verify --pubkey "$r/embedded.pub" --version "$version" \
  "$out/linux/kiln-launcher_${version}_amd64.AppImage" "$out/windows/kiln-launcher_${version}_x64-setup.exe"
check "no secret of this PC in any file or archive" "${low[@]}" python3 -I "$lib/release.py" scan "$out" --tmp "$r/tmp" --secret-file "$key.password" --secret-file "$key" \
  --secret-file "${KILN_AUTHENTICODE_ENV:-$HOME/.config/kiln-release/authenticode.env}" --secret-file "$HOME/.config/kiln-release/nexus.env"
((rc == 0)) || { echo "FAIL  release.sh on $runner ended with $rc (its checks above; $r/build.log)"; bad=1; }
((rrc == 0)) || { echo "FAIL  the signing relay ended with $rrc ($r/relay.log)"; bad=1; }
if ((bad == 0)) && [[ -z $test ]]; then
  say "API record: Unshipped.txt lines into Shipped.txt"
  if "$here/api-gate.sh" promote --if-same-as "$full" --release "$version"; then
    if [[ -n $(ls -A "$work/api-index-xml") ]]; then
      python3 -I "$repo/tools/docs-site/api_index.py" --xml "$work/api-index-xml" >>"$r/local-checks.log" 2>&1 || echo "API index: not regenerated ($r/local-checks.log)"
    fi
    git -C "$repo" status --short -- managed agent | head -20
    echo "Commit these (releasing.md, \"The API record\")"
  else
    echo "API record: not promoted (above); the release itself is fine"
  fi
  if [[ -f $HOME/.config/kiln-release/nexus.env ]]; then
    say "Nexus Mods (dry run)"
    python3 -I "$here/nexus.py" "$out" --work "$work/nexus" || echo "the Nexus dry run failed (the release is fine)"
  fi
fi
if ((bad)); then say "FAILED: see above"; exit 1; fi
say "done"
echo "Release $version is in $out. Nothing is published."
