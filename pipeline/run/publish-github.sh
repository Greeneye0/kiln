#!/usr/bin/env bash
# The draft becomes a release: exactly one, and its tag names the commit the files were built from. Always as a pre-release: the stable
# channel is whatever GitHub calls the latest release, and that word comes with the manifests, after the last look at the hold.
. pipeline/run/publish-lib.sh
need kiln.github
look() { gh_ publish "$P_kiln_github" "v$V" "$BUILD" --look; }
act() { gh_ publish "$P_kiln_github" "v$V" "$BUILD"; }
effect "$@"
