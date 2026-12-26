#!/usr/bin/env bash
# kiln.world's host tests, all of them, for a person: KILN_OUT=… native/services/world/tests/run.sh. The checks start each of
# these as a step of its own (pipeline/checks/native.toml). A new test goes into a file of its own or one of the two parts
# (world_host_test.sh, world_ecs_test.sh), not here.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:?set KILN_OUT}"
export PIPE_CORES=${PIPE_CORES:-$(nproc)}
for part in ai_target_codec_test lifetime_hooks_test world_host_test lifetime_test programs_test attachment_test drawn_slots_test \
    placement_find_test template_read_test rider_focus_test relevance_range_test rider_fall_test rider_airborne_test \
    rider_pairs_test rider_departures_test rider_mount_contact_test rider_rock_check_test rider_landing_test rider_realm_test rider_recovery_test \
    rider_recovery_provider_test rider_teleport_test rider_landing_budget_test client_attachment_slots_test rider_view_test \
    rider_seat_test flight_lead_test world_ecs_test; do
    "$here/$part.sh"
done
if [[ -n ${KILN_CLIENT_EXE:-} && -n ${KILN_SERVER_EXE:-} ]]; then
  python3 -I "$here/relevance_range_sigdb_test.py" --client "$KILN_CLIENT_EXE" --server "$KILN_SERVER_EXE"
fi
