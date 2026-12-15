#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Only fixture directories. The CLI must select the same bytes the profile places and the host runs.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
cd "$here/../../.."
export KILN_INSTALL_PACKAGES=${1:?"usage: library-install.sh <new absolute output directory>"}
KILN_INSTALL_TOOLS=$(mktemp -d)
export KILN_INSTALL_TOOLS
trap 'rm -rf -- "$KILN_INSTALL_TOOLS"' EXIT
dotnet build managed/Kiln.LibraryCheck -c Release -m:4 --nologo -v quiet -o "$KILN_INSTALL_TOOLS/library-check"
bash mods/samples/Community/pack.sh "$KILN_INSTALL_PACKAGES"
# This job supplies the legacy SDK selection. The separately staged companion
# test needs two different runtime bundles and local Blocks and Market inputs.
cargo test --locked -j 4 -p kiln-cli --test libraries -- --nocapture
cargo test --locked -j 4 -p kiln-cli --test libraries -- --ignored --exact install_sdk_selection_into_a_clean_fixture_profile --nocapture
cargo test --locked -j 4 -p kiln-manage --features zip --lib library_install::
export KILN_LIBRARY_PACKAGES="$KILN_INSTALL_PACKAGES/installed"
# Reject a missing copy before allowing any sample assembly fallback.
for id in ledger guild shop loyalty market; do
    files=("$KILN_LIBRARY_PACKAGES/$id"-*.kiln)
    [[ ${#files[@]} == 1 && -f "${files[0]}" ]]
    cmp "${files[0]}" "$KILN_INSTALL_PACKAGES/$(basename "${files[0]}")"
done
dotnet test managed/tests/Kiln.Host.Tests -c Release --nologo -v quiet -m:4 \
    --blame-hang-timeout 4m --blame-hang-dump-type none --logger "console;verbosity=normal" \
    --filter 'FullyQualifiedName~LibraryIntegrationTests.IndependentPackagesGetOneOrderedQuoteAndTwoFinalObservations'
(cd "$KILN_INSTALL_PACKAGES" && sha256sum -c checksums.sha256 && sha256sum installed/*.kiln > installed.sha256)
