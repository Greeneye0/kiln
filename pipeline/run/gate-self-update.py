#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""A player and a server of the last release update to this one, with the files and the addresses that will be published.

    gate-self-update.py launcher frostdev|github    on a clean Ubuntu without a network: the last released launcher finds this release at its real
                                                    address, is told to update and does the rest by itself: it installs the new one, restarts into
                                                    it, and that one puts its Kiln into the game. github: frostdev.io does not answer.
                                                    A release that is signed with a key made for a test (KILN_TEST_UPDATER) is right only when that
                                                    launcher refuses it for its signature and leaves everything as it was
    gate-self-update.py server linux|wine           the last kilnctl and this one put this Kiln over the last one in a server's folder
    gate-self-update.py setup                       this release's Windows setup over the last one's, as the launcher's updater starts it, under Wine

Red only for what the update did wrong. A last launcher that does not start here is INFRA, one that never asked, or whose button nobody found, is UNSURE."""
import glob
import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
import zipfile

HERE = os.path.dirname(os.path.abspath(__file__))
EXIT = {"PASS": 0, "FAIL": 1, "UNSURE": 2, "INFRA": 3, "BROKEN": 4}


def one(pattern):
    found = glob.glob(pattern)
    if len(found) != 1:
        sys.exit(f"gate-self-update: {len(found)} files {pattern}, not one")
    return found[0]


def dep(step):
    return one(f"{os.environ['PIPE_DEP']}/fetch-last-{step}/*")


def number(version):
    """A release's version as it sorts: 0.2.0-dev.33.9 < 0.2.0-dev.33.10+beta.2 < 0.2.0-dev.33.10 < 0.2.0. A test build stands below its release, as in feed.rs."""
    name, _, beta = version.partition("+beta.")
    base, _, pre = name.partition("+")[0].partition("-")
    return [int(x) for x in base.split(".")], not pre, [int(x) for x in re.findall(r"\d+", pre)], not beta, int(beta or 0)


def report(verdict, message, facts=()):
    for x in facts:
        print(f"  {'yes' if x['ok'] else 'NO ' if x['ok'] is False else '?  '} {x['id']}: {x['found']}")
    print(f"{verdict}: {message}")
    with open(os.environ["PIPE_REPORT"], "w", encoding="utf-8") as f:
        json.dump(dict(verdict=verdict, message=message, facts=list(facts)), f)
    return EXIT[verdict]


def fact(id_, ok, found):
    return dict(id=id_, ok=ok, found=str(found)[:300])


def of_facts(facts, what):
    wrong = [f["id"] for f in facts if not f["ok"]]
    return ("FAIL", f"{what}: {'; '.join(wrong)}") if wrong else ("PASS", f"{what}: {len(facts)} facts hold")


# ---------------------------------------------------------------- the launcher

def refused(seen, last_line, source, last):
    """The facts of a release that nobody may get: the last launcher has the real key in it."""
    word = next((x for x in reversed(seen["log"]) if re.search(r"task: update_install\S* failed", x)), last_line)
    settings = {k: seen["settings"].get(k) for k in ("savesKeep", "updateCheck")}
    return [fact(f"it refuses the file from {s} for its signature", f"{s}: the signature does not match the file" in word, word[-300:])
            for s in (("frostdev.io", "GitHub") if source == "frostdev.io" else ("GitHub",))] + [
        fact("it puts nothing into its place", not seen["in_place"], "in place" if seen["in_place"] else "nothing"),
        fact("the last launcher is still the player's", seen.get("file") == last, seen.get("file")),
        fact("the game's Kiln is as it was", seen["game_after"] == seen["game_before"], seen["game_after"]),
        fact("the player's settings are kept", settings == {"savesKeep": 7, "updateCheck": True}, settings)]


