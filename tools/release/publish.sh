#!/usr/bin/env bash
# Publishes a release that release.sh built and github-draft.sh drafted. This is the step that reaches users: run it
# by hand. It asks before each remote change (--yes skips the questions).
#   tools/release/publish.sh RELEASE_DIR --host SSH_HOST [--repo OWNER/NAME] [--no-dev-channel] [--no-beta-channel]
#                            [--sdk-site] [--yes] [--dry-run]
# --host: the frostdev.io web server as ssh knows it (or KILN_RELEASE_HOST); the files go to $KILN_RELEASE_DIR there,
#   default /opt/frostdev-downloads/kiln (the folder the site's nginx serves as /kiln/updates/ and /kiln/downloads/).
# --nexus: afterwards upload it to the Kiln page on Nexus Mods (tools/release/nexus.py --publish; it asks first).
# --sdk-site: also upload sdk/feed/ (the SDK as a static NuGet feed) and sdk/api/ (the modding site and API reference).
#   Without it both stay out of the upload and of the SHA256SUMS that goes up: publishing them is the owner's decision.
#   A release (not a test build) with its sdk/api/ also moves the latest alias: $KILN_RELEASE_DIR/api on the host is a
#   symlink to downloads/<version>/sdk/api, so /kiln/api/ is the newest release's reference, next to the pinned copy at
#   /kiln/downloads/<version>/sdk/api/. It moves only to this release or a newer one (tools/docs-site/latest.py: a hotfix of
#   an older line leaves it). The host serves it once nginx has `location /kiln/api/ { alias <KILN_RELEASE_DIR>/api/; }`
#   (like /kiln/downloads/; the owner adds it once, and a warning below says when /kiln/api/ is not served).
# --no-dev-channel: a stable release normally also becomes the dev channel's newest build; skip that for a hotfix
#   release when a newer dev build is out.
# --no-beta-channel: a release normally also becomes the beta channel's newest build (testers are offered the final
#   build), unless the beta channel already names a newer test build (read back from frostdev.io first); skip it.
# --force-beta-channel: explicitly replace both beta pointers even when live evidence is missing or newer.
# --dry-run: checks the folder and prints every remote command instead of running it (no ssh, rsync, gh or curl).
# A test build (release.sh --beta N): only the beta channel moves: downloads/<version>-beta.<n>/, updates/beta/ on
#   frostdev.io, the draft v<version>-beta.<n> published as a pre-release (never "latest"), the updates-beta pointer
#   (created when missing). Never the dev or stable manifests, updates-dev or Nexus Mods (--nexus is refused). sdk/
#   stays out without --sdk-site. With it (a test build of a release, X.Y.Z), the whole sdk/ goes up under
#   downloads/<version>-beta.<n>/ only, after lib/beta_sdk.py: every package is <version>-beta.<n>, no packed file
#   holds a word of the private list (KILN_PRIVATE_WORDS, outside the repository; missing: refused), and the server
#   holds no other SDK under this number (a rerun of the same files goes on; a fix is beta <n+1>). /kiln/api/, the
#   hosted MCP server's data, the roadmap and the site stay as they are (releasing.md, "A test build's SDK").
# 1. Checks the folder: built from a commit (README.txt says so; a test build of the working tree is refused before
#    anything else), SHA256SUMS, the updater signatures against the launcher's built-in key in tauri.conf.json.
#    The draft must hold both files of the runtime the launchers download (runtime/kiln-runtime-*.tar.zst and .zip), whole.
# 2. frostdev.io: uploads the folder to <host>:/opt/frostdev-downloads/kiln/downloads/<version>/. No manifest moves yet.
#    Never nexus/ (the Nexus Mods build, no self-update: only nexus.py uploads it), sdk/feed/ and sdk/api/ only with
#    --sdk-site; the SHA256SUMS that goes up lists what goes up.
# 3. GitHub, then the channels: a launcher is never offered before both of its runtime files are at both addresses. In
#    this order: both files must answer on frostdev.io with their whole size; the draft v<version> is published (a
#    pre-release for dev builds; "latest" for a stable one), which makes its files downloadable; both must answer on
#    GitHub too; only then the manifests move, on frostdev.io (updates/frostdev.io/<channel>/latest.json to
#    /opt/frostdev-downloads/kiln/updates/<channel>/, each through a temporary name, read back over https) and on GitHub
#    (the `updates-dev` pre-release holds the dev channel's latest.json, created when missing).
# After a stop anywhere, the same command goes on: a release that is published already is taken as it is (its runtime
# files must be whole), and each channel moves to it unless a newer build is there by then, so an old folder can be run
# again without taking a channel back.
# 4. The roadmap (a release, never a test build; releasing.md "The roadmap"): once the GitHub release is published,
#    tools/release/roadmap.py ship moves the version to the released ones in tools/release/roadmap/roadmap.json (its date:
#    the GitHub publish time in New York); publish.sh prints the command that commits it, then roadmap.py deploy updates
#    and deploys the site checkout in KILN_SITE_DIR (default ~/Work/frostdev.io; another site: lib/site-env.sh). A roadmap
#    failure never fails or undoes the release: a loud warning names the retry, and the exit status is the release's.
# 2b. The hosted MCP server (a release, never a test build): sdk/kiln-mcp-data-<version>.zip into $KILN_RELEASE_DIR/mcp/,
#    and its current.zip link moves forward (latest_mcp below; docs/kiln/modding/mcp.md, tools/mcp-host). Afterwards
#    (or after GitHub/Nexus/Docker in a resumed run that skipped frostdev.io), check_mcp_health (lib/mcp_health.py) reads
#    https://frostdev.io/kiln/mcp/health (read-only, bounded timeout) and warns without failing the release when the
#    deployed MCP program is older than the active data bundle, the request fails, or the response is malformed.
# The nginx locations for /kiln/updates/ and /kiln/downloads/ must be live on the host first (releasing.md).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
repo_dir=$(cd "$here/../.." && pwd)
dir="" gh_repo=frostdev-ops/kiln host=${KILN_RELEASE_HOST:-} yes=0 dev_channel=1 beta_channel=1 nexus=0 sdk_site=0 docker_img=0 docker_ghcr=0 dry=0 force_beta=0 published=0
while (($#)); do
  case $1 in
    --repo) gh_repo=$2; shift 2 ;;
    --host) host=$2; shift 2 ;;
    --yes) yes=1; shift ;;
    --no-dev-channel) dev_channel=0; shift ;;
    --no-beta-channel) beta_channel=0; shift ;;
    --force-beta-channel) force_beta=1; shift ;;
    --dry-run) dry=1; yes=1; shift ;;
    --nexus) nexus=1; shift ;;
    --sdk-site) sdk_site=1; shift ;;
    --docker) docker_img=1; shift ;;
    --docker-ghcr) docker_img=1; docker_ghcr=1; shift ;;
    -*) echo "unknown option $1" >&2; exit 2 ;;
    *) dir=$(realpath "$1"); shift ;;
  esac
