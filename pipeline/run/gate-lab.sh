#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# The labs of the release gate (labs/README.md):
#   gate-lab.sh ready        the machine gets what it does not have: the game's server, Wine and a prefix
#   gate-lab.sh mods         the lab mods of all gates, built
#   gate-lab.sh run DIR      one lab, on this release's Kiln. The last released Kiln says whose fault a red is
set -euo pipefail
export PYTHONDONTWRITEBYTECODE=1
lab() {   # what the lab runner's exit code means, for the engine: a machine that cannot, or a mod that does not compile, is no red Kiln
  local rc=0
  python3 tools/pipe/pipe lab "$@" || rc=$?
  case $rc in
    3) printf '{"verdict": "INFRA", "message": "pipe lab %s: this machine could not do it, see the log"}' "$1" >"$PIPE_REPORT" ;;
    4) printf '{"verdict": "BROKEN", "message": "pipe lab %s: a scenario or a lab mod is wrong, see the log"}' "$1" >"$PIPE_REPORT" ;;
  esac
  return $rc
}
last_source=("$PIPE_DEP"/fetch-last-source/kiln-*-src.tar.gz)   # which game builds the last release knows, and lab mods for one of another version line
case ${1:-} in
  ready) lab ready --last-source "${last_source[0]}" ;;
  mods)
    source pipeline/run/dotnet-env.sh
    python3 pipeline/run/unpack.py nuget "$TMPDIR/feed" "$PIPE_DEP/fetch-check-nuget/nuget.tar"
    gates=(labs/gate-*/)
    gates=("${gates[@]#labs/}")
    lab check --compile --last-source "${last_source[0]}" "${gates[@]%/}" ;;
  run)
    exec python3 tools/pipe/pipe lab run "$(basename "$2")" --runtime "$PIPE_DEP/gate-kiln/server" --tools "$PIPE_DEP/gate-labbot/tools" \
      --last "$PIPE_DEP/gate-kiln-last/server" --last-tools "$PIPE_DEP/gate-labbot-last/tools" \
      --last-source "${last_source[0]}" --also "own-mods=$PIPE_DEP/gate-own-mods/own-mods" ;;
  *) echo "gate-lab.sh ready | mods | run DIR" >&2; exit 2 ;;
esac
