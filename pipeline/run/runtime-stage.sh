#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# The runtime as it goes into a bundle: a folder per component, from the outputs of the other steps, by
# tools/package/stage.sh --no-build, which checks that every part is there.
. pipeline/run/runtime-env.sh
for part in "$PIPE_DEP"/*/; do
  [[ $(basename "$part") == fetch-* ]] && continue
  cp -a "$part/." "$KILN_OUT/"
  chmod -R u+w "$KILN_OUT"   # the inputs are read only, and so would be the folders that the next part goes into
done
install -D -m 644 "$PIPE_DEP"/fetch-python-win/*.zip "$src/.cache/python-win-x64/python.zip"
install -D -m 644 "$PIPE_DEP"/fetch-dotnet-win/*.zip "$src/.cache/dotnet-win-x64/runtime.zip"
"$src/tools/package/fetch-dotnet.sh"
# plugins.py also asks whether third_party/shroudforge is checked out, by its build script. This step gets what was built from it instead
# (third-party-shroudforge), so that it can run where there is no checkout. Without that build the stage is refused as ever.
if [[ -s $KILN_OUT/shroudforge-build/shroudforge/shroudforge-runtime.dll ]]; then
  install -D -m 755 /dev/null "$src/third_party/shroudforge/kiln/build.sh"
fi
"$src/tools/package/stage.sh" "$work/stage" --no-build
cp -a "$work/stage/." "$PIPE_OUT/"