def judge(seen, manifest, last=None):
    """(verdict, message, facts) of what the container saw. manifest: the one that is published. last: the SHA-256 of the last launcher, when this
    release is signed with a key made for a test."""
    new, source, log = manifest["version"], {"frostdev": "frostdev.io", "github": "GitHub"}[seen["source"]], "\n".join(seen["log"])
    last_line = next((x for x in reversed(seen["log"]) if "update" in x or "automatic check" in x), "it says nothing about updates")
    if seen.get("trouble") or not seen.get("started"):
        return "INFRA", f"the last released launcher does not start here: {seen.get('trouble') or 'no first line in its log'}", []
    if seen["game_install"] or "unreadable" in seen["game_before"]:
        return "INFRA", f"the last release could not be put into the stand-in for the game: {seen['game_before']}", []
    answered = [u for _, u, code in seen["asked"] if u.endswith("/latest.json") and code == 200]
    if not answered:
        return "UNSURE", "the last released launcher asked for no manifest that is published" + (
            f": it asked for {', '.join(sorted({u for _, u, _ in seen['asked']}))}" if seen["asked"] else ""), []
    facts = [fact("the last launcher is offered this release", seen["offered"], last_line)]
    if not seen["offered"]:
        return "FAIL", f"the last released launcher read {answered[0]} and does not offer {new}: {last_line}", facts
    if not (seen.get("pressed") and seen.get("heard")):
        return "UNSURE", f"nobody could press Update: the buttons that were seen: {', '.join(seen.get('buttons') or []) or 'none'}", facts
    facts.append(fact("the launcher library downloads and verifies the pinned runtime from " + source,
                      seen.get("download") is True, seen.get("runtime_url", "no request")))
    if last:
        facts += refused(seen, last_line, source, last)
        return *of_facts(facts, f"{new} is signed with a key made for a test, and the last released launcher refuses it"), facts
    platform = manifest["platforms"]["linux-x86_64-appimage"]
    came = re.search(rf"{re.escape(new)} from (\S+) is in place", log)
    settings = {k: seen["settings"].get(k) for k in ("savesKeep", "updateCheck", "updateChannel")}
    facts += [
        fact("it downloads this release and puts it into its place", bool(seen["in_place"]), came[0] if came else last_line),
        fact(f"it comes from {source}", bool(came) and came[1] == source, came[1] if came else "nowhere"),
        fact("the file is the one that the manifest names", seen.get("file") == platform["sha256"], seen.get("file")),
        fact("it restarts by itself", bool(seen["restarted"]), last_line),
        fact("this release's launcher runs after it", bool(seen["runs"]), last_line),
        fact("that one knows that it is an update", bool(seen["updated"]), last_line),
        fact("the shipped launcher resumes and checks the pack", f"runtime: Kiln {manifest['kiln']['runtime']} downloaded (Pack, 0 bytes) and checked" in log, last_line),
        fact("this release's Kiln is in the game, without a word of the player", seen["game_after"] == manifest["kiln"]["runtime"], seen["game_after"]),
        fact("the player's settings are kept", settings == {"savesKeep": 7, "updateCheck": True, "updateChannel": manifest["kiln"]["channel"]}, settings)]
    return *of_facts(facts, f"the last released launcher updates itself to {new} from {source}"), facts


