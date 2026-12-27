#!/usr/bin/env bash
# kiln-suite: off (a measurement, not a test)
# Real-Windows benchmark and safety test for kiln.content's write_batch (native/services/content/game.cpp):
# started in win1's WSL, built and run with Windows' own clang-cl + Ninja (as types/bench-types-profiler-win.sh does).
# Console programs only; no window opens.
#   tools/run exec <worktree> --dirty --need wsl --avoid mac1 -- bash native/services/content/tests/bench-write-batch-win.sh [compare|current-only] [base]
set -euo pipefail
[[ $(uname -r) == *[Mm]icrosoft* ]] || { echo 'this measurement starts in win1 WSL'; exit 2; }
repo=$(cd "$(dirname "$0")/../../../.." && pwd)
mode=${1:-current-only}
base=${2:-96dccf60cd6}
stage=$(mktemp -d /mnt/c/kiln-runner/jobs/write-batch-bench-XXXXXXXX)
old=$(mktemp -d)
trap 'rm -rf -- "$stage" "$old"' EXIT
for part in native regmap schema sigdb mods/tests managed/services/Kiln.Items/Data VERSION; do
    mkdir -p "$stage/$(dirname "$part")"
    cp -R "$repo/$part" "$stage/$part"
done
if [[ $mode == compare ]]; then
    git -C "$repo" archive "$base" native/services/content/game.cpp native/services/content/nearmem.cpp native/services/content/nearmem.h native/services/content/nearwin.h native/services/content/content.h native/services/content/guard_code.h | tar -x -C "$old"
    cp -R "$old" "$stage/before"
fi
cat > "$stage/run.ps1" <<'PS'
param($mode)
$ErrorActionPreference = 'Continue'
$J = $PSScriptRoot
$llvm = Get-ChildItem C:\kiln-runner\sdk -Directory -Filter 'llvm-*' | Where-Object { Test-Path "$($_.FullName)\bin\clang-cl.exe" } | Sort-Object Name -Descending | Select-Object -First 1
$sdk = Get-ChildItem C:\kiln-runner\sdk -Directory -Filter 'xwin-*' | Where-Object { Test-Path "$($_.FullName)\crt\include" } | Sort-Object Name -Descending | Select-Object -First 1
if (-not $llvm -or -not $sdk) { throw 'clang-cl or the Windows SDK copy is missing' }
$vs = & "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products * -property installationPath
$cm = "$vs\Common7\IDE\CommonExtensions\Microsoft\CMake"
$env:Path = "$($llvm.FullName)\bin;$cm\CMake\bin;$cm\Ninja;C:\Program Files\Git\bin;" + $env:Path
foreach ($n in 'INCLUDE','LIB','LIBPATH','VCToolsInstallDir','VCINSTALLDIR','WindowsSdkDir','CFLAGS','CXXFLAGS','LDFLAGS') { Remove-Item "Env:\$n" -ErrorAction SilentlyContinue }
$env:XWIN_ROOT = $sdk.FullName
$cmakeArgs = @('-S', "$J\native", '-B', "$J\build", '-G', 'Ninja', "-DCMAKE_TOOLCHAIN_FILE=$J\native\cmake\clang-cl-xwin.cmake", '-DCMAKE_BUILD_TYPE=Release')
$targets = @('write-batch-win')
if ($mode -eq 'compare') {
    $beforeDir = "$J\before\native\services\content" -replace '\\', '/'
    $cmakeArgs += "-DKILN_CONTENT_BEFORE_DIR=$beforeDir"
    $targets = @('write-batch-before', 'write-batch-win')
}
if ($mode -ne 'bench-only') { $targets += 'write-batch-fault-win' }
cmake @cmakeArgs *> "$J\configure.log"
if ($LASTEXITCODE -ne 0) { Get-Content "$J\configure.log" -Tail 40; exit 1 }
cmake --build "$J\build" -j 8 --target @targets *> "$J\build.log"
if ($LASTEXITCODE -ne 0) { Get-Content "$J\build.log" -Tail 50; exit 1 }
$cpu = Get-CimInstance Win32_Processor | Select-Object -First 1
"Windows $([Environment]::OSVersion.Version), $($cpu.Name), $($cpu.NumberOfLogicalProcessors) logical processors"
$failed = 0
if ($mode -eq 'compare') {
    $beforeExe = Get-ChildItem "$J\build" -Recurse -Filter 'write-batch-before.exe' | Select-Object -First 1
    "== write-batch-before (bench)"
    & $beforeExe.FullName bench
    if ($LASTEXITCODE -ne 0) { $failed++ }
    "== write-batch-before (test, red baseline)"
    & $beforeExe.FullName test
    "before test exit=$LASTEXITCODE"
}
$curExe = Get-ChildItem "$J\build" -Recurse -Filter 'write-batch-win.exe' | Select-Object -First 1
"== write-batch-win (bench)"
& $curExe.FullName bench
if ($LASTEXITCODE -ne 0) { $failed++ }
if ($mode -ne 'bench-only') {
    "== write-batch-win (test)"
    & $curExe.FullName test
    if ($LASTEXITCODE -ne 0) { $failed++ }
    $faultExe = Get-ChildItem "$J\build" -Recurse -Filter 'write-batch-fault-win.exe' | Select-Object -First 1
    & $faultExe.FullName
    if ($LASTEXITCODE -ne 0) { $failed++ }
}
exit $failed
PS
/mnt/c/Windows/System32/WindowsPowerShell/v1.0/powershell.exe -NoProfile -ExecutionPolicy Bypass \
    -File "$(wslpath -w "$stage/run.ps1")" "$mode" | tr -d '\r'
