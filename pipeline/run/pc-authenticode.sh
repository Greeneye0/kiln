#!/usr/bin/env bash
# The Authenticode signature of one Windows program, as it arrived on this PC.
# usage: pc-authenticode.sh FILE
set -euo pipefail
tools/release/authenticode.sh verify "$PIPE_IN/release/$1"
