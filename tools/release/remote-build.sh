#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# A whole release build on a rented machine (hz2), signed here: docs/kiln/launcher/releasing.md, "Building on a rented machine".
#   tools/release/remote-build.sh VERSION --commit REV --out DIR --work DIR --notes FILE [--to-publish] [--beta N]
#                                 [--channel dev|stable|beta] [--resume] [--preflight-only]
# The same options and environment as release.sh on this PC (KILN_GLIBC_DIR, KILN_API_BASELINE, KILN_SITE_DIR and
# KILN_NEXUS_ENABLED are needed). REV has to be this checkout's HEAD, or an ancestor of it. --to-publish: the folder goes to
# players (release.sh). --beta N: test build N of VERSION, which needs no --notes. Not here: --launcher-only, --worktree,
# --host-build, --skip-windows, --no-checks (release.sh on this PC).
#   1. checks here (keys, notes, roadmap, versions); one short job there puts the toolchain in place (once per machine)
#   2. sends what the build reads: this PC's NSIS, cargo-xwin, MSVC CRT/SDK, Linux build image, Tauri's tools, the game
#      catalog, the SPDX texts, the notes, the API baseline with its release's README.txt and SHA256SUMS (and those of the
#      release folders beside --out: a stable release's preflight reads them), the site's wiki pages. Never a key, a
#      password or an env file.
#   3. release.sh there (lib/remote-vm.sh), as a whole-machine job of tools/run; meanwhile lib/sign_relay.py signs here
#   4. pulls the folder into --out, the native symbols into <work>/symbols, the logs and stamps into <work>/remote/
#   5. checks here: SHA256SUMS, the updater signatures, that every signed file is one this run signed, and the scan for
#      secrets with the real secrets; then release.sh's closing steps (API record and index, Nexus dry run; for a test
#      build only the search for private words, whose list is on this PC)
# The folder is <out>.unchecked until every check here has passed: what is at --out is whole and good. How a run ended is in
# <work>/remote/result ("rc=0 ..."); tools/release/remote-verify.sh looks at the result once more before it is published.
# This PC only copies, signs and reads. The script holds every slot of the machine until it ends; jobs that run there
# already are waited for, never stopped. When it stops half-way: the same command with --resume, as long as the machine lives
# (about an hour without a job). Exit 0: built and all checks passed; 1: a check failed or the build stopped.
# KILN_REMOTE: hz2. KILN_REMOTE_TOOLS: the folder of tools/run. KILN_REMOTE_HOLD=FILE: a file that keeps other tools' jobs off
# the machine while it exists; made here for the build and removed at its end (one that is there already stays).
# KILN_REMOTE_SIGN_NEW: runtime files (their paths in the runtime zip) that the last release did not have.
# KILN_PIPE_STAGES="checks files": 4 and most of 5 happen while the build still runs (releasing.md, "Files that come early").
# KILN_REMOTE_GAME_KBPS (2500): how fast the files come then while a game runs. KILN_REMOTE_CHECK_CORES (4): for the checks here.
# For a comparison build of an old release only, with keys made for the test: KILN_REMOTE_TEST=DIR (DIR/sign signs PE files,
# DIR/updater.key), KILN_REMOTE_WORK=DIR (the --work path there), KILN_REMOTE_SITE_REV (the site's commit), KILN_RELEASE_OVERLAY
# (release.sh: newer build scripts for that release's sources). Such a folder has a TEST-SIGNED file beside it and no closing
# step runs.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/../.." && pwd)
lib=$here/lib
unset KILN_SIGN_RELAY   # (the machine's side only: here authenticode.sh has the key)
unset KILN_AUTHENTICODE_CA   # (a release is held against the root in the repository, whatever this shell has)
die() { echo "remote-build: $*" >&2; exit 1; }
say() { printf '\n== %s (%s)\n' "$*" "$(date '+%-I:%M:%S %p')"; }
version="" commit="" out="" work="" notes="" resume=0 preflight=0 to_publish=0 beta="" want_channel=""
while (($#)); do
  case $1 in
    --commit) commit=$2; shift 2 ;;
    --out) out=$(realpath -m "$2"); shift 2 ;;
    --work) work=$(realpath -m "$2"); shift 2 ;;
    --notes) notes=$(realpath -e "$2"); shift 2 ;;
    --to-publish) to_publish=1; shift ;;
    --beta) beta=$2; shift 2 ;;
    --channel) want_channel=$2; shift 2 ;;
    --resume) resume=1; shift ;;
    --preflight-only) preflight=1; shift ;;
    -h|--help) sed -n '3,/^set -euo/p' "$0" | sed '$d; s/^# \{0,1\}//'; exit 0 ;;
    -*) die "unknown option $1" ;;
    *) [[ -z $version ]] || die "one version only"; version=$1; shift ;;
  esac
