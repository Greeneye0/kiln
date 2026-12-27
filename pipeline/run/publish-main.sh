#!/usr/bin/env bash
# Kiln's main gets the release and its closing commit. Never forced: if main moved since "go", it gets a merge of the two.
. pipeline/run/publish-lib.sh
need kiln.repo kiln.remote kiln.main author
commit=$(closing commit)
look() {
  local main
  main=$(tip "$P_kiln_repo" "$P_kiln_remote" "$P_kiln_main")
  bring "$P_kiln_repo" "$P_kiln_remote" "$P_kiln_main" "$main"
  holds "$P_kiln_repo" "$commit" "$main" || not_yet "$P_kiln_main is ${main:0:12} and does not have ${commit:0:12}"
  echo "$P_kiln_main has ${commit:0:12}"
}
act() { onto "$P_kiln_repo" "$P_kiln_remote" "$P_kiln_main" "$commit"; }
effect "$@"
