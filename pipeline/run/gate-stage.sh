#!/usr/bin/env bash
# The real `kilnctl bundle create` takes stage.sh's stages: every file in exactly one component (tools/release/test_stage_bundle.py). It needs
# only kilnctl, so a stage that would be refused is known long before the runtime is built.
set -euo pipefail
code=0
KILNCTL=$PIPE_DEP/rust-stamped-linux/cli/kilnctl python3 -I tools/release/test_stage_bundle.py >"$TMPDIR/log" 2>&1 || code=$?
cat "$TMPDIR/log"
((code == 0)) || { echo "kilnctl bundle create would refuse the stage"; exit 1; }
! grep -q 'KILNCTL is not set' "$TMPDIR/log" || { echo "the test left kilnctl bundle create out although it was given a kilnctl"; exit 1; }
