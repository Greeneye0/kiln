#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The page on Nexus Mods, one step at a time, with nexus.py's own functions. A version that is up there cannot be taken back, so
before each POST the file's number of versions is written down: a step that was killed looks at the page and knows whether it landed.
It is written where nexus.py writes it (state["sent"][VERSION] in the state file), so a release that broke off may go on with either of the two.

  publish_nexus.py CONFIG.json ready          save the page's text, make the new one, the changelog and the archives (reads only)
  publish_nexus.py CONFIG.json file KIND      one new version of that file
  publish_nexus.py CONFIG.json page           the changelog and the page's text
  publish_nexus.py CONFIG.json ask            what the page says now, and the text this release would give it (reads only)
With --look: change nothing, exit 1 and say what is missing.
NOT TRIED against the real page yet as a step: how long after a POST the page still shows the old number of versions. For settle_s seconds
after a POST whose answer was lost nothing is sent again; were the page slower than that, a file could get its version twice.
CONFIG: {release, version, api_number, banner, notes, keep, files, api, mod, page, env, state, settle_s, single_part_max, poll_s}
"""
import contextlib
import difflib
import fcntl
import hashlib
import json
import os
import re
import shutil
import sys
import time

sys.dont_write_bytecode = True
HERE = os.path.dirname(os.path.realpath(__file__))
sys.path[:0] = [f"{HERE}/../../pipe", f"{HERE}/.."]
import formats  # noqa: E402
import nexus  # noqa: E402
import release  # noqa: E402

REPO = os.path.realpath(f"{HERE}/../../..")


class Missing(Exception):
    """--look: this is not done yet."""


class Unsure(Exception):
    """Only a person can tell what happened."""


def plain(text):
    """The page's text as nexus.py compares it: the site stores line breaks as "<br />" before each line."""
    return re.sub(r"<br\s*/?>", "", text or "").strip()


def short(version):
    return version.split("-dev.")[-1]


def slug(version):
    """The name of the release's page on the site, as publish-feed.sh gives it: dev-33-34, 1-0-0"""
    return version.split("-", 1)[-1].replace(".", "-")


def sha(path):
    with open(path, "rb") as f:
        return hashlib.file_digest(f, "sha256").hexdigest()


def new_text(live, version, api, banner):
    """The page's text for this release: in the box at the top, the four lines that name the release change, and nothing else."""
    lines = live.split("\n")
    end = next((i for i, line in enumerate(lines) if "[/quote]" in line), None)
    m = re.search(r"Kiln (\d[\w.-]*\w) is out", "\n".join(lines[:(end or 0) + 1]))
    if end is None or not m:
        raise nexus.Fail("the page's text has no box at the top ([quote] … [/quote]) that says \"Kiln <version> is out\": put it back, or write the page by hand")
    old, done = m[1], set()
    o, n = short(old), short(version)
    for i, line in enumerate(lines[:end + 1]):
        if f"Kiln {old} is out" in line:
            line, what = line.replace(f"Kiln {old} is out", f"Kiln {version} is out"), "title"
        elif line.startswith(f"[b][color=#F9C74F]New in {o}[/color][/b]"):
            line, what = f"[b][color=#F9C74F]New in {n}[/color][/b] {banner}", "new"
        elif line.startswith("[b][color=#F9C74F]Mod authors[/color][/b] Mod API "):
            line, what = re.sub(r"Mod API \[b\][\d.]+\[/b\] \(use the [\w.-]+ SDK\)", f"Mod API [b]{api}[/b] (use the {n} SDK)", line), "api"
        elif f"/tag/v{old}]" in line and f"/{slug(old)}]" in line:
            line, what = line.replace(f"/{slug(old)}]", f"/{slug(version)}]").replace(f"/tag/v{old}]", f"/tag/v{version}]") \
                .replace(f"What's new in {o}", f"What's new in {n}"), "links"
        else:
            continue
        lines[i] = line
        done.add(what)
    if done != {"title", "new", "api", "links"}:
        raise nexus.Fail(f"the box at the top of the page lacks the line of {', '.join(sorted({'title', 'new', 'api', 'links'} - done))} for {old}: "
                         "put it back, or write the page by hand")
    text = "\n".join(lines)
    left = [line for line in lines[:end + 1] if old in line or f"{o} " in line] if old != version else []
    left = [line for line in left if banner not in line]
    if left:
        raise nexus.Fail(f"the box at the top of the page still names {old}: {left[0][:120]}")
    return text