def launcher(source):
    release, tmp, out = f"{os.environ['PIPE_IN']}/release", os.environ["TMPDIR"], os.environ["PIPE_OUT"]
    with open(f"{release}/updates/github/latest.json", encoding="utf-8") as f:
        manifest = json.load(f)
    app = dep("appimage")
    last = re.search(r"kiln-launcher_(.+)_amd64", os.path.basename(app))[1]
    if number(manifest["version"]) <= number(last):   # a try on a folder that is out already
        return report("UNSURE", f"{manifest['version']} is not newer than the last release, {last}: no launcher would offer it")
    have = subprocess.run(["tools/release/linux-build/start-image.sh", "--update"], stdout=subprocess.PIPE, text=True)   # makes it on a machine that has none
    if have.returncode:
        return report("INFRA", "the image of the self-update is not on this machine and could not be made: the log says why")
    for d in ("last", "player"):
        os.makedirs(f"{tmp}/{d}")
    shutil.copy(app, f"{tmp}/last/Launcher.AppImage")
    shutil.copy(dep("kilnctl"), f"{tmp}/last/kilnctl")
    shutil.copy(dep("runtime"), f"{tmp}/last/runtime.zip")
    deps = os.environ["PIPE_DEP"]
    shutil.copy(f"{deps}/gate-runtime/gate-runtime", f"{tmp}/last/gate-runtime")
    shutil.copy(f"{deps}/check-runtime-pack/kiln-runtime-pin.json", f"{tmp}/last/pin.json")
    os.chmod(f"{tmp}/last/gate-runtime", 0o755)
    os.chmod(f"{tmp}/last/kilnctl", 0o755)
    name = f"kiln-self-update-{os.urandom(4).hex()}"
    env = dict(NEW=manifest["version"], CHANNEL=manifest["kiln"]["channel"], SOURCE=source, OWNER_UID=os.getuid(), OWNER_GID=os.getgid())
    hold, held = os.pipe()   # the container lives as long as this end is open (ends-with-caller.sh)
    try:
        r = subprocess.run(["docker", "run", "-i", "--rm", "--init", "--platform", "linux/amd64", "--name", name, "--network", "none", "--shm-size", "512m",
                            "--memory", f"{os.environ.get('PIPE_RAM_GB', '4')}g", "-v", f"{release}:/release:ro", "-v", f"{tmp}/last:/last:ro", "-v", f"{tmp}/player:/player",
                            "-v", f"{out}:/out", "-v", f"{HERE}/gate-self-update-inside.py:/inside.py:ro",
                            "-v", f"{os.path.abspath('tools/release/linux-build/ends-with-caller.sh')}:/ends-with-caller.sh:ro",
                            *(w for k, v in env.items() for w in ("-e", f"{k}={v}")), have.stdout.strip(), "bash", "/ends-with-caller.sh", "python3", "-I", "/inside.py"],
                           stdin=hold, timeout=600)
    except subprocess.TimeoutExpired:
        subprocess.run(["docker", "rm", "-f", name], capture_output=True)
        return report("INFRA", "the container did not end in ten minutes")
    finally:
        os.close(held)
        os.close(hold)
    try:
        with open(f"{out}/facts.json", encoding="utf-8") as f:
            seen = json.load(f)
    except (OSError, ValueError):
        return report("INFRA", f"the container ended with {r.returncode} and says nothing")
    last_sha = None
    if os.environ.get("KILN_TEST_UPDATER"):
        with open(app, "rb") as f:
            last_sha = hashlib.sha256(f.read()).hexdigest()
    return report(*judge(seen, manifest, last_sha))


# ---------------------------------------------------------------- a server

OWNERS = {"enshrouded_server.json": '{"name": "a server", "slotCount": 7}\n', "savegame/3ad85aea": "a world\n", "kiln/config/theirs.json": '{"theirs": 1}\n',
          "kiln/mods/theirs/kiln.mod.json": '{"id": "theirs", "name": "Theirs", "version": "1.0.0"}\n', "kiln/data/theirs/book.json": "{}\n"}


def files_of(runtime):
    """({path: SHA-256} of what a server gets of this runtime zip, its version)."""
    sys.path.insert(0, "tools/release/lib")
    import serverpack
    with zipfile.ZipFile(runtime) as z:
        about = serverpack.read_runtime(z)
    parts = serverpack.server_components(about)
    return {f["path"]: f["sha256"] for f in about["files"] if f["component"] in parts}, about["version"]


def server_facts(folder, old, new, version, code, said):
    """What is right in a server's folder after the update. old, new: {path: SHA-256}"""
    def sha(p):
        try:
            with open(f"{folder}/{p}", "rb") as f:
                return hashlib.sha256(f.read()).hexdigest()
        except OSError:
            return None
    other = sorted(p for p, want in new.items() if sha(p) != want)
    stale = sorted(p for p in set(old) - set(new) if os.path.exists(f"{folder}/{p}"))
    theirs = sorted(p for p, text in OWNERS.items() if sha(p) != hashlib.sha256(text.encode()).hexdigest())
    try:
        with open(f"{folder}/kiln/.install.json", encoding="utf-8") as f:
            installed = json.load(f)["runtime"]["version"]
    except (OSError, ValueError, KeyError) as e:
        installed = repr(e)

    def some(paths, none):
        return f"{len(paths)}: {', '.join(paths[:4])}" if paths else none
    return [fact("kilnctl says that it went well", code == 0, said.strip().splitlines()[-1:] or "nothing"),
            fact("every file is this release's", not other, some(other, f"{len(new)} files")),
            fact("no file of the last release is left over", not stale, some(stale, "none")),
            fact("the receipt names this release", installed == version, installed),
            fact("the owner's settings, mods, data and world are as they were", not theirs, some(theirs, f"{len(OWNERS)} files"))]


