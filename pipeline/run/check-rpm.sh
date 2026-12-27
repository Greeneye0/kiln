#!/usr/bin/env bash
# The rpm holds the launcher where a Fedora or openSUSE system looks for it.
set -euo pipefail
python3 -I - tools/release/lib/release.py "$PIPE_IN"/release/linux/*.rpm "$TMPDIR" <<'PY'
import importlib.util, os, sys, tempfile
spec = importlib.util.spec_from_file_location("release", sys.argv[1])
r = importlib.util.module_from_spec(spec)
spec.loader.exec_module(r)
with tempfile.TemporaryDirectory(dir=sys.argv[3]) as d:
    r.extract("rpm", sys.argv[2], d)
    if not any(os.path.isfile(os.path.join(base, "kiln-launcher")) and base.endswith("/usr/bin")
               for base, _, _ in os.walk(d)):
        sys.exit("rpm has no usr/bin/kiln-launcher")
PY
pipeline/run/check-updater.sh present "$PIPE_IN"/release/linux/*.rpm
