#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The commits a release makes, written with git's own objects: no working tree is touched, and the same receipt always gives
the same commit, so a step that was killed makes it again instead of a second one.

  publish_git.py closing REPO TOP MAIN VERSION DAY MADE AUTHOR OUT RELEASE   the roadmap says "released", the next changes are compared with the
                                                                         API of the folder RELEASE, and the next release's labs with its programs
  publish_git.py public PRIVATE COMMIT REPO BASE VERSION MADE AUTHOR OUT PATTERN…   the public site gets the listed files
  publish_git.py check-public PRIVATE COMMIT REPO BASE NEW
  publish_git.py words NAME=REPO:REMOTE:FROM..TO… -- FILE…               no such word in texts and in commits that REMOTE does not have
  publish_git.py onto REPO TIP COMMIT VERSION MADE AUTHOR                 what a branch at TIP gets so that it holds COMMIT
The two checks read their lists from the private file themselves: a command line shows in the machine's process list.
"""
import json
import os
import re
import subprocess
import sys
import tempfile

sys.dont_write_bytecode = True
HERE = os.path.dirname(os.path.realpath(__file__))
sys.path.insert(0, f"{HERE}/../../pipe")
import release  # noqa: E402

ROADMAP, API, LAST = "tools/release/roadmap/roadmap.json", "pipeline/checks/api.toml", "pipeline/checks/last-release.toml"
SHIPPED, UNSHIPPED, LEDGER, MODS = "PublicAPI.Shipped.txt", "PublicAPI.Unshipped.txt", "managed/api-history.tsv", "managed/Kiln.Api/Mods.cs"
INDEX = "agent/skills/kiln-modding/references/api-index/INDEX.md"
RELEASE_FORM = re.compile(rb"^- This copy is the release form for mod API .*\n", re.M)  # RELEASE_LINE of tools/docs-site/api_index.py
UPCOMING = re.compile(rb"^(- .*? )`upcoming`(?= \xe2\x80\x94 |$)")   # a native row's mark there


class Fail(Exception):
    pass


class Git:
    def __init__(self, repo, author="", made=""):
        self.repo = repo
        self.env = {k: v for k, v in os.environ.items() if not k.startswith("GIT_")}
        if author:
            m = re.fullmatch(r"(.+?) <([^<>]+)>", author)
            if not m:
                raise Fail("author in the private file must be \"Name <address>\"")
            for who in ("AUTHOR", "COMMITTER"):
                self.env.update({f"GIT_{who}_NAME": m[1], f"GIT_{who}_EMAIL": m[2], f"GIT_{who}_DATE": made})

    def __call__(self, *args, data=None, ok=(0,), raw=False, **env):
        r = subprocess.run(["git", "-C", self.repo, *args], input=data, capture_output=True, env={**self.env, **env})
        if r.returncode not in ok:
            raise Fail(f"git {' '.join(args)[:120]} failed: {r.stderr.decode(errors='replace').strip()[-400:]}")
        return r.stdout if raw else r.stdout.decode("utf-8", "surrogateescape").strip()

    def has(self, commit):
        return subprocess.run(["git", "-C", self.repo, "cat-file", "-e", f"{commit}^{{commit}}"], capture_output=True, env=self.env).returncode == 0

    def holds(self, old, new):
        """Is `old` in the history of `new`?"""
        return subprocess.run(["git", "-C", self.repo, "merge-base", "--is-ancestor", old, new], capture_output=True, env=self.env).returncode == 0

    def files(self, commit):
        out = {}
        for line in self("ls-tree", "-r", "-z", "--full-tree", commit).split("\0"):
            if line:
                meta, path = line.split("\t", 1)
                mode, _, blob = meta.split()
                out[path] = (mode, blob)
        return out

    def commit(self, base, changes, message, *more_parents):
        """`base` with {path: (mode, blob) or None} changed, as a commit. `base` itself if that changes nothing."""
        with tempfile.TemporaryDirectory() as tmp:
            index = {"GIT_INDEX_FILE": f"{tmp}/index"}
            self("read-tree", base, **index)
            lines = "".join(f"{mode} {blob}\t{path}\0" if new else f"0 {'0' * 40}\t{path}\0"
                            for path, new in sorted(changes.items()) for mode, blob in [new or ("", "")])
            self("update-index", "-z", "--index-info", data=lines.encode("utf-8", "surrogateescape"), **index)
            tree = self("write-tree", **index)
        if tree == self("rev-parse", f"{base}^{{tree}}") and not more_parents:
            return base
        parents = [x for p in (base, *more_parents) for x in ("-p", p)]
        return self("commit-tree", tree, *parents, "-F", "-", data=message.encode())


def keep(out, value):
    with open(out, "w", encoding="utf-8") as f:
        json.dump(value, f)
    print(json.dumps(value))


def merged(git, one, other, message, by_hand):
    """Both as one commit, `one` first. Nobody is asked anything: what does not merge by itself is a person's to do."""
    r = subprocess.run(["git", "-C", git.repo, "merge-tree", "--write-tree", "--name-only", one, other], capture_output=True, text=True, env=git.env)
    if r.returncode:
        raise Fail(f"{by_hand[0]} ({', '.join(x for x in r.stdout.split(chr(10) * 2)[0].splitlines()[1:6])}): {by_hand[1]}")
    return git("commit-tree", r.stdout.split()[0], "-p", one, "-p", other, "-F", "-", data=message.encode())


