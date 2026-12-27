#!/usr/bin/env bash
# One file on the Nexus page gets exactly one new version: publish-nexus-file.sh KIND
. pipeline/run/publish-lib.sh
kind=$1; shift; self=("$0" "$kind")
[[ -n $(ours) ]] || { echo "a newer release is out in every channel: the page stays that one's"; exit 0; }
look() { nexus file "$kind" --look; }
act() { nexus file "$kind"; }
effect "$@"
