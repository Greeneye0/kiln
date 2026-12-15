#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Use the production catalog, the checked dispatcher and the managed host.
# The environment is a disposable test process without any game installation.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
cd "$here/../../.."
out=${1:?"usage: local-weather.sh <new absolute package output directory>"}
export KILN_LIBRARY_PACKAGES="$out"
bash mods/samples/Community/Local/weather.sh "$out"
source "$here/weather-host.sh"
dotnet test managed/tests/Kiln.Host.Tests -c Release --nologo -v quiet -m:4 -p:KilnObservationTests=true \
    --blame-hang-timeout 4m --blame-hang-dump-type none --logger "console;verbosity=normal" \
    --filter 'FullyQualifiedName~LibraryIntegrationTests.Catalog|FullyQualifiedName~LibraryCatalogTests'
(cd "$out" && sha256sum -c checksums.sha256)