done
[[ -n $version && -n $commit && -n $out && -n $work ]] || die "VERSION, --commit, --out and --work are needed"
[[ $version =~ ^[0-9]+\.[0-9]+\.[0-9]+(-dev\.[0-9.]+)?$ ]] || die "a release version, not '$version' (test build N of it: --beta N)"
# rel: the name of the folder, the tag and the launchers' files; build_id: what the updater signatures are for (release.sh)
rel=$version build_id=$version channel=stable
[[ $version != *-* ]] || channel=dev
if [[ -n $beta || $want_channel == beta ]]; then
  [[ $beta =~ ^[1-9][0-9]{0,8}$ ]] || die "--beta takes the test build's number (1, 2, ...), not '$beta'"
  channel=beta rel=$version-beta.$beta build_id=$version+beta.$beta
fi
[[ -z $want_channel || $want_channel == "$channel" ]] || die "--channel $want_channel does not fit $rel (the $channel channel)"
[[ -s $notes || ( -z $notes && $channel == beta ) ]] || die "--notes FILE is needed, and has to hold the release notes"
for v in KILN_GLIBC_DIR KILN_API_BASELINE KILN_SITE_DIR KILN_NEXUS_ENABLED; do [[ -n ${!v:-} ]] || die "$v is not set"; done
for w in ${KILN_PIPE_STAGES:-}; do   # (as release.sh asks there, before the machine is made ready for it)
  [[ $w == files || (($w == checks || $w == gate) && -x $repo/tools/pipe/pipe) ]] \
    || die "KILN_PIPE_STAGES: '$w' is not understood here (the words: files; checks and gate, when the checkout has tools/pipe)"
done
[[ " ${KILN_PIPE_STAGES:-} " != *" gate "* || " $KILN_PIPE_STAGES " == *" checks "* ]] || die "KILN_PIPE_STAGES: the word gate goes with checks"
if [[ " ${KILN_PIPE_STAGES:-} " == *" gate "* ]]; then   # the gate asks this too, after a whole build
  last_says=$(cd "$repo" && python3 -I pipeline/run/last-release.py 2>&1) || die "the release gate holds a new Kiln against the last one: $last_says"
fi
runner=${KILN_REMOTE:-hz2} tools=${KILN_REMOTE_TOOLS:-/mnt/Dongus/kiln-wave/tools} test=${KILN_REMOTE_TEST:-}
[[ $runner =~ ^hz[1-5]$ && -x $tools/$runner ]] || die "no runner $runner"
for d in "$out" "$work" "$KILN_GLIBC_DIR"; do [[ $d == /mnt/?*/?* ]] || die "$d: --out, --work and KILN_GLIBC_DIR have to be under /mnt/"; done
full=$(git -C "$repo" rev-parse --verify "$commit^{commit}")
git -C "$repo" merge-base --is-ancestor "$full" HEAD || die "$commit is not in this checkout's HEAD"
[[ -z $(git -C "$repo" status --porcelain) ]] || die "the checkout has uncommitted or untracked files (git status): commit them first"
((preflight || resume)) || [[ ! -e $out || -z $(ls -A "$out") ]] || die "$out is not empty"
if [[ -z $test ]]; then
  other=$(git -C "$repo" diff --name-only "$full" HEAD -- . ':(exclude)labs' ':(exclude)tools/release' ':(exclude)tools/pipe' ':(exclude)pipeline' \
    ':(exclude)tools/test-nexus-disabled.sh' ':(exclude)docs/kiln/launcher/releasing.md')
  [[ -z $other ]] || die "this checkout has more than newer release tools on top of $commit: $(head -5 <<<"$other" | tr '\n' ' ')"
