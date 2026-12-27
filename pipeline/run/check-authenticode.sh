#!/usr/bin/env bash
# Every Windows program that we ship is signed: as it lies in the folder, inside a setup, inside the runtime zip.
# usage: check-authenticode.sh files            every program and DLL that lies in the folder: kilnctl.exe, kiln.exe, the library checker, the
#                                               debug-inspect helper, the setups themselves, and whatever is new
#        check-authenticode.sh setup FOLDER     the programs and DLLs in FOLDER's setup (not WebView2's own)
#        check-authenticode.sh runtime          the programs and DLLs in the runtime zip (not .NET's own)
set -euo pipefail
source pipeline/run/runtime-version.sh
rel=$PIPE_IN/release d=$TMPDIR/unpacked
mkdir "$d"
case $1 in
  files)
    # by name, so that one that is not there is red
    setup=$(launcher windows _x64-setup.exe)
    files=("$rel/runtime/kilnctl.exe" "$rel/sdk/kiln.exe" "$setup" "$rel/sdk/library-check/Kiln.LibraryCheck.dll")
    [[ $setup == *-beta.* ]] || files+=("$(launcher nexus/windows _x64-setup.exe)")   # a test build has none
    mapfile -t more < <(find "$rel" -type f \( -iname '*.dll' -o -iname '*.exe' \) | sort)
    for f in "${more[@]}"; do [[ " ${files[*]} " == *" $f "* ]] || files+=("$f"); done ;;
  setup)
    setup=$(launcher "$2" _x64-setup.exe)
    7z x -y "-o$d" "$setup" >"$TMPDIR/7z.txt" 2>&1 \
      || { tail -5 "$TMPDIR/7z.txt"; echo "the setup of $2 cannot be unpacked, so not all of it can be checked"; exit 1; }
    mapfile -t files < <(find "$d" -type f \( -iname '*.dll' -o -iname '*.exe' \) -not -iname '*webview*' | sort)
    [[ -f $d/kiln-launcher.exe ]] || { echo "no kiln-launcher.exe found in the setup of $2: nothing was checked"; exit 1; } ;;
  runtime)
    (cd "$d" && unzip -q "$rel/runtime/kiln-runtime-$version.zip")
    mapfile -t files < <(find "$d" -type f \( -iname '*.dll' -o -iname '*.exe' \) -not -path '*/kiln/dotnet/*' | sort)
    ((${#files[@]})) || { echo "no program found in the runtime zip: nothing was checked"; exit 1; } ;;
  *) echo "check-authenticode.sh files | setup FOLDER | runtime"; exit 1 ;;
esac
if [[ -n ${KILN_TEST_SIGNER:-} ]]; then   # [test_keys] of the data file, which no release that goes out has
  # and Microsoft's: a file that is the same as in the last release keeps the signature it went out with
  { printf '%s\n' "$KILN_TEST_SIGNER"; cat tools/release/authenticode-root.pem; } >"$TMPDIR/test-signer.pem"
  export KILN_AUTHENTICODE_CA=$TMPDIR/test-signer.pem
  echo "held against the certificate that was made for this test"
fi
KILN_SIGN_JOBS=$PIPE_CORES tools/release/authenticode.sh verify "${files[@]}"
echo "${#files[@]} files"
