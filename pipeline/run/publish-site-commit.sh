#!/usr/bin/env bash
# The site's commits, private and public, made in the local clones: release data, roadmap, notes, the skill. Nothing is pushed. The
# public one is made file by file from the list public.files, never from the private site's history. With site.folder the site is that folder of
# its repository: public.files count from there, site.files and the commands of site.update from the repository's root.
. pipeline/run/publish-lib.sh
need site.repo site.remote site.main site.update site.files public.repo public.remote public.main public.files author
look() {
  [[ -s $PIPE_OUT/site.json ]] || not_yet "not made in this run"
  [[ -z $BETA ]] || { echo "a beta changes nothing on the site"; return; }
  git -C "$P_site_repo" cat-file -e "$(rel get "$PIPE_OUT/site.json" private)^{commit}" || not_yet "the commit is not in the clone"
}
act() {
  local s=$TMPDIR/site command bad tree new patterns name mail own folder=${P_site_folder:-}
  if [[ -n $BETA ]]; then
    printf '{"private": "%s", "public": "%s"}' "$SITE0" "$PUB0" >"$PIPE_OUT/site.json"
    return
  fi
  bring "$P_site_repo" "$P_site_remote" "$P_site_main" "$SITE0"
  bring "$P_public_repo" "$P_public_remote" "$P_public_main" "$PUB0"
  git clone -q --shared --no-checkout "$P_site_repo" "$s"
  git -C "$s" checkout -q --detach "$SITE0"
  # the Kiln the pages are made from is the closing commit: its roadmap says "released"
  mkdir "$TMPDIR/kiln"
  git -C "$P_kiln_repo" archive "$(closing commit)" tools agent docs | tar -x -C "$TMPDIR/kiln"
  python3 -I "$TMPDIR/kiln/tools/release/roadmap.py" site "$s${folder:+/$folder}"
  export SITE=$s KILN=$TMPDIR/kiln NOTES=$PIPE_IN/receipt/notes.md RELEASE=$PIPE_IN/release VERSION=$V DAY
  for command in "${P_site_update[@]}"; do
    echo "-- $command"
    (cd "$s" && bash -euo pipefail -c "$command") || refuse "a command of site.update failed: ${command:0:80}"
  done
  git -C "$s" add -A
  patterns=$(IFS='|'; echo "${P_site_files[*]}")
  bad=$(git -C "$s" diff --cached --name-only "$SITE0" | grep -vE "$patterns" || true)
  [[ -z $bad ]] || refuse "the release changed files of the site that are not in site.files: $(head -3 <<<"$bad" | paste -sd' ')"
  tree=$(git -C "$s" write-tree) new=$SITE0
  if [[ $tree != "$(git -C "$s" rev-parse "$SITE0^{tree}")" ]]; then
    name=${P_author% <*} mail=${P_author##*<}
    new=$(GIT_AUTHOR_NAME=$name GIT_AUTHOR_EMAIL=${mail%>} GIT_AUTHOR_DATE=$MADE GIT_COMMITTER_NAME=$name GIT_COMMITTER_EMAIL=${mail%>} GIT_COMMITTER_DATE=$MADE \
      git -C "$s" commit-tree "$tree" -p "$SITE0" -m "Kiln $V: release data, roadmap, release notes, the agent skill")
    git -C "$P_site_repo" fetch -q "$s" "+$new:refs/pipe/release/$V"
  fi
  python3 -I tools/release/lib/publish_git.py public "$P_site_repo" "$new${folder:+:$folder}" "$P_public_repo" "$PUB0" "$V" "$MADE" "$P_author" "$PIPE_OUT/site.json" "${P_public_files[@]}"
  # the release goes on top of what the remote has; whoever has more in this clone should not learn from the live site that it is missing
  own=$(git -C "$P_site_repo" log --format=%s "$SITE0..refs/heads/$P_site_main" 2>/dev/null) || own=
  [[ -z $own ]] || rel report PASS "left out: what the site's clone has on $P_site_main and $P_site_remote does not: $(wc -l <<<"$own") commit(s), the newest \"$(head -1 <<<"$own")\""
}
effect "$@"
