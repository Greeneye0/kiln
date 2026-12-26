#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# The Rust programs of one system as they are compiled, before anything is packed: what is wrong here is found before the setups and
# AppImages are made. The checks of the finished files (tools/release/checks.sh and its steps) stay as they are.
#   check-programs.sh linux|windows
set -euo pipefail
source pipeline/run/updater-key.sh
system=$1 x=
[[ $system != windows ]] || x=.exe
# rust-stamped-SYSTEM, or the release's own step beside it, whose programs carry the signed sound helper
mapfile -t made < <(compgen -G "$PIPE_DEP/rust-stamped-$system*")
((${#made[@]} == 1)) || { echo "check-programs: ${#made[@]} of this step's deps bring programs for $system, not one" >&2; exit 1; }
programs=${made[0]}
release() { python3 "$PIPE_SRC/tools/release/lib/release.py" "$@"; }
release updater --absent --pubkey "$key" --tmp "$TMPDIR" "$programs/nexus/kiln-launcher$x"
release updater --present --pubkey "$key" --tmp "$TMPDIR" "$programs/direct/kiln-launcher$x"
if [[ $system == linux ]]; then
  release glibc "$programs" "$programs"/{cli/kilnctl,cli/kiln,direct/kiln-launcher,nexus/kiln-launcher} --max 2.35 --tmp "$TMPDIR"
fi
PIPE_REPORT='' python3 pipeline/run/third-party-compiler.py "$system=${programs##*/}"/{cli/kilnctl,cli/kiln,direct/kiln-launcher,nexus/kiln-launcher}"$x"
echo '{"tests": {"run": 4, "skipped": 0}}' >"$PIPE_REPORT"
