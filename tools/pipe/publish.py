# SPDX-License-Identifier: MIT
"""A release as a person handles it: plan and run of release:VERSION, go, undo, hold, status, accept, prove, and the receipt.

The steps are in pipeline/checks/publish.toml, the ledger and the two files of a release in release.py. `pipe` is the program's own
module: its Loaded, start() and say()."""
import contextlib
import fcntl
import json
import os
import re
import subprocess
import sys
import tempfile
import threading
import time

import formats
import graph as graphs
import keys
import known
import release
import report
import runs as runs_
from formats import EXIT, PipeError
from release import is_version  # noqa: F401  (pipe asks it here)

HERE, CHECKS, READY, GO, UNDO = "pc-checks", "publish-checks", "publish-ready", "publish", "publish-undo"
INPUTS = ("release", "image", "symbols", "relay")   # relay: what this machine signed (signed.jsonl), and the updater key's public half
SCOPES = "kiln-build-publish-"      # the machine that publishes also builds: the names of its scopes say so
AFTER_BUILD = re.compile(r"(docs|tools|pipeline|agent)/.*")   # what may change between the commit that was built and the one that is released
SENDS = {"publish-branch", "publish-draft", "publish-upload", "publish-site-stage"}   # before "go", and yet they leave this machine: a hold stops them too
PUBLISHING = re.compile(rf"(pipeline|tools/pipe|tools/release)/.*|{release.NOTES}/[^/]+\.toml")   # and after the receipt


def release_of(target):
    """"release:0.2.0-dev.33.34" -> the version; None for any other target."""
    if not target.startswith("release:"):
        return None
    version = target.removeprefix("release:")
    if not is_version(version):
        raise PipeError(f"{target}: a release is named release:VERSION, for example release:0.2.0-dev.33.34")
    return version


def reader(tree):
    return lambda path: tree.read(path).decode("utf-8", "replace") if path in tree.files else None


def by_hand(graph, steps):
    """`pipe run TARGET` starts no step that takes a release out or back, whatever words go with it: nobody would have said go or signed off."""
    own = {n for t in (READY, GO, UNDO) if t in graph.targets for x in graph.targets[t][1] for n in graph.entries.get(x, ())}   # none: its input folder was not given
    found = [s.name for s in steps if s.kind == "effect" and s.name in own]
    if found:
        raise PipeError(f"{', '.join(found[:3])}{' …' if found[3:] else ''}: only a release's own commands start this, since they ask for the receipt, the sign-offs "
                        "and the hold: pipe run release:VERSION, pipe go VERSION [--only STEP], pipe undo VERSION")


def state_of(version):
    return release.State(release.private()["state"], version)


working = release.working


def machine_of(a):
    """`pc` is the machine that publishes: the one with the private file (release.private() was read before this)."""
    os.environ.setdefault("PIPE_SCOPE_NAME", SCOPES)
    return runs_.Machine(getattr(a, "cores", None), getattr(a, "ram_gb", None), [*getattr(a, "has", []), "pc"])


# ---------------------------------------------------------------- exceptions

def excuse(accepts, earlier=None):
    """The engine's question about a red or unsure step. Every single finding needs a line of its own, with exactly this check, this file and
    these words. earlier: {(step, key): line} of `pipe accept` in the run before."""

    def ask(result, findings):
        old = (earlier or {}).get((result["step"], result["key"]))
        if old and result["verdict"] == "UNSURE":
            return {"reason": old["reason"], "by": old["by"]}
        if result["verdict"] != "FAIL" or not findings:
            return None
        lines, reasons = [x for x in accepts if x["check"] == result["step"] and "file" in x], []
        for f in findings:
            line = next((x for x in lines if (x["file"], x["finding"]) == said(f)), None)
            if line is None:
                return None
            lines.remove(line)
            reasons.append(line["reason"])
        return {"reason": "; ".join(dict.fromkeys(reasons)), "by": release.BY_DATA}
    return ask


def said(finding):
    """What an [[accept]] line says of it: the file, and the finding's words in one line."""
    return finding.get("file"), " ".join(finding["message"].split())


def in_words(x):
    """An [[accept]] table for a person to read."""
    return f"{x['check']}: " + (f"{x['file']}: " if x.get("file") else "") + (f"{x['finding']}: " if x["finding"] else "") + x["reason"]


FULL = ("check:full", "check:changed")


def accept(pipe, a):
    """`pipe accept STEP --release VERSION`: one [[accept]] line for each thing the check found. For a step of the full check it is one line with the step's
    key: the run is not repeated for it, and with any other input the line says nothing."""
    if not is_version(a.release):
        raise PipeError(f"--release {a.release}: not a version")
    runs = sorted((r for place in run_folders(pipe) for r in runs_.Runs(place).all()), key=lambda r: os.stat(f"{r.path}/plan.json").st_mtime_ns, reverse=True)
    if a.run:   # by name; the start of one is enough when no other begins like it
        runs = [r for r in runs if r.name == a.run] or [r for r in runs if r.name.startswith(a.run)]
        if len(runs) != 1:
            raise PipeError(f"{'several runs are' if runs else 'no run is'} called {a.run!r}")
    run = next((r for r in runs if r.result(a.step)), None)
    r = run and run.result(a.step)
    if not r:
        raise PipeError(f"no run has a result of {a.step}: pipe run release:{a.release} first")
    if r["verdict"] != "FAIL":
        raise PipeError(f"{a.step} is {r['verdict']} in run {run.name}: only a red check gets an [[accept]] line" +
                        (f". An unsure one is accepted in its run: pipe accept {a.step} --run {run.name} --reason …" if r["verdict"] == "UNSURE" else ""))
    if run.plan()["target"] in FULL:
        first = min(r["findings"], key=lambda f: not f.get("file"), default={"message": f"exit {r['exit']}"})
        found = [("key", r["key"], re.sub(r"(?<![\w./:])/(?:[^\s/:()]+/)+", "", said(first)[1]))]   # the line is public: no folder of a machine is in it
    else:
        found = [("file", *said(f)) for f in r["findings"] if f.get("file")]
    if not found:
        raise PipeError(f"{a.step} names no file in what it found, and an exception names one: mend what it found")
    with pipe.Loaded([]) as l:
        path = f"{l.tree.repo}/{release.data_path(a.release)}"
    try:
        with open(path, encoding="utf-8") as f:
            text = f.read()
    except FileNotFoundError:
        raise PipeError(f"{release.data_path(a.release)} does not exist") from None
    old, new = [(k, x[k], x["finding"]) for x in release.parse_data(text, a.release)["accept"] if x["check"] == a.step for k in ("file", "key") if k in x], []
    for f in found:
        old.remove(f) if f in old else new.append(f)
    quoted = lambda s: json.dumps(s, ensure_ascii=False)
    text = text.rstrip("\n") + "\n" + "".join(f"\n[[accept]]\ncheck = {quoted(a.step)}\n{k} = {quoted(f)}\nfinding = {quoted(words)}\nreason = {quoted(' '.join(a.reason.split()))}\n"
                                              for k, f, words in new)
    release.parse_data(text, a.release)
    formats.write_atomic(path, text.encode())
    print(f"{len(new)} [[accept]] written into {release.data_path(a.release)} for {a.step}{'' if new else ': all were there already'}\n" +
          "".join(f"  {f if k == 'file' else f'key {f[:12]} of run {run.name}'}: {words}\n" for k, f, words in new) +
          f"commit it, then pipe run release:{a.release} again")
    return 0


