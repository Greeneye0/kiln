#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Use immutable SDK inputs, build and install both archives in empty profiles, and check installed code in the fixture host.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
cd "$here/../../.."
export KILN_PEER_PACKAGES=${1:?"usage: companion-routes.sh <new absolute result directory>"}
bash "$here/companions.sh" "$KILN_PEER_PACKAGES"
cargo test -j 4 -p kiln-manage --features zip --test community_offers -- --include-ignored
cargo test -j 4 -p kiln-manage --features zip --lib community_offers:: -- --include-ignored
dotnet test managed/tests/Kiln.Host.Tests -c Release --no-build --nologo -v quiet -m:4 -p:KilnPeerTests=true \
    --blame-hang-timeout 4m --blame-hang-dump-type none --logger "console;verbosity=normal" \
    --filter 'FullyQualifiedName~LibraryInstalledCompanions'
dotnet test managed/tests/Kiln.Network.Tests -c Release --nologo -v quiet -m:4 -p:KilnPeerTests=true \
    --blame-hang-timeout 4m --blame-hang-dump-type none --logger "console;verbosity=normal" \
    --filter 'FullyQualifiedName~InstalledClientRoundTrip'
(cd "$KILN_PEER_PACKAGES" && sha256sum -c checksums.sha256)
