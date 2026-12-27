#!/usr/bin/env bash
# The updater's signatures of the direct AppImage and setup: made with the key whose public half the launcher holds, for this version.
set -euo pipefail
source pipeline/run/runtime-version.sh
source pipeline/run/updater-key.sh
if [[ -n ${KILN_TEST_UPDATER:-} ]]; then   # [test_keys] of the data file, which no release that goes out has
  printf '%s\n' "$KILN_TEST_UPDATER" >"$key"
  echo "held against the key that was made for this test"
fi
app=$(launcher linux _amd64.AppImage)
setup=$(launcher windows _x64-setup.exe)
build=${app##*/kiln-launcher_} build=${build%_amd64.AppImage}   # a test build 1.0.0-beta.2 is signed for its build id, 1.0.0+beta.2
python3 tools/release/lib/release.py verify --pubkey "$key" --version "${build/-beta./+beta.}" "$app" "$setup"
