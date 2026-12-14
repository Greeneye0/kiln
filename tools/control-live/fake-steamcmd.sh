#!/bin/sh
# SPDX-License-Identifier: MIT
# tools/control-live: the container run's STEAMCMD_PATH. An update asks it for the game's public build: it answers
# none, so the update skips the game ("offline_skip"), and, as an update that brings a new kilnctl does, it puts a new
# copy of the staged kilnctl in place (a new file), so the manager restarts the control port's daemon at the end.
k=/data/state/kiln/bin/kilnctl
cp -p "$k" "$k.new" && mv -f "$k.new" "$k"
echo "control-live fake steamcmd: no app info" >&2
exit 0
