#!/usr/bin/env bash
# kiln-suite: off (a measurement, not a test)
# bench-types-profiler.sh's measurement on Windows itself, where VirtualQuery costs what a player pays: started in win1's
# WSL, built and run with Windows' own tools there (as items/tests/windows_runtime_test.sh does). Console programs; no
# window opens. types.cpp of the base commit against this tree's, then the two harnesses that test on real pages there:
# types-profiler-harness test and world-named-win (kiln.world's write check, region_win.cpp).
#   tools/run exec <worktree> --need wsl -- bash native/services/types/bench-types-profiler-win.sh [base commit] [GB] [seconds]
set -euo pipefail
[[ $(uname -r) == *[Mm]icrosoft* ]] || { echo 'this measurement starts in win1 WSL'; exit 2; }
repo=$(cd "$(dirname "$0")/../../.." && pwd)
base=${1:-0e4d325fd81} gigabytes=${2:-4} seconds=${3:-2}
stage=$(mktemp -d /mnt/c/kiln-runner/jobs/types-bench-XXXXXXXX)
old=$(mktemp -d)
trap 'rm -rf -- "$stage" "$old"' EXIT
# what native/CMakeLists.txt reads, with its base fingerprint
for part in native regmap schema sigdb mods/tests managed/services/Kiln.Items/Data VERSION; do
    mkdir -p "$stage/$(dirname "$part")"
    cp -R "$repo/$part" "$stage/$part"
done
# unpacked here and copied over: tar cannot set file times on a Windows drive
git -C "$repo" archive "$base" native/services/types native/core/src native/plugins/set/src native/plugins/compat | tar -x -C "$old"
cp -R "$old" "$stage/before"
cat > "$stage/run.ps1" <<'PS'
param($gigabytes, $seconds)
$ErrorActionPreference = 'Continue'
$J = $PSScriptRoot
$llvm = Get-ChildItem C:\kiln-runner\sdk -Directory -Filter 'llvm-*' | Where-Object { Test-Path "$($_.FullName)\bin\clang-cl.exe" } | Sort-Object Name -Descending | Select-Object -First 1
$sdk = Get-ChildItem C:\kiln-runner\sdk -Directory -Filter 'xwin-*' | Where-Object { Test-Path "$($_.FullName)\crt\include" } | Select-Object -First 1
if (-not $llvm -or -not $sdk) { throw 'clang-cl or the Windows SDK copy is missing' }
$vs = & "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products * -property installationPath
$cm = "$vs\Common7\IDE\CommonExtensions\Microsoft\CMake"
$env:Path = "$($llvm.FullName)\bin;$cm\CMake\bin;$cm\Ninja;C:\Program Files\Git\bin;" + $env:Path
foreach ($n in 'INCLUDE','LIB','LIBPATH','VCToolsInstallDir','VCINSTALLDIR','WindowsSdkDir','CFLAGS','CXXFLAGS','LDFLAGS') { Remove-Item "Env:\$n" -ErrorAction SilentlyContinue }
$env:XWIN_ROOT = $sdk.FullName
$old = "$J\before\native\services\types" -replace '\\', '/'
cmake -S "$J\native" -B "$J\build" -G Ninja "-DCMAKE_TOOLCHAIN_FILE=$J\native\cmake\clang-cl-xwin.cmake" -DCMAKE_BUILD_TYPE=Release "-DKILN_TYPES_BEFORE_DIR=$old" *> "$J\configure.log"
if ($LASTEXITCODE -ne 0) { Get-Content "$J\configure.log" -Tail 30; exit 1 }
cmake --build "$J\build" -j 8 --target types-profiler-before types-profiler-harness world-named-win part1b-guards-win *> "$J\build.log"
if ($LASTEXITCODE -ne 0) { Get-Content "$J\build.log" -Tail 45; exit 1 }
$cpu = Get-CimInstance Win32_Processor | Select-Object -First 1
"Windows $([Environment]::OSVersion.Version), $($cpu.Name), $($cpu.NumberOfLogicalProcessors) logical processors"
foreach ($name in 'types-profiler-before','types-profiler-harness') {
    $exe = Get-ChildItem "$J\build" -Recurse -Filter "$name.exe" | Select-Object -First 1
    "== $name"
    & $exe.FullName bench $gigabytes $seconds
    if ($LASTEXITCODE -ne 0) { exit 1 }
}
"== tests on real Windows"
$failed = 0
& (Get-ChildItem "$J\build" -Recurse -Filter 'types-profiler-harness.exe' | Select-Object -First 1).FullName test
if ($LASTEXITCODE -ne 0) { $failed++ }
& (Get-ChildItem "$J\build" -Recurse -Filter 'world-named-win.exe' | Select-Object -First 1).FullName
if ($LASTEXITCODE -ne 0) { $failed++ }
& (Get-ChildItem "$J\build" -Recurse -Filter 'part1b-guards-win.exe' | Select-Object -First 1).FullName
if ($LASTEXITCODE -ne 0) { $failed++ }
exit $failed
PS
/mnt/c/Windows/System32/WindowsPowerShell/v1.0/powershell.exe -NoProfile -ExecutionPolicy Bypass \
    -File "$(wslpath -w "$stage/run.ps1")" "$gigabytes" "$seconds" | tr -d '\r'
