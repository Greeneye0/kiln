#!/usr/bin/env bash
# The changelog and the page's text on Nexus, when every file is up. If somebody edited the text meanwhile, it is made anew first.
. pipeline/run/publish-lib.sh
[[ -n $(ours) ]] || { echo "a newer release is out in every channel: the page stays that one's"; exit 0; }
look() { nexus page --look; }
act() { nexus page; }
effect "$@"
