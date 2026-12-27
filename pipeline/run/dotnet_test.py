# SPDX-License-Identifier: MIT
"""Runs one unit test project (an xunit v3 program that managed-check built), or a shard of it, and reports what ran.

dotnet_test.py PROJECT SHARD [timing]      SHARD: all, or 2of4 (split = "class")

The tests get the folders they had when everything was built in one place, all their own to write to:
  $TMPDIR/t/bin/<project>/release/    working folder; the other projects that the step takes lie beside it
  $TMPDIR/t/src                       the repository's files that the step declares (read only)

Tests that measure time cannot share the machine. <PROJECT>.timing beside the .csproj names them, one Namespace.Class.Method a line,
"#" begins a reason. They are left out here and run with the word "timing", by a step with nothing beside it.

A test that skips itself is green to xunit, also when it does so because a file is missing that it used to have. So every test that may
be skipped stands in managed/tests/skips.txt, with the reason, and any other skipped test is a red one.

xunit prints one JSON object per line; everything else it prints is the tests' own and goes into the log."""
import collections
import json
import os
import re
import signal
import subprocess
import sys
import threading
import time

SHOWN_CHARS = 400        # of a message in the report; the log has all of it
SLOW_S = 60              # a test that runs longer is named in the log: if the step reaches its limit, this is the one
SKIPS = "managed/tests/skips.txt"
NOTHING_HERE = "no test ran in this shard; the sum over all shards decides"
FRAME = re.compile(r" in (?:\.\./)*src/(\S+?):line (\d+)")


class Run:
    """What the lines of one run add up to."""

    def __init__(self, may_skip=()):
        self.may_skip = may_skip
        self.units = collections.defaultdict(lambda: [0, 0.0])   # class -> [cases that ended, seconds]
        self.open = {}         # case id -> (its first line, when it began)
        self.names = {}        # test id -> display name
        self.case_of = {}      # case id -> its first line
        self.ended = set()     # Class.Method of every case that ended
        self.findings, self.why = [], collections.Counter()
        self.alone = []        # Class.Method of the red tests
        self.wanted = None     # how many cases the program is going to run
        self.total = None      # the last line of a run that came to its end
        self.lock = threading.Lock()

    def line(self, text):
        """Takes one line. Returns what of it belongs into the log."""
        at = text.find('{"$type":')
        try:
            d = json.loads(text[at:]) if at >= 0 else None
        except ValueError:
            d = None
        if d is None:
            return text
        with self.lock:
            return text[:at] + self.event(d["$type"], d)

    def event(self, kind, d):
        case = d.get("TestCaseUniqueID")
        if kind == "discovery-complete":
            self.wanted = d.get("TestCasesToRun")
        elif kind == "test-case-starting":
            self.case_of[case] = d
            self.open[case] = (d, time.monotonic())
        elif kind == "test-starting":
            self.names[d["TestUniqueID"]] = d.get("TestDisplayName", "")
        elif kind == "test-skipped":
            return self.skipped(d, self.case_of[case])
        elif kind == "test-case-finished":
            first, _ = self.open.pop(case)
            unit = self.units[first["TestClassName"]]
            unit[0] += 1
            unit[1] = round(unit[1] + float(d.get("ExecutionTime") or 0), 3)
            self.ended.add(method(first))
        elif kind == "test-assembly-finished":
            self.total = d
        elif "Messages" in d:      # a failed test, a failed clean-up, an error of xunit itself
            return self.failed(kind, d, self.case_of.get(case))
        return ""

    def skipped(self, d, first):
        name, reason = self.names.get(d.get("TestUniqueID")) or first["TestCaseDisplayName"], d.get("Reason") or "no reason given"
        self.why[reason] += 1
        if {name, name.partition("(")[0], method(first)} & set(self.may_skip):
            return ""
        self.alone.append(method(first))
        self.findings.append(finding(name, f"skipped, but not in skips.txt: {reason}", first))
        return (f"SKIPPED  {name}\n{reason}\nIf it used to run, find out what it misses here. If it may be skipped in the full check, "
                f"add it to {SKIPS} with the reason.\n\n")

    def failed(self, kind, d, first):
        name = self.names.get(d.get("TestUniqueID")) or (first or {}).get("TestCaseDisplayName") or d.get("TestCollectionDisplayName") or kind
        message = next((m for m in d["Messages"] if m), "") or next(iter(d.get("ExceptionTypes") or []), None) or kind
        stack = "\n".join(s for s in d.get("StackTraces") or [] if s)
        self.findings.append(finding(name, message, first, stack))
        if first:
            self.alone.append(method(first))
        output = (d.get("Output") or "").rstrip()
        what = "FAILED" if kind == "test-failed" else kind
        return f"{what}  {name}\n{message}\n{stack}\n" + (f"output:\n{output}\n" if output else "") + "\n"


