#!/usr/bin/env bash
# The release's commit on GitHub, on its own branch: a draft needs a commit that is there. main moves only after "go".
. pipeline/run/publish-lib.sh
need kiln.repo kiln.remote kiln.branch
look() {
  local have
  have=$(tip "$P_kiln_repo" "$P_kiln_remote" "$P_kiln_branch")
  [[ $have == "$TOP" ]] || not_yet "$P_kiln_branch names ${have:-nothing}, not ${TOP:0:12}"
  echo "$P_kiln_branch is ${TOP:0:12}"
}
act() { push_forward "$P_kiln_repo" "$P_kiln_remote" "$P_kiln_branch" "$TOP"; }
prepare "$@"
