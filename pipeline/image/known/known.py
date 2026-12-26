# SPDX-License-Identifier: MIT
"""The five known steps (image.py known): small, but each goes through a whole toolchain of the image as Kiln's own steps do.
Two machines that hold the same image have to make the same bytes; known.toml holds their SHA-256."""
import collections
import concurrent.futures
import hashlib
import os
import pathlib
import shutil
import sys
import tempfile
import threading

HERE = pathlib.Path(__file__).resolve().parent
REPO = HERE.parents[2]
STEPS = ("win-dll", "rust-linux", "rust-windows", "dotnet-lib", "nsis-setup")
MORE = {"rust-windows": ["pipeline/run/rust-link.py"]}  # what a step reads beside its own folder
Step = collections.namedtuple("Step", "name run src kind")


def make(seal, name, tmp, cores):
    """Runs one step sealed. Returns (Ended, {output: sha256}, the log's text)."""
    import execute
    files = sorted(p.relative_to(REPO).as_posix() for p in (HERE / name).rglob("*") if p.is_file()) + MORE.get(name, [])
    step = Step(f"known-{name}", (f"pipeline/image/known/{name}/build.sh",), tuple(files), "build")
    base = pathlib.Path(tmp) / name
    for d in ("src", "dep", "in", "out", "tmp", "home"):
        (base / d).mkdir(parents=True)
    for f in files:
        (base / "src" / f).parent.mkdir(parents=True, exist_ok=True)
        shutil.copy(REPO / f, base / "src" / f)
    env = {"LANG": "C.UTF-8", "TZ": "UTC", "PIPE_CORES": str(cores), "CMAKE_BUILD_PARALLEL_LEVEL": str(cores), "CARGO_BUILD_JOBS": str(cores)}
    limits = execute.Limits(cores=cores, ram_gb=4, limit_s=300, env=env, caches={}, log=str(base / "log.txt"), tmp=str(base / "tmp"),
                            home=str(base / "home"), report=str(base / "report.json"), stop=threading.Event())
    ended = seal.run_step(step, execute.View(str(base / "src"), str(base / "dep"), str(base / "in")), str(base / "out"), limits)
    made = {p.relative_to(base / "out").as_posix(): hashlib.sha256(p.read_bytes()).hexdigest() for p in sorted((base / "out").rglob("*")) if p.is_file()}
    return ended, made, (base / "log.txt").read_text(errors="replace")


def main(pin=False, keep=None):
    """keep: a folder that takes the outputs, to compare them between two machines."""
    sys.path.insert(0, str(REPO / "tools" / "pipe"))
    import image
    import seal as seals
    seal = seals.Seal()
    file = HERE / "known.toml"
    want = {} if pin else image.read_toml(file)
    if want and want["contents"] != seal.digest:
        raise image.ImageError(f"known.toml belongs to the image {want['contents'][:16]}, this is {seal.digest[:16]}: image.py known --pin")
    red, got = 0, {}
    with tempfile.TemporaryDirectory(prefix="kiln-known-", ignore_cleanup_errors=True) as tmp:
        cores = max(1, int(os.environ.get("PIPE_CORES") or os.cpu_count()) // len(STEPS))
        with concurrent.futures.ThreadPoolExecutor(len(STEPS)) as pool:
            for name, (ended, made, log) in zip(STEPS, pool.map(lambda n: make(seal, n, tmp, cores), STEPS)):
                got[name] = made
                if ended.why != "exit" or ended.exit or ended.left or not made:  # left: the engine takes no output of such a step
                    red += 1
                    print(f"FAIL  {name}: {ended.why} {ended.exit}, {ended.left} processes left {ended.note}\n" + "\n".join(log.splitlines()[-40:]))
                    continue
                other = [f for f in made if made[f] != want.get("step", {}).get(name, {}).get(f)] if want else []
                red += bool(other)
                print(f"{'FAIL' if other else 'PASS'}  {name}: {ended.wall_s:.1f} s, {ended.cpu_s:.1f} CPU seconds, {ended.peak_mb} MB"
                      + (f": other bytes in {', '.join(other)}" if other else ""))
                for f, sha in made.items():
                    print(f"      {sha}  {f}")
        if keep:
            for name in STEPS:
                shutil.copytree(f"{tmp}/{name}/out", f"{keep}/{name}")
    if pin and not red:
        file.write_text("# Written by image.py known --pin; not by hand. The outputs of the five known steps in the image of these contents.\n"
                        f'schema = 1\ncontents = "{seal.digest}"\n'
                        + "".join(f"\n[step.{n}]\n" + "".join(f'"{f}" = "{s}"\n' for f, s in got[n].items()) for n in STEPS))
        print("known: written into known.toml: commit it")
    print(f"known: {len(STEPS) - red} of {len(STEPS)} steps " + ("ended well" if pin else "gave the known bytes") + f" in the image {seal.digest[:16]}")
    return 1 if red else 0
