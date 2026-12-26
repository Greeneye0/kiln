#!/usr/bin/env bash
# Host tests of kiln-emf's EmfApi v10 wheel, v18 attributes, v22-v26 logic, v28-v49 answers, v28 on_player, v29 item names, v31 on_hit, v32 buffs, v33 markers, v35 player_view and v39/v40 orders (src/v26_model.*, api_*.cpp
# against fake Kiln services): no game, no Wine.
# This starts all of them, for a person: native/plugins/emf/tests/run.sh. The checks start each of these parts as a step of
# its own (pipeline/checks/native.toml). A new test goes into one of the parts, not here.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=$here/../../../build}"
export KILN_OUT
export PIPE_CORES=${PIPE_CORES:-$(nproc)}
for part in diff_attr_test program_component_test mod_switch_settings_test settings_schema_test \
    host_model_test host_services_test conformance_test conformance_more_test timing_test; do
    bash "$here/$part.sh"
done
