# SPDX-License-Identifier: MIT
"""Finds rule scripts that see less in pipe than in the repository, and would be green about it.

views.py FOLDER [ENTRY…]     exit 0: no rule script opens a file of the repository that its entry does not name; 1: the findings

A check sees only what its entry names. A script that is told to open a file which is not there says so; one that looks for files by a pattern,
or skips a rule when its file is missing, does not. So every rule (what pipeline/run/rule.py runs, without outputs of other steps) runs here
once with the whole repository, and what it opens is held against its entry. Its own verdict does not matter here.
"""
import concurrent.futures
import json
import os
import shlex
import subprocess
import sys
import tempfile

sys.dont_write_bytecode = True
sys.path.insert(0, os.path.dirname(os.path.realpath(__file__)))
import complete  # noqa: E402
import graph  # noqa: E402

RULE, SELF = "pipeline/run/rule.py", "tools/pipe/views.py"
# Runs a script and writes each file it opens to a file: processes that it forks write there too.
WATCH = '''
import os, runpy, sys
to, sys.argv = os.open(sys.argv[1], os.O_WRONLY | os.O_APPEND), sys.argv[2:]
seen = set()
def hook(event, args):
    if event == "open" and args and isinstance(args[0], (str, bytes, os.PathLike)):
        path = os.path.realpath(os.fsdecode(args[0]))
        if path not in seen:
            seen.add(path)
            os.write(to, os.fsencode(path) + b"\\0")
sys.path[0] = os.path.dirname(os.path.abspath(sys.argv[0]))
sys.addaudithook(hook)
runpy.run_path(sys.argv[0], run_name="__main__")
'''


def rules(declared):
    """{entry: (its script and arguments, its patterns)}"""
    out = {}
    for name, (_, e) in declared.entries.items():
        words = shlex.split(e["run"])
        if e["kind"] != "check" or words[0] != RULE or "discover" in e:
            continue
        words = words[1:]
        while words[0].startswith("--"):
            words = words[2:]
        if words[0].endswith(".py") and words[0] != SELF and not any("$PIPE_DEP" in w for w in words):
            out[name] = words, e.get("src", [])
    return out


def opened(folder, words):
    """(the repository's files that a script opened, how it ended)"""
    with tempfile.TemporaryDirectory(prefix="views-") as tmp:
        log = f"{tmp}/opened"
        open(log, "wb").close()
        env = {**os.environ, "TMPDIR": tmp, "KILN_OUT": f"{tmp}/out"}
        r = subprocess.run([sys.executable, "-B", "-c", WATCH, log, *words], cwd=folder, env=env, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
        with open(log, "rb") as f:
            paths = {os.fsdecode(p) for p in f.read().split(b"\0") if p}
    root = os.path.realpath(folder) + "/"
    return {p.removeprefix(root) for p in paths if p.startswith(root)}, r


def findings(folder, only=()):
    repo = complete.Repo(folder)
    todo = {n: r for n, r in rules(complete.declared(repo)).items() if not only or n in only}
    bad = []
    with concurrent.futures.ThreadPoolExecutor(2) as ex:   # the long ones take several cores themselves
        for (name, (words, patterns)), (paths, r) in zip(todo.items(), ex.map(lambda x: opened(folder, x[0]), todo.values())):
            named, taken = {words[0]}, set()
            for p in patterns:
                if ":" not in p:
                    (taken if p.startswith("!") else named).update(repo.files.match(p.removeprefix("!")))
            unseen = sorted(p for p in (paths & repo.files.known) - (named - taken) if "/__pycache__/" not in p)
            if "Traceback (most recent call last)" in r.stdout.decode(errors="replace"):
                bad.append((words[0], f"[check.{name}] could not run here: {r.stdout.decode(errors='replace').strip().splitlines()[-1][:300]}"))
            elif not paths & repo.files.known:
                bad.append((words[0], f"[check.{name}] opened no file of the repository: what does it check?"))
            if unseen:
                bad.append((unseen[0], f"{words[0]} opens {'this and ' + str(len(unseen) - 1) + ' more' if unseen[1:] else 'this'}, and src of [check.{name}] does "
                                       f"not name {'them' if unseen[1:] else 'it'}: in pipe the rule sees less, and may be green about it"))
    return bad, len(todo)


def main(argv):
    if len(argv) < 2:
        print("usage: views.py FOLDER [ENTRY…]", file=sys.stderr)
        return 2
    bad, count = findings(argv[1], argv[2:])
    for path, text in bad:
        print(f"{path}: {text}")
    print(f"{count} rule scripts, each run with the whole repository; {len(bad)} findings")
    if os.environ.get("PIPE_REPORT"):
        with open(os.environ["PIPE_REPORT"], "w", encoding="utf-8") as f:
            json.dump({"findings": [{"file": p, "message": t} for p, t in bad]}, f)
    return 1 if bad else 0 if count else 2


if __name__ == "__main__":
    sys.exit(main(sys.argv))
