# SPDX-License-Identifier: MIT
# Real-Windows NTFS ACL test driver for kcompat::CheckedPath (../compat.h).
# Run via tools/run exec <wt> --need windows -- powershell -NoProfile -ExecutionPolicy Bypass -File native/plugins/compat/tests/checked_path_win_test.ps1
$ErrorActionPreference = 'Stop'
$wt = (Resolve-Path (Join-Path $PSScriptRoot "..\..\..\..")).Path
$me = [System.Security.Principal.WindowsIdentity]::GetCurrent().Name
$tempBase = if (Test-Path 'C:\kiln-runner\jobs') { 'C:\kiln-runner\jobs' } else { $env:TEMP }
$stage = Join-Path $tempBase "checked-path-win-$([guid]::NewGuid())"

function Cleanup-Stage {
    param([string]$Dir)
    if (Test-Path -LiteralPath $Dir) {
        icacls "$Dir" /grant "${me}:(OI)(CI)F" /T /C /Q 2>$null | Out-Null
        icacls "$Dir" /reset /T /C /Q 2>$null | Out-Null
        Get-ChildItem -LiteralPath $Dir -Recurse -Force -ErrorAction SilentlyContinue |
            Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint } |
            ForEach-Object { cmd /c rmdir "$($_.FullName)" 2>$null | Out-Null }
        Remove-Item -LiteralPath $Dir -Recurse -Force -ErrorAction Stop
    }
}

New-Item -ItemType Directory -Path $stage | Out-Null
try {
    $llvm = Get-ChildItem C:\kiln-runner\sdk -Directory -Filter 'llvm-*' -ErrorAction SilentlyContinue |
        Where-Object { Test-Path "$($_.FullName)\bin\clang-cl.exe" } | Sort-Object Name -Descending | Select-Object -First 1
    $xwin = Get-ChildItem C:\kiln-runner\sdk -Directory -Filter 'xwin-*' -ErrorAction SilentlyContinue |
        Where-Object { Test-Path "$($_.FullName)\crt\include" } | Select-Object -First 1
    if (-not $llvm -or -not $xwin) { throw 'win1 clang-cl / xwin SDK missing under C:\kiln-runner\sdk' }
    $env:Path = "$($llvm.FullName)\bin;" + $env:Path

    $clang = "$($llvm.FullName)\bin\clang-cl.exe"
    $xinc = "$($xwin.FullName)\crt\include"
    $um = "$($xwin.FullName)\sdk\include\um"
    $ucrt = "$($xwin.FullName)\sdk\include\ucrt"
    $shared = "$($xwin.FullName)\sdk\include\shared"
    $clib = "$($xwin.FullName)\crt\lib\x86_64"
    $umlib = "$($xwin.FullName)\sdk\lib\um\x86_64"
    $ucrtlib = "$($xwin.FullName)\sdk\lib\ucrt\x86_64"
    $exe = Join-Path $stage 'checked_path_win_test.exe'

    & $clang /nologo /std:c++20 /EHsc /MT /W3 /WX -fuse-ld=lld `
        "/imsvc$xinc" "/imsvc$ucrt" "/imsvc$um" "/imsvc$shared" `
        "/I$wt\native\plugins\compat" "/I$wt\native\core\abi" "/I$wt\native\third_party" `
        "$PSScriptRoot\checked_path_win_test.cpp" "/Fo:$stage\checked_path_win_test.obj" "/Fe:$exe" /link `
        "/LIBPATH:$clib" "/LIBPATH:$ucrtlib" "/LIBPATH:$umlib" kernel32.lib advapi32.lib
    if ($LASTEXITCODE -ne 0) { throw "compile failed ($LASTEXITCODE)" }

    $work = Join-Path $stage 'work'
    New-Item -ItemType Directory -Path $work -Force | Out-Null
    & $exe $work $me
    $rc = $LASTEXITCODE
    if ($rc -ne 0) { exit $rc }
} finally {
    Cleanup-Stage -Dir $stage
}
