#!/usr/bin/env bash
# The server image: this version's tag names it, and the tag of every channel that offers this release; latest goes with stable, and with
# dev until there is a stable release (release.py, image_tags).
. pipeline/run/publish-lib.sh
follows=dev; [[ " ${CHANNELS[*]} " != *" stable "* ]] || follows=stable
mine=$(ours) tags=("$V")
for t in "${IMAGE_TAGS[@]}"; do
  ch=$t; [[ $t != latest ]] || ch=$follows
  ! grep -qx "$ch" <<<"$mine" || tags+=("$t")
done
look() { registry look "$PIPE_IN/image/image.tar" "${tags[@]}"; }
act() { registry push "$PIPE_IN/image/image.tar" "${tags[@]}"; }
effect "$@"