done
[[ -d $dir && -n $host ]] || { echo "usage: $0 RELEASE_DIR --host SSH_HOST [--repo OWNER/NAME] [--no-dev-channel] [--sdk-site] [--docker] [--docker-ghcr] [--yes]" >&2; exit 2; }
# a test build of a working tree (release.sh --worktree) never goes up: README.txt names the commit, as github-draft.sh
# reads it, or nothing is done
grep -Eq 'from commit [0-9a-f]{7,40}' "$dir/README.txt" 2>/dev/null ||
  { echo "$dir was not built from a commit (a test build of a working tree?): never published" >&2; exit 1; }
# a build of a commit with other build scripts (release.sh KILN_RELEASE_OVERLAY) names the commit too, then says it is a test build
if grep -qF '(a test build, not a release)' "$dir/README.txt" 2>/dev/null; then
  echo "$dir is a test build (README.txt says so): never published" >&2; exit 1
fi
if grep -q '^Built without --to-publish' "$dir/README.txt"; then
  echo "WARNING: built without release.sh --to-publish: players' launchers of this folder send no usage counts (releasing.md, \"The build that goes to players\")" >&2
fi
ask() { ((yes)) && return 0; read -r -p "$1 [y/N] " a; [[ $a == y || $a == Y ]]; }
# every remote command goes through r: printed instead of run in a dry run
r() { if ((dry)); then printf 'would run:'; printf ' %q' "$@"; echo; else "$@"; fi; }
# what stays out of downloads/<version>/: sums_skip (a grep -E alternative of SHA256SUMS paths) and rsync_skip
publish_filter() {
  sums_skip='nexus|updates' rsync_skip=(--exclude updates/ --exclude /nexus/ --exclude /SHA256SUMS)
  if [[ $channel == beta ]] && ((beta_sdk)); then
    echo "a test build: sdk/ goes up under downloads/$name/ only; /kiln/api/, the MCP data and the roadmap stay"
  elif [[ $channel == beta ]]; then
    sums_skip+='|sdk' rsync_skip+=(--exclude /sdk/)
    echo "a test build: sdk/ stays out; --sdk-site publishes it under downloads/$name/sdk/"
  elif ((sdk_site)); then
    echo "sdk/feed/ and sdk/api/ go up too (--sdk-site): the NuGet feed and the API reference become public"
  else
    sums_skip+='|sdk/feed|sdk/api' rsync_skip+=(--exclude /sdk/feed/ --exclude /sdk/api/)
    echo "sdk/feed/ (the NuGet feed) and sdk/api/ (the API reference) stay out; --sdk-site publishes them"
  fi
}
version=$(python3 -c 'import json,sys; print(json.load(open(sys.argv[1]))["version"])' "$dir/updates/github/latest.json")
beta=$(python3 -c 'import json,sys; print(json.load(open(sys.argv[1])).get("kiln", {}).get("beta") or "")' "$dir/updates/github/latest.json")
case $version in *-*) channel=dev ;; *) channel=stable ;; esac
# the id the files are signed for (a test build's: X.Y.Z-dev.N+beta.B), and the name of its tag and download folder
build_id=$version name=$version
if [[ -n $beta ]]; then
  [[ $version == *"+beta.$beta" ]] || { echo "the manifest's version $version does not name beta $beta" >&2; exit 1; }
  channel=beta version=${version%%+*} name=${version%%+*}-beta.$beta
  ((nexus)) && { echo "a test build never goes to Nexus Mods: drop --nexus" >&2; exit 2; }
  # a test build's folder holds the beta channel's manifests only
  for f in "$dir"/updates/frostdev.io/*/latest.json; do
    [[ $f == "$dir/updates/frostdev.io/beta/latest.json" ]] || { echo "a test build's folder must not hold $f" >&2; exit 1; }
  done
fi
tag=v$name
remote=${KILN_RELEASE_DIR:-/opt/frostdev-downloads/kiln}

# KILN_SITE_DIR, KILN_SITE_ORIGIN, KILN_SITE_LIVE_HOST, KILN_SITE_LIVE_LINK: the environment, else
# ~/.config/kiln-release/site.env. A wrong site stops here, before anything is public (a test build never touches the
# site's pages: its live revision does not matter)
source "$here/lib/site-env.sh"
load_site_env
site_check=("$here/roadmap.py")
if [[ $channel != beta ]] && ((!dry)); then site_check+=(--live); fi
check_site_env "${site_check[@]}"

echo "== checking $dir ($name, $channel)"
python3 "$here/lib/release.py" sums "$dir" --check
pub=$(mktemp) sums=$(mktemp)
trap 'rm -f "$pub" "$sums"' EXIT
python3 -c 'import json,sys; print(json.load(open(sys.argv[1]))["plugins"]["updater"]["pubkey"])' \
  "$repo_dir/launcher/src-tauri/tauri.conf.json" >"$pub"
mapfile -t signed < <(find "$dir/linux" "$dir/windows" -name '*.sig' | sed 's/\.sig$//')
python3 "$here/lib/release.py" verify --pubkey "$pub" --version "$build_id" "${signed[@]}"
# what the launchers in this folder download: their runtime as a .tar.zst, and the zip itself (release.sh, 4.)
runtime_files=()
for f in "$dir/runtime/kiln-runtime-$version".{tar.zst,zip}; do [[ -f $f ]] && runtime_files+=("$f"); done
if ((dry)); then
  echo "would check: gh release view $tag --repo $gh_repo (a draft, or published by a run that stopped, with ${runtime_files[*]##*/})"
