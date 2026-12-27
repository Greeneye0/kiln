#!/usr/bin/env bash
# The staged site goes live, and the private site's main follows it. A site that somebody put live since "go" is never replaced: it may have
# work that this one lacks.
. pipeline/run/publish-lib.sh
need host.name site.repo site.remote site.main site.live site.activate author
rev=$(site private)
look() {
  local live main
  main=$(tip "$P_site_repo" "$P_site_remote" "$P_site_main")
  bring "$P_site_repo" "$P_site_remote" "$P_site_main" "$main"
  live=$(remote "$P_site_live")
  [[ $live == "$rev" ]] || holds "$P_site_repo" "$rev" "$live" || not_yet "${live:0:12} is live, not ${rev:0:12}"
  holds "$P_site_repo" "$rev" "$main" || not_yet "the private site's main does not have ${rev:0:12}"
  echo "${live:0:12} is live, with this release"
}
act() {
  local live
  live=$(remote "$P_site_live")
  if [[ $live == "$LIVE0" ]]; then
    printf %s "$rev" >"$STATE/site"   # for undo: the site that this release puts live
    REV=$rev bash -euo pipefail -c "$P_site_activate" || refuse "the site did not go live (see the log)"
    live=$rev
  fi
  onto "$P_site_repo" "$P_site_remote" "$P_site_main" "$rev"
  [[ $live == "$rev" ]] || refuse "somebody put ${live:0:12} live on the site since this release was prepared. The release's pages are in the private site's main now: deploy that by hand, then start the same command again"
}
effect "$@"
