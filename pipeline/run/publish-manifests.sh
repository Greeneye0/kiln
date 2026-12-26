#!/usr/bin/env bash
# The channel manifests, last of all: from here on the release is public. The hold is read once more right before the first one.
# Before that, every file they offer must answer on both hosts. A channel that names a newer build by now is left alone.
# `pipe undo` takes the same lock, so the two never work at once.
. pipeline/run/publish-lib.sh
need host.name host.root host.web kiln.github
github=$PIPE_IN/release/updates/github/latest.json
look() {
  local ch i there
  for ch in "${CHANNELS[@]}"; do
    for i in 1 2 3 4 5; do   # the web server may still show the old one for a moment
      web "updates/$ch/latest.json" >"$TMPDIR/$ch.json" || true
      cmp -s "$TMPDIR/$ch.json" "$(manifest "$ch")" && break
      there=$(rel ahead "$TMPDIR/$ch.json")
      [[ -z $there ]] || { echo "the channel $ch names $there, which is newer: it stays"; break; }
      [[ $i != 5 ]] || not_yet "updates/$ch/latest.json is not this release's"
      sleep 0.2
    done
  done
  gh_ pointers "$P_kiln_github" "v$V" "$BUILD" "$github" "${CHANNELS[@]}" --look
}
act() {
  local ch f why there bad
  exec 9>"$SHARED/manifests.lock"
  flock -w 60 9 || no_answer "pipe undo works on the manifests right now"
  for ch in "${CHANNELS[@]}"; do
    [[ $(rel get "$(manifest "$ch")" version) == "$SIGNED_AS" ]] || refuse "the manifest of $ch in the release's folder is not $SIGNED_AS's"
    [[ $P_host_web != https://* ]] || ! rel files "$(manifest "$ch")" | grep -vF "$P_host_web/downloads/$V/" || refuse "the manifest of $ch offers a file that is not under $P_host_web/downloads/$V/"
    bad=$(lacking "$(manifest "$ch")")
    [[ -z $bad ]] || refuse "the manifest of $ch offers what the web server does not have: $(head -1 <<<"$bad")"
    remote "mkdir -p $(q "$P_host_root/updates/$ch")"
    upload "$(manifest "$ch")" "$P_host_name:$P_host_root/updates/$ch/.latest.json.new"
  done
  gh_ whole "$P_kiln_github" "v$V" "$github"
  runtime_served   # also after a stop between two channels, before any rename or GitHub pointer
  for ch in "${CHANNELS[@]}"; do
    f=$(q "$P_host_root/updates/$ch")
    channel "$ch" >"$TMPDIR/$ch.json"
    there=$(rel ahead "$TMPDIR/$ch.json")
    [[ -z $there ]] || { echo "the channel $ch names $there, which is newer: it stays"; remote "rm -f $f/.latest.json.new"; continue; }
    why=$(rel public) || no_answer "$why"   # written down before, not after: when the connection breaks in the middle, nobody is told that it is not public
    remote "mv -f $f/.latest.json.new $f/latest.json"
  done
  gh_ pointers "$P_kiln_github" "v$V" "$BUILD" "$github" "${CHANNELS[@]}"
}
effect "$@"
