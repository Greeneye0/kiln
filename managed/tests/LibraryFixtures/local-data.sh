#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Keep the two alternative Market providers in separate package directories.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
cd "$here/../../.."
out=${1:?"usage: local-data.sh <new absolute output directory>"}
export KILN_NUMBER_PACKAGES="$out/prices" KILN_MINT_PACKAGES="$out/mint" KILN_LIBRARY_LOCAL=1
bash mods/samples/Community/Local/data.sh "$out"
source "$here/number-host.sh"
dotnet test managed/tests/Kiln.Host.Tests -c Release -m:4 -v quiet -p:KilnCurrencyTests=true \
    --logger "console;verbosity=normal" --blame-hang-timeout 4m --blame-hang-dump-type none \
    --filter 'FullyQualifiedName~LibraryAppliedPrices|FullyQualifiedName~LibraryNumberTests|FullyQualifiedName~LibraryCurrencyTests|FullyQualifiedName~LibraryInstallationTests'
(cd "$out" && sha256sum -c checksums.sha256)