# ---------------------------------------------------------------- before "go"

MADE_FOR_A_TEST = "test_keys: it is signed with keys made for a test, so it can be built and checked, and never goes out"


def faults_of(tree, version):
    """[(file, text)] of the data file, the notes and the places that name the version, without building anything."""
    read = reader(tree)
    bad = release.data_faults(read, version)
    if not any(path == release.data_path(version) for path, _ in bad):
        bad += release.place_faults(read, version, release.parse_data(read(release.data_path(version)), version)["api"])
    newest = release.newest(tree.files)
    if newest != version and release.data_path(version) in tree.files:
        bad.append((release.data_path(newest), f"a data file for a later release: this commit is {newest}'s, and its places are checked for that one"))
    return bad


TO_MEND = """A commit's message can be changed until it is pushed and built. A word that means something else gets a table in {path}:
[[accept]]
check = "check-commit-words"
file = "…"       # as above, up to the first colon
finding = "…"    # the rest
reason = "…\""""


def worded(tree, version):
    """[(file, finding)] that check-commit-words would stop the release for, before anything is built: after that no message can change without a
    new build. The messages that the remote does not have yet, and the notes; what the data file accepts is left out."""
    read, remote, step = reader(tree), release.private()["kiln.remote"], "check-commit-words"
    seen = subprocess.run(["git", "-C", tree.repo, "for-each-ref", "--count=1", f"refs/remotes/{remote}/"], capture_output=True, env=tree.env)
    if seen.returncode or not seen.stdout:
        raise PipeError(f"which commits {remote} has is not known here: git fetch {remote}, then the same command again", "INFRA")
    with tempfile.TemporaryDirectory(prefix="pipe-words-") as d:
        formats.write_atomic(f"{d}/notes.md", (read(release.notes_path(version)) or "").encode())
        r = subprocess.run([sys.executable, "-I", f"{tree.repo}/tools/release/lib/publish_git.py", "words", f"kiln={tree.repo}:{remote}:{tree.commit}", "--", f"{d}/notes.md"],
                           env={**os.environ, "PIPE_REPORT": f"{d}/report.json"}, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
        told = formats.read_report(f"{d}/report.json")
    if r.returncode and not told.get("findings"):
        raise PipeError(f"the words of the commits could not be looked at: {told.get('message') or r.stdout[-300:]}")
    found, text = [said(f) for f in told.get("findings", [])], read(release.data_path(version))
    for x in release.parse_data(text, version)["accept"] if found and text else ():
        if x["check"] == step and (x.get("file"), x["finding"]) in found:
            found.remove((x["file"], x["finding"]))
    return found


def plan(pipe, a):
    version = release_of(a.target)
    if a.only or a.fresh or a.anew or a.ahead or a.post or a.json or a.machines > 1:
        raise PipeError(f"pipe plan release:{version} always shows all of it, on this machine: it takes --input, --cores, --ram-gb and --has")
    machine = runs_.Machine(a.cores, a.ram_gb, [*a.has, "pc"])
    with pipe.Loaded(a.input) as l:
        faults = faults_of(l.tree, version)
        words = worded(l.tree, version) if os.environ.get(release.PRIVATE_ENV) else []
        for path, text in [*faults, *words]:
            print(f"FAULT    {path}: {text}")
        if words:
            print(TO_MEND.format(path=release.data_path(version)))
        if not faults:
            print(f"{release.data_path(version)}, the notes and every place that names the version are in order")
        try:
            data = release.parse_data(reader(l.tree)(release.data_path(version)) or "", version)
        except PipeError:
            data = {"accept": [], "hold": "", "sign_off": []}
        if data.get("test_keys"):
            faults.append((release.data_path(version), MADE_FOR_A_TEST))
            print(f"FAULT    {release.data_path(version)}: {MADE_FOR_A_TEST}")
        if data.get("channels"):
            print(f"Kiln {version} for {', '.join(data['channels'])}, API {data['api']}: \"{data['headline']}\"")
            if data["channels"] == ["beta"]:
                print("test build's SDK: " + ("offered on the site" if data.get("sdk_site") else "stays out"))
        for x in data["accept"]:
            print(f"accepted {in_words(x)}")
        if data.get("unchecked"):
            print(f"goes without its full check, if that is missing: {data['unchecked']}")
        code = EXIT["FAIL"] if faults or words else 0
        if os.environ.get(release.PRIVATE_ENV):
            p = release.private()
            state = release.State(p["state"], version)
            held = state.hold(l.tree.repo)
            print(f"{held}: nothing leaves this machine until that is lifted" if held else "nothing holds it")
            build, n = l.tree.commit, state.now()
            if n["receipt"]:  # what is prepared from this commit names the one that was built
                r = release.load_receipt(f"{state.folder(n['receipt'])}/in/receipt.json")[0]
                build = r["commit"] if r["top"] == l.tree.commit else build
            if "release" in l.folders:
                with contextlib.suppress(PipeError):  # a run says why
                    build = built_from(l, version)
            say_signs(state.signs(data["sign_off"], build))
            print(f"who may say go: {who_may(version, p.get('standing_go'))}")
        else:
            if data["hold"]:
                print(f"on hold: {data['hold']}")
            for s in data["sign_off"]:
                print(f"sign-off {s['name']}: {s['file']}; whether it is there shows on the machine with the private file")
        say_steps(l, data)
        if data.get("channels"):
            print("what nobody can take back once it is out, not even pipe undo:\n" + "\n".join(lasting(version, data)))
        if "release" in l.folders and code == 0:
            code = say_known(pipe, l, version)
        lacks = [k for k in INPUTS[:2] if k not in l.folders]
        if lacks:
            print("the checks before the receipt: give " + " ".join(f"--input {k}=DIR" for k in lacks) + " to see them")
            return code
        store = pipe.Store(pipe.places()[0], create=False)
        steps = pipe.plans.choose(l.graph, CHECKS)
        pipe.plans.hash_inputs(steps, l.folders, min(8, machine.cores))
        p = pipe.plans.make(l.graph, CHECKS, steps, l.tree, l.folders, store, machine)
        print(report.plan(p, machine, l.tree))
        return max([code, *(c for c, _ in p.missing)])


def say_steps(l, data):
    """What each step will do, in a person's words: before go, after it, and where it becomes public."""
    entries = graphs.declared(l.tree).entries
    left = release.left_alone(data) if data.get("channels") else {}
    for target, when in ((READY, "before go, seen by nobody but for the branch on GitHub with the commits and the notes"), (GO, "after go")):
        names = l.graph.targets[target][1]
        print(f"{when}: {len(names)} steps, {report.span(sum(entries[n][1].get('est_s', 10) for n in names if n not in left))} of work")
        for n in names:
            print(f"  {'-' if n in left else '*'} {n.removeprefix('publish-'):<24} {'NOT DONE: ' + left[n] if n in left else entries[n][1]['why']}")
            if n == "publish-manifests":
                print("  ==== from here on it is public, a hold comes too late, and only pipe undo helps; the rest goes side by side ====")


def say_known(pipe, l, version):
    try:
        with tempfile.TemporaryDirectory(prefix="pipe-known-") as scratch:
            runs = known.find(l, built_from(l, version), pipe.Store(pipe.places()[0], create=False), run_folders(pipe), scratch)
        print(f"checked as a whole: {', '.join(sorted({r['run'] for r in runs}))}")
        return 0
    except PipeError as e:
        print(f"REFUSED  {e}")
        return EXIT[e.verdict]


def run_folders(pipe):
    """Where runs are kept whose answer counts: here, and what the door brought from other machines."""
    more = release.private().get("build.runs") or [] if os.environ.get(release.PRIVATE_ENV) else []
    return [pipe.places()[1], *more]


def lasting(version, data):
    """What stays after an undo. Said before go, and again by undo."""
    files = data["nexus"]["files"]
    return ["  players who have it already keep it: only a newer version reaches them",
            f"  the commits in the branches, the tag v{version}, the download folder and the image's tag {version} stay; a version never gets other files, so a repair is the next version",
            "  who was told is told: GitHub writes to everybody who watches the repository",
            *([f"  {len(files)} files on Nexus, the changelog and the page's text there: hide the files and put the text back by hand (nexus/page-before.bbcode in the "
               "release's private folder has it)"] if files else []),
            *([] if data["channels"] == ["beta"] else ["  the hosted MCP server's program (its data goes back), and the old releases that went to the archive"])]


def who_may(version, standing):
    if standing and release.PATCH.fullmatch(version):
        return "a patch: the standing permission of the private file covers it, or somebody names its receipt"
    return "somebody who names its receipt; no standing permission covers it"


def say_signs(signs):
    """Every sign-off, there or open. True when none is open."""
    for s, lacks in signs:
        print(f"sign-off OPEN  {s['name']}: {lacks}" if lacks else f"sign-off there {s['name']}: {s['file']}")
        if not any("{commit}" in x for x in s["must_say"]):
            print(f"               it counts for any build, also a later one: its must_say has no {{commit}} ({s['name']})")
    return not any(lacks for _, lacks in signs)


def run(pipe, a):
    """`pipe run release:VERSION`: the folder is built if there is none, then come this machine's checks, the receipt, and everything that can be
    ready before "go"."""
    version = release_of(a.target)
    if a.only or a.fresh or a.keep_going or a.anew or a.ahead or a.cold or a.post:
        raise PipeError(f"pipe run release:{version} always does all of it, on the machine with the private file: it takes --input, --cores, --ram-gb and --has; "
                        "for one check: pipe run STEP")
    state, machine = state_of(version), machine_of(a)
    if not a.input:
        code, a.input = build(pipe, version)
        if code:
            return code
    given = runs_.folders_of(a.input)
    lacks = [k for k in INPUTS if k not in given]
    if lacks:
        raise PipeError("a release needs its folders: add " + " ".join(f"--input {k}=DIR" for k in lacks))
    with working(state, "pipe run"):
        if state.now()["public"]:
            raise PipeError(f"{version} is public already, and a version never gets other files: pipe go {version} finishes what is open, "
                            f"pipe undo {version} takes it back")
        with pipe.Loaded(a.input) as l:
            newest = release.newest(l.tree.files)
            if release.data_path(version) not in l.tree.files:
                raise PipeError(f"{release.data_path(version)} does not exist: a release has one data file (tools/release/release.example.toml shows it)")
            if newest != version:
                raise PipeError(f"this commit has a data file for {newest} already, and its places are checked for that one: release {version} from a branch without it")
            built = built_from(l, version)
            data = release.parse_data(reader(l.tree)(release.data_path(version)) or "", version)
            if data["test_keys"]:
                raise PipeError(f"{release.data_path(version)}: {MADE_FOR_A_TEST}")
            with tempfile.TemporaryDirectory(prefix="pipe-known-") as scratch:
                checked = known.find(l, built, pipe.Store(pipe.places()[0]), run_folders(pipe), scratch)
            pipe.say(f"these very files passed every check in {' and '.join(sorted({r['run'] for r in checked}))}")
            if not any(known.made_it(r["steps"]) for r in checked):
                pipe.say("NOTE     no run of pipe is known that made this folder: what is signed in it is as good as the machine that built it")
            before = full_check(pipe, l, built, data)
            mine = {}
            if data["build"]:
                release.set_values(release.build_values(data), over=True)
            secrets(state)
            for target in (HERE, CHECKS):
                code, done = pipe.start(l, machine, target, excuse=excuse(data["accept"], earlier(pipe, target, checked)))
                if code:
                    return code
                mine[target] = done
            rid = write_receipt(pipe, l, checked, before, mine, state, version, data, built)
        folder = state.folder(rid)
        formats.write_atomic(f"{folder}/inputs.json", json.dumps({k: os.path.realpath(v) for k, v in given.items()}).encode())
        state.note("prepare", receipt=rid)
        with pipe.Loaded([*a.input, f"receipt={folder}/in"]) as l:
            same_files(l, release.load_receipt(f"{folder}/in/receipt.json")[0])
            code, _ = pipe.start(l, machine, READY, excuse=excuse(data["accept"], earlier(pipe, READY)),
                                 before=lambda step: state.hold(l.tree.repo) if step.name in SENDS else "")
        if code:
            held = state.hold(l.tree.repo)
            if held:
                print(f"\n{held}\nno further step sends anything out. Once the hold is lifted, the same command again goes on")
            return code
        state.note("ready", receipt=rid)
    print(f"\nready: Kiln {version}. No launcher is offered it, and no page names it; its branch on GitHub shows the commits and the notes.\n"
          f"{state.hold(l.tree.repo) or 'nothing holds it'}\nwho may say go: {who_may(version, release.private().get('standing_go'))}")
    say_signs(state.signs(data["sign_off"], built))
    print(f"publish it: pipe go {version} --receipt {rid[:12]}")
    return 0


def full_check(pipe, l, built, data):
    """The green runs of the full check and of what was touched since the release before, on the commit that was built. Without them nothing is released,
    unless the release's data file says why."""
    version = data["version"]
    found, open_ = known.before_freeze(l, built, version, run_folders(pipe))
    for r in found:
        pipe.say(f"before the freeze: {r['asked']}, green in {r['run']} @{r['commit'][:7]}, {r['steps']} steps")
        for x in r["excused"]:
            pipe.say(f"  not green there, and accepted: {x['step']} was {x['verdict']}: {x['reason']}")
    if open_ and not data["unchecked"]:
        how = release.private().get("build.check", "").replace("$VERSION", version)
        raise PipeError(f"a release needs green checks of its commit, and nobody knows of these ({built[:12]}):" + "".join(
            f"\n  {command}: " + ("; ".join(near[:3]) or "no run of it is known at all") + (f"\n    start it: {how.replace('$CHECK', command.removeprefix('pipe check '))}" if how else "")
            for command, near in open_.items())
            + f"\nthen the same command again goes on. A release that goes without them says why in {release.data_path(version)}: unchecked = \"…\"", "FAIL")
    for command in open_:
        pipe.say(f"NOT CHECKED: no green `{command}` of {built[:12]} is known, and {release.data_path(version)} says why: {data['unchecked']}")
    return found


def build(pipe, version):
    """(exit code, the --input words) of a release that nobody gave a folder of: the one a build left where the private file says, or a new one."""
    p = release.private()
    at = f"{os.path.abspath(os.path.expanduser(p['build.to']))}/{version}"
    if not os.path.isdir(f"{at}/release"):
        with pipe.Loaded([]) as l:
            words = worded(l.tree, version)
        if words:
            raise PipeError(f"nothing is built yet: {len(words)} of the private lists' words would become public\n" + "".join(f"  {f}: {x}\n" for f, x in words) +
                            TO_MEND.format(path=release.data_path(version)), "FAIL")
        print(f"no {at}/release yet: {p['build.start']}", flush=True)
        r = subprocess.run(["bash", "-c", p["build.start"]], env={**os.environ, "VERSION": version})
        if r.returncode:
            print(f"the build ended with {r.returncode}, see above. Mended, the same command again goes on")
            return (r.returncode if r.returncode in EXIT.values() else EXIT["INFRA"]), []
        if not os.path.isdir(f"{at}/release"):
            raise PipeError(f"the build says it is done, and there is no {at}/release: build.to in the private file must be where it delivers", "INFRA")
    return 0, [f"{k}={at}/{k}" for k in INPUTS if os.path.isdir(f"{at}/{k}")]


def searched(p):
    """The files with what no file of a release may hold: those of secrets.files, and every key that a release is signed or uploaded with, named there or not."""
    key, login = p.get("sign.updater"), os.environ.get("KILN_AUTHENTICODE_ENV") or f"{p['home']}/.config/kiln-release/authenticode.env"   # as tools/release/authenticode.sh
    own = [p.get("nexus.env"), *([key, f"{key}.password"] if key else [])]
    if not p.get("sign.command") and (key or os.path.exists(login)):
        own.append(login)
    return list(dict.fromkeys(os.path.expanduser(f) for f in [*p["secrets.files"], *own] if f))


def secrets(state):
    """What pc-scan looks for, for the steps that name it: the files, and a made-up name for what is in them, a new one when that changes."""
    files = searched(release.private())
    gone = [f for f in files if not os.path.isfile(f) or not os.path.getsize(f)]
    if gone:
        raise PipeError(f"{gone[0]} holds a secret of a release, as the private file says, and is not there or empty. A search for nothing finds nothing")
    now = keys.key_of("".join(sorted(keys.file_hash(f) for f in files)).encode())
    path, name = f"{os.path.dirname(state.path)}/secret-set.json", ""
    with contextlib.suppress(FileNotFoundError, ValueError, KeyError):
        with open(path, encoding="utf-8") as f:
            kept = json.load(f)
        name = kept["name"] if kept["of"] == now else ""
    if not name:
        name = os.urandom(8).hex()
        formats.write_atomic(path, json.dumps({"of": now, "name": name}).encode())
        os.chmod(path, 0o600)
    os.environ.update(KILN_SECRET_FILES=":".join(files), KILN_SECRET_SET=name)
    os.environ.pop("KILN_BUILD_HOME", None)   # this machine's own home folder is what no file may name here


# ---------------------------------------------------------------- a run that builds a release (the target `release`)

def before_build(l, runs):
    """What a person should know before a release is built: its data, who has to sign, what is accepted, what holds it, and what else was on this machine."""
    d, tree = l.release, l.tree
    out = [f"FAULT    {path}: {text}" for path, text in faults_of(tree, d["version"])] or [f"{release.data_path(d['version'])}, the notes and every place that names the version are in order"]
    out.append(f"Kiln {d['version']} for {', '.join(d['channels'])}, API {d['api']}: \"{d['headline']}\"")
    out += [f"accepted {in_words(x)}" for x in d["accept"]]
    out += [f"goes without its full check, if that is missing: {d['unchecked']}"] if d["unchecked"] else []
    out += [f"sign-off {s['name']}: {s['file']}, asked for before go" for s in d["sign_off"]]
    out.append(holds(l)(None) or "nothing holds it")
    others = {}
    for r in runs.all():   # what nobody read may have left something: a release gets a machine to itself
        p = r.plan()
        ours = not p["dirty"] and subprocess.run(["git", "-C", tree.repo, "merge-base", "--is-ancestor", p["commit"], tree.commit], capture_output=True, env=tree.env).returncode == 0
        if not ours:
            others.setdefault(p["commit"][:12] + (" with changes" if p["dirty"] else ""), p["target"])
    out.append(f"NOT A FRESH MACHINE: code that is not in this release ran here: {', '.join(f'{t} @{c}' for c, t in list(others.items())[:5])}{' …' if others.keys() - list(others)[:5] else ''}. "
               "Build a release on a machine that never had it" if others else "a fresh machine, as far as the runs of pipe tell: only commits of this release ran here")
    return out


def holds(l):
    """The engine's question before every step: does somebody hold the release? The data file as it is on the disk says so everywhere, the ledger where the
    private file is; on several machines that is the one that signs, and it asks before every step that it takes."""
    version = l.release["version"]
    state = state_of(version) if os.environ.get(release.PRIVATE_ENV) else None

    def ask(step):
        if state:
            return state.hold(l.tree.repo)
        reason = release.held_in_data(l.tree.repo, version)
        return f"on hold: {reason}" if reason else ""
    return ask


def asks(pipe, l, target, steps):
    """What the engine asks while it builds a release. Stops before the first step when a place names another version: that costs the whole build later."""
    effect = next((s.name for s in steps if s.kind == "effect"), "")
    if l.tree.dirty and effect:
        raise PipeError(f"the checkout has changes that are in no commit, and {effect} signs or delivers what is built here: commit them first. "
                        f"What only builds goes without: pipe run {target} --ahead, or --only STEP")
    runs = runs_.Runs(pipe.places()[1])
    print("\n".join(before_build(l, runs)))
    faults = faults_of(l.tree, l.release["version"])
    if faults:
        raise PipeError(f"{faults[0][0]}: {faults[0][1]}{f' (and {len(faults) - 1} more, above)' if faults[1:] else ''}: nothing was built", "FAIL")
    held = holds(l)(None)
    if held:
        raise PipeError(f"{held}: nothing was built", "STOPPED")
    return {"excuse": excuse(l.release["accept"], earlier(pipe, target)), "before": holds(l)}


def accepted(pipe, l, target):
    """The same exceptions for somebody who has the checks of a finished folder run by hand."""
    return {} if l.accepts is None else {"excuse": excuse(l.accepts, earlier(pipe, target))}


def earlier(pipe, target, checked=()):
    """What `pipe accept` said in the newest run of this target, and in those that saw the folder whole: the same key is the same question."""
    last = next((r for r in runs_.Runs(pipe.places()[1]).all() if r.plan()["target"] == target), None)
    return {**{(s["step"], s["key"]): s["accepted"] for r in checked for s in r["steps"] if s["accepted"]}, **(last._accepted if last else {})}


def built_from(l, version):
    """The commit the folder was built from. What is released is HEAD: that commit and, on top, only what is no part of the build."""
    if l.tree.dirty:
        raise PipeError("the checkout has changes that are in no commit: commit them first, since the receipt names a commit")
    folder = l.folders["release"].path
    with open(f"{folder}/README.txt", encoding="utf-8") as f:
        m = re.search(r"\bfrom commit ([0-9a-f]{7,40})\b", f.read())
    if not m:
        raise PipeError(f"{folder}/README.txt does not say from which commit it was built: a build of a changed checkout is never released")
    r = subprocess.run(["git", "-C", l.tree.repo, "rev-parse", "--verify", "-q", f"{m[1]}^{{commit}}"], capture_output=True, text=True, env=l.tree.env)
    built = r.stdout.strip()
    if not built:
        raise PipeError(f"the folder was built from {m[1]}, and this clone does not have that commit: git fetch it")
    if subprocess.run(["git", "-C", l.tree.repo, "merge-base", "--is-ancestor", built, l.tree.commit], capture_output=True, env=l.tree.env).returncode:
        raise PipeError(f"HEAD ({l.tree.commit[:12]}) does not contain {built[:12]}, from which the folder was built: check out the release's branch")
    other = [p for p in l.tree.git("diff", "--name-only", "-z", "--no-renames", built, l.tree.commit).split("\0") if p and not AFTER_BUILD.fullmatch(p)]
    if other:
        raise PipeError(f"HEAD differs from the build ({built[:12]}) in files that go into Kiln: {', '.join(other[:5])}{' …' if other[5:] else ''}. "
                        "Build again, or release from a branch that only adds notes")
    return built


# ---------------------------------------------------------------- the receipt

def write_receipt(pipe, l, checked, before, mine, state, version, data, built):
    """What was checked, from which commit, and every file with its SHA-256. It is public: no machine, no folder, no address is in it.
    checked: the runs that saw the folder whole (known.find); before: the checks of its commit (known.before_freeze); mine: {target: run} of what this machine itself looked at.
    The same release gives the same receipt, so what was prepared for it stays good; only another day makes a new one."""
    store = pipe.Store(pipe.places()[0])
    for f in l.folders.values():
        f.hash(sorted(f.files))
    rows = {k: [[p, f.files[p][0], f.sums[p], f.files[p][1][0]] for p in sorted(f.files)] for k, f in l.folders.items()}
    signed = {p for p, *_ in rows["release"]}
    notes = l.tree.read(release.notes_path(version))
    done = mine[CHECKS]
    here, steps = ([known.public(r) for r in known.rows_of(x, store, l.graph.steps.values()).values()] for x in (mine[HERE], done))
    ground = next(o for o in done.result("publish-ground")["outputs"] if o["path"] == "ground.json")
    new = {"schema": release.SCHEMA, "kind": "kiln-release-receipt", "version": version, "made": formats.now(), "day": release.new_york_day(),
           "commit": built, "top": l.tree.commit, "tree": l.tree.tree, "api": data["api"], "release": data,
           "go": who_may(version, release.private().get("standing_go")),
           "notes": {"path": release.notes_path(version), "sha256": keys.key_of(notes)}, "ground": json.loads(store.read(ground["sha256"])), "steps": steps,
           "checked": checked, "before_freeze": before, HERE: here,   # the runs that saw this very folder whole, and what only the machine that signs can look at
           "files": [{"path": p, "mode": m, "sha256": h, "size": n, "signature": f"{p}.sig" if f"{p}.sig" in signed else None} for p, m, h, n in rows.pop("release")],
           "inputs": {k: [{"path": p, "mode": m, "sha256": h, "size": n} for p, m, h, n in v] for k, v in rows.items()}}
    now = state.now()
    if now["receipt"]:
        with contextlib.suppress(PipeError):
            old, rid = release.load_receipt(f"{state.folder(now['receipt'])}/in/receipt.json")
            if rid == now["receipt"] and _lasting(old) == _lasting(new):
                pipe.say(f"the receipt is the one from {old['made']}: {rid[:12]}")
                return rid
    data = json.dumps(new, ensure_ascii=False, indent=1).encode() + b"\n"
    rid = release.receipt_id(data)
    os.makedirs(f"{state.folder(rid)}/in", exist_ok=True)
    formats.write_atomic(f"{state.folder(rid)}/in/notes.md", notes)
    formats.write_atomic(f"{state.folder(rid)}/in/receipt.json", data)
    state.note("receipt", receipt=rid)
    pipe.say(f"receipt {rid[:12]}: {len(new['files'])} files, {len(steps) + len(here) + sum(len(c['steps']) for c in checked)} steps, commit {l.tree.commit[:12]}")
    return rid


def _lasting(receipt):
    """A receipt without its times."""
    def rows(steps):
        return [{k: s[k] for k in ("step", "key", "digest", "accepted")} for s in steps]
    r = {k: v for k, v in receipt.items() if k not in ("made", HERE)}   # that one has a new key whenever the machine's packages change
    r["steps"], r["checked"] = rows(r["steps"]), [{"commit": c["commit"], "steps": rows(c["steps"])} for c in r["checked"]]
    return r


def other_files(name, folder, want):
    """What is not the same in this folder, hashed now, and in the receipt."""
    folder.hash(sorted(folder.files))
    return [f"{name}:{p}: " + ("the receipt does not have it" if p not in want else "it is gone" if p not in folder.sums else "it is another file")
            for p in sorted(set(want) | set(folder.sums)) if want.get(p) != folder.sums.get(p)]


def same_files(l, r):
    """What goes out is what was checked: every folder is hashed again right before."""
    bad = [x for name, rows in {"release": r["files"], **r["inputs"]}.items() for x in other_files(name, l.folders[name], Named(rows).sums)]
    if bad:
        raise PipeError(f"these are not the files that were checked: {bad[0]}{f' (and {len(bad) - 1} more)' if bad[1:] else ''}. Put the checked ones back, or "
                        f"pipe run release:{r['version']} checks these and makes a new receipt", "FAIL")


class Named:
    """An input folder as a receipt lists it: enough to recompute keys, no file needed."""

    def __init__(self, rows):
        self.files = {r["path"]: (r["mode"], None) for r in rows}
        self.sums = {r["path"]: r["sha256"] for r in rows}


def prove(pipe, a):
    """Every key of a receipt again, from its commits in this clone and the receipt itself. No file of the release is needed; a folder
    given with --input is hashed and compared too, and so is what this machine's store still has of the steps that made it."""
    if is_version(a.what):
        n = state_of(a.what).now()
        if not n["receipt"]:
            raise PipeError(f"{a.what} has no receipt here: name the file (downloads/{a.what}/receipt.json of the release)")
        a.what = f"{state_of(a.what).folder(n['receipt'])}/in/receipt.json"
    r, rid = release.load_receipt(a.what)
    bad = []
    with tempfile.TemporaryDirectory(prefix="pipe-prove-") as scratch:
        tree = keys.Tree.at(".", r["top"], scratch)
        folders = {"release": Named(r["files"]), **{k: Named(v) for k, v in r["inputs"].items()}}
        graph = graphs.load(tree, folders)
        said = []   # keys that hold a value of a machine
        saw = {s["step"] for c in r["checked"] for s in c["steps"]}
        bad += [f"{s.name}: the commit has this check, no run of the receipt does" for t in known.WHOLE for s in graph.wanted(t) if s.name not in saw]
        for target, commit, steps in ((CHECKS, r["top"], r["steps"]), (HERE, r["top"], r[HERE]), *((c["target"], c["commit"], c["steps"]) for c in r["checked"])):
            if commit != r["top"]:
                one = keys.Tree.at(".", commit, f"{scratch}/checked")
                graph, of = graphs.load(one, folders), one
            else:
                of = tree
            wrong, untold = known.again(graph.wanted(target), of, folders, {s["step"]: s for s in steps}, "the receipt")
            bad, said = bad + wrong, said + untold
        store, again = pipe.Store(pipe.places()[0], create=False), {}
        for c in r["checked"]:
            made = [s for s in c["steps"] if s["kind"] not in ("check", "lab")]
            again[c["run"], c["target"]] = len(made), *known.stored(store, made)
            bad += again[c["run"], c["target"]][1]
        notes = tree.read(r["notes"]["path"]) if r["notes"]["path"] in tree.files else b""
        if keys.key_of(notes) != r["notes"]["sha256"]:
            bad.append(f"{r['notes']['path']}: the commit has other notes")
        data = reader(tree)(release.data_path(r["version"]))
        if data is None or release.parse_data(data, r["version"]) != r["release"]:
            bad.append(f"{release.data_path(r['version'])}: the commit has another one")
    for name, path in runs_.folders_of(a.input).items():
        if name not in folders:
            raise PipeError(f"--input {name}: the receipt knows {', '.join(folders)}")
        bad += other_files(name, keys.Folder(name, path), folders[name].sums)
    print(f"receipt {rid[:12]}: Kiln {r['version']}, built from {r['commit'][:12]}, checked at {r['top'][:12]}, made {r['made']}")
    for (name, _), (made, _, read, absent) in again.items():
        print(f"checked as a whole in {name}" + (f", where {made} steps made something: {read} files of theirs read again in this store" +
              (f", {absent} steps are not in it any more" if absent else "") if made else ""))
    every = [*(s for c in r["checked"] for s in c["steps"]), *r[HERE], *r["steps"]]
    for s in every:
        if s["accepted"]:
            print(f"accepted  {s['step']}: {s['accepted']['reason']} ({s['accepted']['by']})")
    print("\n".join(f"WRONG  {x}" for x in bad) if bad else f"PROVED  {len(every) - len(said)} keys and {len(r['files'])} files, "
          f"by hashing alone{f'; {len(said)} keys hold a value of the machine and are taken as said' if said else ''}{'; the folders ' + ', '.join(runs_.folders_of(a.input)) + ' hold these very files' if a.input else ''}")
    return EXIT["FAIL"] if bad else 0


# ---------------------------------------------------------------- "go"

def go(pipe, a):
    version = _version(a.version)
    p = release.private()
    state, machine = release.State(p["state"], version), machine_of(a)
    with working(state, "pipe go"):
        n = state.now()
        rid = named(version, n, a.receipt, p.get("standing_go"))
        r, there = release.load_receipt(f"{state.folder(rid)}/in/receipt.json")
        if there != rid:
            raise PipeError(f"the receipt's file was changed after it was written ({state.folder(rid)}/in/receipt.json): pipe run release:{version} makes a new one")
        with open(f"{state.folder(rid)}/inputs.json", encoding="utf-8") as f:
            given = [f"{k}={v}" for k, v in json.load(f).items()]
        with pipe.Loaded([*given, f"receipt={state.folder(rid)}/in"]) as l:
            same_checkout(l, r)
            same_files(l, r)
            rows = {s["step"]: s for s in [*(s for c in r["checked"] for s in c["steps"]), *r["steps"]]}
            lacks = [s.name for t in (*known.WHOLE, CHECKS) for s in l.graph.wanted(t) if not (s.name in rows and (rows[s.name]["verdict"] == "PASS" or rows[s.name]["accepted"]))]
            if lacks:
                raise PipeError(f"the receipt is not complete, it lacks {', '.join(lacks)}: pipe run release:{version} makes a new one")
            held = state.hold(l.tree.repo) if not n["public"] else ""
            if held:
                print(f"{held}\nnothing was done. The hold wins over every go: pipe hold {version} --lift, or empty hold in {release.data_path(version)}")
                return EXIT["STOPPED"]
            if not n["public"] and not say_signs(state.signs(r["release"]["sign_off"], r["commit"])):
                print(f"nothing was done: go can't be given while a sign-off is open. Once it is there: pipe go {version} --receipt {rid[:12]}")
                return EXIT["STOPPED"]
            steps = [s for x in l.graph.targets[GO][1] for s in l.graph.entries[x]]
            state.note("go", receipt=rid, by=(a.by or runs_._person()) + ("" if a.receipt else ", with the standing permission"), checkout=l.tree.repo, steps=steps)
            over = threading.Event()

            def watch(engine):
                """`pipe undo` does not wait for the steps that run: they end within a second, and every one of them can be cut."""
                def look():
                    while not over.wait(0.5):
                        if state.now()["undoing"]:
                            pipe.say("pipe undo takes this release back: stopping")
                            engine.halt_now("pipe undo")
                            return
                threading.Thread(target=look, daemon=True).start()

            def after(step, verdict):
                if step.name in steps:
                    state.note("step", receipt=rid, step=step.name, verdict=verdict)

            try:  # every go is a run of its own: each step looks first, so what is done costs a look, and nothing old is trusted
                code, _ = pipe.start(l, machine, GO, only=a.only, more=formats.now(ms=True), began=watch, before=lambda step: state.stopped(l.tree.repo), after=after,
                                     excuse=excuse(r["release"]["accept"], earlier(pipe, GO)))
            finally:
                over.set()
        n = state.now()
        if n["undoing"]:
            print(f"\nKiln {version} is taken back by pipe undo")
            return EXIT["STOPPED"]
        held = "" if n["public"] else state.hold(l.tree.repo)
        if held:
            print(f"\n{held}\nno launcher is offered {version}.")
            out = [text for s, text in (("publish-folder", f"the download folder downloads/{version}, which no page links"),
                                        ("publish-github", f"the release v{version} on GitHub, and who watches the repository was told")) if n["done"].get(s) == "PASS"]
            if out:
                print(f"but this is out already: {'; '.join(out)}. pipe undo {version} makes it a draft again")
            print(f"Once the hold is lifted: pipe go {version} --receipt {rid[:12]}")
            return EXIT["STOPPED"]
        if n["open"]:
            print(f"\nNOT FINISHED: Kiln {version} is {'public' if n['public'] else 'not public'}, open: {', '.join(n['open'])}\n"
                  f"pipe go {version} --receipt {rid[:12]} goes on")
            return code or EXIT["UNSURE"]
        if not n["finished"]:
            state.note("finished", receipt=rid)
    print(f"\nFINISHED: Kiln {version} is out, {len(steps)} steps done and read back\n" + "\n".join(later(r, p)))
    return code


def named(version, n, asked, standing):
    """The receipt this go is for, or an error that says why there is none."""
    if not n["receipt"]:
        raise PipeError(f"{version} is not prepared: pipe run release:{version} --input release=DIR --input image=DIR --input symbols=DIR")
    if asked is not None:
        if not re.fullmatch(r"[0-9a-f]{12,64}", asked):
            raise PipeError(f"--receipt {asked}: at least the first 12 digits of a receipt's id")
        if not n["receipt"].startswith(asked):
            raise PipeError(f"{asked[:12]} is not the receipt of {version} any more: {n['receipt'][:12]} is. "
                            "That go was for other files; whoever gave it has to say it again")
    elif standing != "patches" or not release.PATCH.fullmatch(version) or n["undone"]:
        why = "it was taken back once" if n["undone"] else "it is no patch" if standing else "the private file has no standing permission"
        raise PipeError(f"which files? pipe go {version} --receipt {n['receipt'][:12]} names them ({why})")
    if n["ready"] != n["receipt"]:
        raise PipeError(f"what comes before go is not done to its end: pipe run release:{version} goes on with it")
    return n["receipt"]


def same_checkout(l, r):
    """The steps of a go run from this checkout: it must be the receipt's commit. Only the publishing itself may have been mended since."""
    if l.tree.commit != r["top"] or l.tree.dirty:
        with tempfile.TemporaryDirectory(prefix="pipe-top-") as scratch:
            top = keys.Tree.at(l.tree.repo, r["top"], scratch).files
        other = sorted(p for p in set(top) | set(l.tree.files) if top.get(p) != l.tree.files.get(p) and not PUBLISHING.fullmatch(p))
        if other:
            raise PipeError(f"this checkout is not the one the receipt was made from: {', '.join(other[:5])}{' …' if other[5:] else ''} differ. "
                            f"git checkout {r['top'][:12]}, then again")
    data = release.parse_data(reader(l.tree)(release.data_path(r["version"])) or "", r["version"])
    changed = [k for k in data if k != "hold" and data[k] != r["release"].get(k)]
    if changed:
        raise PipeError(f"{release.data_path(r['version'])} changed since the receipt was made ({', '.join(changed)}): pipe run release:{r['version']} prepares it again")


def later(r, p):
    """What only shows after a while. It never holds a release back; somebody looks."""
    out = ["look later:"]
    if p.get("nexus.page") and r["release"]["nexus"]["files"]:
        out.append(f"  the version at the top of the page is {r['version']}: {p['nexus.page']}")
        out.append(f"  the scan result of {len(r['release']['nexus']['files'])} new files: {p['nexus.page']}?tab=files")
    for f in r["files"]:
        if f["path"].startswith("windows/") and f["path"].endswith(".exe"):
            out.append(f"  what the virus scanners say about {f['path']}: https://www.virustotal.com/gui/file/{f['sha256']}")
    return out if out[1:] else []


# ---------------------------------------------------------------- undo, hold, status

def undo(pipe, a):
    version, began = _version(a.version), time.monotonic()
    state, machine = state_of(version), machine_of(a)
    n = state.now()
    rid = n["went"]
    if not rid:
        raise PipeError(f"no go was ever given for {version} here: there is nothing to take back")
    state.note("undo", receipt=rid, by=a.by or runs_._person())   # from now on a go that runs starts no step
    alone, code = False, 0
    for wait in (5, 600):  # a second time only when a go was still at it: what its last step did while the first undo looked goes back too
        with working(state, "pipe undo", wait=wait) as alone:
            if not alone:
                pipe.say("pipe go still ends its last step: the manifests go back meanwhile" if wait == 5 else "pipe go does not end")
                if wait != 5:
                    break
            with pipe.Loaded([f"receipt={state.folder(rid)}/in"]) as l:
                def after(step, verdict):
                    if step.name == "publish-undo-manifests" and verdict == "PASS":
                        pipe.say(f"no launcher is offered {version} any more, {time.monotonic() - began:.1f} s after the command")
                code, _ = pipe.start(l, machine, UNDO, more=formats.now(ms=True), after=after)
            if alone and not code:
                state.note("undone", receipt=rid)
        if alone or code:
            break
    if code or not alone:
        print(f"\nNOT TAKEN BACK to the end: pipe undo {version} goes on")
        return code or EXIT["UNSURE"]
    r, _ = release.load_receipt(f"{state.folder(rid)}/in/receipt.json")
    print(f"\nTAKEN BACK: Kiln {version}, {time.monotonic() - began:.0f} s\nwhat cannot be taken back, as far as it was out:\n" + "\n".join(lasting(version, r["release"])))
    with contextlib.suppress(FileNotFoundError):
        with open(f"{state.folder(rid)}/undo-lacks", encoding="utf-8") as f:
            lacks = f.read().strip()
        if lacks:
            print(f"\nLOOK: the build that players are offered now does not have all of its files on the web server:\n{lacks}\nPut them back there, or bring out the next version soon")
            return EXIT["UNSURE"]
    return 0


def hold(a):
    version = _version(a.version)
    state, by = state_of(version), a.by or runs_._person()
    if a.lift:
        state.note("lift", by=by)
        left = state.hold((state.now()["go"] or {}).get("checkout"))
        print(f"{version}: the hold is lifted" + (f", but it is still {left} ({release.data_path(version)})" if left else ""))
        return 0
    state.note("hold", reason=" ".join(a.reason.split()), by=by)
    if state.now()["public"]:
        print(f"{version} is public already, so nothing is held: pipe undo {version} takes it back")
        return EXIT["FAIL"]
    print(f"{version} is on hold: no go starts another step until pipe hold {version} --lift")
    return 0


def describe(state):
    """Everything about a release, as `pipe status VERSION --json` gives it."""
    n = state.now()
    r = release.load_receipt(f"{state.folder(n['receipt'])}/in/receipt.json")[0] if n["receipt"] else None
    held = "" if n["public"] else state.hold((n["go"] or {}).get("checkout"))
    signs = state.signs(r["release"]["sign_off"], r["commit"]) if r else []
    waits = any(lacks for _, lacks in signs) and not n["public"]
    prepared = n["ready"] == n["receipt"]
    answer = next(text for true, text in (
        (not r, "NOT PREPARED"),
        (n["undoing"] and n["done"], "BEING TAKEN BACK"),
        (n["finished"] and not n["open"], "FINISHED"),
        (held, "ON HOLD"),
        (n["public"], "NOT FINISHED"),
        (n["undoing"], "TAKEN BACK"),
        (n["go"], "GO WAS GIVEN"),
        (prepared and waits, "WAITS FOR A SIGN-OFF"),
        (prepared, "READY"),
        (True, "BEING PREPARED")) if true)
    accepted = [{k: x.get(k, "") for k in ("check", "file", "finding", "reason")} for x in r["release"]["accept"]] if r else []
    accepted += [{"check": s["step"], "file": "", "finding": "", "reason": f"{s['accepted']['reason']} ({s['accepted']['by']})"} for s in (r or {"steps": []})["steps"]
                 if s["accepted"] and s["accepted"]["by"] != release.BY_DATA]
    return {"schema": release.SCHEMA, "version": state.version, "answer": answer, "receipt": n["receipt"], "made": r and r["made"], "commit": r and r["commit"],
            "public": n["public"], "held": held, "open": n["open"] if n["go"] else [], "done": sorted(s for s, v in n["done"].items() if v == "PASS"), "steps": n["steps"],
            "red": sorted(s for s, v in n["done"].items() if v != "PASS"), "accepted": accepted,
            "sign_off": [{"name": s["name"], "file": s["file"], "open": lacks} for s, lacks in signs], "go": n["go"] and {k: n["go"][k] for k in ("t", "by")}}


def status(a):
    d = describe(state_of(_version(a.run)))
    if a.json:
        print(json.dumps(d, ensure_ascii=False, indent=1))
        return 0
    v = d["version"]
    print(f"{d['answer']}   Kiln {v}" + (f"   receipt {d['receipt'][:12]}, made {d['made']} from {d['commit'][:12]}" if d["receipt"] else ""))
    if d["held"]:
        print(f"  {d['held']}")
    if d["go"]:
        print(f"  go: {d['go']['by']}, {d['go']['t']}; {len(d['steps']) - len(d['open'])} of {len(d['steps'])} steps done, {'public' if d['public'] else 'not public'}")
    for s in d["open"]:
        print(f"  open: {s}{' (red)' if s in d['red'] else ''}")
    for x in d["sign_off"]:
        print(f"  sign-off  {x['name']}: {'OPEN: ' + x['open'] if x['open'] else x['file'] + ' is there'}")
    for x in d["accepted"]:
        print(f"  accepted  {in_words(x)}")
    go = f"pipe go {v} --receipt {(d['receipt'] or '')[:12]}"
    following = {"NOT PREPARED": f"pipe run release:{v} --input release=DIR --input image=DIR --input symbols=DIR",
                 "BEING PREPARED": f"pipe run release:{v} …, the same command again goes on",
                 "WAITS FOR A SIGN-OFF": f"write what is open above, then {go}",
                 "READY": go, "GO WAS GIVEN": go, "NOT FINISHED": go,
                 "ON HOLD": f"pipe hold {v} --lift", "BEING TAKEN BACK": f"pipe undo {v}"}.get(d["answer"])
    if following:
        print(f"  next: {following}")
    return 0


def _version(text):
    if not is_version(text):
        raise PipeError(f"{text}: not a version like 0.2.0-dev.33.34")
    return text
