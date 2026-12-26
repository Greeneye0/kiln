#!/usr/bin/env bash
# The self-update in a launcher build: feeds, updater key and plugin, in every file inside it. A Nexus Mods build has none of it, a
# direct build has all of it.
# usage: check-updater.sh absent|present FILE-OF-THE-RELEASE...
#        check-updater.sh absent-installed     what the Nexus setup installed under Wine, and no .sig anywhere in nexus/
set -euo pipefail
source pipeline/run/updater-key.sh
how=$1
shift
cd "$PIPE_IN/release"
case $how in
  absent|present) set -- "--$how" --pubkey "$key" "$@" ;;
  absent-installed) set -- --absent --pubkey "$key" --no-sig nexus "$PIPE_DEP/check-nsis-nexus/kiln-launcher.exe" ;;
  *) echo "check-updater.sh absent|present FILE... | absent-installed"; exit 1 ;;
esac
python3 "$PIPE_SRC/tools/release/lib/release.py" updater --tmp "$TMPDIR" "$@"
