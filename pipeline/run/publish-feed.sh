#!/usr/bin/env bash
# The status feed that the launcher's Play page shows: this release and its headline in each channel, everything else as it was.
. pipeline/run/publish-lib.sh
need host.name host.root site.pages kiln.github
feed=$P_host_root/status/feed.json
slug=${V#*-}; notes=$P_site_pages/announcements/${slug//./-}
[[ -z $BETA ]] || notes=https://github.com/$P_kiln_github/releases/tag/v$V   # a beta has no page of its own
mine=$(ours)
[[ -n $mine ]] || { echo "a newer release is out in every channel: the feed is that one's"; exit 0; }
fetch() { remote "if test -f $(q "$feed"); then cat $(q "$feed"); fi" >"$1"; }
look() {
  fetch "$TMPDIR/feed"
  python3 -I - "$TMPDIR/feed" "$SIGNED_AS" "$HEADLINE" "$notes" $mine <<'PY' || not_yet "the feed does not show this release"
import json, sys
path, version, headline, notes, *channels = sys.argv[1:]
text = open(path, encoding="utf-8").read()
latest = (json.loads(text) if text else {}).get("latest") or {}
ok = all((latest.get(c) or {}).get(k) == v for c in channels for k, v in (("version", version), ("headline", headline), ("notesUrl", notes)))
sys.exit(0 if ok else 1)
PY
  echo "the feed shows $V in" $mine
}
act() {
  local ch at summary was
  fetch "$TMPDIR/feed"; was=$(sha <"$TMPDIR/feed")
  cp "$TMPDIR/feed" "$TMPDIR/new"
  for ch in $mine; do
    at=$(rel get "$(manifest "$ch")" pub_date)
    summary=${SUMMARY:-$(rel get "$(manifest "$ch")" notes | head -1 | cut -c1-200)}
    python3 -I tools/status/feed.py set-release "$TMPDIR/new" --channel="$ch" --version="$SIGNED_AS" --published-at="$at" --notes-url="$notes" --headline="$HEADLINE" \
      ${summary:+--summary="$summary"} || refuse "feed.py did not take the release (see the log)"
  done
  python3 -I tools/status/feed.py validate "$TMPDIR/new" || refuse "the new feed is not valid (see the log)"
  put_feed "$TMPDIR/new" "$was"
}
effect "$@"
