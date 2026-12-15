#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Exercise the CLI, its actual metadata checker and the public harness in disposable directories.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
cd "$here/../../.."
export KILN_INSTALL_PACKAGES=${1:?"usage: local.sh <new absolute output directory>"}
KILN_INSTALL_TOOLS=$(mktemp -d)
export KILN_INSTALL_TOOLS
trap 'rm -rf -- "$KILN_INSTALL_TOOLS"' EXIT
bash mods/samples/Community/Local/pack.sh "$KILN_INSTALL_PACKAGES"
cp "$KILN_INSTALL_PACKAGES/libraries.lock.json" "$KILN_INSTALL_TOOLS/example.lock.json"
dotnet build managed/Kiln.LibraryCheck -c Release -m:4 --nologo -v quiet -o "$KILN_INSTALL_TOOLS/library-check"
cargo test --locked -j 3 -p kiln-cli --test libraries install_sdk_selection_into_a_clean_fixture_profile -- --ignored --nocapture
# The CLI test calculates its selection independently. Preserve its own check
# and verify the shipped example describes exactly the same archives.
python3 -I - "$KILN_INSTALL_TOOLS/example.lock.json" "$KILN_INSTALL_PACKAGES/libraries.lock.json" <<'PY'
import json, pathlib, sys
example, checked = (json.loads(pathlib.Path(p).read_bytes()) for p in sys.argv[1:])
if example != checked:
    raise SystemExit("The documented sample selection differs from the verified offline install")
print("PASS generated lock matches the CLI's independent five-archive selection")
PY
dotnet build "$here/LocalHarness/LocalHarness.csproj" -c Release -m:4 --nologo -v quiet
dotnet "$here/LocalHarness/bin/Release/net10.0/LocalHarness.dll" "$KILN_INSTALL_PACKAGES"
(cd "$KILN_INSTALL_PACKAGES" && sha256sum -c checksums.sha256 && sha256sum installed/*.kiln > installed.sha256)
