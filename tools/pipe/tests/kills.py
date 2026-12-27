# SPDX-License-Identifier: MIT
"""Kills every publish step at 20 moments or more and starts it again. The world must then look exactly as if nobody had killed it: one upload,
one tag, one release, nothing half done. The kills_*.py take one part each, so they can run beside each other."""
import concurrent.futures
import hashlib
import json
import os
import re
import tempfile
import unittest

from tests.world import KINDS, V, World, read, run

import release

TRIES, WORKERS = 20, int(os.environ.get("KILL_WORKERS") or os.environ.get("PIPE_CORES") or 4)
ONLY = os.environ.get("KILL_ONLY")   # one step's name, while somebody works on its script
READY = ("publish-closing", "publish-site-commit", "publish-branch", "publish-draft", "publish-upload", "publish-site-stage", "publish-nexus-ready", "publish-before")
GO = ("publish-folder", "publish-github", "publish-manifests", "publish-feed", "publish-api", "publish-mcp", "publish-site", "publish-main", "publish-site-source",
      "publish-image", "publish-nexus-launcher-linux", "publish-nexus-runtime", "publish-nexus-page", "publish-tidy", "publish-symbols")
UNDO = ("publish-undo-manifests", "publish-undo-github", "publish-undo-image", "publish-undo-site", "publish-undo-links")
ORDER = (*READY, *GO, *UNDO)  # of the six Nexus files two: one that gets a new version, one that is new. The script is the same for all
PARTS = {"drafts": ("publish-closing", "publish-draft"), "hidden": ("publish-upload", "publish-before"), "public": ("publish-folder", "publish-api"),
         "sites": ("publish-mcp", "publish-image"), "nexus": ("publish-nexus-launcher-linux", "publish-symbols"), "undo": (UNDO[0], UNDO[-1])}


def picture(w):
    """Everything anybody outside can see, without times and running numbers."""
    out = {}
    for top in ("web", "live", "archive", "kept-symbols"):
        for base, dirs, files in os.walk(f"{w.base}/{top}"):
            for n in [*files, *(d for d in dirs if os.path.islink(f"{base}/{d}"))]:
                p = f"{base}/{n}"
                with open(p, "rb") if not os.path.islink(p) else open(os.devnull, "rb") as f:
                    data = f.read()
                if n == "feed.json":
                    data = re.sub(rb'"updatedAt": "[^"]*"', b"", data)
                out[os.path.relpath(p, w.base)] = f"-> {os.readlink(p)}" if os.path.islink(p) else hashlib.sha256(data).hexdigest()
    hub = json.loads(read(f"{w.base}/github/state.json"))
    out["github"] = [{**{k: v for k, v in r.items() if k != "id"}, "assets": sorted((a["name"], a["state"], a["digest"]) for a in r["assets"])} for r in hub["releases"]]
    out["tags"] = hub["tags_made"]
    for name in ("kiln", "site", "public"):
        out[f"git {name}"] = run("git", "-C", f"{w.base}/remote/{name}.git", "for-each-ref", "--format=%(refname) %(objectname)")
    out["nexus files"] = {f["name"]: f["versions"] for f in w.nexus.files}
    out["nexus texts"] = (w.nexus.description, [c["version"] for c in w.nexus.changelogs])
    out["nexus errors"] = list(w.nexus.errors)
    out["registry"] = {tag: w.image(tag) for (_, tag) in w.registry.manifests if not tag.startswith("sha256:")}
    folder = f"{w.state}/{V}/{w.receipt[:12]}"
    out["prepared"] = sorted(os.path.relpath(f"{base}/{n}", folder) for base, _, files in os.walk(folder) for n in files if not n.endswith(".tmp"))
    return out


def moments(count, wall):
    """Every call to the outside (before it, and after it took effect), none left out: the one right after an upload arrived is what this is
    for. And between them by the clock, until there are 20."""
    rest = max(TRIES - count, 0)
    return [("at", i) for i in range(1, count + 1)] + [("after", round(wall * i / (rest + 1), 3)) for i in range(1, rest + 1)]


