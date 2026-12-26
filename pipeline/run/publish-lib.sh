# shellcheck shell=bash disable=SC2034,SC2154
# Sourced by the publish-*.sh steps. A step defines `look` (is it done? prints what is missing and ends with an error if not) and
# `act` (do it), and ends with `effect "$@"`. Started again after any kill, it looks first and does only what is missing.
# The release and the private file's values are shell variables (tools/pipe/release.py shell); `need host.root` ends the step with
# a clear message when the private file has no such value.
set -euo pipefail
rel() { python3 -I tools/pipe/release.py "$@"; }
vars=$(rel shell ${version:-})   # before the receipt is written, the step says which version
eval "$vars"
if [[ -n $LEFT_ALONE ]]; then echo "$LEFT_ALONE"; exit 0; fi   # release.py, left_alone: not a step of this release
self=("$0")                      # how the script calls itself; one with an argument adds it

refuse() { rel report FAIL "$*"; echo "REFUSE: $*"; exit 1; }
no_answer() { rel report INFRA "$*"; echo "NO ANSWER: $*"; exit 3; }
not_yet() { echo "$*"; exit 1; }
need() {
  local k v
  for k; do
    v=P_${k//./_}
    declare -p "$v" >/dev/null 2>&1 || refuse "the private file has no $k: $(rel meaning "$k")"
  done
}

effect() {
  local rc=0
  if [[ ${1:-} == --look ]]; then look; return; fi
  "${self[@]}" --look >"$TMPDIR/look" 2>&1 || rc=$?
  if [[ ${1:-} == --verify ]]; then
    cat "$TMPDIR/look"
    ((rc == 0)) || [[ -s $PIPE_REPORT ]] || refuse "read back, it is not done: $(tail -1 "$TMPDIR/look")"
    return "$rc"
  fi
  if ((rc == 0)); then echo "done already: $(tail -1 "$TMPDIR/look")"; return; fi
  if [[ -s $PIPE_REPORT ]]; then cat "$TMPDIR/look"; exit 1; fi   # it could not tell, or a person has to decide
  act
}
# A step from before "go": while `pipe go` runs it only looks. What was prepared must be what the receipt names.
prepare() {
  if [[ -n $GONE && $# == 0 ]]; then
    act() { refuse "this is not prepared any more ($(tail -1 "$TMPDIR/look")): pipe run release:$V prepares it again, then go"; }
  fi
  effect "$@"
}

# ---- the web server
ssh_options=(-o BatchMode=yes -o ConnectTimeout=15 -o ServerAliveInterval=15 -o ServerAliveCountMax=4)   # a dead connection ends after a minute
remote() { # a command there; no answer from ssh itself is not an answer of the command
  local rc=0
  ssh "${ssh_options[@]}" "$P_host_name" "$@" || rc=$?
  ((rc != 255)) || no_answer "the web server does not answer (ssh): see the log, then start the same command again"
  return "$rc"
}
tidy_commands() {
  # An old server might silently accept an extra option after --delete. Replace the operation itself.
  need host.tidy host.tidy_left
  [[ $P_host_tidy == *" --delete" && $P_host_tidy_left == *" --list" ]] ||
    refuse "host.tidy and host.tidy_left must end in --delete and --list for the runtime-preserving archive helper"
  P_host_tidy=${P_host_tidy}-unpinned
  P_host_tidy_left=${P_host_tidy_left}-unpinned
}
upload() { rsync -a --chmod=D755,F644 -e "ssh ${ssh_options[*]}" ${P_host_rsync[@]+"${P_host_rsync[@]}"} "$@"; }
web() { curl -fsS --connect-timeout 15 --max-time 60 "$P_host_web/$1?$(date +%s%N)"; }
web_or_none() { # the same; nothing when the server says that there is no such file
  local rc=0
  web "$1" || rc=$?
  ((rc == 0 || rc == 22)) || no_answer "the web server does not answer (http): see the log, then start the same command again"
}
served_size() {
  # A redirect's Content-Length is never evidence for the destination.
  curl -fsSIL --connect-timeout 15 --max-time 60 "$1" | tr -d '\r' |
    awk '/^HTTP\// {n=""} tolower($1) == "content-length:" {n=$2} END {print n}'
}
lacking() { # FILE [SAVED RUNTIME LIST]: what the web server does not have whole
  local url size have
  rel files "$1" >"$TMPDIR/files" || return 1
  if [[ -s ${2:-} ]]; then cat "$2" >>"$TMPDIR/files"; fi
  while read -r url size; do
    url=$P_host_web/downloads/${url#*downloads/}
    have=$(served_size "$url") || have=
    [[ $have == "$size" ]] || echo "$url: ${have:-no} bytes, not $size"
  done <"$TMPDIR/files"
}
runtime_served() {
  local path size url have i
  rel runtimes "$PIPE_IN/receipt/receipt.json" >"$TMPDIR/runtime-files" || refuse "the receipt must name both runtime files"
  while read -r path size; do
    for url in "$P_host_web/$path" "https://github.com/$P_kiln_github/releases/download/v$V/${path##*/}"; do
      for ((i=1; ; ++i)); do
        have=$(served_size "$url") || have=
        [[ $have == "$size" ]] && break
        [[ $url == https://github.com/* && $i -lt 12 ]] || refuse "$url does not answer with the whole runtime file (${have:-no} bytes, expected $size)"
        sleep 5
      done
    done
  done <"$TMPDIR/runtime-files"
}
sha() { sha256sum | cut -d' ' -f1; }
q() { printf '%q' "$1"; }

# ---- git
tip() { # repo remote branch: the commit a remote branch names now, empty when there is none
  local out
  out=$(git -C "$1" ls-remote "$2" "refs/heads/$3") || no_answer "git ls-remote of $3 failed (see the log)"
  echo "${out%%[[:space:]]*}"
}
holds() { git -C "$1" merge-base --is-ancestor "$2" "$3" 2>/dev/null; }
bring() { git -C "$1" cat-file -e "$4^{commit}" 2>/dev/null || git -C "$1" fetch -q "$2" "refs/heads/$3"; }   # its commit into the clone
push_forward() { # repo remote branch commit: never forced
  git -C "$1" push -q "$2" "$4:refs/heads/$3" || refuse "$3 did not take ${4:0:12}: it moved, or pushing is not allowed (see the log). Nothing is ever forced"
}

onto() { # repo remote branch commit: push the commit; when the branch moved, its merge with it. Only for a release that is public already
  local at new
  at=$(tip "$1" "$2" "$3")
  bring "$1" "$2" "$3" "$at"
  new=$(python3 -I tools/release/lib/publish_git.py onto "$1" "$at" "$4" "$V" "$MADE" "$P_author")
  push_forward "$1" "$2" "$3" "$new"
}

gh_() { python3 -I tools/release/lib/publish_github.py "$@"; }
registry() { need registry.image registry.env; python3 -I tools/release/lib/publish_registry.py "$P_registry_image" "${P_registry_url:-}" "$P_registry_env" "$@"; }
nexus() {
  need nexus.api nexus.mod nexus.page nexus.env nexus.state
  python3 -I - "$TMPDIR/nexus.json" "$PIPE_IN/release" "$V" "$API" "$BANNER" "${notes:-$PIPE_IN/receipt/notes.md}" "$STATE/nexus" "$P_nexus_api" "$P_nexus_mod" "$P_nexus_page" \
    "$P_nexus_env" "$P_nexus_state" "${NEXUS_FILES[@]}" <<'PY'
import json, os, sys
names = ("release", "version", "api_number", "banner", "notes", "keep", "api", "mod", "page", "env", "state")
c = dict(zip(names, sys.argv[2:13]), files=sys.argv[13:], settle_s=600, single_part_max=100 << 20, poll_s=3)
if c["api"].startswith("http://"):  # a test's own server on this machine
    c.update(settle_s=6, single_part_max=4000, poll_s=0.01)
json.dump(c, open(sys.argv[1], "w"))
PY
  python3 -I tools/release/lib/publish_nexus.py "$TMPDIR/nexus.json" "$@"
}
# ---- what the release stands on outside
ground() { # FILE
  need kiln.repo kiln.remote kiln.main kiln.github site.repo site.remote site.main site.live public.repo public.remote public.main host.name host.root
  local d=$TMPDIR/ground main site live public ch rc
  mkdir -p "$d"
  main=$(tip "$P_kiln_repo" "$P_kiln_remote" "$P_kiln_main")
  site=$(tip "$P_site_repo" "$P_site_remote" "$P_site_main")
  public=$(tip "$P_public_repo" "$P_public_remote" "$P_public_main")
  live=$(remote "$P_site_live")
  [[ $main && $site && $public && $live =~ ^[0-9a-f]{40}$ ]] || refuse "Kiln's main, the sites' mains or the live commit cannot be read (the log has the answers)"
  for ch in stable dev beta; do channel "$ch" >"$d/web-$ch.json"; done
  gh_ save "$P_kiln_github" "$d" stable dev beta
  rel ground "$d" "$main" "$site" "$live" "$public" >"$1"
}
channel() { # the web server's manifest of a channel; nothing when the channel is new
  local f
  f=$(q "$P_host_root/updates/$1/latest.json")
  remote "if test -f $f; then cat $f; fi"
}
# The channels that name this release now. A newer one may be out in the others by the time a step is made up for: what follows a channel
# (the feed, the image tags, the page on Nexus) is that release's then.
ours() {
  local ch
  for ch in "${CHANNELS[@]}"; do
    channel "$ch" >"$TMPDIR/ours.json"
    if [[ -s $TMPDIR/ours.json && $(rel get "$TMPDIR/ours.json" version) == "$SIGNED_AS" ]]; then echo "$ch"; fi
  done
}
put_feed() { # FILE WAS: the new feed, only onto the one it was made from: somebody may have announced something in between
  local f new
  f=$(q "$P_host_root/status/feed.json") new=$(q "$P_host_root/status/feed.json.new-$ID")
  remote "mkdir -p $(q "$P_host_root/status")"
  upload "$1" "$P_host_name:$P_host_root/status/feed.json.new-$ID"
  remote "test \"\$(cat $f 2>/dev/null | sha256sum | cut -d' ' -f1)\" = $2 && chmod 644 $new && mv -f $new $f" ||
    refuse "somebody changed the feed at this very moment: start the same command again"
}
closing() { rel get "$PIPE_DEP/publish-closing/closing.json" "$1"; }
site() { rel get "$PIPE_DEP/publish-site-commit/site.json" "$1"; }
manifest() { echo "$PIPE_IN/release/updates/frostdev.io/$1/latest.json"; }
hidden() { echo "$P_host_root/downloads/.new-${1:-$ID}"; }
