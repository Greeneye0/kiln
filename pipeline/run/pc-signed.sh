#!/usr/bin/env bash
# Every program with a signature, in the folder and in its zips, is one that this PC's relay signed in this very run, byte for byte; so is every
# file with an updater signature; and no setup is without one.
set -euo pipefail
python3 -I tools/release/lib/sign_relay.py audit "$PIPE_IN/release" "$PIPE_IN/relay/signed.jsonl"
