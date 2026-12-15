#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.staged on the host (no Windows, no game): src/staged.cpp as it is, with ASan+UBSan, every crash point of six
# scenarios run in forked children (native/core/tests/staged_test.cpp). The Win32 file calls: test-staged-wine.sh.
#   native/core/tests/test-staged.sh
# Environment: KILN_OUT (output folder, default native/build), CXX (default clang++).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
src=$here/../src
out=${KILN_OUT:-$here/../../build}/staged-test
mkdir -p "$out"
scratch=$(mktemp -d "${TMPDIR:-/tmp}/kiln-staged-test.XXXXXX")
trap 'chmod -R u+w "$scratch" 2>/dev/null; rm -rf "$scratch"' EXIT
"${CXX:-clang++}" -std=c++20 -O1 -g -Wall -Wextra -Werror -pthread -fsanitize=address,undefined -fno-sanitize-recover=undefined \
  -I"$src" -I"$here/../abi" -I"$here/../../third_party" "$here/staged_test.cpp" "$src/staged.cpp" -o "$out/staged_test"
# Exercise a dynamic DEFLATE block, extra entries, a ZIP comment and a real contract.
python3 - "$scratch" "$here/../../../schema/fixtures/libraries/market.json" <<'PY'
from pathlib import Path
from struct import pack_into, unpack_from
from unittest.mock import patch
from zipfile import ZipFile, ZIP_DEFLATED
import sys
def package(library, suffix):
    path = Path(sys.argv[1]) / (("library" if library else "legacy") + suffix + ".kiln")
    with ZipFile(path, "w", ZIP_DEFLATED) as z:
        z.writestr("notes.txt", "libraries in a different file must not affect a legacy update")
        z.writestr("kiln.mod.json", Path(sys.argv[2]).read_bytes() if library else b'{"id":"market","version":"1"}')
        z.comment = b"fixture"
    return path

for library in [False, True]:
    package(library, "")
    # Use small, real ZIP64 entries. Force the sentinel values in the old end
    # record as a large archive would, without needing a multi-gigabyte fixture.
    with patch("zipfile.ZIP64_LIMIT", 0):
        path = package(library, "-zip64")
    raw = bytearray(path.read_bytes())
    end = raw.rindex(b"PK\x05\x06")
    assert raw[end - 20:end - 16] == b"PK\x06\x07"
    pack_into("<HHII", raw, end + 8, 65535, 65535, 0xffffffff, 0xffffffff)
    path.write_bytes(raw)
    with ZipFile(path) as z:
        assert z.testzip() is None and z.getinfo("kiln.mod.json").extra.startswith(b"\x01\x00")

# The small manifest and its compressed bytes fit the narrow fields. Only
# its local offset uses ZIP64. Also keep a damaged copy for early refusal.
with patch("zipfile.ZIP64_LIMIT", 64):
    path = package(False, "-offset")
raw = bytearray(path.read_bytes())
end = raw.rindex(b"PK\x05\x06")
pack_into("<HHII", raw, end + 8, 65535, 65535, 0xffffffff, 0xffffffff)
path.write_bytes(raw)
with ZipFile(path) as z:
    assert z.testzip() is None and len(z.getinfo("kiln.mod.json").extra) == 12
at = raw.rindex(b"PK\x01\x02")
extra = at + 46 + unpack_from("<H", raw, at + 28)[0]
assert unpack_from("<HH", raw, extra) == (1, 8)
pack_into("<H", raw, extra + 2, 7)
(path.parent / "legacy-incomplete.kiln").write_bytes(raw)
PY
KILN_STAGED_PACKAGES=$scratch KILN_STAGED_SCRATCH=$scratch/run KILN_STAGED_FIXTURE=$here/../../../schema/fixtures/staged/paths.json "$out/staged_test"
