#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Host test of Kiln's question on a game build it has not verified: builds unverified_prompt_test.cpp against
# native/core/src/unverified_prompt.h as it is with the host's C++ compiler and runs it, and checks in boot.cpp that the
# dialog shows that text with the header's default answer, Yes (ask_unverified_build). Exit code 0 = every check passed. No Wine and no game are needed.
#   native/core/tests/test-unverified-prompt.sh
# Env: KILN_OUT                 build dir (default native/build); the test goes to $KILN_OUT/unverified-prompt-test
#      KILN_UNVERIFIED_BOOT_SRC another boot.cpp to check (to see a broken rule fail)
#      CXX                      the host compiler (default c++)
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
boot=${KILN_UNVERIFIED_BOOT_SRC:-$here/../src/boot.cpp}
out=${KILN_OUT:-$here/../../build}/unverified-prompt-test
mkdir -p "$out"
fail=0
python3 -I - "$boot" <<'PY' || fail=1
import pathlib, re, sys
src = pathlib.Path(sys.argv[1]).read_text()
start = src.find('bool ask_unverified_build(const std::string& sha256, const std::string& backup) {')
body = src[start:src.find('\n}\n', start)] if start >= 0 else ''
fails = []
if not body: fails.append('boot.cpp has no ask_unverified_build')
if 'to_wide(unverified_prompt_text(sha256, backup, config().new_build_backup.enabled))' not in body: fails.append('the dialog does not show unverified_prompt_text for this start and kiln.json')
if 'MB_YESNO' not in body: fails.append('the dialog is no Yes/No question')
if '#include "unverified_prompt.h"' not in src: fails.append('boot.cpp does not include unverified_prompt.h')
# Yes is the default answer (owner 2026-12-01): the flags take the header's choice, no hard-coded default button
if 'kUnverifiedPromptDefaultYes ? MB_DEFBUTTON1 : MB_DEFBUTTON2' not in body: fails.append('the default button is not kUnverifiedPromptDefaultYes')
if re.search(r'MB_YESNO[^;]*\bMB_DEFBUTTON[12]\b', body): fails.append('a hard-coded default button in the MessageBoxW flags')
for f in fails: print('FAIL boot.cpp: ' + f, file=sys.stderr)
print(f'boot.cpp: 6 checks, {len(fails)} failures')
sys.exit(1 if fails else 0)
PY
"${CXX:-c++}" -std=c++20 -O1 -Wall -Wextra -Werror -I "$here/../src" "$here/unverified_prompt_test.cpp" -o "$out/unverified_prompt_test"
"$out/unverified_prompt_test" || fail=1
exit $fail