else
  case $(gh release view "$tag" --repo "$gh_repo" --json isDraft -q .isDraft) in
    true) ;;
    false) published=1; echo "$tag is published already: going on from there" ;;
    *) echo "no draft $tag on $gh_repo (tools/release/github-draft.sh first)" >&2; exit 1 ;;
  esac
  # size, name, sha256 (GitHub makes it; empty for an old file) of every file that is up whole
  assets=$(gh release view "$tag" --repo "$gh_repo" --json assets -q '.assets[] | select((.state // "uploaded") == "uploaded") | "\(.size) \(.name) \(.digest // "")"')
  for f in "${runtime_files[@]}"; do
    has=$(awk -v n="${f##*/}" '$2 == n {print $1, $3; exit}' <<<"$assets")
    if [[ ${has%% *} != "$(stat -c %s "$f")" || ( ${has#* } == sha256:* && ${has#* } != "sha256:$(sha256sum <"$f" | cut -d' ' -f1)" ) ]]; then
      if ((published)); then echo "the published $tag does not hold this folder's ${f##*/} whole, which its launchers download: is this the folder it was made from? If so, put the file back: gh release upload $tag --repo $gh_repo --clobber $(printf %q "$f"). No channel was moved." >&2
      else echo "the draft $tag does not hold ${f##*/} whole, which its launchers download (tools/release/github-draft.sh again). Nothing was published." >&2; fi
      exit 1
    fi
  done
fi

# a test build's SDK (--sdk-site): checked here, before anything is uploaded (lib/beta_sdk.py)
beta_sdk=0
if [[ $channel == beta ]] && ((sdk_site)); then
  [[ $version =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || { echo "a test build of $version packs its SDK with the release's own version: it never goes up (leave out --sdk-site)" >&2; exit 2; }
  [[ -d $dir/sdk ]] || { echo "no sdk/ in $dir: leave out --sdk-site" >&2; exit 2; }
  python3 -I "$here/lib/beta_sdk.py" versions "$dir" --name "$name" || { rc=$?; echo "nothing was uploaded (--sdk-site)" >&2; exit "$rc"; }
  python3 -I "$here/lib/beta_sdk.py" words "$dir" --repo "$repo_dir" || { rc=$?; echo "nothing was uploaded (--sdk-site)" >&2; exit "$rc"; }
  beta_sdk=1
fi
# one number is never two SDKs: what the server holds under downloads/<name>/sdk/ must be this folder's (a run that
# stopped goes on), else nothing is uploaded. The listing ends END-OF-LIST: a cut connection is not an empty folder
beta_sdk_once() {
  local d=$remote/downloads/$name/sdk listing rc=0
  if ((dry)); then echo "would check: $host:$d/ is not there, or holds these files only"; return 0; fi
  listing=$(mktemp)
  ssh "$host" "$(printf 'd=%q; if [ -e "$d" ] || [ -L "$d" ]; then cd "$d" && find -L . -type f -exec sha256sum {} + || exit 1; fi; echo END-OF-LIST' "$d")" >"$listing" ||
    { rm -f "$listing"; echo "cannot read $host:$d/, so nobody knows what is under $name: nothing was uploaded" >&2; exit 1; }
  python3 -I "$here/lib/beta_sdk.py" same "$dir/sdk" --listing "$listing" --name "$name" || rc=$?
  rm -f "$listing"
  ((rc == 0)) || { echo "nothing was uploaded" >&2; exit "$rc"; }
}

# the channels this folder moves: a test build only beta; a release its own, dev for a stable one (unless
# --no-dev-channel), and beta unless --no-beta-channel or the beta channel names a newer test build already
beta_move=1 beta_warning="" mcp_expected_bundle="" mcp_warning="" mcp_health_checked=0 nexus_published=0 docker_published=0
if [[ $channel != beta ]]; then
  beta_move=0
  if ((beta_channel)); then
    if ((dry)); then
      echo "would read both beta pointers before either pointer moves (frostdev.io and GitHub)"
      beta_move=1
    else
      fd_live=$(mktemp) gh_live=$(mktemp)
      # Fetch both before either host is changed. A failed fetch is an unreadable manifest,
      # never evidence that the beta channel is older.
      curl -fLsS --connect-timeout 15 --max-time 60 "https://frostdev.io/kiln/updates/beta/latest.json" >"$fd_live" || : >"$fd_live"
      curl -fLsS --connect-timeout 15 --max-time 60 "https://github.com/$gh_repo/releases/download/updates-beta/latest.json" >"$gh_live" || : >"$gh_live"
      guard_args=()
      ((force_beta)) && guard_args+=(--force)
      if beta_warning=$(python3 "$here/lib/beta_guard.py" "$build_id" "$fd_live" "$gh_live" "${guard_args[@]}"); then beta_move=1; else beta_warning=${beta_warning:-"WARNING: BETA CHANNEL NOT MOVED: decision helper failed."}; fi
      rm -f "$fd_live" "$gh_live"
      echo "$beta_warning" >&2
    fi
  else
    beta_warning="Beta channel stays: --no-beta-channel."
  fi
fi
channels=()
for f in "$dir"/updates/frostdev.io/*/latest.json; do
  ch=$(basename "$(dirname "$f")")
  case $ch in
    beta) ((beta_move)) || continue ;;
    dev) [[ $channel == stable && $dev_channel == 0 ]] && continue ;;
  esac
  channels+=("$ch")
done
# A release that is published already: the run that published it stopped, or somebody runs an old folder again. Each
# channel still moves to it, unless one of its two manifests names a newer build by now.
live_manifest() { # url file: 0 read, or not there at all (no file); 1 no answer, so nobody knows what is there
  local code
  code=$(curl -LsS --connect-timeout 15 --max-time 60 -o "$2" -w '%{http_code}' "$1") || code=000
  # an empty answer is a manifest that cannot be read (beta_guard: nobody knows), never "not there"
  case $code in 200) ;; 404) rm -f "$2" ;; *) return 1 ;; esac
}
if ((published)); then
  still=()
  for ch in "${channels[@]}"; do
    # a release's beta channel was decided above, or forced
    if [[ $ch == beta ]] && { [[ $channel != beta ]] || ((force_beta)); }; then still+=("$ch"); continue; fi
    gh_url=https://github.com/$gh_repo/releases/download/updates-$ch/latest.json
    [[ $ch == stable ]] && gh_url=https://github.com/$gh_repo/releases/latest/download/latest.json
    fd_live=$(mktemp) gh_live=$(mktemp) rc=0
    if live_manifest "https://frostdev.io/kiln/updates/$ch/latest.json" "$fd_live" && live_manifest "$gh_url" "$gh_live"; then
      why=$(python3 "$here/lib/beta_guard.py" "$build_id" "$fd_live" "$gh_live" --again "$ch") || rc=$?
    else
      rc=2 why="the $ch channel's manifests could not be read, so nobody knows whether a newer build is out"
    fi
    rm -f "$fd_live" "$gh_live"
    case $rc in
      0) still+=("$ch") ;;
      1) echo "$why" >&2 ;;
      *) echo "$why. Nothing was changed: run this again." >&2; exit 1 ;;
    esac
  done
  channels=("${still[@]}")
fi
echo "channels to move: ${channels[*]:-none}"

# the latest alias of the API reference (--sdk-site, a release): $remote/api -> downloads/<name>/sdk/api, swapped in one rename
latest_api() {
  [[ -f $dir/sdk/api/index.html ]] || { echo "no sdk/api/ in $dir: /kiln/api/ stays where it was"; return 0; }
  local current="" why rc=0
  if ((dry)); then echo "would read which release $host:$remote/api names, and move it only to this one or a newer one"
  else  # readlink's own failure (exit 1) is "no alias yet"; ssh's (255: no connection) is "not known": the alias only moves forward
    current=$(ssh "$host" readlink "$remote/api" 2>/dev/null) || rc=$?
    ((rc != 255)) || { echo "WARNING: /kiln/api/ not moved: $host could not be asked which release it names (ssh failed)" >&2; return 0; }
    ((rc == 0)) || current=""
    rc=0
  fi
  why=$(python3 -I "$repo_dir/tools/docs-site/latest.py" newer "$name" "$current") || rc=$?
  if ((rc == 1)); then echo "$why: /kiln/api/ stays"; return 0; fi
  ((rc == 0)) || { echo "WARNING: /kiln/api/ not moved: latest.py failed ($rc)" >&2; return 0; }
  # a failed swap (say $remote/api is a real folder, which mv -T will not replace) is a warning: the release is out by now,
  # and set -e must not stop publish.sh before GitHub and the roadmap
  if ! r ssh "$host" "ln -sfn downloads/$name/sdk/api $remote/.api.new && mv -T $remote/.api.new $remote/api"; then
    echo "WARNING: /kiln/api/ not moved: the link swap on $host failed (above; is $remote/api a folder, not a link?). The release itself is published; once fixed: ssh $host 'ln -sfn downloads/$name/sdk/api $remote/.api.new && mv -T $remote/.api.new $remote/api'" >&2
    return 0
  fi
  ((dry)) && return 0
  if curl -fsSI "https://frostdev.io/kiln/api/index.html" >/dev/null; then echo "https://frostdev.io/kiln/api/ is $name"
  else echo "WARNING: $host:$remote/api now names $name, but https://frostdev.io/kiln/api/ is not served: add the nginx location /kiln/api/ (alias $remote/api/)" >&2; fi
}

# the hosted Kiln MCP server's data (a release, never a test build; docs/kiln/modding/mcp.md): the release's
# sdk/kiln-mcp-data-<name>.zip, already uploaded in downloads/<name>/sdk/, is copied into $remote/mcp/ and the current.zip
# link there moves to it, only forward (latest.py, as for /kiln/api/). The server (tools/mcp-host, the folder mounted
# read-only) sees the new file within a minute; nothing restarts. A failure is a warning: the release is out by then.
latest_mcp() {
  local z=kiln-mcp-data-$name.zip current="" rc=0
  mcp_expected_bundle=""
  [[ -f $dir/sdk/$z ]] || { echo "no sdk/$z in $dir: the hosted MCP server keeps its data"; return 0; }
  if ((dry)); then echo "would read which release $host:$remote/mcp/current.zip names, and move it only to this one or a newer one"
  else  # as latest_api: no link yet moves it, an ssh that could not connect (255) leaves it
    current=$(ssh "$host" readlink "$remote/mcp/current.zip" 2>/dev/null) || rc=$?
    ((rc != 255)) || { echo "WARNING: the MCP data not moved: $host could not be asked which release it holds (ssh failed)" >&2; return 0; }
    ((rc == 0)) || current=""
    rc=0
  fi
  current=${current//$'\r'/}
  current=${current#"${current%%[![:space:]]*}"}
  current=${current%"${current##*[![:space:]]}"}
  current=${current##*/}; current=${current#kiln-mcp-data-}; current=${current%.zip}
  python3 -I "$repo_dir/tools/docs-site/latest.py" newer "$name" "$current" >/dev/null || rc=$?
  if ((rc == 1)); then mcp_expected_bundle=$current; echo "the hosted MCP server keeps the newer $current"; return 0; fi
  ((rc == 0)) || { echo "WARNING: the MCP data not moved: latest.py failed ($rc)" >&2; return 0; }
  if ! r ssh "$host" "mkdir -p $remote/mcp && cp -f $remote/downloads/$name/sdk/$z $remote/mcp/.$z.new && mv -f $remote/mcp/.$z.new $remote/mcp/$z && ln -sfn $z $remote/mcp/.current.new && mv -T $remote/mcp/.current.new $remote/mcp/current.zip"; then
    echo "WARNING: the hosted MCP server's data was not moved to $name (above). The release itself is published." >&2
    return 0
  fi
  ((dry)) && return 0
  mcp_expected_bundle=$name
  echo "$host:$remote/mcp/current.zip is $name (the hosted MCP server loads it within a minute; check https://frostdev.io/kiln/mcp/health)"
}

# read-only post-publication check of the hosted MCP server's program and active data bundle versions (lib/mcp_health.py):
# never redeploys and never changes the player release's exit status.
check_mcp_health() {
  mcp_health_checked=1
  local url=${KILN_MCP_HEALTH_URL:-https://frostdev.io/kiln/mcp/health}
  local timeout=${KILN_MCP_HEALTH_TIMEOUT:-10}
  local out="" rc=0
  local args=("--url=$url" "--timeout=$timeout" "--release-version=$name" "--release-dir=$dir" "--host=$host")
  [[ -n ${mcp_expected_bundle:-} ]] && args+=("--expected-bundle=$mcp_expected_bundle")
  ((dry)) && args+=(--dry-run)
  out=$(python3 -I "$here/lib/mcp_health.py" "${args[@]}" </dev/null 2>&1) || rc=$?
  if ((rc == 0)); then
    echo "$out"
  else
    if [[ $out == WARNING:* ]]; then
      mcp_warning=$out
    else
      mcp_warning="WARNING: HOSTED MCP HEALTH CHECK FAILED ($url): ${out:-helper exited $rc}. The player release itself is unaffected."
    fi
    echo "$mcp_warning" >&2
  fi
  return 0
}

release_notes_url() {
  local v=${1%%+*}
  # Beta test builds are not added to the public release notes archive; link their GitHub pre-release tag.
  if [[ $v == *-beta.* || $1 == *+beta.* ]]; then
    printf 'https://github.com/%s/releases/tag/%s\n' "$gh_repo" "$tag"
    return 0
  fi
  local slug=$v
  if [[ $slug =~ ^[0-9]+\.[0-9]+\.[0-9]+-(.+)$ ]]; then
    slug=${BASH_REMATCH[1]}
  fi
  printf '%s/announcements/%s\n' "${KILN_SITE_ORIGIN:-https://frostdev.io/kiln}" "${slug//./-}"
}

update_status_feed() {
  local feed_cli="$repo_dir/tools/status/feed.py"
  [[ -f $feed_cli ]] || return 0
  ((${#channels[@]})) || return 0
  local tmp_feed q_status_dir q_feed_path q_new_path
  tmp_feed=$(mktemp) || { echo "WARNING: status feed ($host:$remote/status/feed.json) temp file failed; continuing (non-fatal)." >&2; return 0; }
  printf -v q_status_dir '%q' "$remote/status"
  printf -v q_feed_path '%q' "$remote/status/feed.json"
  printf -v q_new_path '%q' "$remote/status/.feed.json.new"
  if ((dry)); then
    echo "would fetch $host:$remote/status/feed.json into $tmp_feed (or initialize empty feed if absent)"
    local dry_notes_url
    dry_notes_url=$(release_notes_url "$build_id")
    for ch in "${channels[@]}"; do
      local f=$dir/updates/frostdev.io/$ch/latest.json
      echo "would run: python3 -I $feed_cli set-release $tmp_feed --channel=$ch --version=$build_id --notes-url=$dry_notes_url --headline=\"\$(feed.py headline $f)\" (from $f)"
    done
    r ssh "$host" "mkdir -p $q_status_dir"
    r rsync -a --chmod=F644 "$tmp_feed" "$host:$remote/status/.feed.json.new"
    r ssh "$host" "chmod 0644 $q_new_path && mv -f $q_new_path $q_feed_path"
    rm -f "$tmp_feed"
    return 0
  fi
  local fetch_rc=0 ok=1
  ssh "$host" "if test -f $q_feed_path; then cat $q_feed_path; else exit 44; fi" >"$tmp_feed" 2>/dev/null || fetch_rc=$?
  if ((fetch_rc == 44)); then
    : >"$tmp_feed"
  elif ((fetch_rc != 0)); then
    ok=0
  fi
  if ((ok)); then
    for ch in "${channels[@]}"; do
      local f=$dir/updates/frostdev.io/$ch/latest.json
      local ver pub notes notes_url
      ver=$(python3 -I -c 'import json,sys; print(json.load(open(sys.argv[1]))["version"])' "$f" 2>/dev/null) || { ok=0; break; }
      pub=$(python3 -I -c 'import json,sys; print(json.load(open(sys.argv[1])).get("pub_date") or "")' "$f" 2>/dev/null || true)
      notes=$(python3 -I -c 'import json,sys; n=(json.load(open(sys.argv[1])).get("notes") or "").strip(); print(n.splitlines()[0][:200] if n else "")' "$f" 2>/dev/null || true)
      notes_url=$(release_notes_url "$ver")
      # Play's news slide (33.17): a short plain line from the notes' lead (feed.py headline). Optional: if it can't be
      # made or set-release refuses it, the release is set without it, never not at all
      local headline
      headline=$(python3 -I "$feed_cli" headline "$f" 2>/dev/null || true)
      local args=(set-release "$tmp_feed" "--channel=$ch" "--version=$ver" "--notes-url=$notes_url")
      [[ -n $pub ]] && args+=("--published-at=$pub")
      [[ -n $notes ]] && args+=("--summary=$notes")
      if [[ -n $headline ]] && python3 -I "$feed_cli" "${args[@]}" "--headline=$headline"; then
        :
      else
        [[ -z $headline ]] || echo "WARNING: status feed headline for $ch refused; setting the release without it." >&2
        python3 -I "$feed_cli" "${args[@]}" || { ok=0; break; }
      fi
    done
  fi
  if ((ok)) \
    && chmod 0644 "$tmp_feed" \
    && ssh "$host" "mkdir -p $q_status_dir" \
    && rsync -a --chmod=F644 "$tmp_feed" "$host:$remote/status/.feed.json.new" \
    && ssh "$host" "chmod 0644 $q_new_path && mv -f $q_new_path $q_feed_path"; then
    echo "https://frostdev.io/kiln/status/feed.json updated for: ${channels[*]}"
  else
    echo "WARNING: status feed ($host:$remote/status/feed.json) was not updated; continuing (non-fatal)." >&2
  fi
  rm -f "$tmp_feed"
}

# both runtime files answer at an address with their whole size, or no launcher is offered
runtime_served() { # address tries
  local f url size n whole
  for f in "${runtime_files[@]}"; do
    url=$1/${f##*/} whole=$(stat -c %s "$f")
    if ((dry)); then echo "would check: $url answers with $whole bytes"; continue; fi
    for ((n = 1; ; n++)); do
      size=$(curl -fsSIL --connect-timeout 15 --max-time 60 "$url" | tr -d '\r' | awk 'tolower($1) == "content-length:" {n = $2} END {print n}') || size=""
      [[ $size == "$whole" ]] && break
      ((n < $2)) || { echo "$url does not answer with the whole file (${size:-no} bytes, not $whole): no manifest was moved, so no launcher is offered without its runtime. Run this again once it does." >&2; return 1; }
      sleep "${KILN_PUBLISH_RETRY_SECONDS:-5}"
    done
  done
}

echo "== frostdev.io ($host:$remote)"
if ask "Upload $name to $host:$remote/downloads/$name?"; then
  if ((beta_sdk)); then beta_sdk_once; fi
  r ssh "$host" mkdir -p "$remote/downloads"
  # The download folder excludes Nexus builds and update manifests (published separately), and without --sdk-site the
  # NuGet feed and the API reference (publish_filter: the same paths out of the rsync and out of the SHA256SUMS); a
  # test build's whole sdk/ stays out without it
  publish_filter
  grep -Ev "^[0-9a-f]+  ($sums_skip)/" "$dir/SHA256SUMS" >"$sums"
  r rsync -a --chmod=D755,F644 "${rsync_skip[@]}" "$dir/" "$host:$remote/downloads/$name/"
  r rsync -a --chmod=F644 "$sums" "$host:$remote/downloads/$name/SHA256SUMS"
  ((dry)) || { curl -fsSI "https://frostdev.io/kiln/downloads/$name/SHA256SUMS" >/dev/null && echo "downloads reachable"; }
fi

# the fixed pre-release that holds a channel's latest.json on GitHub (created when missing)
pointer() { # release-name title-word
  if ((dry)) || ! gh release view "$1" --repo "$gh_repo" >/dev/null 2>&1; then
    r gh release create "$1" --repo "$gh_repo" --prerelease --target "$( ((dry)) && echo HEAD || git -C "$repo_dir" rev-parse HEAD)" \
      --title "Kiln Launcher $2 channel" \
      --notes "The $2 channel's update manifest (latest.json), for the launcher's self-update. Not a release: the builds are in the v* releases."
  fi
  r gh release upload "$1" --repo "$gh_repo" --clobber "$dir/updates/github/latest.json"
}
echo "== GitHub ($gh_repo), then the channels"
gh_published=0
if ask "Publish $tag on GitHub and offer it to the launchers of these channels, on frostdev.io and GitHub: ${channels[*]:-none}?"; then
  runtime_served "https://frostdev.io/kiln/downloads/$name/runtime" 1 || exit 1
  if ((!published)); then
    if [[ $channel == stable ]]; then r gh release edit "$tag" --repo "$gh_repo" --draft=false --latest
    else r gh release edit "$tag" --repo "$gh_repo" --draft=false --prerelease; fi
  fi
  gh_published=1
  # GitHub may need a moment before a release it just published answers
  runtime_served "https://github.com/$gh_repo/releases/download/$tag" 12 || exit 1
  for ch in "${channels[@]}"; do
    f=$dir/updates/frostdev.io/$ch/latest.json
    r ssh "$host" mkdir -p "$remote/updates/$ch"
    r rsync -a --chmod=F644 "$f" "$host:$remote/updates/$ch/.latest.json.new"
    r ssh "$host" mv -f "$remote/updates/$ch/.latest.json.new" "$remote/updates/$ch/latest.json"
    ((dry)) && continue
    got=$(curl -fsS "https://frostdev.io/kiln/updates/$ch/latest.json" | sha256sum | cut -d' ' -f1) || got=""
    [[ $got == "$(sha256sum <"$f" | cut -d' ' -f1)" ]] && echo "https://frostdev.io/kiln/updates/$ch/latest.json is $build_id" \
      || echo "WARNING: https://frostdev.io/kiln/updates/$ch/latest.json does not match yet (cache?)" >&2
  done
  # the dev channel's fixed pre-release (GitHub's "latest" skips pre-releases); a stable release also serves dev
  if [[ " ${channels[*]} " == *" dev "* ]]; then
    pointer updates-dev dev
    echo "published $tag; dev channel -> $build_id"
  elif [[ $channel != beta ]]; then
    echo "published $tag; the dev channel stays where it was"
  fi
  # the beta channel's: a test build, or a release a tester is offered (the same manifest, GitHub's file URLs)
  if [[ " ${channels[*]} " == *" beta "* ]]; then
    pointer updates-beta beta
    echo "published $tag; beta channel -> $build_id"
  else
    echo "the beta channel stays where it was"
  fi
  update_status_feed
  if ((sdk_site)) && [[ $channel != beta ]]; then latest_api; fi
  if [[ $channel != beta ]]; then latest_mcp; fi
fi
if [[ $channel != beta ]] && ((gh_published && !mcp_health_checked)); then
  check_mcp_health
fi

# 4. the roadmap: the version as released on the site's roadmap page. Its failure is a warning, never the release's
roadmap_warning=""
if [[ $channel != beta ]]; then
  site_pages=${KILN_SITE_ORIGIN:-https://frostdev.io/kiln}
  echo "== Roadmap (${site_pages#https://}/roadmap)"
  site_dir=${KILN_SITE_DIR:-$HOME/Work/frostdev.io}
  roadmap=(python3 -I "$here/roadmap.py")
  roadmap_file=tools/release/roadmap/roadmap.json
  deploy_args=(deploy "$site_dir" --version "$version")
  ((yes && !dry)) && deploy_args+=(--yes)
  commit_cmd="git -C $(printf %q "$repo_dir") commit -m $(printf %q "Kiln roadmap: $version released") -- $roadmap_file"
  # by hand, roadmap.py reads only the environment: the retry names another site itself
  site_vars=""
  if [[ -v KILN_SITE_ORIGIN ]]; then
    printf -v site_vars 'KILN_SITE_ORIGIN=%q KILN_SITE_LIVE_HOST=%q KILN_SITE_LIVE_LINK=%q ' "$KILN_SITE_ORIGIN" "$KILN_SITE_LIVE_HOST" "$KILN_SITE_LIVE_LINK"
  fi
  deploy_cmd="${site_vars}python3 -I $(printf %q "$here/roadmap.py") $(printf '%q ' "${deploy_args[@]}")"
  deploy_cmd=${deploy_cmd% }
  retry="  python3 -I $(printf %q "$here/roadmap.py") ship $version   (add --date YYYY-MM-DD if GitHub has no publish date)
  $commit_cmd
  $deploy_cmd"
  if ((dry)); then
    "${roadmap[@]}" check "$version" || echo "WARNING: the roadmap check failed (above): the real run would not update the roadmap" >&2
    r "${roadmap[@]}" ship "$version"
    echo "would print: $commit_cmd"
    r "${roadmap[@]}" "${deploy_args[@]}"
  elif ((!gh_published)); then
    roadmap_warning="the GitHub release was not published in this run, so the roadmap was left alone. Once it is:
$retry"
  elif ! "${roadmap[@]}" ship "$version"; then
    roadmap_warning="roadmap.py ship failed (above). Fix the source, then:
$retry"
  else
    if ! git -C "$repo_dir" diff --quiet -- "$roadmap_file"; then
      echo "The roadmap source changed in $repo_dir: commit it (and push it with the release branch):"
      echo "  $commit_cmd"
    fi
    "${roadmap[@]}" "${deploy_args[@]}" || roadmap_warning="roadmap.py deploy failed or was declined (above). The source is shipped; to retry the site:
  $deploy_cmd"
  fi
  # said now as well as at the end: a later step (Nexus Mods) may stop the script first
  if [[ -n $roadmap_warning ]]; then echo "WARNING: ROADMAP NOT UPDATED: $roadmap_warning" >&2; fi
fi

if ((nexus)); then
  echo "== Nexus Mods"
  python3 -I "$here/nexus.py" "$dir"
  if ask "Upload these files to Nexus Mods and post the changelog?"; then
    python3 -I "$here/nexus.py" "$dir" --publish
    nexus_published=1
  fi
fi

if ((docker_img)); then
  echo "== Docker server image"
  docker_channel=dev
  if [[ $channel == beta ]] || (( ! dev_channel && beta_channel )); then
    docker_channel=beta
  fi
  docker_build_args=(--release-dir "$dir" --channel "$docker_channel")
  ((docker_ghcr)) && docker_build_args+=(--ghcr)
  ((dry)) && docker_build_args+=(--dry-run)
  "$repo_dir/docker/server/build.sh" "${docker_build_args[@]}"
  if ask "Push the Docker server image tags?"; then
    docker_push_args=(--release-dir "$dir" --channel "$docker_channel" --yes)
    ((docker_ghcr)) && docker_push_args+=(--ghcr)
    ((dry)) && docker_push_args+=(--dry-run)
    "$repo_dir/docker/server/push.sh" "${docker_push_args[@]}"
    docker_published=1
  fi
fi

if [[ $channel != beta ]] && (((nexus_published || docker_published) && !mcp_health_checked)); then
  check_mcp_health
fi

if [[ -n $beta_warning ]]; then
  printf '\n== Beta channel publication decision\n%s\n' "$beta_warning" >&2
fi
if [[ -n ${mcp_warning:-} ]]; then
  printf '\n== Hosted MCP server version check\n%s\n' "$mcp_warning" >&2
fi
if [[ -n $roadmap_warning ]]; then
  printf '\n%s\nWARNING: ROADMAP NOT UPDATED. The release %s itself is published; only %s/roadmap is behind.\n%s\n%s\n' \
    "$(printf '!%.0s' {1..100})" "$name" "${site_pages#https://}" "$roadmap_warning" "$(printf '!%.0s' {1..100})" >&2
fi
exit 0
