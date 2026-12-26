#!/usr/bin/env bash
# The folder is this version's: no file name carries another version of Kiln. (Its notes: check-release-data.sh.)
set -euo pipefail
source pipeline/run/release-version.sh
bad=0
# what stands behind kiln, Kiln.Api, kiln-launcher_ … and looks like a version
while IFS=$'\t' read -r file other; do
  echo "$file carries the version $other, and this is $name"; bad=1
done < <(cut -c67- "$PIPE_IN/release/SHA256SUMS" | grep -v '^sdk/api/\|^samples/' | python3 -I -c '
import re, sys
version, name = sys.argv[1:]
for line in sys.stdin:
    for v in re.findall(r"(?i)kiln[A-Za-z.-]*[._-](\d+\.\d+\.\d+(?:-(?:dev|beta)[.\d]*\d)?(?:-beta\.\d+)?)", line.rsplit("/", 1)[-1]):
        if v not in (version, name) and not line.endswith(".vsix\n"):   # the extension has a version of its own
            print(line.strip(), v, sep="\t")' "$version" "$name")
((bad == 0)) && echo "every file is $name's"
exit "$bad"
