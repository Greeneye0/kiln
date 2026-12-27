#!/usr/bin/env bash
# The NuGet feed in sdk/feed: its addresses, and each package's versions and files are the nupkgs in sdk/.
set -euo pipefail
source pipeline/run/runtime-version.sh
sdk_release
source pipeline/run/release-time.sh # the packages' "published"
python3 -I tools/release/lib/feed.py check "$PIPE_IN/release/sdk/feed" --nupkgs "$PIPE_IN/release/sdk" \
  --base-url "https://frostdev.io/kiln/downloads/$name/sdk/feed/"
