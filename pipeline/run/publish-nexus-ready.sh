#!/usr/bin/env bash
# For Nexus: the page's text as it is now, the new one made from it, the changelog, and the archives, all kept until "go".
. pipeline/run/publish-lib.sh
look() { nexus ready --look; }
act() { nexus ready; }
prepare "$@"
