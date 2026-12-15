#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Pack and test the local bare apiVersion 0.2.63 Wick and CampLights product-query examples
# against the trusted host Kiln.Blocks service lookup and real Blocks application lifecycle.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
cd "$here/../../.."
out=${1:?"usage: local-blocks.sh <new absolute output directory>"}
[[ "$out" == /* && ! -e "$out" ]] || { echo "Use a new absolute output directory" >&2; exit 2; }
export KILN_LOCAL_BLOCKS_PACKAGES="$out"
bash mods/samples/Community/Local/pack-blocks.sh "$out"
test -s "$out/libraries.lock.json"
source "$here/require-groups.sh"
require_library_groups Kiln.Host.Tests \
    'FullyQualifiedName~LibraryBlockInstallationTests|FullyQualifiedName~LibraryLocalBlockPackageTests|FullyQualifiedName~LibraryInstallationTests'
require_library_groups Kiln.Blocks.Tests \
    'FullyQualifiedName~LocalBlocksLibraryTests|FullyQualifiedName~KindLibraryTests|FullyQualifiedName~AppliedQueryEvidenceTests' \
    -p:KilnProductTests=true
(cd "$out" && sha256sum -c checksums.sha256)
