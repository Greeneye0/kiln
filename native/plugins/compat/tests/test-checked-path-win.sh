#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln-suite: off (needs Windows itself: Wine does not enforce NTFS folder ACLs)
# Real-Windows NTFS ACL test for kcompat::CheckedPath (../compat.h). Runs on win1 WSL -> PowerShell, or invoke
# checked_path_win_test.ps1 directly with `tools/run exec <wt> --need windows`. Never Wine.
set -euo pipefail
[[ $(uname -r) == *[Mm]icrosoft* ]] || { echo 'checked_path_win_test requires real Windows (win1)'; exit 2; }
here=$(cd "$(dirname "$0")" && pwd)
/mnt/c/Windows/System32/WindowsPowerShell/v1.0/powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass \
  -File "$(wslpath -w "$here/checked_path_win_test.ps1")"
