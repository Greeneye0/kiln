#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Pack the real offline companion into a disposable SDK. Run its Linux apphost,
# check the Windows payload format, then exercise a copied CLI with both builds.
set -euo pipefail
cd "$(dirname "$0")/../../.."
out=${1:?"usage: local-checker.sh <new absolute results directory>"}
[[ "$out" == /* && ! -e "$out" ]] || { echo "Choose a new absolute directory" >&2; exit 2; }
mkdir -p "$out"
work=$(mktemp -d "${KILN_OUT:?}/check-pair.XXXXXXXX")
trap 'rm -rf -- "$work"' EXIT
export KILN_STAGED_CHECKER_SDK="$work/current" KILN_MISMATCHED_CHECKER_SDK="$work/different"
export KILN_LOCAL_PACKAGES="$work/quotes" KILN_LOCAL_BLOCKS_PACKAGES="$work/blocks"
export CARGO_BUILD_JOBS=3 CARGO_PROFILE_TEST_DEBUG=0 CARGO_INCREMENTAL=0
export SOURCE_DATE_EPOCH=${SOURCE_DATE_EPOCH:-1797350400}
tool=tools/package/library-check.sh
version=$(bash tools/release/version.sh build)
platforms=linux-x86_64,windows-x86_64
bash "$tool" stage "$work/current" --version "$version" --artifacts "$work/current-build"
bash "$tool" check "$work/current" "$version" --platforms "$platforms"
digest() { (cd "$work/current" && sha256sum "kiln-library-check-$version.zip"); }
digest > "$out/companion.sha256"
bash "$tool" finalize "$work/current" "$version" --platforms "$platforms"
digest | cmp "$out/companion.sha256" -
cp "$work/current/library-check/manifest.json" "$out/"
python3 -I tools/release/lib/release.py glibc "$work/current" --max 2.35 --tmp "$work"
python3 -I tools/release/lib/release.py scan "$work/current" --tmp "$work"

# Use a different product build that can still carry this tree's mod API.
# Removing the manifest must not turn it into a matching development checker.
other=$(bash tools/release/version.sh dev 1)
if [[ "$version" == "$other" ]]; then other=$(bash tools/release/version.sh dev 2); fi
bash "$tool" stage "$work/different" --version "$other" --skip-windows --artifacts "$work/other-build"
bash "$tool" check "$work/different" "$other" --platforms linux-x86_64
"$work/different/library-check/Kiln.LibraryCheck" --identity
bash mods/samples/Community/Local/pack.sh "$work/quotes"
bash mods/samples/Community/Local/pack-blocks.sh "$work/blocks"
cargo test --locked -p kiln-cli --test libraries -- --ignored --exact \
    staged_companion_archive_runs_real_install_verify_blocks_and_refuses_missing_or_mismatched --nocapture \
    2>&1 | tee "$out/pair.log"
grep -F 'test result: ok. 1 passed' "$out/pair.log"
for group in quotes blocks; do
    (cd "$work/$group" && sha256sum -c checksums.sha256)
done
