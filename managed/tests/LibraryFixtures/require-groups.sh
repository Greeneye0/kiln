#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Both local rehearsals pack one SDK's examples. Only request the reverse
# compatibility test when a second, later release's archives are supplied.
local_block_package_tests='FullyQualifiedName~LibraryLocalBlockPackageTests.PreflightAndRuntimeHostSelectLocalBlockPackages'
local_block_package_tests+='|FullyQualifiedName~LibraryLocalBlockPackageTests.ACrossedBlocksReference'
local_block_package_tests+='|FullyQualifiedName~LibraryLocalBlockPackageTests.LocalBlockPackagesRejectPrivateBlocksDll'
if [[ -n ${KILN_LATER_BLOCKS_PACKAGES:-} ]]; then
    local_block_package_tests+='|FullyQualifiedName~LibraryLocalBlockPackageTests.ALaterReleasesBlocksPackage'
fi

# Source from a fixture after preparing its real archives. VSTest can return
# success for an empty selection. Require at least one pass in each group.
require_library_groups() (
    set -euo pipefail
    local project=$1 filter=$2 log term
    local -a terms
    shift 2
    log=$(mktemp "${KILN_OUT:?}/$project.XXXXXXXX")
    trap 'rm -f -- "$log"' EXIT
    dotnet test "managed/tests/$project" -c Release --nologo -v quiet -m:4 "$@" \
        --blame-hang-timeout 4m --blame-hang-dump-type none --logger "console;verbosity=normal" \
        --filter "$filter" | tee "$log"
    IFS='|' read -r -a terms <<<"$filter"
    for term in "${terms[@]}"; do
        if ! grep -F '  Passed ' "$log" | grep -F ".${term#FullyQualifiedName~}" >/dev/null; then
            echo "Missing passing cases for $project $term" >&2
            return 1
        fi
    done
    if grep -E '  Skipped |Skipped: +[1-9]' "$log"; then
        echo "Unexpected skipped fixture in $project" >&2
        return 1
    fi
)
