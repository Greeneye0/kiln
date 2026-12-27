#!/usr/bin/env bash
# What players get now, kept for `pipe undo`: the manifests on both hosts, the status feed, the links, the live site, the image tags.
. pipeline/run/publish-lib.sh
need host.name host.root host.web kiln.github site.live
look() {
  [[ -d $STATE/before ]] || not_yet "not written down yet"
  echo "written down: $(cat "$STATE/before/names")"
}
act() {
  local d=$STATE/before.new ch f
  rm -rf -- "$d"; mkdir -p "$d"
  for ch in "${CHANNELS[@]}"; do
    channel "$ch" >"$d/web-$ch.json"
    if [[ -s $d/web-$ch.json ]]; then
      local previous
      previous=$(rel get "$d/web-$ch.json" version)
      web_or_none "downloads/${previous/+/-}/receipt.json" >"$TMPDIR/previous"
      # Releases before pipe have no receipt. Keep the sizes beside the old manifest even if that folder disappears.
      if [[ -s $TMPDIR/previous ]]; then rel runtimes "$TMPDIR/previous" "$previous" >"$d/web-$ch.json.runtimes"; fi
    else
      rm "$d/web-$ch.json"
    fi
  done
  gh_ save "$P_kiln_github" "$d" "${CHANNELS[@]}"
  ! grep -sqF "\"version\": \"$SIGNED_AS\"" "$d"/*.json || refuse "a channel names $V already, and what it named before is not written down: publish this version by hand to its end"
  f=$(q "$P_host_root/status/feed.json")
  remote "if test -f $f; then cat $f; fi" >"$d/feed"
  remote "readlink $(q "$P_host_root/api"); true" >"$d/api"
  remote "readlink $(q "$P_host_root/mcp/current.zip"); true" >"$d/mcp"
  remote "$P_site_live" >"$d/site"
  registry save "$d/image" "${IMAGE_TAGS[@]}"
  for f in "$d"/*.json; do [[ ! -e $f ]] || rel get "$f" version; done | sort -u | paste -sd' ' >"$d/names"
  # undo gives this back: it is only worth something while its files are there
  for f in "$d"/web-*.json; do [[ ! -e $f ]] || lacking "$f" "$f.runtimes"; done | sort -u >"$d/gone"
  [[ ! -s $d/gone ]] || { echo "UNDO COULD NOT BRING BACK THE BUILD FROM BEFORE, its files are not there any more:"; cat "$d/gone"; }
  mv -T "$d" "$STATE/before"
}
prepare "$@"
