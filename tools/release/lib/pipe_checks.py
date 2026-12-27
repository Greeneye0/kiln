#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""What a run of the release checks in tools/pipe leaves for release.sh (pipe-checks.sh calls this; PIPE_STORE, PIPE_RUNS: where it ran).

usage: pipe_checks.py TOOLS_PIPE TARGET EXIT_CODE SINCE CHECKS_DIR LOG [FOLDER LIST]

Prints what every step printed, for release.log: indented, so that no line of a step looks like a check's result. Writes
CHECKS_DIR/TARGET.results: one PASS or FAIL line per check, in the target's order; an answer that is neither (INFRA, UNSURE, BROKEN,
NOT RUN) is a FAIL that names it. Puts the logs and pictures of the start tests into CHECKS_DIR/start-ubuntu22[-nexus], and what a lab of the
gate that is not green left into CHECKS_DIR/gate/ (a red try before or after the one that counts: red-1/ in there).
It ends well only if that file is there, whole, and from a run that was at work after SINCE (seconds since 1970): the last run in
PIPE_RUNS may be the one of an earlier try, when tools/pipe could not start this time. LOG is only named in the lines.
FOLDER LIST: the run was one beside the build (KILN_PIPE_STAGES, word files). It counts only if it is an answer about the files of the finished
FOLDER: every check green, or one red for good, and the files are those of LIST, the last list. Else the last line on stderr says why not,
and the checks run once more on that folder; what the labs left until then is in CHECKS_DIR/gate/early/."""
import datetime
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import early_files

START = {"check-ubuntu-direct": "start-ubuntu22", "check-ubuntu-nexus": "start-ubuntu22-nexus"}


def kept_in(step, verdict):
    """The folder in CHECKS_DIR for what this step left, or None: gate-lab/labs/gate-start/scenario.toml -> gate/gate-start."""
    if step["step"].startswith("gate-") and step["kind"] in ("check", "lab") and verdict != "PASS":
        return "gate/" + (step["step"].split("/")[-2] if step["step"].endswith("/scenario.toml") else step["step"])
    return START.get(step["step"])


def keep(step, r, store, checks, early=False):
    """What a step left, for people, into its folder. Of a lab that was red and then green the red try is what they want to see."""
    to = kept_in(step, r["verdict"])
    if not to or early and not to.startswith("gate/"):
        return
    to = os.path.join(checks, to.replace("gate/", "gate/early/", 1) if early else to)
    reds = [t for t in r["tries"] if t["verdict"] == "FAIL" and t.get("outputs")] if step["step"].startswith("gate-") else []
    if not all([store.lay_out(r, to), *(store.lay_out(t, os.path.join(to, f"red-{i}")) for i, t in enumerate(reds, 1))]):
        print(f"  | (its pictures and logs are no longer in {os.environ['PIPE_STORE']})")


def results(lines, code, log="release.log"):
    """The engine's lines as release.sh's. A run that did not end well, or that looked at nothing, is never all PASS."""
    out = []
    for line in lines:
        word, _, text = line.partition("  ")
        out.append(line if word == "PASS" else f"FAIL  {text} (see {log})" if word == "FAIL" else f"FAIL  {text} [{word}] (see {log})")
    if (code or not out) and not any(x.startswith("FAIL") for x in out):
        out.append(f"FAIL  the checks in tools/pipe ended with exit code {code}" + ("" if out else " and looked at nothing") + f" (see {log})")
    return out


def at_work(run, since):
    """Did an engine begin or end this run after that time? (It may have begun before: a second command follows an engine that is still at it.)"""
    return any(e["ev"] in ("begin", "done") and datetime.datetime.fromisoformat(e["t"]).timestamp() >= since - 0.001 for e in run.events())


def no_answer(run, lines, code):
    """Why a run beside a build says nothing about the release, or "". What ended another way than by itself was no look at all of the files, and
    red and then green (UNSURE) may have been the build beside it."""
    done = run.done()
    if not done or done["exit"] != code:
        return f"tools/pipe ended with {code} and without an answer"
    if (code == 0 and lines and all(x.startswith("PASS") for x in lines)) or (code == 1 and any(x.startswith("FAIL ") for x in lines)):
        return ""
    first = next((x for x in lines if not x.startswith("PASS")), "no check ran")
    return f"{done['verdict']}: {first}"


def main(tools, target, code, since, checks, log, folder=None, listed=None):
    sys.path.insert(0, tools)
    import report
    import runs
    from formats import PipeError, write_atomic
    from store import Store
    try:
        run, store = runs.Runs(os.environ["PIPE_RUNS"]).find(None), Store(os.environ["PIPE_STORE"], create=False)
        plan = run.plan()
    except PipeError as e:
        raise SystemExit(f"pipe_checks.py: {e}") from None
    if plan["target"] != target or not at_work(run, float(since)):
        raise SystemExit(f"pipe_checks.py: tools/pipe did not start on {target}: the last run, {run.name}, is an earlier one")
    lines = report.check_lines(run)
    if folder:
        why = no_answer(run, lines, int(code))
        if why:
            for s in plan["steps"]:   # the next run may be green, and this is all that is left of a fault that comes and goes
                if r := run.result(s["step"]):
                    keep(s, r, store, checks, early=True)
            raise SystemExit(f"pipe_checks.py: {why}")
        try:
            early_files.same(listed, folder)
        except (early_files.Trouble, OSError) as e:
            raise SystemExit(f"pipe_checks.py: {e}") from None
    for s in plan["steps"]:
        r = run.result(s["step"])
        if r is None:
            continue
        print(f"-- {s['step']}: {r['verdict']}, {r['wall_s']:.1f} s")
        for line in report.log(run, s["step"], store).splitlines():
            print("  | " + line)
        keep(s, r, store, checks)
    sys.stdout.flush()
    write_atomic(os.path.join(checks, target + ".results"), "".join(x + "\n" for x in results(lines, int(code), log)).encode())


if __name__ == "__main__":
    if len(sys.argv) not in (7, 9):
        sys.exit("usage: pipe_checks.py TOOLS_PIPE TARGET EXIT_CODE SINCE CHECKS_DIR LOG [FOLDER LIST]")
    main(*sys.argv[1:])
