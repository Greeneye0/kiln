#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# The cook tools' sound helper for Linux and for Windows (tools/soundcook/native). kiln-manage carries it inside
# (KILN_COOK_HELPERS), so it comes before every Rust program that cooks.
. pipeline/run/runtime-env.sh
bash "$src/tools/soundcook/native/build.sh"
# The linker writes the clock into the file, or a hash in its place if it is told /Brepro. CMake takes the linker beside the compiler and
# not steady_links' own, so CMake gets the flag. Without it every build made another helper, and so another kiln and launcher.
began=$(date +%s)
LDFLAGS=/Brepro bash "$src/tools/soundcook/native/build.sh" --windows
python3 - "$KILN_OUT/soundcook/win/bin/kiln-soundcook.exe" "$began" <<'PY'
import struct, sys, time
with open(sys.argv[1], "rb") as f:
    head = f.read(4096)
at = struct.unpack_from("<I", head, struct.unpack_from("<I", head, 60)[0] + 8)[0]
if int(sys.argv[2]) <= at <= time.time():
    sys.exit("cook-helper: the Windows helper holds the time of this build, so the next build would make another file")
PY
mkdir "$PIPE_OUT/cook-helpers"
cp "$KILN_OUT/soundcook/bin/kiln-soundcook" "$KILN_OUT/soundcook/win/bin/kiln-soundcook.exe" "$PIPE_OUT/cook-helpers/"
