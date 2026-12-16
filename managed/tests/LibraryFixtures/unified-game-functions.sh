#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Controlled Linux test host only. Compiles production GameFunctionsCore + dynamic_host::Bridge
# into a portable shared library and runs mixed native + managed registry unification tests.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
cd "$here/../../.."
out=${KILN_OUT:-$(mktemp -d)}
cxx=${CXX:-$(command -v clang++ || command -v g++)}
"$cxx" -std=c++20 -O2 -shared -fPIC -Wall -Wextra -Werror -pthread \
    -Inative/core/abi -Inative/core/src -Inative/third_party \
    native/core/tests/game_functions_unified_fixture.cpp \
    native/core/src/services/game_functions_core.cpp \
    -o "$out/libkiln_unified_gf_fixture.so"
export LD_LIBRARY_PATH="$out:${LD_LIBRARY_PATH:-}"
dotnet test managed/tests/Kiln.Host.Tests -c Release --nologo -v quiet -m:4 -p:KilnUnifiedGameFunctionTests=true \
    --blame-hang-timeout 4m --blame-hang-dump-type none --logger "console;verbosity=normal" \
    --filter "${1:-FullyQualifiedName~UnifiedGameFunctionRegistryTests}"