def method(case):
    return f"{case['TestClassName']}.{case.get('TestMethodName') or ''}"


def finding(name, message, case, stack=""):
    """One entry of the report: the test, and the line in its own file where it failed, else where it begins."""
    f = {"test": name, "message": message if len(message) <= SHOWN_CHARS else message[:SHOWN_CHARS] + "…"}
    file = re.sub(r"^(\.\./)*src/", "", (case or {}).get("SourceFilePath") or "")
    lines = [(p, int(n)) for p, n in FRAME.findall(stack)]
    if file:
        f["file"], f["line"] = file, next((n for p, n in lines if p == file), case.get("SourceLineNumber") or 0)
    elif lines:
        f["file"], f["line"] = lines[0]
    return f


def ended(code):
    return f"signal {-code} ({signal.strsignal(-code)})" if code < 0 else f"exit {code}"


def crashed(run, code, errors):
    """The findings when the program ended in the middle: the tests that ran, those in the crash's own stack first."""
    how = ended(code)
    cases = [c for c, _ in run.open.values()]
    # a stack names a method as Class.Method( or, in async code and lambdas, as Class.<Method>
    in_stack = [c for c in cases if any(f"{c['TestClassName']}{x}" in errors for x in
                                        (f".{c['TestMethodName']}(", f".<{c['TestMethodName']}>", f"+<{c['TestMethodName']}>"))]
    named = in_stack or cases
    run.alone[:0] = [method(c) for c in named]
    if not named:
        return [{"message": f"the test program ended with {how} before its last line, while no test ran"}]
    beside = "" if len(named) == 1 else f", {len(named)} tests ran at that moment"
    return [finding(c["TestCaseDisplayName"], f"the test program crashed in this test ({how}{beside})" if in_stack or len(named) == 1 else
                    f"the test program crashed while this test ran ({how}{beside}; its stack names none of them)", c) for c in named]


def execute(command, folder, may_skip):
    """Runs the test program. Returns (Run, exit code, what it wrote to stderr)."""
    run, errors = Run(may_skip), []
    # after a crash: a report with the stacks of all threads, native frames too, printed below the runtime's own words
    env = {**os.environ, "DOTNET_DbgEnableMiniDump": "1", "DOTNET_EnableCrashReportOnly": "1", "DOTNET_DbgMiniDumpName": f"{os.environ['TMPDIR']}/crash"}
    p = subprocess.Popen(command, cwd=folder, env=env, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.PIPE)

    def read_errors():
        for raw in p.stderr:
            errors.append(raw.decode(errors="replace"))
            say(errors[-1], end="")

    done = threading.Event()

    def name_slow_ones():
        named, over = set(), None
        while not done.wait(5):
            if run.total and not over:
                over = time.monotonic()
            elif over and over + SLOW_S < time.monotonic() and None not in named:
                named.add(None)
                say(f"all tests ended {SLOW_S} s ago, but the test program does not end: something that a test started still runs")
            with run.lock:
                slow = [(c, d) for c, (d, began) in run.open.items() if time.monotonic() - began > SLOW_S and c not in named]
            for c, d in slow:
                named.add(c)
                say(f"still running after {SLOW_S} s: {d['TestCaseDisplayName']}")

    threads = [threading.Thread(target=f, daemon=True) for f in (read_errors, name_slow_ones)]
    for t in threads:
        t.start()
    for raw in p.stdout:
        text = run.line(raw.decode(errors="replace").rstrip("\n"))
        if text:
            say(text)
    code = p.wait()
    threads[0].join()
    done.set()
    return run, code, "".join(errors)


