#!/usr/bin/env bash
# A report made by kiln-manage goes through the relay's own check of it (relay/zipcheck.mjs of the input folder `report-relay`).
set -euo pipefail
export KILNBOT_DIR=$PIPE_IN/report-relay
pipeline/run/cargo.sh cargo test --locked -p kiln-manage --features zip --lib a_real_report_passes_the_relays_zip_check -- --nocapture 2>&1 | tee "$TMPDIR/said"
grep -q '^relay zipcheck: ok' "$TMPDIR/said" || { echo "relay-reports: the test did not run the relay's check" >&2; exit 1; }
