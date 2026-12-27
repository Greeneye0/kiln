#!/usr/bin/env bash
# The release on GitHub is a draft again. Its tag stays: GitHub keeps it, and it names the same commit.
. pipeline/run/publish-lib.sh
need kiln.github
look() { gh_ undraft "$P_kiln_github" "v$V" --look; }
act() { gh_ undraft "$P_kiln_github" "v$V"; }
effect "$@"