class Kills(unittest.TestCase):
    """setUpClass makes a world whose receipt is written and nothing else, and the steps."""

    @classmethod
    def setUpClass(cls):
        tmp = tempfile.TemporaryDirectory(prefix="pipe-test-", ignore_cleanup_errors=True)
        cls.addClassCleanup(tmp.cleanup)
        cls.tmp = tmp.name
        first = World(f"{tmp.name}/first")
        fresh = first.keep(f"{tmp.name}/fresh")
        first.prepare()
        cls.w = World(f"{tmp.name}/w", like=fresh)
        cls.addClassCleanup(cls.w.close)
        cls.w.receipt = first.receipt
        kept = f"{cls.w.state}/{V}/{first.receipt[:12]}"
        os.makedirs(kept)
        run("cp", "-a", f"{first.state}/{V}/{first.receipt[:12]}/in", kept)
        cls.state = release.State(cls.w.state, V)
        cls.rid = release.load_receipt(f"{kept}/in/receipt.json")[1]
        cls.state.note("receipt", receipt=cls.rid)
        cls.state.note("prepare", receipt=cls.rid)
        cls.w.lay_in()
        cls.steps = cls.w.graph().steps
        cls.at, cls.kept = 0, {}   # how far self.w is in ORDER; {step: the world right before it}
        first.close()

    def kill(self, part):
        """Runs everything before this part untouched, then kills each step of the part."""
        first, last = PARTS[part]
        self.before(first)
        self.kill_all(ORDER[ORDER.index(first):ORDER.index(last) + 1])

    def before(self, name):
        """The world as it is when this step begins."""
        while name not in self.kept:
            n = ORDER[self.at]
            if n not in self.kept:
                self.enter(n)
                self.kept[n] = self.w.keep(f"{self.tmp}/before-{n}")
            if n != name:
                self.pass_(n)
        return self.kept[name]

    def pass_(self, n):
        """This step, untouched. Returns its seconds."""
        verdict, said, wall = self.w.step(self.steps[n])
        self.assertEqual("PASS", verdict, f"{n}: {said}")
        type(self).at += 1
        return wall

    def enter(self, name):
        if name == GO[0]:
            self.state.note("ready", receipt=self.rid)
            self.state.note("go", receipt=self.rid, by="test", checkout=self.w.kiln, steps=list(GO))
        elif name == UNDO[0]:
            self.state.note("undo", receipt=self.rid, by="test")

    def kill_all(self, names):
        """Each step in turn: once untouched, for its picture and its moments; then its kills, each in a copy of the world before it."""
        tasks, bad = [], []
        for n in names:
            kept, wall = self.before(n), self.pass_(n)
            seen, count = picture(self.w), len(self.w.moments)
            if ONLY in (None, n):
                tasks += [(n, kept, seen, how, at) for how, at in moments(count, wall)]
        worlds = [World(f"{self.tmp}/copy{i}", like=tasks[0][1]) for i in range(WORKERS)]
        for w in worlds:
            self.addCleanup(w.close)

        def one(w, task):
            n, kept, seen, how, at = task
            for _ in range(8):
                w.take(kept)
                first, said, _ = w.step(self.steps[n], **{"kill_at" if how == "at" else "kill_after": at})
                if first == "STOPPED" or how == "at":
                    break
                at *= 0.7  # it had ended before the kill came: that is no try, so earlier
            again, said, _ = w.step(self.steps[n])
            now = picture(w)
            wrong = {k: (seen.get(k), now.get(k)) for k in {*seen, *now} if seen.get(k) != now.get(k)}
            if again != "PASS" or wrong or first != "STOPPED":
                bad.append(f"{n} killed {how} {at} ({first}), again: {again} {said if again != 'PASS' else ''}\n   " + "\n   ".join(f"{k}: {str(a)[:300]} != {str(b)[:300]}" for k, (a, b) in wrong.items()))

        with concurrent.futures.ThreadPoolExecutor(WORKERS) as pool:
            # each world takes every WORKERS-th task: no two tries share one
            done = [pool.submit(lambda i=i: [one(worlds[i], t) for t in tasks[i::WORKERS]]) for i in range(WORKERS)]
            for d in done:
                d.result()
        print(f"\n{len({t[0] for t in tasks})} steps, {len(tasks)} kills, each in the middle of its step; {len(bad)} worlds differ")
        self.assertEqual([], bad, "\n".join(bad[:8]))

    def versions(self, w=None):
        """How many versions of this release each Nexus file got."""
        had = {"launcher-linux": 5, "launcher-windows": 5, "sdk": 5}
        now = {f["name"]: f["versions"] for f in (w or self.w).nexus.files}
        return {k: now.get(KINDS[k][1], 0) - had.get(k, 0) for k in KINDS}
