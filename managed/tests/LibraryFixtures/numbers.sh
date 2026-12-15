#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Independent builds and an in-process declared-registry stage, no game installation required.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
cd "$here/../../.."
out=${1:?"usage: numbers.sh <new absolute package output directory>"}
[[ "$out" == /* && ! -e "$out" ]] || { echo "Use a new absolute output directory" >&2; exit 2; }
export KILN_NUMBER_PACKAGES="$out"
mkdir -p "$out"
for name in Shop Guild Rates MarketPrices; do
    dotnet build "mods/samples/Community/$name/$name.csproj" -c Release -v quiet -nologo -m:4 \
        -t:KilnPack -p:KilnPackageOutputPath="$out"
done
(cd "$out" && sha256sum ./*.kiln > checksums.sha256)
r=native/services/content/registry
"${CXX:-g++}" -std=c++20 -O0 -shared -fPIC -Wall -Wextra -Wno-unused-function -pthread \
    -Inative/core/abi -I"$r" -Inative/third_party \
    native/services/content/tests/library_number_fixture.cpp \
    "$r/declared.cpp" "$r/declared_table.cpp" "$r/ir.cpp" "$r/compose.cpp" "$r/report.cpp" \
    -o "$KILN_OUT/libkiln_number_fixture.so"
export LD_LIBRARY_PATH="$KILN_OUT:${LD_LIBRARY_PATH:-}"
dotnet test managed/tests/Kiln.Host.Tests -c Release --nologo -v quiet -m:4 -p:KilnNumberTests=true \
    --blame-hang-timeout 4m --blame-hang-dump-type none --logger "console;verbosity=normal" \
    --filter 'FullyQualifiedName~LibraryAppliedPrices|FullyQualifiedName~LibraryNumberTests'
(cd "$out" && sha256sum -c checksums.sha256)
