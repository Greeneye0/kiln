#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Run the real Windows fixtures (including SEH and detours) on win1, through tools/win1 native's WSL runner. Never Wine.
set -euo pipefail
[[ $(uname -r) == *[Mm]icrosoft* ]] || { echo 'items Windows fixtures require win1 WSL'; exit 2; }
repo=$(cd "$(dirname "$0")/../../../.." && pwd)
stage=$(mktemp -d /mnt/c/kiln-runner/jobs/items-runtime-XXXXXXXX)
trap 'rm -rf -- "$stage"' EXIT
for part in native regmap schema sigdb mods/tests managed/services/Kiln.Items/Data VERSION; do
    mkdir -p "$stage/$(dirname "$part")"
    cp -R "$repo/$part" "$stage/$part"
done
cat > "$stage/run.ps1" <<'PS'
$ErrorActionPreference = 'Continue'
$J = $PSScriptRoot
$llvm = Get-ChildItem C:\kiln-runner\sdk -Directory -Filter 'llvm-*' | Where-Object { Test-Path "$($_.FullName)\bin\clang-cl.exe" } | Sort-Object Name -Descending | Select-Object -First 1
$xwin = Get-ChildItem C:\kiln-runner\sdk -Directory -Filter 'xwin-*' | Where-Object { Test-Path "$($_.FullName)\crt\include" } | Select-Object -First 1
if (-not $llvm -or -not $xwin) { throw 'win1 clang-cl / xwin SDK missing' }
$vs = & "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products * -property installationPath
$cm = "$vs\Common7\IDE\CommonExtensions\Microsoft\CMake"
$env:Path = "$($llvm.FullName)\bin;$cm\CMake\bin;$cm\Ninja;C:\Program Files\Git\bin;" + $env:Path
foreach ($n in 'INCLUDE','LIB','LIBPATH','VCToolsInstallDir','VCINSTALLDIR','WindowsSdkDir','CFLAGS','CXXFLAGS','LDFLAGS') { Remove-Item "Env:\$n" -ErrorAction SilentlyContinue }
$env:XWIN_ROOT = $xwin.FullName
cmake -S "$J\native" -B "$J\build" -G Ninja "-DCMAKE_TOOLCHAIN_FILE=$J\native\cmake\clang-cl-xwin.cmake" -DCMAKE_BUILD_TYPE=Release *> "$J\configure.log"
if ($LASTEXITCODE -ne 0) { Get-Content "$J\configure.log" -Tail 30; exit 1 }
cmake --build "$J\build" -j 8 --target kiln-items items-move-test items-instances-test items-results-test items-unmoved-abi-test items-respec-sources-test *> "$J\build.log"
if ($LASTEXITCODE -ne 0) { Get-Content "$J\build.log" -Tail 45; exit 1 }
$bin = "$J\build\bin\items-tests"
$failed = 0
foreach ($mode in 'take-unchanged','checked-take','received','replace','stamps','review','chain-before','chain-after','partial-install','links','move-off','give-equip','within','storage','all') {
    & "$bin\items-move-test.exe" $mode
    if ($LASTEXITCODE -ne 0) { $failed++ }
}
foreach ($name in 'items-instances-test','items-results-test','items-respec-sources-test') {
    & "$bin\$name.exe"
    if ($LASTEXITCODE -ne 0) { $failed++ }
}
& "$bin\items-unmoved-abi-test.exe" "$J\build\bin\services\kiln-items.dll"
if ($LASTEXITCODE -ne 0) { $failed++ }
"items Windows runtime: $failed failed of 19 runs"
exit [int]($failed -ne 0)
PS
/mnt/c/Windows/System32/WindowsPowerShell/v1.0/powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$(wslpath -w "$stage/run.ps1")"
