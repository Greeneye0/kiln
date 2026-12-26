#!/usr/bin/env bash
# What an installed launcher checks before it takes an update: the signatures of the direct AppImage and setup, for this version, with the
# public key that is built into the launcher (relay/updater.pub; in a test build the key made for the test).
set -euo pipefail
source pipeline/run/runtime-version.sh
app=$(launcher linux _amd64.AppImage)
setup=$(launcher windows _x64-setup.exe)
build=${app##*/kiln-launcher_} build=${build%_amd64.AppImage}   # a test build 1.0.0-beta.2 is signed for its build id, 1.0.0+beta.2
python3 -I tools/release/lib/release.py verify --pubkey "$PIPE_IN/relay/updater.pub" --version "${build/-beta./+beta.}" "$app" "$setup"