def onto(repo, tip, commit, version, made, author):
    git = Git(repo, author, made)
    if git.holds(tip, commit):
        print(commit)
    elif git.holds(commit, tip):
        print(tip)
    else:  # somebody pushed since "go"; the release is public, so it is not prepared again
        print(merged(git, tip, commit, f"Merge the release of Kiln {version}\n",
                     ("the branch moved since \"go\" and does not merge with the release's commit by itself",
                      f"merge {commit[:12]} into it by hand in {repo}, push that, then start the same command again")))


def ship_api(git, top, base, version):
    """`base` with this release's API as shipped, by `api-gate.sh promote`: the lines that Unshipped.txt has at `top`, the commit that was built,
    go into Shipped.txt and into the ledger. A line that main got since then is in no release and stays where it is. The index says for each
    entry since which mod API it is there, and that is the same before and after: only its line about the release's form goes. A release that keeps
    the number of the one before has no such line, and its new native rows (new managed API needs a new number) are "upcoming" until now."""
    built, files = git.files(top), git.files(base)
    blob = lambda commit, p: git("cat-file", "blob", f"{commit}:{p}", raw=True)  # noqa: E731
    record = lambda p, name: p.startswith("managed/") and p.endswith(f"/{name}")  # noqa: E731
    if LEDGER in files and f"\t{version}\t".encode() in blob(base, LEDGER):
        return base  # main has it already
    changes = {}
    with tempfile.TemporaryDirectory() as tmp:
        for commit, names in ((base, [p for p in files if record(p, SHIPPED) or p == LEDGER]),
                              (top, [p for p in built if record(p, UNSHIPPED) or p == MODS or p.startswith("native/core/abi/")])):
            for p in names:
                os.makedirs(os.path.dirname(f"{tmp}/{p}"), exist_ok=True)
                with open(f"{tmp}/{p}", "wb") as f:
                    f.write(blob(commit, p))
        r = subprocess.run([sys.executable, "-I", f"{HERE}/apigate.py", "--repo", tmp, "promote", "--release", version], capture_output=True, text=True)
        if r.returncode:
            raise Fail(f"api-gate.sh promote: {(r.stderr or r.stdout).strip()}")
        print(r.stdout.strip())
        native = INDEX.replace("INDEX.md", "native")
        came = {x for p in built if p.startswith(native) for x in blob(top, p).splitlines() if UPCOMING.match(x)}
        api = re.search(rb'ApiVersion = "([^"]+)"', blob(top, MODS))[1] if came else b""
        for p in files:
            old = new = None
            if record(p, SHIPPED) or p == LEDGER:
                old = blob(base, p)
                with open(f"{tmp}/{p}", "rb") as f:
                    new = f.read()
            elif record(p, UNSHIPPED) and p in built:
                old, went = blob(base, p), {x.strip() for x in blob(top, p).splitlines()} - {b"", b"#nullable enable"}
                new = b"".join(x for x in old.splitlines(keepends=True) if x.strip() not in went)
            elif p == INDEX:
                old = blob(base, p)
                new = RELEASE_FORM.sub(b"", old)
            elif p.startswith(native) and came:
                old = blob(base, p)
                new = b"".join(UPCOMING.sub(rb"\1`" + api + b"`", x) if x.rstrip(b"\r\n") in came else x for x in old.splitlines(keepends=True))
            if new != old:
                changes[p] = (files[p][0], git("hash-object", "-w", "--stdin", data=new))
    return git.commit(base, changes, f"api: ship the API of {version}\n")


