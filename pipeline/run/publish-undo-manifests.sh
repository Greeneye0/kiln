#!/usr/bin/env bash
# The manifests from before come back: first the web server's, then GitHub's. From then on no launcher is offered this release.
# Only a channel that names this release goes back: another one that came out since then stays.
. pipeline/run/publish-lib.sh
need host.name host.root host.web kiln.github
before=$STATE/before
[[ -d $before ]] || refuse "what was out before this release is not written down ($V was not prepared by pipe)"
names_it() { [[ -s $1 && $(rel get "$1" version) == "$SIGNED_AS" ]]; }
look() {
  local ch
  for ch in "${CHANNELS[@]}"; do
    web_or_none "updates/$ch/latest.json" >"$TMPDIR/$ch.json"
    ! names_it "$TMPDIR/$ch.json" || not_yet "updates/$ch/latest.json still names $V"
  done
  gh_ back "$P_kiln_github" "v$V" "$BUILD" "$before" "${CHANNELS[@]}" --look
  [[ -e $STATE/undo-lacks ]] || not_yet "nobody looked yet whether the files of the build from before are there"
}
act() {
  local ch f
  rm -f "$STATE/undo-lacks"
  exec 9>"$SHARED/manifests.lock"
  flock -w 60 9 || no_answer "pipe go still works on the manifests"
  for ch in "${CHANNELS[@]}"; do
    channel "$ch" >"$TMPDIR/$ch.json"
    names_it "$TMPDIR/$ch.json" || { echo "updates/$ch/latest.json does not name $V: it stays"; continue; }
    f=$(q "$P_host_root/updates/$ch")
    if [[ -e $before/web-$ch.json ]]; then
      remote "cat >$f/.latest.json.old && chmod 644 $f/.latest.json.old && mv -f $f/.latest.json.old $f/latest.json" <"$before/web-$ch.json"
      echo "$(date +%T) updates/$ch/latest.json is the one from before"
    else   # the channel was new with this release
      remote "rm -f $f/latest.json"
      echo "$(date +%T) updates/$ch/latest.json is gone, as before"
    fi
  done
  gh_ back "$P_kiln_github" "v$V" "$BUILD" "$before" "${CHANNELS[@]}"
  # what players are offered now must be there; `pipe undo` prints this file at its end
  for f in "$before"/web-*.json; do [[ ! -e $f ]] || lacking "$f" "$f.runtimes"; done | sort -u >"$TMPDIR/lacks"
  cp "$TMPDIR/lacks" "$STATE/undo-lacks.new"; mv "$STATE/undo-lacks.new" "$STATE/undo-lacks"
}
effect "$@"
