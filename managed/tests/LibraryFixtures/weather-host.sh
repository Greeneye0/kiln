# SPDX-License-Identifier: MIT
# Use the production catalog dispatcher in a disposable process. Source from the repository root.
cxx=${CXX:-$(command -v clang++ || command -v g++)}
"$cxx" -std=c++20 -O2 -shared -fPIC -Wall -Wextra -Werror -pthread \
    -Inative/core/abi -Inative/core/src -Inative/third_party \
    native/core/tests/library_catalog_fixture.cpp native/core/src/services/game_functions_core.cpp \
    -o "$KILN_OUT/libkiln_catalog_fixture.so"
export LD_LIBRARY_PATH="$KILN_OUT:${LD_LIBRARY_PATH:-}"