def say(text, end="\n"):
    sys.stdout.write(text + end)
    sys.stdout.flush()


def names_in(path):
    """The lines of a list of tests, without the reasons."""
    with open(path, encoding="utf-8") as f:
        return [x for x in (re.sub(r"(^|\s)#.*", "", line).strip() for line in f) if x]


def lists_of(project):
    """The project's folder in the repository, its tests that measure time, and its tests that may be skipped."""
    from glob import glob
    timing = glob(f"managed/**/{project}.timing", recursive=True)
    files = timing + glob(f"managed/**/{project}.csproj", recursive=True)
    skips = [x.split(None, 1) for x in (names_in(SKIPS) if os.path.exists(SKIPS) else [])]
    return (os.path.dirname(files[0]) if files else project, [x for p in timing for x in names_in(p)],
            {test for name, test in (x for x in skips if len(x) == 2) if name == project})


def listed(program, folder):
    """Every test case of the project: [(class, Class.Method)]"""
    r = subprocess.run([*program, "-list", "full/json", "-noColor"], cwd=folder, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, check=True)
    text = r.stdout.decode()
    return [(c["Class"], f"{c['Class']}.{c['Method']}") for c in json.loads(text[text.index("["):])]


def lay_out(project):
    """The folders above. Returns the project's own one, and the projects that its lists of assemblies name but the step does not take."""
    missing = set()
    t = f"{os.environ['TMPDIR']}/t"
    os.makedirs(t)
    # copies, not links: tests write into these folders, and what they write to must not be the store's
    subprocess.run(["cp", "-r", "--no-preserve=mode", f"{os.environ['PIPE_DEP']}/managed-check/bin", f"{t}/bin"], check=True)
    os.symlink(os.environ["PIPE_SRC"], f"{t}/src")
    folder = f"{t}/bin/{project}/release"
    for n in os.listdir(folder):
        if n.endswith(".txt"):
            with open(f"{folder}/{n}", encoding="utf-8") as f:
                text = f.read()
            if "@bin@/" in text:
                with open(f"{folder}/{n}", "w", encoding="utf-8") as f:
                    f.write(text.replace("@bin@/", f"{t}/bin/"))
                missing |= {x for x in re.findall(r"@bin@/([^/\s]+)/", text) if not os.path.isdir(f"{t}/bin/{x}")}
    return folder, sorted(missing)


