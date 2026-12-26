#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The API since the last release, as the record of it says (managed/**/PublicAPI.*.txt): nothing that was shipped is gone, and new API has a
higher number. These are api-gate.sh's `removed` and `version-rule`. They read the last release out of git, by its tag, and a step has no git: so
this runs in the clone of Kiln that the private file names (kiln.repo). It brings the newest tags there and changes nothing else.

    gate-api-record.py [--verify]    the same question both times"""
import os
import subprocess
import sys

sys.path.insert(0, "tools/pipe")
import release  # noqa: E402
from formats import PipeError  # noqa: E402


def main(args):
    if args not in ([], ["--verify"]):
        sys.exit(__doc__)
    p, commit = release.private(), os.environ["PIPE_COMMIT"]
    clone = os.path.expanduser(p["kiln.repo"])
    env = {**os.environ, "GIT_TERMINAL_PROMPT": "0", "KILN_API_GATE_REPO": clone, **({"HOME": os.path.expanduser(p["home"])} if p.get("home") else {})}

    def git(*a):
        return subprocess.run(["git", "-C", clone, *a], capture_output=True, text=True, env=env)
    r = git("fetch", "-q", "--tags", p["kiln.remote"])   # GitHub makes a release's tag when it is published
    if r.returncode:
        raise PipeError(f"gate-api-record: the tags of {p['kiln.remote']} cannot be fetched into kiln.repo: {r.stderr.strip()}", "INFRA")
    if git("cat-file", "-e", f"{commit}^{{commit}}").returncode:
        raise PipeError(f"gate-api-record: kiln.repo has no {commit[:12]}, the commit that is built: fetch it there", "INFRA")
    before = commit if "-beta." in os.environ["KILN_RELEASE_NAME"] else f"{commit}^"   # built again after it was published, a release has its own tag
    last = git("describe", "--tags", "--abbrev=0", "--match", "v*", "--exclude", "v*-beta.*", before).stdout.strip()
    if not last:
        sys.exit("gate-api-record: no release has a tag before this commit, so there is nothing to compare its API with")
    for what, why in (("removed", f"API that {last} shipped is gone: mods are built with it"), ("version-rule", "new API needs a higher number: tools/release/api-gate.sh bump-api")):
        code = subprocess.run(["tools/release/api-gate.sh", what, last, commit], env=env).returncode
        if code:
            sys.exit(f"gate-api-record: {why}")


if __name__ == "__main__":
    try:
        main(sys.argv[1:])
    except PipeError as e:
        release.report(e.verdict, str(e))
        sys.exit(str(e))