def closing(repo, top, main, version, day, made, author, out, folder):
    git = Git(repo, author, made)
    for c in (top, main):
        if not git.has(c):
            raise Fail(f"{c[:12]} is not in the local clone of Kiln: git fetch there")
    base = top
    if not git.holds(main, top):  # others' work landed after the build: it stays, the release is merged into it
        base = merged(git, main, top, f"Merge the release of Kiln {version}\n",
                      ("main moved after the build and does not merge with it by itself", "merge main into the release branch by hand, then prepare again"))
    base = ship_api(git, top, base, version)
    there = [p for p in (ROADMAP, API, LAST) if p in git.files(base)]
    with tempfile.TemporaryDirectory() as tmp:
        for p in there:
            os.makedirs(os.path.dirname(f"{tmp}/{p}"), exist_ok=True)
            with open(f"{tmp}/{p}", "wb") as f:
                f.write(git("cat-file", "blob", f"{base}:{p}", raw=True))
        run, folder = f"{HERE}/../../../pipeline/run", os.path.abspath(folder)
        pins = ((API, f"{run}/api-baseline.py", f"{folder}/sdk/Kiln.Api.{version}.nupkg"), (LAST, f"{run}/last-release.py", folder))   # each compares itself with the roadmap
        for script, *args in ((f"{HERE}/../roadmap.py", "--source", f"{tmp}/{ROADMAP}", "ship", version, "--date", day),
                              *(x for p, script, new in pins if p in there for x in ((script, "--set", new), (script,)))):
            r = subprocess.run([sys.executable, "-I", script, *args], capture_output=True, text=True, cwd=tmp)
            if r.returncode:
                raise Fail(f"{os.path.basename(script)} {args[0] if args else ''}: {(r.stderr or r.stdout).strip()}")
        changes = {p: ("100644", git("hash-object", "-w", f"{tmp}/{p}")) for p in there}
    commit = git.commit(base, changes, f"Kiln roadmap: {version} released\n")
    git("update-ref", f"refs/pipe/release/{version}", commit)
    keep(out, {"commit": commit, "base": base, "main": main, "day": day})


def listed(git, commit, patterns):
    return {p: v for p, v in git.files(commit).items() if any(re.search(x, p) for x in patterns)}


def public(private, commit, repo, base, version, made, author, out, *patterns):
    """File by file, never commit by commit: nothing of the private history gets near the public clone. commit is COMMIT, or COMMIT:FOLDER when
    the site is a folder of its repository; the files have their names inside it then."""
    src, git = Git(private), Git(repo, author, made)
    if not git.has(base):
        raise Fail(f"{base[:12]} is not in the local clone of the public site: git fetch there")
    want, have = listed(src, commit, patterns), listed(git, base, patterns)
    changes = {p: None for p in have if p not in want}
    for p, (mode, blob) in want.items():
        if have.get(p) != (mode, blob):
            if git("hash-object", "-w", "--stdin", data=src("cat-file", "blob", blob, raw=True)) != blob:
                raise Fail(f"{p} did not arrive as it is")
            changes[p] = (mode, blob)
    new = git.commit(base, changes, f"Kiln {version}: release data, roadmap, release notes, the agent skill\n")
    git("update-ref", f"refs/pipe/release/{version}", new)
    keep(out, {"private": commit.partition(":")[0], "public": new, "files": len(changes)})