def main():
    project, shard, what = [*sys.argv[1:], ""][:3]
    folder, missing = lay_out(project)
    if missing:
        deps = ", ".join(f'"managed-check:bin/{x}/**"' for x in missing)
        text = f"{project} uses the output of {', '.join(missing)}: add {deps} to deps in the checks.toml beside its .csproj"
        say(text)
        return report({"verdict": "BROKEN", "message": text}, 1)
    program = ["dotnet", f"{project}.dll"]
    home, timing, may_skip = lists_of(project)
    if what == "timing" and not timing:
        text = f"{project}.timing names no test: write one Namespace.Class.Method a line into it, or remove the file"
        say(text)
        return report({"verdict": "BROKEN", "message": text}, 1)
    options, tests = ["-maxThreads", os.environ["PIPE_CORES"]], {}
    if what == "timing":
        options = ["-parallel", "none"] + [x for m in timing for x in ("-method", m)]
    else:
        options += [x for m in timing for x in ("-method-", m)]
    if shard != "all":
        sys.path.insert(0, "tools/pipe")
        import shards
        try:
            cases = [c for c, m in listed(program, folder) if m not in timing]
        except (subprocess.CalledProcessError, ValueError, KeyError) as e:
            how = ended(e.returncode) if isinstance(e, subprocess.CalledProcessError) else repr(e)
            text = f"the test program could not list its tests: {how}"
            say(text)
            return report({"findings": [{"message": text}], "message": text}, 1)
        whole = collections.Counter(cases)
        with open(f"{os.environ['PIPE_DEP']}/{shards.TIMES}", encoding="utf-8") as f:
            mine = shards.pick(whole, shard, json.load(f))
        tests["whole"] = whole
        options += [x for c in mine for x in ("-class", c)]
        say(f"shard {shard}: {len(mine)} of {len(whole)} classes, {sum(whole[c] for c in mine)} of {len(cases)} test cases")
        if not mine:
            return report({"tests": {**tests, "run": 0, "skipped": 0, "units": {}}, "verdict": "PASS", "message": NOTHING_HERE}, 0)

    run, code, errors = execute([*program, "-reporter", "json", "-noColor", "-noAutoReporters", *options], folder, may_skip)

    findings = run.findings
    total = run.total or {}
    if run.total is None:
        findings = crashed(run, code, errors) + findings
        crash_report()
    elif total["TestsTotal"] - total.get("TestsNotRun", 0) == 0:
        findings.append({"message": "no test ran"})
    elif what == "timing":
        findings += [{"message": f"{project}.timing names {m}, which is no test"} for m in timing if m not in run.ended]
    ran_cases = sum(n for n, _ in run.units.values())
    if run.total and run.wanted is not None and ran_cases != run.wanted:
        findings.append({"message": f"the test program was to run {run.wanted} test cases, and {ran_cases} came to an end"})
    if code and not findings:
        findings.append({"message": f"the test program ended with {ended(code)}, but no test failed"})
    elif total.get("TestsFailed") and not findings:
        findings.append({"message": f"the test program counts {total['TestsFailed']} failed tests, but named none"})
    skipped = total.get("TestsSkipped", sum(run.why.values()))
    ran = total.get("TestsTotal", sum(n for n, _ in run.units.values())) - total.get("TestsNotRun", 0) - skipped
    tests.update(run=ran, skipped=skipped, why=dict(run.why), units=run.units)
    say(f"{project}: {ran} tests ran, {total.get('TestsFailed', len(findings))} failed, {skipped} skipped")
    if findings:
        more = {"message": findings[0]["message"]}
        alone = list(dict.fromkeys(run.alone))[:5]
        if alone:
            say("alone, in a checkout:  dotnet run -c Release --project " + home + " --" + "".join(f" -method '{m}'" for m in alone))
    elif shard != "all" and not ran:
        more = {"verdict": "PASS", "message": NOTHING_HERE}
    else:
        more = {}
    return report({"tests": tests, "findings": findings, **more}, 1 if findings else 0)


def crash_report():
    """The stacks of the crashed program's threads, as the runtime's own helper wrote them."""
    path = f"{os.environ['TMPDIR']}/crash.crashreport.json"
    try:
        with open(path, encoding="utf-8") as f:
            threads = json.load(f)["payload"]["threads"]
    except (OSError, ValueError, KeyError) as e:
        say(f"no crash report ({type(e).__name__}): only what the runtime printed itself is above")
        return
    for t in sorted(threads, key=lambda t: t.get("crashed") != "true"):
        frames = [x.get("method_name") or x.get("unmanaged_name") or f"{x.get('native_module', '?')}+{x.get('native_image_offset', '?')}"
                  for x in t.get("stack_frames", [])]
        if t.get("crashed") == "true" or any("Tests" in x for x in frames):
            say(f"thread {t.get('native_thread_id', '?')}{' CRASHED' if t.get('crashed') == 'true' else ''}")
            say("".join(f"    {x}\n" for x in frames[:60]))


def report(what, code):
    with open(os.environ["PIPE_REPORT"], "w", encoding="utf-8") as f:
        json.dump(what, f, ensure_ascii=False)
    return code


if __name__ == "__main__":
    sys.exit(main())
