#!/usr/bin/env bash
# The site from before goes live again, unless somebody put another one live since then. The commits that were pushed stay in main.
# NOT TRIED against the real site yet: site.activate for an older commit. The web server keeps only some of the older ones.
. pipeline/run/publish-lib.sh
need host.name site.live site.staged site.activate
back=$(cat "$STATE/before/site")
[[ -e $STATE/site ]] || { echo "this release never put a site live"; exit 0; }
rev=$(cat "$STATE/site")
look() {
  local live
  live=$(remote "$P_site_live")
  [[ $live != "$rev" || $rev == "$back" ]] || not_yet "this release's site is still live"
  echo "${live:0:12} is live"
}
act() {
  remote "set -- $back; $P_site_staged" || refuse "the site from before (${back:0:12}) is not on the web server any more: deploy that commit by hand"
  REV=$back bash -euo pipefail -c "$P_site_activate" || refuse "the site from before did not go live (see the log)"
}
effect "$@"
