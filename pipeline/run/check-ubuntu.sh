#!/usr/bin/env bash
# The Linux files start on a clean Ubuntu 22.04: kilnctl and kiln on the bare image; the AppImage with a minimal desktop, its --selftest
# and its window. The images are kept ones; a machine that has none makes them (tools/release/linux-build/start-image.sh).
# usage: check-ubuntu.sh direct | nexus
# Its outputs are the logs and the picture, also when it is red.
set -euo pipefail
source pipeline/run/release-version.sh
code=0
tools/release/linux-build/start-test.sh "$PIPE_IN/release" --distro ubuntu22 --distribution "$1" --kiln-version "$version" --out "$PIPE_OUT" --wait 5 --kept || code=$?
if ((code == 3)); then
  echo '{"verdict": "INFRA", "message": "the Ubuntu 22.04 images are not on this machine and could not be made: the log says why"}' >"$PIPE_REPORT"
elif ((code)) && [[ -s $PIPE_OUT/launcher.log ]]; then
  echo "--- the launcher's own log"
  tail -40 "$PIPE_OUT/launcher.log"
fi
exit "$code"
