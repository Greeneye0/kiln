#!/usr/bin/env bash
# The quest service's host tests, all of them, for a person: native/services/quests/tests/run.sh. The checks start each of
# these as a step of its own (pipeline/checks/native.toml). A new test goes into a part, not here.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
export PIPE_CORES=${PIPE_CORES:-$(nproc)}
for part in packs_test host_test share_test summon_room_test summon_staff_test local_journal_test; do
    "$here/$part.sh"
done
