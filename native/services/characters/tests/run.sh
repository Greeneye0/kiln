#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:?set KILN_OUT}/server-characters-host
mkdir -p "$out"
# The transport must know the result format of every qualified server even on hosts without archived binaries.
python3 -I "$here/server_characters_sigdb_test.py"
# The character editor's body anchors (colours, scale, retarget selection) on every measured client and server; a build
# whose exe is not on this host is skipped.
python3 -I "$here/character_body_sigdb_test.py"
# The character creator, barber and barber change anchors (every measured build present on the host; offline records always).
python3 -I "$here/character_editor_sigdb_test.py"
# The character editor native UI & draft preview anchors (char-2-creator; offline always, archived clients when present).
python3 -I "$here/character_editor_ui_sigdb_test.py"
flags=(-std=c++20 -O1 -g -pthread -Wall -Wextra -Werror -fsanitize=address,undefined -fno-sanitize-recover=all)
# The local character a game client plays (local_character_core.h), on a fake memory.
g++ "${flags[@]}" "$here/local_character_test.cpp" -o "$out/local_character"
"$out/local_character"
# The players a game client knows of (client_players_core.h) on a fake memory, and its anchors on the client exes.
g++ "${flags[@]}" "$here/client_players_test.cpp" -o "$out/client_players"
"$out/client_players"
python3 -I "$here/characters_client_sigdb_test.py"
# When both reads begin: nothing of the game is followed before their first user (the built files, on a fake core and Gate).
g++ "${flags[@]}" -isystem "$here/../../../core/tests/stubs" -I"$here/.." -I"$here/../../../core/abi" "$here/client_reads_start_test.cpp" -o "$out/client_reads_start"
"$out/client_reads_start"
g++ "${flags[@]}" -isystem "$here/../../../core/tests/stubs" -I"$here/.." -I"$here/../../../core/abi" "$here/ranged_test.cpp" -o "$out/ranged"
"$out/ranged"
python3 -I "$here/ranged_sigdb_test.py"
g++ "${flags[@]}" -I"$here/../../../core/abi" "$here/server_transport_test.cpp" "$here/../server_transport.cpp" -o "$out/transport"
# kiln::RawHook intentionally retains each continuation until process exit (kiln_hook.hpp).
ASAN_OPTIONS=detect_leaks=0 "$out/transport"
# Mods' presets as tiles of the creator's first tab: no number of a mod's in the page or in what it sends.
g++ "${flags[@]}" -I"$here/../../../core/abi" "$here/preset_tiles_test.cpp" -o "$out/preset_tiles"
"$out/preset_tiles"
g++ "${flags[@]}" -isystem "$here/../../../third_party" "$here/tile_picture_test.cpp" "$here/../tile_picture.cpp" -o "$out/tile_picture"
"$out/tile_picture"
# Character editor C11 ABI & host core tests (ASan/UBSan + TSan).
gcc -std=c11 -Wall -Wextra -Werror -I"$here/../../../core/abi" "$here/character_editor_abi_test.c" -o "$out/char_editor_abi"
"$out/char_editor_abi"
g++ "${flags[@]}" -isystem "$here/../../../core/tests/stubs" -isystem "$here/../../../third_party" -I"$here/../../../core/abi" "$here/character_editor_open_test.cpp" "$here/../character_editor_core.cpp" "$here/../tile_picture.cpp" -o "$out/char_editor_open"
"$out/char_editor_open"
"$out/char_editor_open" shutdown
g++ "${flags[@]}" -I"$here/../../../core/abi" "$here/character_editor_core_test.cpp" "$here/../character_editor_core.cpp" -o "$out/char_editor_core"
ASAN_OPTIONS=detect_leaks=0 "$out/char_editor_core"
g++ -std=c++20 -O1 -g -pthread -Wall -Wextra -Werror -fsanitize=thread -fno-sanitize-recover=all -I"$here/../../../core/abi" "$here/character_editor_core_test.cpp" "$here/../character_editor_core.cpp" -o "$out/char_editor_core_tsan"
"$out/char_editor_core_tsan"
