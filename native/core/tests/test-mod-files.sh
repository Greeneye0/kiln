#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Portable test of the process-bound managed/native content-directory handoff. No game or Windows runtime.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:?set KILN_OUT to the build directory}"
out=$KILN_OUT/mod-files-tests
mkdir -p "$out"
"${CXX:-c++}" -std=c++20 -Wall -Wextra -Werror -I "$here/../abi" -I "$here/../../third_party" \
    "$here/mod_files_test.cpp" -o "$out/mod-files-test"
"$out/mod-files-test" "$out/fixture"
# Native readers run in plugin on_ready, before the ordinary CLR host entry. Keep this startup barrier pinned.
python3 -I - "${KILN_PACKAGE_BOOT_SOURCE:-$here/../src/boot.cpp}" "$here/../src/clr.cpp" "$here/../../../managed/Kiln.Host/Entry.cs" <<'PY'
from pathlib import Path
import sys
boot, clr, entry = (Path(p).read_text() for p in sys.argv[1:])
preflight = boot.find('clr::prepare_mod_files(api())')
plugins = boot.index('if (hooks) load_plugins()')
decide = boot.index('boot_svc::decide(hooks, f.safe_idle)')
assert 0 <= preflight < decide < plugins, 'package file preflight must precede native boot scanning and plugin on_ready'
assert plugins < boot.index('clr::boot(api())'), 'the actual host and mod startup must stay after plugins'
assert 'if (allow_mods && config().clr && clr::packages_present())' in boot, 'folder-only starts keep their existing CLR timing'
prepare = clr[clr.index('bool prepare_mod_files('):clr.index('\nbool boot(')]
assert 'g_prepare_files(api)' in prepare and 'g_host_init(' not in prepare, 'preflight must not invoke Host.Init'
assert 'public static int PrepareModFiles(void* pointer)' in entry and 'L"PrepareModFiles"' in clr, 'native and managed preflight entry names match'
cook_pre = boot.find('clr::prepare_server_cook(api())')
assert preflight < cook_pre < decide < plugins, 'server cook preflight must follow package files and precede boot_svc::decide and plugins'
assert 'side == KILN_SIDE_SERVER && allow_mods && config().clr && clr::server_cook_candidates_present()' in boot, 'server cook preflight must stay server-only and skip servers without cookable mods'
assert 'public static int PrepareServerCook(void* pointer)' in entry and 'L"PrepareServerCook"' in clr, 'native and managed server cook preflight entry names match'
# A failed cook preflight must never remove a mod from an existing world.
fallback = boot[cook_pre:decide]
assert 'KLOG_E(' in fallback and all(word not in fallback for word in ('allow_mods =', 'hooks =', 'set_runtime_state(', 'return;', 'safe_idle =')), 'cook failure must log and continue with the ordinary mod list'
assert 'step("services", {}, "Checking mod cooks")' in boot[preflight:cook_pre] and 'step("services")' in fallback, 'cook detail must use the running step and clear before plugins'
print('package and server cook startup ordering: 10 checks passed')
PY
