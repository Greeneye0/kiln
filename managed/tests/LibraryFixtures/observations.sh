#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Portable test process only. Build the real native dispatch implementation and enter it with
# a synthetic action. The driver is excluded from the usual host and every shipping project.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
cd "$here/../../.."
out=${1:?"usage: observations.sh <new absolute package output directory>"}
export KILN_OBSERVATION_CONTROLS=1 KILN_OBSERVATION_PACKAGES="$out"
bash mods/samples/Community/Observations/pack.sh "$out"
cxx=${CXX:-$(command -v clang++ || command -v g++)}
"$cxx" -std=c++20 -O2 -shared -fPIC -Wall -Wextra -Werror -pthread \
    -Inative/core/abi -Inative/core/src -Inative/third_party \
    native/core/tests/community_observations_fixture.cpp native/core/src/services/game_functions_core.cpp \
    -o "$KILN_OUT/libkiln_observation_fixture.so"
export LD_LIBRARY_PATH="$KILN_OUT:${LD_LIBRARY_PATH:-}"
dotnet test managed/tests/Kiln.Host.Tests -c Release --nologo -v quiet -m:4 -p:KilnObservationTests=true \
    --blame-hang-timeout 4m --blame-hang-dump-type none --logger "console;verbosity=normal" \
    --filter 'FullyQualifiedName~LibraryPhysicalTests|FullyQualifiedName~LibraryNativeAdmissionTests'
(cd "$out" && sha256sum -c checksums.sha256 && sha256sum -c control-checksums.sha256)