def server(where):
    release, tmp = f"{os.environ['PIPE_IN']}/release/runtime", os.environ["TMPDIR"]
    wine = ["wine"] if where == "wine" else []
    end = ".exe" if wine else ""

    def install(ctl, runtime, folder):
        def path(p):
            return subprocess.run(["winepath", "-w", p], capture_output=True, text=True, check=True).stdout.strip() if wine else p
        r = subprocess.run([*wine, ctl, "bundle", "install", path(runtime), "--dir", path(folder)], capture_output=True, text=True, errors="replace", timeout=240)
        return r.returncode, r.stdout + r.stderr
    last_ctl, new_ctl = f"{tmp}/last-kilnctl{end}", f"{tmp}/new-kilnctl{end}"
    shutil.copy(dep(f"kilnctl{end.replace('.', '-')}"), last_ctl)
    shutil.copy(f"{release}/kilnctl{end}", new_ctl)
    for p in (last_ctl, new_ctl):
        os.chmod(p, 0o755)
    last, new = dep("runtime"), one(f"{release}/kiln-runtime-*.zip")
    (old_files, old_version), (new_files, version) = files_of(last), files_of(new)
    if wine:
        os.environ.update(WINEPREFIX=f"{tmp}/pfx", WINEDEBUG="-all", WINEDLLOVERRIDES="mscoree,mshtml=;winemenubuilder.exe=d")
        os.makedirs(f"{tmp}/pfx")
        if subprocess.run(["wine", "wineboot", "-i"], capture_output=True, timeout=180).returncode:
            return report("INFRA", "Wine makes no prefix here")
    facts = []
    for by, ctl in (("the last kilnctl", last_ctl), ("this kilnctl", new_ctl)):
        folder = f"{tmp}/server-{len(facts)}"
        os.makedirs(folder)
        with open(f"{folder}/enshrouded_server.exe", "w", encoding="ascii") as f:
            f.write("a stand-in for the server\n")
        code, said = install(last_ctl, last, folder)
        print(said)
        for p, text in OWNERS.items():
            os.makedirs(os.path.dirname(f"{folder}/{p}") or folder, exist_ok=True)
            with open(f"{folder}/{p}", "w", encoding="utf-8", newline="") as f:
                f.write(text)
        before = server_facts(folder, {}, old_files, old_version, code, said)
        if not all(f["ok"] for f in before):   # nothing of this release was asked yet
            return report("INFRA", "the last release cannot be installed here, so nobody knows about an update", before)
        code, said = install(ctl, new, folder)
        print(said)
        facts += [{**f, "id": f"{by}: {f['id']}"} for f in server_facts(folder, old_files, new_files, version, code, said)]
    if wine:
        subprocess.run(["wineserver", "-k"], capture_output=True)
    return report(*of_facts(facts, f"a server's Kiln goes from {old_version} to {version}"), facts)


# ---------------------------------------------------------------- the Windows setup

def installed(file, version):
    """(ok, what it says) of the --selftest report of the launcher that the setup left. Which Nexus registration it was built with is
    check-nsis's question: that one runs in the release and knows its settings, this one runs on any folder. A test build's launcher says the
    Kiln version alone (1.0.0-beta.2 is Kiln 1.0.0); its number is in the address of the runtime that it fetches."""
    kiln = re.sub(r"-beta\.\d+$", "", version)
    try:
        with open(file, encoding="utf-8") as f:
            r = json.load(f)
        bad = [f"{c['name']}: {c['detail']}" for c in r["checks"] if c["ok"] is not True]
        good = r["ok"] is True and bool(r["checks"]) and not bad and (r["distribution"], r["releaseBuild"], r["kiln"]) == ("direct", True, kiln)
        good = good and r.get("runtimeMarker") == "KILN-LAUNCHER-RUNTIME:fetch"
        if kiln != version and not any(c["name"] == "runtime_source" and f"/downloads/{version}/runtime/" in c["detail"] for c in r["checks"]):
            good, bad = False, [*bad, f"runtime_source does not name {version}"]
        return good, "; ".join([f"Kiln {r['kiln']}, {r['distribution']}, {len(r['checks'])} checks", *bad])
    except (OSError, ValueError, KeyError) as e:
        return False, f"no report: {e!r}"


