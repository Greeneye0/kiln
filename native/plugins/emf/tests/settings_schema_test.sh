#!/usr/bin/env bash
# The settings schema's "shared" keybinds (no game or Wine).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=$here/../../../build}"
mkdir -p "$KILN_OUT/emf-settings-test"
python3 -I "$here/settings_schema_test.py" "$here/../src" "$here/../../../third_party" "$KILN_OUT/emf-settings-test"
