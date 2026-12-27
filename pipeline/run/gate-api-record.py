#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The API since the last release, as the record of it says (managed/**/PublicAPI.*.txt): nothing that was shipped is gone, and new API has a
higher number. These are api-gate.sh's `removed` and `version-rule`. They read the last release out of git, by its tag, and a step has no git: so
this runs in the clone of Kiln that the private file names (kiln.repo). It brings the newest tags there and changes nothing else.

    gate-api-record.py [--verify]    the same question both times"""
import os
from pathlib import Path
import subprocess
import sys
import tempfile

sys.path.insert(0, "tools/pipe")
import release  # noqa: E402
from formats import PipeError  # noqa: E402


def predecessors(p, git, clone, commit, env):
    """Stable cuts must compare the resolved commits, including a launcher-only release before the last full SDK."""
    name = os.environ["KILN_RELEASE_NAME"]
    beta = "-beta." in name
    args = ["--repo", clone, "--commit", commit, "--version", name]
    guard = [sys.executable, "-I", "tools/release/lib/release_guard.py"]
    if not beta:
        applies = subprocess.run([*guard, "applies", *args], env=env, text=True, stdout=subprocess.PIPE)
        if applies.returncode or not applies.stdout.startswith(("legacy:", "stable:")):
            sys.exit("gate-api-record: cannot tell if this release ships the stable API")
        print(applies.stdout, end="", flush=True)
        if applies.stdout.startswith("stable:"):
            packages = list(Path(os.environ["PIPE_DEP"], "api-baseline").glob("*.nupkg"))
            if len(packages) != 1:
                sys.exit("gate-api-record: api-baseline must supply one pinned Kiln.Api package")
            if p.get("build.releases"):
                args += ["--releases", os.path.expanduser(p["build.releases"])]
            with tempfile.TemporaryDirectory() as work:
                check = [*guard, "check", *args, "--origin", "--remote", p["kiln.remote"], "--baseline", str(packages[0]),
                         "--candidate", os.getcwd(), "--work", work]
                if subprocess.run(check, env=env).returncode:
                    sys.exit("gate-api-record: the stable release check failed")
                lines = Path(work, "result").read_text().splitlines()
                previous, = [line.split("=", 1)[1] for line in lines if line.startswith("previous_commit=")]
                return [previous, *(line.split()[1] for line in lines if line.startswith("also_compare="))]
    before = commit if beta else f"{commit}^"   # a rebuild may already have its own tag
    last = git("describe", "--tags", "--abbrev=0", "--match", "v*", "--exclude", "v*-beta.*", before).stdout.strip()
    if not last:
        sys.exit("gate-api-record: no release has a tag before this commit, so there is nothing to compare its API with")
    return [last]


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
    for last in predecessors(p, git, clone, commit, env):
        for what, why in (("removed", f"API that {last} shipped is gone: mods are built with it"), ("version-rule", "new API needs a higher number: tools/release/api-gate.sh bump-api")):
            if subprocess.run(["tools/release/api-gate.sh", what, last, commit], env=env).returncode:
                sys.exit(f"gate-api-record: {why}")


if __name__ == "__main__":
    try:
        main(sys.argv[1:])
    except PipeError as e:
        release.report(e.verdict, str(e))
        sys.exit(str(e))
