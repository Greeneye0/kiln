#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The site's wiki pages and its list of known problems, as the assistant's data has them (sdk/kiln-mcp-data-*.zip): out of the newest main of
the site's clone that the private file names (site.repo, and site.folder when the site is a folder of it). Nothing else of the site leaves this machine.

    site-pages.py             brings them: site/src/content/kiln-wiki/**, site/public/kiln/known-issues.json
    site-pages.py --verify    they are the site's files, and all of them are there"""
import io
import json
import os
import subprocess
import sys
import tarfile

sys.path.insert(0, "tools/pipe")
import release  # noqa: E402
from formats import PipeError  # noqa: E402

PAGES, ISSUES = "src/content/kiln-wiki", "public/kiln/known-issues.json"


def main(args):
    if args not in ([], ["--verify"]):
        sys.exit(__doc__)
    p, out = release.private(), f"{os.environ['PIPE_OUT']}/site"
    git = ["git", "-C", os.path.expanduser(p["site.repo"])]
    env = {**os.environ, "GIT_TERMINAL_PROMPT": "0", **({"HOME": os.path.expanduser(p["home"])} if p.get("home") else {})}

    def run(*a, data=None):
        r = subprocess.run([*git, *a], capture_output=True, input=data, env=env)
        if r.returncode:
            raise PipeError(f"site-pages: git {a[0]} in site.repo: {r.stderr.decode('utf-8', 'replace').strip()}", "INFRA")
        return r.stdout

    if not args:
        run("fetch", "-q", p["site.remote"], p["site.main"])
        commit = run("rev-parse", "FETCH_HEAD").decode().strip()
        os.makedirs(out)
        inside = f"{p['site.folder']}/" if p.get("site.folder") else ""
        with tarfile.open(fileobj=io.BytesIO(run("archive", commit, inside + PAGES, inside + ISSUES))) as t:
            members = [m for m in t.getmembers() if m.name.startswith(inside)]
            for m in members:
                m.name = m.name.removeprefix(inside)
            t.extractall(out, members, filter="data")
        print(f"the site's pages at {commit[:12]}")   # not into a file: the data changes when a page does, not with every commit there
    here = sorted(os.path.relpath(os.path.join(d, n), out) for d, _, names in os.walk(out) for n in names)
    if not any(x.startswith(f"{PAGES}/") for x in here) or ISSUES not in here:
        sys.exit(f"site-pages: there is no {ISSUES if ISSUES not in here else PAGES} in the site's main")
    with open(f"{out}/{ISSUES}", encoding="utf-8") as f:
        json.load(f)
    blobs = run("hash-object", "--no-filters", "--stdin-paths", data="".join(f"{out}/{x}\n" for x in here).encode())
    known = run("cat-file", "--batch-check", data=blobs).decode().splitlines()
    other = [x for x, line in zip(here, known, strict=True) if not line.split()[1:2] == ["blob"]]
    if other:
        sys.exit(f"site-pages: {other[0]} is no file of the site")
    print(f"{len(here)} files")


if __name__ == "__main__":
    try:
        main(sys.argv[1:])
    except PipeError as e:
        release.report(e.verdict, str(e))
        sys.exit(str(e))
