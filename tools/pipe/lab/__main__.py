# SPDX-License-Identifier: MIT
"""python3 -I tools/pipe/lab check ...: what `pipe lab` does, before `pipe` itself is there."""
from pathlib import Path
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
sys.path[:] = [p for p in sys.path if Path(p).resolve() != Path(__file__).resolve().parent]  # else `judge`, `parts` ... would be modules of their own

from lab import cli  # noqa: E402

sys.exit(cli.main(sys.argv[1:]))
