#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# host tests of kiln.net's portable parts (no game, no Wine): the pairing of the game's session message calls
# (session_io.cpp: every read freed, every allocation committed or aborted) and the outbound gate and retry queue
# (outbound.cpp: nothing sent once the game's shutdown begins; bounded retries) and Kiln's hold on channel 12 at the game's
# machine loop (machine_loop_test.cpp: a frame queued after Kiln's drain never reaches the game's free) and the watch over
# the game's network session (health_test.cpp: the packet pool, the game's trouble lines, the stall watchdog, the receive
# budget, the tick-stats "net" section) and the guard's bookkeeping on a Kiln client's create path (create_guard_test.cpp:
# the creates of this connection Kiln or the game dropped, so their children are dropped too; both reader shapes), under
# ASan/UBSan and then TSan; entity holds' tables and parent walk (holds_test.cpp: kiln.net.holds, holds.h); and when the
# client counts the server connection as gone (client_watch_test.cpp: client_watch.h, a held game thread is no silence, KR-36MA)
# and the order it tells its subscribers of that connection in (client_queue_test.cpp: client_queue.h, the last frames before a
# close are delivered, before its DOWN; none after a later UP), and the store for received messages (receive_store_test.cpp:
# the size rule, the lines and the watch over the receive step; receive_store_hook_test.cpp: the hook around the session's create).
#   native/services/net/tests/test-net-host.sh
# Build output: $KILN_OUT/net-host-tests (KILN_OUT default native/build).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../../build}/net-host-tests
mkdir -p "$out"
cxx=${CXX:-$(command -v clang++ || command -v g++ || echo clang++)}  # clang++ here, g++ in the runner's WSL
flags=(-std=c++20 -O1 -g -Wall -Wextra -Werror -pthread -fno-sanitize-recover=all)
"$cxx" "${flags[@]}" -fsanitize=address,undefined "$here/session_io_test.cpp" "$here/../session_io.cpp" -o "$out/session_io_test"
"$out/session_io_test"
"$cxx" "${flags[@]}" -fsanitize=address,undefined "$here/machine_loop_test.cpp" "$here/../session_io.cpp" -o "$out/machine_loop_test-asan"
timeout 600 "$out/machine_loop_test-asan"
"$cxx" "${flags[@]}" -fsanitize=thread "$here/machine_loop_test.cpp" "$here/../session_io.cpp" -o "$out/machine_loop_test-tsan"
timeout 600 "$out/machine_loop_test-tsan"
"$cxx" "${flags[@]}" -fsanitize=address,undefined "$here/outbound_test.cpp" "$here/../outbound.cpp" -o "$out/outbound_test-asan"
timeout 600 "$out/outbound_test-asan"
"$cxx" "${flags[@]}" -fsanitize=thread "$here/outbound_test.cpp" "$here/../outbound.cpp" -o "$out/outbound_test-tsan"
timeout 600 "$out/outbound_test-tsan"
"$cxx" "${flags[@]}" -fsanitize=address,undefined "$here/health_test.cpp" "$here/../health.cpp" -o "$out/health_test-asan"
timeout 600 "$out/health_test-asan"
"$cxx" "${flags[@]}" -fsanitize=thread "$here/health_test.cpp" "$here/../health.cpp" -o "$out/health_test-tsan"
timeout 600 "$out/health_test-tsan"
"$cxx" "${flags[@]}" -fsanitize=address,undefined "$here/create_guard_test.cpp" "$here/../create_guard.cpp" -o "$out/create_guard_test-asan"
timeout 600 "$out/create_guard_test-asan"
"$cxx" "${flags[@]}" -fsanitize=thread "$here/create_guard_test.cpp" "$here/../create_guard.cpp" -o "$out/create_guard_test-tsan"
timeout 600 "$out/create_guard_test-tsan"
"$cxx" "${flags[@]}" -fsanitize=address,undefined "$here/client_watch_test.cpp" -o "$out/client_watch_test-asan"
timeout 600 "$out/client_watch_test-asan"
"$cxx" "${flags[@]}" -fsanitize=thread "$here/client_watch_test.cpp" -o "$out/client_watch_test-tsan"
timeout 600 "$out/client_watch_test-tsan"
"$cxx" "${flags[@]}" -fsanitize=address,undefined "$here/client_queue_test.cpp" -o "$out/client_queue_test"
"$out/client_queue_test"
"$cxx" "${flags[@]}" -fsanitize=address,undefined "$here/holds_test.cpp" -o "$out/holds_test-asan"
timeout 600 "$out/holds_test-asan"
"$cxx" "${flags[@]}" -fsanitize=thread "$here/holds_test.cpp" -o "$out/holds_test-tsan"
timeout 600 "$out/holds_test-tsan"
"$cxx" "${flags[@]}" -fsanitize=address,undefined "$here/receive_store_test.cpp" -o "$out/receive_store_test-asan"
timeout 600 "$out/receive_store_test-asan"
"$cxx" "${flags[@]}" -fsanitize=address,undefined -I"$here/../../../core/abi" "$here/receive_store_hook_test.cpp" "$here/../receive_store_hook.cpp" \
    -o "$out/receive_store_hook_test-asan"
timeout 600 "$out/receive_store_hook_test-asan"
