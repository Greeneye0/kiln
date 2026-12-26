#!/usr/bin/env bash
# The status feed's release lines, the API reference and the MCP server's data are the ones from before, where they name this release.
. pipeline/run/publish-lib.sh
need host.name host.root
before=$STATE/before feed=$P_host_root/status/feed.json
fetch() { remote "if test -f $(q "$feed"); then cat $(q "$feed"); fi" >"$1"; }
merge() { # only this release's lines go back: an announcement made since then stays
  python3 -I - "$1" "$before/feed" "$SIGNED_AS" <<'PY'
import json, sys
path, before, version = sys.argv[1:]
text, old = open(path, encoding="utf-8").read(), open(before, encoding="utf-8").read()
if not text:
    sys.exit()
d, old = json.loads(text), (json.loads(old) if old else {}).get("latest") or {}
latest = d.get("latest") or {}
for c in [c for c, e in latest.items() if (e or {}).get("version") == version]:
    if old.get(c):
        latest[c] = old[c]
    else:
        del latest[c]
open(path, "w", encoding="utf-8").write(json.dumps(d, ensure_ascii=False, indent=2) + "\n")
PY
}
links=(api mcp/current.zip) saved=(api mcp) names=("downloads/$V/sdk/api" "kiln-mcp-data-$V.zip")
look() {
  local i at
  fetch "$TMPDIR/feed"
  ! grep -qF "\"version\": \"$SIGNED_AS\"" "$TMPDIR/feed" || not_yet "the feed still shows $V"
  for i in 0 1; do
    at=$(remote "readlink $(q "$P_host_root/${links[i]}"); true")
    [[ $at != "${names[i]}" ]] || not_yet "${links[i]} still names $at"
  done
  echo "neither the feed nor a link names $V"
}
act() {
  local i l was
  fetch "$TMPDIR/feed"
  if [[ -s $TMPDIR/feed ]]; then
    was=$(sha <"$TMPDIR/feed")
    merge "$TMPDIR/feed"
    python3 -I tools/status/feed.py validate "$TMPDIR/feed"
    put_feed "$TMPDIR/feed" "$was"
  fi
  for i in 0 1; do
    l=$(q "$P_host_root/${links[i]}")
    if [[ -s $before/${saved[i]} ]]; then
      remote "test \"\$(readlink $l)\" != $(q "${names[i]}") || { ln -sfn $(q "$(cat "$before/${saved[i]}")") $l.old && mv -T $l.old $l; }"
    else   # it was new with this release
      remote "test \"\$(readlink $l)\" != $(q "${names[i]}") || rm -f $l"
    fi
  done
}
effect "$@"
