#!/usr/bin/env bash
# kiln.creature_control on the host (no game, no Wine): the broker's registry and lease life with address and
# undefined-behaviour sanitizers, and the layout guard against the committed type dumps.
#   [KILN_OUT=<build dir>] native/services/creature_control/tests/run.sh
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=/tmp/kiln-creature-control-tests}"
out=$KILN_OUT/creature-control-tests
mkdir -p "$out"
g++ -std=c++20 -O0 -g0 -Wall -Wextra -I"$here/.." -I"$here/../../../core/abi" -I"$here/../../../third_party" \
    "$here/guard_runtime_test.cpp" "$here/../types_guard.cpp" -o "$out/guard-runtime-test"
"$out/guard-runtime-test" "$here"/../../../../sigdb/types/*/*.json
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/.." -I"$here/../../../core/abi" \
    "$here/broker_test.cpp" "$here/../registry.cpp" "$here/../lease.cpp" "$here/../quarantine.cpp" "$here/../mover.cpp" -o "$out/broker-test"
# kiln.pets' native safety model (dev.32): rows, death and hit policies, pairs, withdrawal, worker reads
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/.." -I"$here/../../../core/abi" \
    "$here/pets_test.cpp" "$here/../pets_safety.cpp" -o "$out/pets-test"
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/.." -I"$here/../../../core/abi" "$here/ground_test.cpp" -o "$out/ground-test"
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/.." -I"$here/../../../third_party" "$here/flight_test.cpp" -o "$out/flight-test"
# a flight's own collision body and its last contact, over the core's real dispatcher
core=$here/../../../core
g++ -std=c++20 -O1 -Wall -Wextra -Wno-unused-function -pthread -I"$core/abi" -I"$core/src" -I"$core/../third_party" \
    -c "$core/src/services/game_functions_core.cpp" -o "$out/game_functions_core.o"
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/.." -I"$core/abi" -I"$core/src" -I"$core/../third_party" \
    "$here/flight_contact_test.cpp" "$here/../flight_contact.cpp" "$here/../flight_attitude.cpp" \
    "$out/game_functions_core.o" -o "$out/flight-contact-test"
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/.." -I"$here/../../../core/abi" -I"$here/../../../third_party" \
    "$here/flight_runtime_test.cpp" "$here/../flight.cpp" "$here/../flight_attitude.cpp" "$here/../flight_contact.cpp" \
    "$here/../registry.cpp" "$here/../lease.cpp" \
    "$here/../program.cpp" "$here/../ground.cpp" "$here/../ground_jump.cpp" "$here/../ground_pivot.cpp" \
    "$here/../quarantine.cpp" "$here/../mover.cpp" -o "$out/flight-runtime-test"
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/.." -I"$here/../../../core/abi" "$here/ground_pivot_test.cpp" "$here/../ground_pivot.cpp" -o "$out/ground-pivot-test"
"$out/flight-test"
"$out/flight-contact-test"
"$out/flight-runtime-test"
"$out/ground-test"
"$out/ground-pivot-test"
"$out/pets-test"
"$out/broker-test"
python3 "$here/guard_dump_test.py"
python3 -I "$here/flight_contact_sigdb_test.py"
