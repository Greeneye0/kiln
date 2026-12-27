# SPDX-License-Identifier: MIT
"""python3 -m tests test_graph: one file of tests. In a step it also says in $PIPE_REPORT how many ran, so that none at all is not green."""
import collections
import json
import os
import sys
import unittest


def main():
    r = unittest.TextTestRunner(verbosity=2).run(unittest.defaultTestLoader.loadTestsFromName(f"tests.{sys.argv[1]}"))
    if os.environ.get("PIPE_REPORT"):
        report = {"tests": {"run": r.testsRun - len(r.skipped), "skipped": len(r.skipped), "why": dict(collections.Counter(why for _, why in r.skipped))},
                  "findings": [{"test": str(t), "message": text.strip().splitlines()[-1]} for t, text in [*r.failures, *r.errors]]}
        with open(os.environ["PIPE_REPORT"], "w", encoding="utf-8") as f:
            json.dump(report, f)
    return 0 if r.wasSuccessful() else 1


if __name__ == "__main__":
    sys.exit(main())
