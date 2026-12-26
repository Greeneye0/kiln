#!/usr/bin/env bash
# The two programs of kiln-emf that hold real time against a limit, and so run alone on a machine (native-timing): a write
# returns within 150 ms while the disk takes 300, and one entity scan against the other.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=$here/../../../build}"
out=$KILN_OUT/emf-host-test
mkdir -p "$out"
# kiln-emf's disk thread and the slow-Pre line (0.2.0-dev.29.17); argv[1]: the sources the no-disk-on-tick check reads
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread -I"$here/../src" \
    "$here/io_worker_test.cpp" -o "$out/io_worker_test"
"$out/io_worker_test" "$here/../src"
# the benchmark at -O2 without sanitizers
g++ -std=c++20 -O2 -Wall -Wextra -I"$here/../src" "$here/entity_scan_test.cpp" -o "$out/entity_scan_bench"
"$out/entity_scan_bench" bench
"$out/entity_scan_bench" bench fresh