fi
key=$HOME/.config/kiln-release/updater.key signer=("$here/authenticode.sh" sign) once=$here/authenticode.sh
if [[ -n $test ]]; then key=$test/updater.key signer=("$test/sign") once=""; fi
[[ -f $key && -f $key.password ]] || die "no updater key at $key (+ .password)"
[[ -n $test ]] || "$here/authenticode.sh" available || die "no authenticode.env: a release's Windows files are signed"
if ! python3 -I "$here/roadmap.py" check "$version" >/dev/null 2>&1; then
  [[ $channel == beta ]] || die "the roadmap has no entry for $version (roadmap.py check $version)"
  echo "WARNING: the roadmap has no usable entry for $version; a test build goes on, the release will not" >&2
fi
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
# the relay compares Python's files with this copy, so it has to be the pinned one
pin() { sed -n "s/^$1=\([0-9A-Za-z.]*\)$/\1/p" "$repo/tools/package/fetch-python.sh"; }
pyzip=$HOME/.cache/kiln-release/python-$(pin VERSION)-embed-amd64.zip
[[ -f $pyzip && $(sha256sum <"$pyzip" | cut -d' ' -f1) == "$(pin SHA256)" ]] \
  || die "$pyzip is not the pinned Python: tools/package/fetch-python.sh, then copy .cache/python-win-x64/python.zip there"
