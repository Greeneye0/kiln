#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Only fixture directories. The CLI must select the same bytes the profile places and the host runs.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
cd "$here/../../.."
export KILN_INSTALL_PACKAGES=${1:?"usage: library-install.sh <new absolute output directory>"}
bash mods/samples/Community/pack.sh "$KILN_INSTALL_PACKAGES"
cargo test -j 4 -p kiln-cli --test libraries -- --include-ignored --nocapture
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
