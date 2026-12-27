#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# gate-self-update.py for what runs under Wine, on a display of its own.
set -euo pipefail
source pipeline/run/private-display.sh
pipeline/run/gate-self-update.py "$@"