baseline=$(realpath -e "$KILN_API_BASELINE")
last=$(dirname "$(dirname "$baseline")")  # the last release's folder
last_runtime=$(ls "$last"/runtime/kiln-runtime-*.zip) && last_setup=$(ls "$last"/windows/*-setup.exe) \
  || die "KILN_API_BASELINE is not in a release folder: that folder's runtime and setup name the files to sign"
# the relay refuses a program that runtime does not have, in the middle of the build: said here instead (this checkout is the
# release's; a comparison build is of an older commit, whose files it does not list)
[[ -n $test ]] || python3 -I "$lib/sign_relay.py" new-files "$repo" "$last_runtime" ${KILN_REMOTE_SIGN_NEW:-} || die "new files in the runtime (above)"

mkdir -p "$work/remote"
source "$lib/run-locks.sh"
source "$lib/remote-fetch.sh"
release_lock "$work" "another release runs in $work" "remote release $rel, since $(date '+%F %T')" || exit 1
r=$work/remote
base=/srv/kiln-release name=$rel
[[ -z $test ]] || name=$rel-test
rin=$base/$name/in
vm_work=${KILN_REMOTE_WORK:-$work}
got=$out.unchecked
job="" relay="" ssh=() held="" early=0
[[ " ${KILN_PIPE_STAGES:-} " != *" files "* ]] || ((preflight)) || early=1   # the files come while the build runs (lib/remote-early.sh)
early_stop() { :; }
before_check() { :; }
low=(nice -n 19 ionice -c 3)
cleanup() {
  local rc=$?
  early_stop
  ((preflight)) || printf 'rc=%s %s %s %s\n' "$rc" "$rel" "$full" "$(date '+%F %T')" >"$r/result"
  [[ -z $held ]] || rm -f -- "$held"
  [[ -z $relay ]] || kill "$relay" 2>/dev/null || true
  [[ -z $job ]] || kill -TERM -- "-$job" 2>/dev/null || true   # its own group: tools/run ends the job on the machine
  ((${#ssh[@]} == 0)) || "${ssh[@]}" -O exit "$host" 2>/dev/null || true
}
trap cleanup EXIT
trap 'exit 130' INT TERM HUP
if ((!preflight)); then
  rm -f -- "$r/result"
  # whose signatures the stages of an earlier run hold: known here only, the machine is not told (KILN_SIGN_RELAY_IDENTITY)
  secret_files=("$key.password" "$key" "${KILN_AUTHENTICODE_ENV:-$HOME/.config/kiln-release/authenticode.env}" "$HOME/.config/kiln-release/nexus.env")
  secrets=("$key"); [[ -n $test ]] || secrets+=("${KILN_AUTHENTICODE_ENV:-$HOME/.config/kiln-release/authenticode.env}")
  identity=$(python3 -I "$lib/resume.py" digest "${secrets[@]}" | sha256sum | cut -d' ' -f1)
  if ((resume)) && [[ -f $r/identity && $(<"$r/identity") != "$identity" ]]; then
    die "the signing settings or keys changed since the run before: build again without --resume"
  fi
  (umask 077; printf '%s\n' "$identity" >"$r/identity")
  # nothing old may stand at --out while this run goes on; --resume fetches on top of it
  if ((resume)) && [[ -e $out && -n $(ls -A "$out") ]]; then rm -rf -- "$got" && mv -T -- "$out" "$got"
  elif ((!resume)); then rm -rf -- "$got" "$got.arriving"; fi
  if [[ -n ${KILN_REMOTE_HOLD:-} && ! -e $KILN_REMOTE_HOLD ]]; then : >"$KILN_REMOTE_HOLD" && held=$KILN_REMOTE_HOLD; fi
fi

# ---------------------------------------------------------------- 1, 2: the machine, and what the build reads
say "the toolchain on $runner"
"$tools/run" exec "$repo" --only "$runner" --need py314 --need docker -- \
  bash tools/release/lib/remote-vm.sh prepare "$USER" >"$r/prepare.log" 2>&1 || { tail -15 "$r/prepare.log" >&2; die "the toolchain is not ready ($r/prepare.log)"; }
grep -oE 'remote-vm: .*' "$r/prepare.log" || true
mapfile -t line < <("$tools/$runner" sshcmd)
((${#line[@]} == 2)) || die "no SSH command for $runner"
eval "ssh=(${line[0]})"
host=${line[1]}
ssh+=(-o ControlMaster=auto -o "ControlPath=${XDG_RUNTIME_DIR:-$(mktemp -d)}/kiln-remote-$$" -o ControlPersist=900 -o ServerAliveInterval=15 -o LogLevel=ERROR)
on() { "${ssh[@]}" "$host" "$@"; }
rsh=$(printf '%q ' "${ssh[@]}")
send() { rsync -a --no-o --no-g -z --compress-choice=zstd -e "$rsh" "$@" || die "cannot send to $runner"; }
say "sending what the build reads"
# (the relay's folder too: a request that an earlier run left there would be answered in place of this run's)
on "mkdir -p '$rin' && find '$rin' -mindepth 1 -delete && mkdir -p '$rin/site' && rm -rf '$base/$name/relay' && mkdir -p '$base/$name/relay/req' '$base/$name/relay/resp'"
(cd "$HOME" && send -R --exclude='aarch64/' --exclude='arm64/' ./.cache/cargo-xwin/xwin "./${nsis#"$HOME"/}" ./.local/share/kiln/catalog \
  ./.local/bin/osslsigncode "$host:/home/$USER/") & p1=$!
send -L "$(command -v cargo-xwin)" "$host:$base/cargo-xwin" & p2=$!
[[ -z $notes ]] || send "$notes" "$host:$rin/notes.md"
send_releases "$baseline" "$(dirname "$out")" "$base/$name" || die "cannot send the last release's package and what tells of the releases before"
send --rsync-path="sudo mkdir -p /usr/share/licenses && sudo rsync" /usr/share/licenses/spdx "$host:/usr/share/licenses/"
if [[ -d $KILN_GLIBC_DIR/home/.cache/tauri ]]; then send "$KILN_GLIBC_DIR/home/.cache/tauri" "$host:$rin/"; fi
git -C "$KILN_SITE_DIR" archive "${KILN_REMOTE_SITE_REV:-HEAD}" astro.config.mjs src public/kiln/known-issues.json | on "tar -x -C '$rin/site'"
overlay=""
if [[ -n $test && -n ${KILN_RELEASE_OVERLAY:-} ]]; then overlay=$rin/overlay; send "$KILN_RELEASE_OVERLAY/" "$host:$overlay/"; fi
image=$("$here/linux-build/image.sh")
start_images=()   # of the checks in tools/pipe (lib/pipe-checks.sh); built here once
if [[ " ${KILN_PIPE_STAGES:-} " == *" checks "* ]]; then
  mapfile -t start_images < <("$here/linux-build/start-image.sh")
  ((${#start_images[@]} == 2)) || die "no images for the start test (tools/release/linux-build/start-image.sh)"
fi
if [[ " ${KILN_PIPE_STAGES:-} " == *" gate "* ]]; then
  start_images+=("$("$here/linux-build/start-image.sh" --update)") || die "no image for the self-update (tools/release/linux-build/start-image.sh --update)"
fi
for i in "$image" kiln-osslsigncode:1 "${start_images[@]}"; do
  if ! grep -qF "have image $i" "$r/prepare.log"; then
    docker save "$i" | zstd -q -3 -T2 | on "zstd -dc | docker load -q" >/dev/null || die "cannot send the image $i"
  fi
done
wait "$p1" || die "cannot send this PC's tools"
wait "$p2" || die "cannot send cargo-xwin"
on "ln -sfn '$nsis/bin/makensis' /home/$USER/.local/bin/makensis && install -m 755 $base/cargo-xwin /home/$USER/.local/bin/cargo-xwin \
  && HOME=/home/$USER /home/$USER/.local/bin/makensis -VERSION && /home/$USER/.local/bin/cargo-xwin --version" || die "makensis or cargo-xwin does not run on $runner"
args=("$version" --commit "$full")
[[ -z $notes ]] || args+=(--notes "$rin/notes.md")
[[ $channel != beta ]] || args+=(--beta "$beta")
((to_publish)) && args+=(--to-publish)
((resume)) && args+=(--resume)
((preflight)) && args+=(--preflight-only)
((resume || preflight)) || args+=(--force)
printf '%s\n' "${args[@]}" | on "cat >'$rin/args'"
build_dir=${CARGO_BUILD_BUILD_DIR:-$(sed -n 's/^build-dir *= *"\(.*\)"/\1/p' "${CARGO_HOME:-$HOME/.cargo}/config.toml" 2>/dev/null || true)}
{
  [[ -z ${KILN_PIPE_STAGES:-} ]] || echo "KILN_PIPE_STAGES=$KILN_PIPE_STAGES"
  printf '%s\n' "KILN_VM_WORK=$vm_work" "KILN_GLIBC_DIR=$KILN_GLIBC_DIR" ${build_dir:+"CARGO_BUILD_BUILD_DIR=$build_dir"} \
    "KILN_API_BASELINE=$base/$name/last/$(basename "$last")/sdk/$(basename "$baseline")" "KILN_SITE_DIR=$rin/site" "KILN_NEXUS_ENABLED=$KILN_NEXUS_ENABLED" \
    "KILN_DOCS_STRICT=1" "LANG=${LANG:-C.UTF-8}" "TZ=$(timedatectl show -p Timezone --value)" "KILN_SIGN_RELAY_AUTHENTICODE=1"
  [[ -z $overlay ]] || echo "KILN_RELEASE_OVERLAY=$overlay"
  echo "KILN_SIGN_RELAY_IDENTITY=${test:+test-}pc"   # for --resume; nothing that comes from a key or a setting goes there
  # (the second and third line: the build's switches back to the way before, =0; KILN_LAB_GAME: a folder with the game's server on that machine)
  for v in KILN_NEXUS_OAUTH_CLIENT_ID KILN_NEXUS_OAUTH_REDIRECT_URI KILN_FEED_URL \
      KILN_ONE_SOLUTION KILN_LAUNCHER_COMPILE_ONCE KILN_SIGN_ONCE \
      KILN_SETUP_STORE_RUNTIME KILN_DOCS_ONCE KILN_GATES_BACKGROUND KILN_LAB_GAME; do [[ ! -v $v ]] || printf '%s=%s\n' "$v" "${!v}"; done
} | on "cat >'$rin/env'"

# ---------------------------------------------------------------- 3: the build there, the signatures here
say "release.sh $rel on $runner (log $r/build.log)"
mkdir -p "$r/tmp" "$r/last"
if [[ -n $test ]]; then cp "$test/updater.key.pub" "$r/embedded.pub"
else python3 -I -c 'import json,sys; print(json.load(open(sys.argv[1]))["plugins"]["updater"]["pubkey"])' "$repo/launcher/src-tauri/tauri.conf.json" >"$r/embedded.pub"; fi
((!early)) || on "rm -rf '$vm_work/early'"   # lists of an earlier run
((resume)) || : >"$r/signed.jsonl"
(cd "$r/last" && 7z x -y -bso0 -bsp0 "$last_setup" '$PLUGINSDIR/*.dll') || die "cannot read the last setup's plugins"
export "${runner^^}_JOB_TIMEOUT=18000"
whole=(--whole-machine "Kiln $rel, the release build")
((preflight)) && whole=()   # it signs nothing and is short: an ordinary job
setsid "$tools/run" exec "$repo" "${whole[@]}" --only "$runner" --need py314 --need docker -- \
  bash tools/release/lib/remote-vm.sh build "$USER" "$name" >"$r/build.log" 2>&1 &
job=$!
# (the values reach Python through its environment, never pasted into its code: a quote or a backslash in a path stays itself)
R_HOST=${host:-} R_RUNNER=${runner:-} R_TOOLS=${tools:-} R_BASE=${base:-} R_NAME=${name:-} R_VM_WORK=${vm_work:-} R_GOT=${got:-} \
R_VERSION=${version:-} R_REL=${rel:-} R_BUILD_ID=${build_id:-} R_DIR=$r R_JOB=$job R_LAST_RUNTIME=${last_runtime:-} \
R_ALLOW_NEW=${KILN_REMOTE_SIGN_NEW:-} R_ONCE=${once:-} R_PYZIP=${pyzip:-} R_NSIS=${nsis:-} R_KEY=${key:-} R_TAURI=${tauri:-} \
R_EARLY=${early:-0} \
python3 -I - "$r/relay.json" "${#ssh[@]}" "${ssh[@]}" "${signer[@]}" <<'PY'
import json, os, sys
e = os.environ
n = int(sys.argv[2])
json.dump({"ssh": sys.argv[3:3 + n], "signer": sys.argv[3 + n:], "host": e["R_HOST"], "runner": e["R_RUNNER"], "tools": e["R_TOOLS"],
  "relay": e["R_BASE"] + "/" + e["R_NAME"] + "/relay", "vm_work": e["R_VM_WORK"], "vm_out": e["R_BASE"] + "/" + e["R_NAME"] + "/out",
  "out": e["R_GOT"], "version": e["R_VERSION"], "name": e["R_REL"], "build_id": e["R_BUILD_ID"],
  "tmp": e["R_DIR"] + "/tmp", "log": e["R_DIR"] + "/signed.jsonl", "pid": int(e["R_JOB"]), "last_runtime": e["R_LAST_RUNTIME"],
  "allow_new": e["R_ALLOW_NEW"].split(),
  "signer_once": [e["R_ONCE"], "sign-once"] if e["R_ONCE"] else None, "foreign_zips": [e["R_PYZIP"]],
  "foreign_dirs": [e["R_NSIS"] + "/share/nsis/Plugins/x86-unicode", e["R_DIR"] + "/last"], "key": e["R_KEY"], "tauri": [e["R_TAURI"]],
  "early": e["R_EARLY"] == "1"},
  open(sys.argv[1], "w"), indent=1)
PY
if ((preflight)); then
  rc=0; wait "$job" || rc=$?
  job=""
  grep -E 'release: |preflight' "$r/build.log" | tail -20 || true
  ((rc == 0)) || { tail -25 "$r/build.log" >&2; die "the preflight failed ($r/build.log)"; }
  say "preflight passed"; exit 0
fi
python3 -I "$lib/sign_relay.py" serve "$r/relay.json" > >(tee -a "$r/relay.log") 2>&1 &
relay=$!
if ((early)); then
  # shellcheck source=lib/remote-early.sh
  source "$lib/remote-early.sh"
  early_begin || { echo "remote-build: the files cannot come early ($r/early): they come when the build is done"; early=0; }
fi
watch_build "$job" "$relay"
job="" relay=""
grep -E '(PASS|FAIL)  |[]] == ' "$r/build.log" | sed 's/^\[[^]]*\] //' || true

# ---------------------------------------------------------------- 4: back
say "pulling the results"
((!early)) || early_end || { early=0; early_old_way; }
rm -f -- "$r/release.log" "$r/sdk.log" "$r/launcher-windows.log"
for f in release.log sdk.log launcher-windows.log; do pull "$host:$vm_work/$f" "$r/" 2>/dev/null || true; done
[[ ! -s $r/release.log ]] || cp -p "$r/release.log" "$work/release.log"   # where a build on this PC has it
if ! fetch_folder "$base/$name/out" "$vm_work" "$full" "$got" "$r"; then
  grep -E 'release: |remote-vm: |error' "$r/build.log" | tail -15 >&2 || true
  die "no release folder from $runner (exit $rc; $r/build.log, $r/release.log). The same command with --resume goes on there"
fi
mkdir -p "$work/symbols" "$work/api-index-xml"
pull --delete "$host:$vm_work/symbols/" "$work/symbols/" || die "the native symbols did not come over (--resume fetches them again)"
rm -rf -- "$r/start-ubuntu22" "$r/gate"
((early)) || { rm -rf -- "$work/api-index-xml" && mkdir -p "$work/api-index-xml"; }
pull "$host:$vm_work/checks/start-ubuntu22" "$r/" 2>/dev/null || true
pull "$host:$vm_work/checks/gate" "$r/" 2>/dev/null || true   # what the labs that were not green left behind
pull --prune-empty-dirs --include='*/' --include='*.xml' --exclude='*' "$host:$vm_work/api-index/artifacts/bin/" "$work/api-index-xml/" 2>/dev/null || true

# ---------------------------------------------------------------- 5: checks and closing steps here
say "checks on this PC"
bad=0
check() { local t=$1; shift; before_check; if "$@" >>"$r/local-checks.log" 2>&1; then echo "PASS  $t"; else echo "FAIL  $t ($r/local-checks.log)"; bad=1; fi; }
: >"$r/local-checks.log"
mkdir -p "$r/tmp"   # (the relay removed its own)
[[ -z $test ]] || echo "signed with keys made for a test ($test): never publish $out" >"$out.TEST-SIGNED"
if ((early)) && early_lines; then ! grep -q '^FAIL' "$r/early/pc-checks.results" || bad=1; else
check "SHA256SUMS matches the folder" "${low[@]}" python3 -I "$lib/release.py" sums "$got" --check
check "every signed file is one this run signed" "${low[@]}" python3 -I "$lib/sign_relay.py" audit "$got" "$r/signed.jsonl"
check "updater signatures verify against the launcher's key" python3 -I "$lib/release.py" verify --pubkey "$r/embedded.pub" --version "$build_id" \
  "$got/linux/kiln-launcher_${rel}_amd64.AppImage" "$got/windows/kiln-launcher_${rel}_x64-setup.exe"
if [[ -z $test ]]; then
  setups=("$got"/windows/*-setup.exe)
  [[ $channel == beta ]] || setups+=("$got"/nexus/windows/*-setup.exe)   # (a test build has no Nexus build)
  check "Authenticode signatures verify" "$here/authenticode.sh" verify "$got/runtime/kilnctl.exe" "$got/sdk/kiln.exe" "${setups[@]}"
fi
check "no secret of this PC in any file or archive" "${low[@]}" python3 -I "$lib/release.py" scan "$got" --tmp "$r/tmp" "${secret_files[@]/#/--secret-file=}"
fi
((rc == 0)) || { echo "FAIL  release.sh on $runner ended with $rc (its checks above; $r/build.log)"; bad=1; }
((rrc == 0)) || { echo "FAIL  the signing relay ended with $rrc ($r/relay.log)"; bad=1; }
if ((bad)); then say "FAILED: see above. The folder is $got, for looking only"; exit 1; fi
rm -rf -- "$got.arriving"
mv -T -- "$got" "$out"
if [[ -z $test && $channel == beta ]]; then
  # release.sh there could not look: the private list never leaves this PC. A warning, as in a build here (publish.sh refuses)
  if [[ $version == *-* ]]; then :   # (a dev release's test build has no SDK of its own)
  elif python3 -I "$lib/beta_sdk.py" words "$out" --repo "$repo" >>"$r/local-checks.log" 2>&1; then echo "PASS  the test build's SDK holds no word of the private list"
  else echo "WARN  the private list: publish.sh --sdk-site will refuse this SDK ($r/local-checks.log)"; fi
elif [[ -z $test ]]; then
  say "API record: Unshipped.txt lines into Shipped.txt"
  if "$here/api-gate.sh" promote --if-same-as "$full" --release "$version"; then
    if [[ -n $(ls -A "$work/api-index-xml") ]]; then
      python3 -I "$repo/tools/docs-site/api_index.py" --xml "$work/api-index-xml" >>"$r/local-checks.log" 2>&1 || echo "API index: not regenerated ($r/local-checks.log)"
    else echo "API index: not regenerated: its files did not come from $runner (releasing.md, \"The API record\")"; fi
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
say "done"
((to_publish)) || echo "Built without --to-publish: not the folder for players (its launchers send no usage counts)"
echo "Release $rel is in $out. Nothing is published. Next: tools/release/remote-verify.sh (releasing.md)"
