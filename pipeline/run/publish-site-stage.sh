#!/usr/bin/env bash
# The site with this release on it, built and on the web server, not shown yet.
. pipeline/run/publish-lib.sh
need host.name site.repo site.staged site.build site.stage
rev=$(site private)
look() {
  remote "set -- $rev; $P_site_staged" || not_yet "${rev:0:12} is not staged"
  echo "${rev:0:12} is staged"
}
act() {
  export SITE=$TMPDIR/site DIST=$STATE/site-$rev REV=$rev
  git clone -q --shared --no-checkout "$P_site_repo" "$SITE"
  git -C "$SITE" fetch -q "$P_site_repo" "refs/pipe/release/$V"
  git -C "$SITE" checkout -q --detach "$rev"
  if [[ ! -e $DIST.ok ]]; then
    rm -rf -- "$DIST"; mkdir -p "$DIST"
    (cd "$SITE" && bash -euo pipefail -c "$P_site_build") || refuse "the site's build failed (see the log)"
    touch "$DIST.ok"
  fi
  (cd "$SITE" && bash -euo pipefail -c "$P_site_stage") || refuse "staging the site failed (see the log)"
}
prepare "$@"
