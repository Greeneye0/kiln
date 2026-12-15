#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
set -euo pipefail
cd "$(dirname "$0")/../../.."
host=native/plugins/emf/lua/src/lua_host
lua=native/plugins/emf/lua/third_party/lua
${CXX:-g++} -std=c++20 -fPIC -shared -O1 -I"$host" -I"$host/.." -I"$lua" -x c++ \
    "$lua"/*.c "$host"/{library_bindings,lua_json}.cpp managed/tests/LibraryFixtures/emf-lua.cpp \
    -o "$KILN_OUT/libkiln_lua_fixture.so"
export LD_LIBRARY_PATH="$KILN_OUT:${LD_LIBRARY_PATH:-}"
dotnet build mods/samples/Community/EmfQuotes/PriceBoard/PriceBoard.csproj -c Release -m:4 -v quiet --nologo \
    -t:KilnPack -p:KilnPackageOutputPath="$KILN_OUT/priceboard"
test -s "$KILN_OUT/priceboard/priceboard-1.0.0.kiln"
export KILN_EMF_PRICEBOARD_PACKAGE="$KILN_OUT/priceboard/priceboard-1.0.0.kiln"
dotnet test managed/tests/Kiln.Host.Tests -c Release -m:4 -p:KilnEmfLuaTests=true --nologo -v quiet \
    --logger "console;verbosity=normal" --filter 'FullyQualifiedName~EmfLua'