class Page:
    def __init__(self, config, look):
        self.c, self.look = config, look
        nexus.check_api_url(config["api"])
        self.api = nexus.Api(config["api"], nexus.read_key(config["env"]), config["version"], dry=look)
        self.keep = config["keep"]
        os.makedirs(f"{self.keep}/files", exist_ok=True)

    def mod(self):
        return self.api.call("GET", f"/mods/{self.c['mod']}")["data"]

    def files(self):
        return {f["name"]: f for f in self.api.call("GET", f"/mods/{self.c['mod']}/files")["data"]["mod_files"]}

    def changelogs(self):
        return [e for e in self.api.call("GET", f"/mods/{self.c['mod']}/changelogs")["data"] if e.get("version") == self.c["version"]]

    def path(self, name):
        return f"{self.keep}/{name}"

    def text(self, name):
        try:
            with open(self.path(name), encoding="utf-8") as f:
                return f.read()
        except FileNotFoundError:
            return None

    def write(self, name, text):
        formats.write_atomic(self.path(name), text.encode())

    # ------------------------------------------------------------ before "go"

    def ask(self):
        c = self.c
        live, files = plain(self.mod().get("description")), self.files()
        new = new_text(live, c["version"], c["api_number"], c["banner"]) if c["files"] else live
        print("\n".join(difflib.unified_diff(live.splitlines(), new.splitlines(), "the page now", "after this release", lineterm="", n=0)))
        for kind in c["files"]:
            f = files.get(nexus.KINDS[kind][1])
            print(f"{kind}: " + (f"{f['versions_count']} versions, one more comes" if f else "NOT ON THE PAGE: a new file would be made there"))
        return f"{len(self.changelogs())} changelogs of {c['version']} are there"

    def ready(self):
        c = self.c
        live, before, new = plain(self.mod().get("description")), self.text("page-before.bbcode"), self.text("page.bbcode")
        if new is None or live not in (before, new):
            if self.look:
                raise Missing("the page's new text is not made yet" if new is None else
                              "somebody edited the page's text since the new one was made from it")
            new = new_text(live, c["version"], c["api_number"], c["banner"])
            if not nexus.names_version(new, c["version"]):
                raise nexus.Fail(f"the page's new text does not name {c['version']}")
            self.write("page-before.bbcode", live)
            self.write("page.bbcode", new)
            print("\n".join(difflib.unified_diff(live.splitlines(), new.splitlines(), "the page now", "after this release", lineterm="", n=0)))
        with open(c["notes"], encoding="utf-8") as f:
            changelog = re.sub(r"^# .*\n+", "", f.read().strip())
        if len(changelog) > 65000:
            raise nexus.Fail(f"the notes have {len(changelog)} characters, a changelog there holds 65000")
        if self.text("changelog.md") != changelog:
            if self.look:
                raise Missing("the changelog is not made yet")
            self.write("changelog.md", changelog)
        for kind in c["files"]:
            if self.record(kind).get("done") or self.by_hand(kind) or self.archive(kind):
                continue
            if self.look:
                raise Missing(f"the archive of {kind} is not made yet")
            tmp = self.path(f"files/{kind}.tmp")
            os.makedirs(tmp, exist_ok=True)
            z = nexus.make_zip(c["release"], kind, c["version"], tmp)
            nexus.refuse_nested_archives(z)
            if kind in nexus.LAUNCHER_KINDS:
                nexus.validate_launcher_archive(z, REPO)
            os.makedirs(self.path(f"files/{kind}"), exist_ok=True)
            self.write(f"files/{kind}.sha256", sha(z))
            os.replace(z, self.path(f"files/{kind}/{os.path.basename(z)}"))
            print(f"{kind}: {os.path.basename(z)}")
        return f"the page's text, the changelog and {len(c['files'])} archives are ready"

    def archive(self, kind):
        folder = self.path(f"files/{kind}")
        names = [n for n in os.listdir(folder) if not n.endswith(".tmp")] if os.path.isdir(folder) else []
        if not names or sha(f"{folder}/{names[0]}") != self.text(f"files/{kind}.sha256"):  # not made, or not what was made
            return None
        return f"{folder}/{names[0]}"

    # ------------------------------------------------------------ after "go"

    def record(self, name):
        return nexus.load_state(self.c["state"]).get("sent", {}).get(self.c["version"], {}).get(name, {})

    def by_hand(self, kind):
        """nexus.py finished this version, this file with it."""
        return kind in (nexus.load_state(self.c["state"]).get("releases", {}).get(self.c["version"], {}).get("files") or {})

    def send(self, name, before, path, body):
        state = nexus.load_state(self.c["state"])
        sent = state.setdefault("sent", {}).setdefault(self.c["version"], {})
        return nexus.send(self.api, path, body, sent, name, before, lambda: nexus.save_state(self.c["state"], state))

    def landed(self, name, count):
        """After a POST whose answer nobody saw: did it land? count() is what the page says now."""
        rec = self.record(name)
        if not rec or rec.get("done"):
            return bool(rec)
        while True:
            now = count()
            if now == rec["before"] + 1:
                return True
            if now != rec["before"]:
                raise Unsure(f"the page had {rec['before']} of {name} before this release's POST and has {now} now, so somebody else added one too: look at "
                             f"{self.c['page']}. If this release's is there, write \"done\": true into sent / {self.c['version']} / {name} in {self.c['state']}, else "
                             "take that entry out")
            if not self.wait(rec):
                return False

    def wait(self, rec):
        """The page may show a POST late. Waits a little; False once that time is over."""
        left = self.c["settle_s"] - (time.time() - rec["at"])
        if left > 0:
            time.sleep(min(left, 2))
        return left > 0

    @contextlib.contextmanager
    def turn(self):
        """One upload after the other, as always: six at once is something nobody ever tried there."""
        with open(self.path("upload.lock"), "w", encoding="utf-8") as f:
            fcntl.flock(f, fcntl.LOCK_EX)
            yield

    def file(self, kind):
        if self.look:
            return self.one_file(kind)
        with self.turn():
            return self.one_file(kind)

    def one_file(self, kind):
        c = self.c
        category, name, about = nexus.KINDS[kind]
        done = self.record(kind)
        if done.get("done"):
            while (self.files().get(name) or {}).get("versions_count", 0) < (done.get("before") or 0) + 1:
                if self.wait(done):
                    continue
                raise nexus.Fail(f"{kind} was uploaded, but the page does not list it: look at {c['page']}")
            return f"{name}: this release's version is there"
        if self.by_hand(kind):
            return f"{name}: nexus.py uploaded {c['version']} already"

        def count():
            return (self.files().get(name) or {}).get("versions_count", 0)

        if self.landed(kind, count):
            if self.look:
                raise Missing(f"{kind}: it is there, but not written down")
            state = nexus.load_state(c["state"])
            state["sent"][c["version"]][kind]["done"] = True
            nexus.save_state(c["state"], state)
            return self.uploaded(kind, name, "that lost its answer")
        if self.look:
            raise Missing(f"{kind} has no version of this release")
        z = self.archive(kind)
        if not z:
            raise nexus.Fail(f"the archive of {kind} is not there, or it was changed after it was made ({self.path(f'files/{kind}')})")
        have = self.files().get(name)
        body = {"upload_id": nexus.upload(self.api, z, c["single_part_max"], poll_s=c["poll_s"]), "name": name, "version": c["version"], "description": about,
                "file_category": category, "allow_mod_manager_download": False, "primary_mod_manager_download": False,
                "update_mod_version": category == "main"}
        before = (have or {}).get("versions_count", 0)
        if have:
            version = self.send(kind, before, f"/mod-files/{have['id']}/versions",
                                {**body, "archive_existing_file": True} if kind in nexus.LAUNCHER_KINDS else body)["data"]["version"]["id"]
        else:
            version = self.send(kind, before, "/mod-files", {**body, "mod_id": c["mod"]})["data"]["id"]
        return self.uploaded(kind, name, version)

    def uploaded(self, kind, name, version):
        shutil.rmtree(self.path(f"files/{kind}"), ignore_errors=True)   # without it nothing can go up a second time
        return f"{name}: version {version} added"

    def page(self):
        c = self.c
        changelog, new = self.text("changelog.md"), self.text("page.bbcode")
        if changelog is None or new is None:
            raise nexus.Fail(f"the page's texts are not there: pipe run release:{c['version']} makes them")
        posted = self.changelogs()
        if len(posted) > 1:
            raise Unsure(f"the page has {len(posted)} changelogs of {c['version']}: remove one at {c['page']}")
        if not posted and not self.landed("changelog", lambda: len(self.changelogs())):
            if self.look:
                raise Missing("the page has no changelog of this release")
            self.send("changelog", 0, f"/mods/{c['mod']}/changelogs", {"version": c["version"], "changelog": changelog})
        live = plain(self.mod().get("description"))
        if live != new.strip():
            if live != (self.text("page-before.bbcode") or "").strip():
                raise nexus.Fail(f"somebody edited the page's text since the new one was made from it: pipe run release:{c['version']} makes it anew, then go again")
            if self.look:
                raise Missing("the page still has the old text")
            self.api.call("PATCH", f"/mods/{c['mod']}", {"description": new.strip()})
        if not self.look:  # nexus.py refuses this version from here on; what was sent stays written down, for a second look at the files
            state = nexus.load_state(c["state"])
            ids = {k: f["id"] for k, (_, name, _) in nexus.KINDS.items() for f in [self.files().get(name)] if f and k in c["files"]}
            state.setdefault("files", {}).update(ids)
            state.setdefault("releases", {})[c["version"]] = {"files": ids, "at": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime())}
            nexus.save_state(c["state"], state)
        posted = self.changelogs()
        want = [line.strip() for line in changelog.split("\n") if line.strip()]
        if posted and posted[0].get("entries") is not None and [x.strip() for x in posted[0]["entries"] if x.strip()] != want:
            raise nexus.Fail(f"the changelog on the page is not the one that was sent: look at {c['page']}")
        return "the changelog and the page's text are this release's"


def main(argv):
    look = "--look" in argv
    path, what, *a = [x for x in argv if x != "--look"]
    with open(path, encoding="utf-8") as f:
        page = Page(json.load(f), look)
    print({"ready": page.ready, "ask": page.ask, "file": page.file, "page": page.page}[what](*a))


if __name__ == "__main__":
    try:
        main(sys.argv[1:])
    except Missing as e:
        print(e)
        sys.exit(1)
    except Unsure as e:
        release.report("UNSURE", str(e))
        print(f"UNSURE: {e}")
        sys.exit(1)
    except nexus.Fail as e:
        release.report("FAIL", str(e))
        print(f"REFUSE: {e}")
        sys.exit(1)
