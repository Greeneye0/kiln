#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Called by local-selections.sh --rehearse. Exercise the archives that were just
# built from the editable ZIP, even if the source-tree projects would also work.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
cd "$here/../../.."
tools=${1:?disposable CLI directory}
authored=${2:?offline authoring results}
(cd "$authored" && sha256sum -c checksums.sha256)
groups="$authored/packages"
export KILN_INSTALL_TOOLS="$tools" KILN_INSTALL_PACKAGES="$tools/rehearsal"
mkdir "$KILN_INSTALL_PACKAGES"
cp "$groups"/{quotes,travel,clock}/*.kiln "$groups/listeners"/{firstquote,quotereminder}-*.kiln \
   "$authored"/{market,travel}.contract.json "$KILN_INSTALL_PACKAGES/"
# Reuse the installer test's isolated fake profile and placement check.
# It independently computes the basket and inspects every installed byte.
export CARGO_PROFILE_TEST_DEBUG=0
cargo test --locked -p kiln-cli --test libraries -- --ignored --exact \
    install_sdk_selection_into_a_clean_fixture_profile --nocapture | tee "$tools/placement.log"
grep -q 'test result: ok. 1 passed;' "$tools/placement.log"
dotnet build "$here/LocalHarness/LocalHarness.csproj" -c Release -m:4 -v quiet --nologo
dotnet "$here/LocalHarness/bin/Release/net10.0/LocalHarness.dll" "$KILN_INSTALL_PACKAGES"

export KILN_NUMBER_PACKAGES="$groups/prices" KILN_MINT_PACKAGES="$groups/mint" KILN_LIBRARY_LOCAL=1
export KILN_LIBRARY_PACKAGES="$groups/weather" KILN_LOCAL_BLOCKS_PACKAGES="$groups/blocks"
export KILN_LOCAL_RELOAD_PACKAGES="$groups/quotes"
source "$here/number-host.sh"
source "$here/weather-host.sh"
source "$here/require-groups.sh"
KILN_ORCHARD_PACKAGES="$groups/orchard" require_library_groups Kiln.TestKit.Tests 'FullyQualifiedName~OrchardGameFunctionTests|FullyQualifiedName~OrchardContractTests'
require_library_groups Kiln.Host.Tests 'FullyQualifiedName~LibraryAppliedPrices|FullyQualifiedName~LibraryCurrencyTests|FullyQualifiedName~LibraryIntegrationTests.Catalog|FullyQualifiedName~LibraryLocalBlockPackageTests|FullyQualifiedName~LibraryIntegrationTests.ServerLibraryReload|FullyQualifiedName~LibraryIntegrationTests.WarmInstalledPricePackages' \
    -p:KilnCurrencyTests=true -p:KilnObservationTests=true -p:KilnLocalReloadTests=true
require_library_groups Kiln.Blocks.Tests 'FullyQualifiedName~LocalBlocksLibraryTests|FullyQualifiedName~AppliedQueryEvidenceTests' \
    -p:KilnProductTests=true
echo "PASS editable source archives through profile placement, TestKit, applied data, weather observations and block queries"
