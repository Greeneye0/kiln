#!/usr/bin/env bash
# The closing commits, made with git's own objects in the local clone. "api: ship the API of …": what this release's API added is shipped now
# (api-gate.sh promote). Then the roadmap says "released", the API checks compare with the package of this release, and the next release's labs
# with its programs. Always the same commit for the same receipt, so making it again changes nothing.
# publish-main pushes it after "go".
. pipeline/run/publish-lib.sh
need kiln.repo kiln.remote kiln.main author
look() {
  [[ -s $PIPE_OUT/closing.json ]] || not_yet "not made in this run"
  git -C "$P_kiln_repo" cat-file -e "$(rel get "$PIPE_OUT/closing.json" commit)^{commit}" || not_yet "the commit is not in the clone"
}
act() {
  if [[ -n $BETA ]]; then   # nothing to close: a beta is announced nowhere, and main stays as it is
    git -C "$P_kiln_repo" cat-file -e "$TOP^{commit}" 2>/dev/null || refuse "the local clone of Kiln has no ${TOP:0:12}: fetch it there"
    printf '{"commit": "%s"}' "$TOP" >"$PIPE_OUT/closing.json"
    return
  fi
  bring "$P_kiln_repo" "$P_kiln_remote" "$P_kiln_main" "$MAIN0"
  git -C "$P_kiln_repo" cat-file -e "$TOP^{commit}" 2>/dev/null || refuse "the local clone of Kiln has no ${TOP:0:12}: fetch it there"
  python3 -I tools/release/lib/publish_git.py closing "$P_kiln_repo" "$TOP" "$MAIN0" "$V" "$DAY" "$MADE" "$P_author" "$PIPE_OUT/closing.json" \
    "$PIPE_IN/release"
}
effect "$@"
