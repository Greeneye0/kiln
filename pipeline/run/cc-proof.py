#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Wrong reuse is the worst that the object cache of the native build could do. This plants changes of headers in the real sources and holds
the cache against the compiler itself: exactly the units that read the header must be compiled again.

    cc-proof.py BUILD-FOLDER REPORT [PLANTS]      after a build with the launcher (native.sh proof)

What a unit reads comes from the compiler's /showIncludes, not from the lists that the cache keeps. The compiler's own dependency list names a
little more: a header that a __has_include finds and nothing includes. A change of such a one may compile its unit again. Three kinds of
change: a line more in a header; a new file of the same name where the compiler may look first, in a folder that is searched earlier or beside
a header on the way (Microsoft's compiler looks there too); and one real build after a change, with Ninja."""
import collections
import concurrent.futures
import itertools
import json
import os
import random
import re
import shlex
import shutil
import subprocess
import sys
import time

SRC = os.getcwd()
sys.path.insert(0, f"{SRC}/tools/pipe")
import cc  # noqa: E402

TMP = f"{os.environ.get('TMPDIR') or '/tmp'}/cc-proof"
NOTE = re.compile(rb"Note: including file: +(.*)")


def units(build):
    """The compiles of this build: [(arguments with the compiler, folder)]"""
    found = json.loads(subprocess.run(["ninja", "-C", build, "-t", "compdb"], check=True, capture_output=True).stdout)
    out = []
    for c in found:
        words = shlex.split(c["command"])
        at = next((i for i, w in enumerate(words) if w.endswith("/tools/pipe/cc.py")), None)
        if at is not None and os.path.exists(os.path.join(c["directory"], c["output"])):
            out.append((words[at + 1:], c["directory"]))
    return out


def reads(unit, may_fail=False):
    """The files that the compiler opens for a unit by its own word (/showIncludes), and what its dependency list has beyond them: headers
    that a __has_include found and nothing includes. None for a unit that may fail and does."""
    args, folder = unit
    os.chdir(folder)
    os.makedirs(TMP, exist_ok=True)
    dep = f"{TMP}/{os.getpid()}.d"
    args = [a for a in args if not a[1:].startswith("clang:-M") and a[:3] != "/Fo" and a not in ("/c", "-c")]
    r = subprocess.run([*args[:1], "/E", "/showIncludes", "/clang:-MD", f"/clang:-MF{dep}", *args[1:]], stdout=subprocess.DEVNULL, stderr=subprocess.PIPE)
    if r.returncode and may_fail:
        return None
    if r.returncode:
        raise SystemExit(f"cc-proof: {args[-1]} cannot be preprocessed: {r.stderr[-400:].decode(errors='replace')}")
    opened = {os.path.realpath(os.fsdecode(p.strip())) for p in NOTE.findall(r.stderr)} - {""}
    listed = {p for p in map(os.path.realpath, cc.read_list(dep)) if not p.lower().endswith(cc.SOURCES)}
    os.unlink(dep)
    return sorted(opened), sorted(listed - opened)


class Once(cc.Files):
    """Each file is looked at once by each process between two changes."""

    def look(self, path):
        if path not in self.had:
            self.had[path] = super().look(path)
        return self.had[path]


LOOK = {}


def finds(unit, change):
    """Does the cache have a result for this unit as the files are now? change: a new number after each change."""
    args, folder = unit
    os.chdir(folder)
    if (change, folder) not in LOOK:
        LOOK.clear()
        LOOK[change, folder] = files = Once(TMP)
        files.had = {}
    cache = cc.Cache(os.environ["CC_CACHE"], LOOK[change, folder])
    call = cc.cl_call(args[0], args[1:])
    return not call.why and cache.find(cache.unit(call))[0] is not None


class Planted:
    def __init__(self, path, more=b"", new=False):
        self.path, self.new, self.folders = path, new, []
        d = os.path.dirname(path)
        while new and not os.path.isdir(d):
            self.folders.append(d)
            d = os.path.dirname(d)
        os.makedirs(os.path.dirname(path), exist_ok=True)
        self.old = None if new else open(path, "rb").read()
        with open(path, "wb") as f:
            f.write((self.old or b"") + more)

    def __enter__(self):
        return self

    def __exit__(self, *_):
        if self.new:
            os.unlink(self.path)
            for d in self.folders:
                os.rmdir(d)
        else:
            with open(self.path, "wb") as f:
                f.write(self.old)


def tell(text):
    print(f"{time.strftime('%H:%M:%S')}  {text}", flush=True)


def main(build, report, plants="200"):
    dice, wrong, build = random.Random(33), [], os.path.realpath(build)
    with concurrent.futures.ProcessPoolExecutor(int(os.environ.get("PIPE_CORES", "8"))) as pool:
        every = units(build)
        name = lambda i: os.path.relpath(next(a for a in reversed(every[i][0]) if a.lower().endswith(cc.SOURCES)), SRC)
        users, askers, on_the_way = collections.defaultdict(set), collections.defaultdict(set), []
        for i, (opened, listed) in enumerate(pool.map(reads, every, chunksize=2)):
            on_the_way.append(sorted({os.path.dirname(p) for p in opened if p.startswith(f"{SRC}/")}))
            for p in opened:
                if p.startswith((f"{SRC}/", f"{build}/")):
                    users[p].add(i)
            for p in listed:
                askers[p].add(i)
        tell(f"{len(every)} units read {len(users)} headers of ours")
        changes = itertools.count()

        def ask():
            n = next(changes)
            return {i for i, found in enumerate(pool.map(finds, every, itertools.repeat(n), chunksize=8)) if not found}

        never = ask()  # nothing planted: what the cache cannot keep, whatever happens
        if len(never) > len(every) // 20:
            raise SystemExit(f"cc-proof: {len(never)} of {len(every)} units are not in the cache after the build, {name(min(never))} for one: nothing can be proven")

        def held(what, expected, may):
            got = ask() - never
            stale, needless = sorted(expected - never - got), sorted(got - expected - may)
            tell(f"{what}: {len(got)} units again, {len(stale)} taken though changed, {len(needless)} needlessly")
            if stale or needless:
                wrong.append({"change": what, "taken though changed": [name(i) for i in stale][:5], "compiled needlessly": [name(i) for i in needless][:5]})

        headers = sorted(users)
        chosen = dice.sample(headers, min(int(plants), len(headers)))
        while len(chosen) < int(plants):  # fewer headers than plants: some twice, with another change
            chosen.append(dice.choice(headers))
        hit = 0
        for n, p in enumerate(chosen):
            with Planted(p, f"\n// planted {n}\n".encode() if n % 2 else f"\n#define KILN_PLANTED_{n} {n}\n".encode()):
                held(f"a line in {os.path.relpath(p, SRC)}", users[p], askers[p])
            hit += len(users[p])

        # a file of that name where the compiler may look before: beside the source or in a folder of an earlier option, and beside a header on
        # the way. What counts are those that the compiler then reads (20 of each kind), or that stop it. One that it does not read may compile
        # a unit for nothing: the cache does not know the way, so it takes every name for possible beside every file
        new_files = {"in front": [0, 0], "on the way": [0, 0]}  # read by the compiler, tried
        for kind, count in new_files.items():
            for p in dice.sample(headers, len(headers)):
                if count[0] == 20 or count[1] == 150:
                    break
                some = sorted(users[p])
                if len(some) > 12:
                    continue
                args = every[some[0]][0]
                search = [os.path.realpath(d) for d, _ in cc.cl_call(args[0], args[1:]).search]
                at = next((n for n, d in enumerate(search) if p.startswith(f"{d}/")), None)
                if at is None:
                    continue
                below, beside = p[len(search[at]) + 1:], os.path.dirname(f"{SRC}/{name(some[0])}")
                where = [beside, *search[:at]] if kind == "in front" else [d for d in on_the_way[some[0]] if d not in (beside, *search)]
                news = [f"{d}/{below}" for d in where if d.startswith((f"{SRC}/", f"{build}/")) and not os.path.lexists(f"{d}/{below}")]
                if not news:
                    continue
                new = news[0] if kind == "in front" else dice.choice(news)
                with open(p, "rb") as f:
                    same = f.read()
                with Planted(new, same, new=True):
                    now = zip(some, pool.map(reads, [every[i] for i in some], itertools.repeat(True)))
                    expected = {i for i, said in now if not said or os.path.realpath(new) in said[0]} - never
                    got = ask() - never
                tell(f"a new {os.path.relpath(new, SRC)} {kind}: read by {len(expected)} units, {len(got)} units again, {len(expected - got)} taken though changed")
                if expected - got:
                    wrong.append({"change": f"a new {os.path.relpath(new, SRC)}", "taken though changed": [name(i) for i in sorted(expected - got)][:5]})
                count[0] += bool(expected)
                count[1] += 1
        if not new_files["in front"][0]:
            raise SystemExit(f"cc-proof: none of {new_files['in front'][1]} new files was read by the compiler: that part proves nothing")
        if ask() - never:
            raise SystemExit("cc-proof: after all changes were taken back the cache does not find every unit again")

    # and once with Ninja, in a new build folder
    tell("one build with Ninja")
    middle = sorted((p for p in headers if p.startswith(f"{SRC}/")), key=lambda p: (abs(len(users[p]) - len(every) // 20), p))[0]
    log = f"{TMP}/ninja.log"
    out = os.path.dirname(build)
    aside = f"{out}/cmake.first"
    os.rename(build, aside)
    try:
        with Planted(middle, f"\n// planted {os.urandom(8).hex()}\n".encode()):  # another line each time: this one is compiled, and its objects are kept
            subprocess.run([f"{SRC}/native/build.sh", *json.loads(os.environ["CC_PROOF_TARGETS"])], check=True, env={**os.environ, "CC_LOG": log}, stdout=subprocess.DEVNULL)
        with open(log, encoding="utf-8") as f:
            made = {os.path.relpath(os.path.realpath(r["source"]), SRC) for r in map(json.loads, f) if r["did"] != "taken"
                    and r["source"].startswith((f"{SRC}/", f"{build}/")) and "CMakeFiles" not in r["source"]}  # not CMake's own tries of the compiler
        expected, may = ({name(i) for i in found} for found in (users[middle] | never, askers[middle]))
        tell(f"Ninja, a line in {os.path.relpath(middle, SRC)}: {len(made)} units again, {len(expected - made)} taken though changed, {len(made - expected - may)} needlessly: {', '.join(sorted(made - expected - may)[:5]) or 'none'}")
        if expected - made or made - expected - may:
            wrong.append({"change": f"Ninja, a line in {os.path.relpath(middle, SRC)}", "taken though changed": sorted(expected - made)[:5],
                          "compiled needlessly": sorted(made - expected - may)[:5]})
    finally:
        shutil.rmtree(build, ignore_errors=True)
        os.rename(aside, build)
    said = {"wrong": wrong, "units": len(every), "headers": len(headers), "plants": len(chosen), "units they reach": hit, "new files": {k: {"read by the compiler": n, "not read": tried - n} for k, (n, tried) in new_files.items()},
            "headers that are only asked for": {os.path.relpath(p, SRC): len(found) for p, found in sorted(askers.items()) if found},
            "ninja": {"header": os.path.relpath(middle, SRC), "compiled": len(made)}, "never kept": [name(i) for i in sorted(never)]}
    with open(report, "w", encoding="utf-8") as f:
        f.write(json.dumps(said, indent=1) + "\n")
    print(json.dumps(said, indent=1)[:4000])
    return 1 if wrong else 0


if __name__ == "__main__":
    sys.exit(main(*sys.argv[1:]))