def setup():
    release, tmp = f"{os.environ['PIPE_IN']}/release", os.environ["TMPDIR"]
    prefix = f"{tmp}/pfx"
    os.makedirs(prefix)
    os.environ.update(WINEPREFIX=prefix, WINEDEBUG="-all", WINEDLLOVERRIDES="mscoree,mshtml=;winemenubuilder.exe=d")
    new, last = one(f"{release}/windows/kiln-launcher_*_x64-setup.exe"), dep("setup")
    version = re.search(r"kiln-launcher_(.+)_x64-setup", os.path.basename(new))[1]

    print(f"under {subprocess.run(['wine', '--version'], capture_output=True, text=True, timeout=60).stdout.strip() or 'a Wine that does not say which'}", flush=True)

    def wine(*words):
        with open(f"{tmp}/wine.log", "w+", encoding="utf-8", errors="replace") as log:   # a file: a pipe would also wait for whatever the setup leaves running
            try:
                code = subprocess.run(["wine", *words], stdin=subprocess.DEVNULL, stdout=log, stderr=log, timeout=180).returncode
                subprocess.run(["wineserver", "-w"], timeout=180)
            finally:
                log.seek(0)
                print("\n".join(f"  wine {os.path.basename(words[0])}: {x}" for x in log.read().splitlines()[-15:]), flush=True)
        return code

    def launchers():
        return sorted(p for p in glob.glob(f"{prefix}/drive_c/**/kiln-launcher.exe", recursive=True))
    wine("wineboot", "-i")
    # as if WebView2 were there, so that the setups download nothing (check-nsis.sh says why under HKCU)
    wine("reg", "add", r"HKCU\SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}", "/v", "pv", "/t", "REG_SZ", "/d", "120.0.0.0", "/f")
    code = wine(last, "/S")
    if len(before := launchers()) != 1:
        return report("INFRA", f"the last release's setup ended with {code} and left {len(before)} launchers")
    was = hashlib.sha256(open(before[0], "rb").read()).hexdigest()
    users = one(f"{prefix}/drive_c/users/*/AppData/Local") if len(glob.glob(f"{prefix}/drive_c/users/*/AppData/Local")) == 1 else \
        next(p for p in glob.glob(f"{prefix}/drive_c/users/*/AppData/Local") if "Public" not in p)
    data, text = f"{users}/Kiln/settings.json", '{"savesKeep": 7}\n'
    os.makedirs(os.path.dirname(data), exist_ok=True)
    with open(data, "w", encoding="utf-8") as f:
        f.write(text)
    code = wine(new, "/P", "/UPDATE")   # the updater's words (tauri-plugin-updater, installMode passive) but /R, which starts the launcher's window
    after = launchers()
    facts = [fact("the setup ends well", code == 0, f"exit {code}"),
             fact("there is one launcher, where the last one was", after == before, ", ".join(p[len(prefix):] for p in after) or "none")]
    if after:
        facts.append(fact("it is another one", hashlib.sha256(open(after[0], "rb").read()).hexdigest() != was, "changed or not"))
        answer = f"{tmp}/selftest.json"
        code = wine(after[0], "--selftest", "--out", "Z:" + answer.replace("/", "\\"))
        good, says = installed(answer, version)
        facts.append(fact("the installed launcher passes its --selftest and says this version", code == 0 and good, f"exit {code}, {says}"))
    with open(data, encoding="utf-8") as f:
        kept = f.read()
    facts.append(fact("the player's settings are kept", kept == text, kept.strip()))
    return report(*of_facts(facts, f"the setup of {version} over the last release's"), facts)


def main(what):
    ways = {("launcher", "frostdev"): launcher, ("launcher", "github"): launcher, ("server", "linux"): server, ("server", "wine"): server, ("setup",): setup}
    if what not in ways:
        sys.exit(__doc__)
    try:
        return ways[what](*what[1:])
    except subprocess.TimeoutExpired as e:   # it stops the release as a red does, and says that the machine may have been slow
        return report("INFRA", f"{' '.join(os.path.basename(str(x)) for x in e.cmd[:3])} did not end in {e.timeout:.0f} s")


if __name__ == "__main__":
    sys.exit(main(tuple(sys.argv[1:])))
