#!/usr/bin/env bash
# Every service that publishing talks to is asked once, and nothing is changed anywhere. All questions are asked, also after a wrong answer.
# What cannot be tried without doing it: a release that becomes a draft again, the "latest" release going back, an older image under a tag,
# an older site going live, a POST to Nexus. The scripts that do these say NOT TRIED until a real release or an undo did them.
. pipeline/run/release-version.sh
version=$name
. pipeline/run/publish-lib.sh
STATE=$TMPDIR/state notes=docs/kiln/release-notes/$V.md bad=() asked=0
ask() { # WHAT COMMAND…: its last lines are the answer
  local what=$1 rc; shift
  asked=$((asked + 1))
  set +e   # not "|| rc=$?": bash would then ignore every error inside
  ( set -e; "$@" ) >"$TMPDIR/answer" 2>&1
  rc=$?
  set -e
  if ((rc)); then bad+=("$what"); echo "NO   $what"; else echo "ok   $what"; fi
  tail -n 25 "$TMPDIR/answer" | cut -c1-300 | sed 's/^/       /'
}
folders() {
  remote "cd $(q "$P_host_root") && for d in downloads updates status mcp; do test -w \$d || { echo \"\$d cannot be written\"; exit 1; }; done; readlink api; readlink mcp/current.zip; df -h . | tail -1"
}
manifests() {
  local ch lacks=""
  for ch in stable dev beta; do
    channel "$ch" >"$TMPDIR/$ch.json"
    [[ -s $TMPDIR/$ch.json ]] || { echo "$ch: nothing is out"; continue; }
    web "updates/$ch/latest.json" | cmp - "$TMPDIR/$ch.json"
    echo "$ch: $(rel get "$TMPDIR/$ch.json" version)"
    lacks+=$(lacking "$TMPDIR/$ch.json")
  done
  [[ -z $lacks ]] || { echo "$lacks"; exit 1; }
}
feed() { web status/feed.json >"$TMPDIR/feed"; python3 -I tools/status/feed.py validate "$TMPDIR/feed"; }
live_site() {
  local live main
  live=$(remote "$P_site_live"); main=$(tip "$P_site_repo" "$P_site_remote" "$P_site_main")
  echo "live is $live, main is $main"
  remote "set -- $live; $P_site_staged" || { echo "site.staged does not know the commit that is live"; exit 1; }
}
branches() {
  local r
  for r in kiln site public; do
    local repo=P_${r}_repo remote=P_${r}_remote main=P_${r}_main at
    at=$(tip "${!repo}" "${!remote}" "${!main}")
    [[ $at ]] || { echo "$r: no branch ${!main}"; exit 1; }
    bring "${!repo}" "${!remote}" "${!main}" "$at"
    git -C "${!repo}" push --dry-run -q "${!remote}" "$at:refs/heads/pipe-ask-$$"   # asks for the right to push; no branch is made
    echo "$r: ${!main} is ${at:0:12}, and this login may push"
  done
}
tidy() { local left; tidy_commands; left=$(remote "$P_host_tidy_left"); echo "host.tidy would move: ${left:-nothing}"; }
health() { curl -fsS --max-time 20 "$P_mcp_health"; }
images() { mkdir -p "$STATE"; registry save "$STATE/image" latest stable dev beta; }
symbols() { # the first release that keeps some makes the folder itself
  local d=$P_symbols_to
  while [[ ! -e $d ]]; do d=$(dirname "$d"); done
  [[ -d $d && -w $d ]] || { echo "$d cannot be written"; exit 1; }
}
need host.name host.root host.web host.tidy_left kiln.repo kiln.remote kiln.main kiln.github site.repo site.remote site.main site.live site.staged public.repo public.remote \
  public.main mcp.health symbols.to registry.image registry.env nexus.api nexus.mod nexus.page nexus.env nexus.state
ask "the web server's folders" folders
ask "the channel manifests, and every file they offer" manifests
ask "the status feed" feed
ask "the site that is live" live_site
ask "the three branches" branches
ask "old releases on the web server" tidy
ask "the hosted MCP server" health
ask "GitHub's releases" gh_ ask "$P_kiln_github" "$V"
ask "the server image's tags" images
ask "the page on Nexus" nexus ask
ask "the folder for the symbols" symbols
((${#bad[@]} == 0)) || refuse "${#bad[@]} of $asked questions got a wrong answer: ${bad[*]}"
echo "$asked questions, every answer as expected; nothing was changed"