def check_public(private, commit, repo, base, new, patterns, unlisted):
    """check-site-public: what would be pushed to the public site is made of the listed files only, byte for byte. commit is as in public()."""
    src, git = Git(private), Git(repo)
    bad = []
    if git.has(commit.partition(":")[0]):
        bad.append(("", "the private site's commits are in the public clone: a push could take them along. Make a fresh clone of the public site"))
    if new != base and git("rev-list", "--parents", "-n", "1", new).split()[1:] != [base]:
        bad.append(("", f"{new[:12]} is not one commit on the public main {base[:12]}"))
    want, have, old = listed(src, commit, patterns), git.files(new), git.files(base)
    for p in sorted(set(have) | set(old)):
        if have.get(p) != old.get(p) and not any(re.search(x, p) for x in patterns):
            bad.append((p, "it changes, but it is not on the list of public files"))
    for p, v in sorted(want.items()):
        if have.get(p) != v:
            bad.append((p, "it is not byte for byte the private site's"))
    for p in sorted(have):
        if have[p] != old.get(p) or p in want:
            text = git("cat-file", "blob", have[p][1], raw=True).decode("utf-8", "replace")
            bad += [(p, f"it names an unlisted page (entry {i} of public.unlisted)") for i, x in enumerate(unlisted, 1) if re.search(x, text, re.I)]
    return bad


def _reasons(v):
    """Why somebody accepted something, wherever a receipt has it."""
    own = [v["reason"]] if isinstance(v, dict) and "reason" in v else []
    return own + [x for one in (v.values() if isinstance(v, dict) else v if isinstance(v, list) else ()) for x in _reasons(one)]


def words(lists, ranges, files):  # lists: {"attribution": [pattern…], "banned": …, "unpublished": …}
    """check-commit-words. A finding never repeats the word: the lists are private, and what a check prints gets copied around."""
    texts = []
    for r in ranges:
        name, rest = r.split("=", 1)
        repo, remote, span = rest.rsplit(":", 2)
        git = Git(repo)
        texts += [(f"commit {c[:12]} of {name}", git("show", "-s", "--format=%B", c), True) for c in git("rev-list", span, "--not", f"--remotes={remote}").split()]
    for path in files:
        with open(path, encoding="utf-8") as f:
            text = f.read()
        if os.path.basename(path) == "receipt.json":   # its lists of files and steps are names that the build gave, not words that a person wrote
            named, all_ = ("files", "inputs", "steps", "checked", "pc-checks"), json.loads(text)
            text = json.dumps({**{k: v for k, v in all_.items() if k not in named}, "accepted": _reasons([all_.get(k) for k in named])}, ensure_ascii=False, indent=1)
        texts.append((os.path.basename(path), text, False))
    bad = []
    for where, text, message in texts:
        for kind in ("attribution", "banned", "unpublished"):
            if kind == "attribution" and not message:
                continue
            for i, x in enumerate(lists[kind], 1):
                bad += [(where, f"line {n} matches entry {i} of words.{kind}") for n, line in enumerate(text.splitlines(), 1) if re.search(x, line, re.I)]
    print(f"{len(texts)} texts looked at: {sum(m for *_, m in texts)} commit messages, {len(files)} files")
    return bad


def findings(bad, what):
    for where, text in bad:
        print(f"{where or what}: {text}")
    if bad:
        release.report("FAIL", f"{bad[0][0] or what}: {bad[0][1]}" + (f" (and {len(bad) - 1} more)" if bad[1:] else ""),
                       [{"file": w, "message": t} if w else {"message": t} for w, t in bad])
        return 1
    return 0


def main(argv):
    what, *a = argv
    if what == "closing":
        closing(*a)
    elif what == "public":
        public(*a)
    elif what == "check-public":
        p = release.private()
        return findings(check_public(*a, p["public.files"], p.get("public.unlisted", [])), "the public site's commit")
    elif what == "words":
        p, i = release.private(), a.index("--")
        return findings(words({k: p[f"words.{k}"] for k in ("attribution", "banned", "unpublished")}, a[:i], a[i + 1:]), "")
    elif what == "onto":
        onto(*a)
    else:
        raise Fail(f"publish_git.py {what}: unknown")
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main(sys.argv[1:]))
    except (Fail, release.PipeError) as e:
        release.report("FAIL", str(e))
        print(f"REFUSE: {e}", file=sys.stderr)
        sys.exit(1)
