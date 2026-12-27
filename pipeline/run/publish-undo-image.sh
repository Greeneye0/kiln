#!/usr/bin/env bash
# The tags that name this release's image name the one from before again. The version's own tag stays, and so does a tag that names another
# image by now. NOT TRIED against the real registry yet: putting an older manifest back under a tag.
. pipeline/run/publish-lib.sh
look() { registry back "$STATE/before/image" "$V" --look; }
act() { registry back "$STATE/before/image" "$V"; }
effect "$@"
