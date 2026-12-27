#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Kiln's build image: builds it, proves it, names it. README.md says when to use which.

  image.py digest             the digest every key holds (built.toml); says so if the recipe has changed since
  image.py build [--pin]      if the image is not here: downloads what lock.toml names, builds, compares the contents with
                              built.toml, and removes our images but the last two. --pin: builds in any case and writes
                              the new digest into built.toml instead of comparing
  image.py verify [--list]    reads every file of the image that is here again and compares (10 seconds to half a minute).
                              --list: prints one line per setting and file, to compare two images with diff
  image.py versions           the image's tools
  image.py known [--pin] [--keep=DIR]     builds the five known steps in it and compares their outputs with known.toml;
                              --keep: and leaves the outputs in DIR

Python 3.12, standard library, Docker with buildx. The image is private (it holds Microsoft's SDK) and never pushed."""
import concurrent.futures
import fcntl
import hashlib
import json
import os
import pathlib
import shutil
import subprocess
import sys
import tempfile
import time
import tomllib
import urllib.request

HERE = pathlib.Path(__file__).resolve().parent
RECIPE = ("Dockerfile", "lock.toml", "tools/contents", "tools/enter", "tools/rust-tool", "tools/versions")
STORE = pathlib.Path(os.environ.get("PIPE_STORE") or pathlib.Path.home() / "kiln-store") / "image"
AGAIN = "python3 pipeline/image/image.py build"
NEEDS_GB = 25            # of free disk, for Docker to build it from nothing
KEPT_DOWNLOADS = 14 * 86400
RECORD = 2               # the format of what verify() notes about an image


class ImageError(Exception):
    """The text says what is wrong, where, and what to do next."""


class NotHere(ImageError):
    """Nothing is wrong, the image is only not on this machine."""


def read_toml(path, schema=1):
    with open(path, "rb") as f:
        d = tomllib.load(f)
    if d.get("schema") != schema:
        raise ImageError(f"{path}: format {d.get('schema')!r}, this program knows {schema}")
    return d


def recipe(here=HERE):
    """The digest of what the image is made from: path and bytes of each file of the recipe."""
    h = hashlib.sha256()
    for name in RECIPE:
        data = (here / name).read_bytes()
        h.update(f"{name} {len(data)}\n".encode() + data)
    return h.hexdigest()


def pinned(here=HERE):
    """built.toml: {recipe, contents}. Raises if the recipe was changed and the image not built and pinned again."""
    try:
        b = read_toml(here / "built.toml")
    except FileNotFoundError:
        raise ImageError(f"{here / 'built.toml'} is missing: {AGAIN} --pin on one of our runners makes it") from None
    if b["recipe"] != recipe(here):
        raise ImageError("pipeline/image has changed since the image was built (built.toml names another recipe). Build it "
                         f"on one of our runners and commit the new digest: {AGAIN} --pin")
    return b


def lock(here=HERE):
    """lock.toml, checked: each file has an address, a SHA-256 and a use; names are unique and stay inside their folder."""
    d = read_toml(here / "lock.toml")
    bad, seen = [], set()
    for f in d["file"]:
        name = f.get("name", "")
        if set(f) != {"name", "url", "sha256", "why"}:
            bad.append(f"file {name!r}: has {sorted(f)}, needs name, url, sha256, why")
        elif not f["url"].startswith("https://"):
            bad.append(f"file {name!r}: the address is not https")
        elif len(f["sha256"]) != 64 or set(f["sha256"]) - set("0123456789abcdef"):
            bad.append(f"file {name!r}: sha256 is not 64 small hex digits")
        if name in seen:
            bad.append(f"file {name!r} stands there twice")
        if not name or name.startswith("/") or ".." in pathlib.PurePosixPath(name).parts:
            bad.append(f"file {name!r}: not a path inside the download folder")
        seen.add(name)
    if "@sha256:" not in d["base"]["image"]:
        bad.append("base.image is not named by digest")
    for p in d["rust"]["part"]:
        if set(p) != {"name", "version", "commit", "pinned_in", "makes"}:
            bad.append(f"rust.part {p.get('name')!r}: has {sorted(p)}, needs name, version, commit, pinned_in, makes")
    if bad:
        raise ImageError(f"{here / 'lock.toml'}:\n  " + "\n  ".join(bad))
    return d


def run(*cmd, **kw):
    kw.setdefault("check", True)
    return subprocess.run([str(c) for c in cmd], text=True, **kw)


def docker(*args, **kw):
    """docker with its output captured; an ImageError that says what Docker said."""
    try:
        r = run("docker", *args, check=False, capture_output=True, **kw)
    except FileNotFoundError:
        raise ImageError("Docker is not installed on this machine") from None
    if r.returncode:
        raise ImageError(f"docker {' '.join(map(str, args[:3]))}: {r.stderr.strip() or 'exit ' + str(r.returncode)}")
    return r.stdout


# ---------------------------------------------------------------- the image on this machine

def tag(contents):
    return f"kiln-build:{contents[:16]}"


def ready(here=HERE):
    """The image of built.toml on this machine: (image ID, contents, {tool: version}). The name says nothing: the image has been read
    whole and compared once since it came here. The record of that is kept by image ID, which Docker makes from the digests of the
    layers and settings, so another image under the same name is read again."""
    b = pinned(here)
    try:
        found = json.loads(docker("image", "inspect", tag(b["contents"])))[0]["Id"]
    except ImageError as e:
        if "No such image" not in str(e):
            raise
        raise NotHere(f"the build image {tag(b['contents'])} is not on this machine: {AGAIN}, or docker load it from a "
                      "machine that has it") from None
    try:
        rec = json.loads(note(found, "json").read_text())
    except (FileNotFoundError, ValueError):
        rec = {}
    if rec.get("schema") != RECORD:
        try:
            rec = verify(found)
        except ImageError as e:
            rec = {"contents": f"it cannot be read: {e}"}
    if rec["contents"] != b["contents"]:
        raise ImageError(f"the image {tag(b['contents'])} on this machine is another one than built.toml says "
                         f"({rec['contents']}): docker image rm {tag(b['contents'])}, then {AGAIN}")
    return found, b["contents"], rec["versions"]


def note(image, kind):
    return STORE / f"{image.removeprefix('sha256:')}.{kind}"


def hold(image):
    """Keeps the image on this machine as long as this program lives, and notes that it was used: tidy() goes by both."""
    STORE.mkdir(parents=True, exist_ok=True)
    fd = os.open(note(image, "lock"), os.O_RDWR | os.O_CREAT, 0o644)
    fcntl.flock(fd, fcntl.LOCK_SH)
    os.utime(fd)
    docker("image", "inspect", image)  # it may just have been removed
    return fd


def tidy(current):
    """Removes our older images from this machine. Ours are the ones with a recipe's label, nothing else is looked at. The current one
    stays and the one used last before it, and every one in which an engine or a container is at work."""
    def used(image):
        return max((p.stat().st_mtime for p in (note(image, "lock"), note(image, "json")) if p.exists()), default=0)

    ours = set(docker("image", "ls", "--no-trunc", "--quiet", "--filter", "label=kiln.image.recipe").split()) - {current}
    for image in sorted(ours, key=used, reverse=True)[1:]:
        with open(note(image, "lock"), "a", encoding="ascii") as f:
            try:
                fcntl.flock(f, fcntl.LOCK_EX | fcntl.LOCK_NB)
                tags = [t for t in json.loads(docker("image", "inspect", image))[0]["RepoTags"] or [] if t.startswith("kiln-build:")]
                docker("image", "rm", *(tags or [image]))
            except (BlockingIOError, ImageError) as e:  # Docker removes none that a container uses
                print(f"image: the older image {image[7:19]} stays: {'an engine uses it' if isinstance(e, BlockingIOError) else e}")
                continue
        for kind in ("json", "lock"):
            note(image, kind).unlink(missing_ok=True)
        print(f"image: removed the older image {image[7:19]}")


def cgroup_parent(build=False):
    """The option that keeps a container in the slice of the job that starts it, under the limits of that slice. Docker's service
    starts the containers, so without it they are under no limit of the job. [] where Docker cannot: without systemd, or in a slice
    of a user's own systemd. A container's option takes the slice's name; that of an image's build takes its whole path, and puts
    the containers beside the slice when it gets the name."""
    try:
        with open("/proc/self/cgroup", encoding="utf-8") as f:
            parts = next((x[3:].strip() for x in f if x.startswith("0::")), "").split("/")
    except FileNotFoundError:
        return []
    slices = [i for i, p in enumerate(parts) if p.endswith(".slice")]
    if not slices or any(p.startswith("user@") for p in parts) or docker("info", "--format", "{{.CgroupDriver}}").strip() != "systemd":
        return []
    return ["--cgroup-parent", "/".join(parts[:slices[-1] + 1]) if build else parts[slices[-1]]]


def inside(image, *cmd, **kw):
    """Runs one of the image's own programs, as root (it reads every file), without a network and without any mount, below the limits of this job."""
    return docker("run", "--rm", *cgroup_parent(), "--network", "none", "--read-only", "--entrypoint", cmd[0], image, *cmd[1:], **kw)


def settings(image):
    """What a container gets from the image beside its files: one line for each environment value, the first program, the volumes."""
    c = json.loads(docker("image", "inspect", image))[0]["Config"]
    return [*(f"env {x}" for x in c.get("Env") or []), f"entrypoint {json.dumps(c.get('Entrypoint') or [])}",
            *(f"volume {x}" for x in sorted(c.get("Volumes") or {}))]


def verify(image):
    """Reads the whole image and keeps what it found under the image's ID. contents: the SHA-256 over the files' digest and the settings."""
    files = inside(image, "/usr/local/lib/kiln/contents").strip()
    contents = hashlib.sha256("\n".join([files, *settings(image)]).encode()).hexdigest()
    versions = dict(x.split(" ", 1) for x in inside(image, "/bin/cat", "/etc/kiln-image/versions.txt").splitlines())
    rec = {"schema": RECORD, "contents": contents, "versions": versions, "checked": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime())}
    STORE.mkdir(parents=True, exist_ok=True)
    path = note(image, "json")
    tmp = path.with_suffix(f".{os.getpid()}.tmp")
    tmp.write_text(json.dumps(rec, indent=1) + "\n")
    tmp.rename(path)
    return rec


# ---------------------------------------------------------------- building it

def fetch(files, folder):
    """Downloads into the store (by SHA-256: a file that is there is not fetched again) and links them into folder."""
    dl = STORE / "dl"
    dl.mkdir(parents=True, exist_ok=True)

    def one(f):
        have = dl / f["sha256"]
        for attempt in range(3):
            if have.exists():
                with open(have, "rb") as h:
                    if hashlib.file_digest(h, "sha256").hexdigest() == f["sha256"]:
                        break
                have.unlink()
            tmp = dl / f"{f['sha256']}.{os.getpid()}.tmp"
            try:
                req = urllib.request.Request(f["url"], headers={"User-Agent": "curl/8"})
                with urllib.request.urlopen(req, timeout=60) as r, open(tmp, "wb") as w:
                    shutil.copyfileobj(r, w, 1 << 20)
                with open(tmp, "rb") as h:
                    got = hashlib.file_digest(h, "sha256").hexdigest()
                if got != f["sha256"]:
                    raise ImageError(f"{f['name']}: {f['url']} gives a file with SHA-256 {got}, lock.toml says "
                                     f"{f['sha256']}. Somebody replaced it: find out who before you change lock.toml")
                tmp.rename(have)
            except OSError as e:
                if attempt == 2:
                    raise ImageError(f"{f['name']}: cannot download {f['url']}: {e}") from None
                time.sleep(3 * (attempt + 1))
            finally:
                tmp.unlink(missing_ok=True)
        to = folder / f["name"]
        to.parent.mkdir(parents=True, exist_ok=True)
        os.link(have, to)

    with concurrent.futures.ThreadPoolExecutor(8) as pool:
        for done in [pool.submit(one, f) for f in files]:
            done.result()


def context(d, folder):
    """The build context "dl": the files of lock.toml under their names, and what is written from it."""
    fetch(d["file"], folder)
    (folder / "rust-parts.txt").write_text("".join(f"{p['name']} {p['version']} {p['commit']}\n" for p in d["rust"]["part"]))
    for f in d["file"]:  # rustup asks its server for the sum of a release's manifest first
        if f["name"].startswith("rust/dist/channel-rust-"):
            (folder / f"{f['name']}.sha256").write_text(f"{f['sha256']}  {pathlib.PurePosixPath(f['name']).name}\n")


def room():
    """Raises if Docker's disk cannot hold a build."""
    where = docker("info", "--format", "{{.DockerRootDir}}").strip()
    free = shutil.disk_usage(where if os.path.exists(where) else "/").free / 1e9
    if free < NEEDS_GB:
        raise ImageError(f"the disk of {where} has {free:.0f} GB free, a build of the image needs {NEEDS_GB}: make room, then start it again")


def build(pin=False):
    """One at a time on a machine: a second job waits, and then finds the image there."""
    d, r = lock(), recipe()
    want = None if pin else pinned()["contents"]
    STORE.mkdir(parents=True, exist_ok=True)
    with open(STORE / "build.lock", "a", encoding="ascii") as f:
        try:
            fcntl.flock(f, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            print("image: another job builds an image on this machine: waiting for it", flush=True)
            fcntl.flock(f, fcntl.LOCK_EX)
        if not pin:
            try:
                found, contents, _ = ready()
                print(f"image: {tag(contents)} is here already ({found})")
                return
            except NotHere:
                pass
            except ImageError as e:
                print(f"image: {e}", flush=True)
        room()
        _build(d, r, want)


def _build(d, r, want):
    jobs = int(os.environ.get("PIPE_CORES") or os.cpu_count() or 4)
    for old in STORE.glob("context-*"):  # of a build that was killed
        shutil.rmtree(old, ignore_errors=True)
    with tempfile.TemporaryDirectory(dir=STORE, prefix="context-") as tmp:  # beside the downloads: they are linked, not copied
        t0 = time.monotonic()
        context(d, pathlib.Path(tmp))
        t1 = time.monotonic()
        print(f"image: {len(d['file'])} files of lock.toml are here and right ({t1 - t0:.0f} s)", flush=True)
        name = f"kiln-build:recipe-{r[:16]}"
        try:
            run("docker", "buildx", "build", "--load", "--platform", "linux/amd64", "--progress", "plain", "--provenance", "false",
                "--build-arg", f"BASE={d['base']['image']}", "--build-arg", f"APT_SNAPSHOT={d['base']['apt_snapshot']}",
                "--build-arg", f"JOBS={jobs}", *cgroup_parent(build=True), "--build-context", f"dl={tmp}", "--build-context", f"tools={HERE / 'tools'}",
                "--label", f"kiln.image.recipe={r}", "--tag", name, "-f", HERE / "Dockerfile", HERE / "tools")
        except subprocess.CalledProcessError as e:
            raise ImageError(f"docker buildx build ended with {e.returncode}: the failed step is in the output above") from None
    image = json.loads(docker("image", "inspect", name))[0]
    print(f"image: built in {time.monotonic() - t1:.0f} s, {image['Size'] / 1e9:.1f} GB", flush=True)
    rec = verify(image["Id"])
    print("\n".join(f"image: {k} {v}" for k, v in rec["versions"].items()))
    print(f"image: contents {rec['contents']}")
    if want is None:
        (HERE / "built.toml").write_text(
            "# Written by image.py build --pin; not by hand. contents is the digest that every key of a sealed step holds.\n"
            f'schema = 1\nrecipe = "{r}"\ncontents = "{rec["contents"]}"\n')
        print("image: written into built.toml: commit it")
    elif rec["contents"] != want:
        raise ImageError(f"this build gave other files than built.toml says ({want[:16]}). Compare the two images: "
                         "image.py verify --list on both machines, then diff. If the change is wanted: build --pin")
    docker("tag", image["Id"], tag(rec["contents"]))
    print(f"image: ready as {tag(rec['contents'])} ({image['Id']})")
    os.close(hold(image["Id"]))  # used now
    tidy(image["Id"])
    needed = {f["sha256"] for f in d["file"]}
    for f in (STORE / "dl").iterdir():
        if f.name not in needed and time.time() - f.stat().st_mtime > KEPT_DOWNLOADS:
            f.unlink()


def main(argv):
    keep = next((a.removeprefix("--keep=") for a in argv[1:] if a.startswith("--keep=")), None) if argv[:1] == ["known"] else None
    cmd, flags = (argv[0] if argv else ""), {a for a in argv[1:] if keep is None or not a.startswith("--keep=")}
    allowed = {"digest": set(), "build": {"--pin"}, "verify": {"--list"}, "versions": set(), "known": {"--pin"}}
    if cmd not in allowed or flags - allowed[cmd]:
        print(__doc__, file=sys.stderr)
        return 4
    try:
        if cmd == "digest":
            print(pinned()["contents"])
        elif cmd == "build":
            build(pin="--pin" in flags)
        elif cmd == "versions":
            print("\n".join(f"{k} {v}" for k, v in ready()[2].items()))
        elif cmd == "known":
            ready()  # says what is missing before anything starts
            sys.path.insert(0, str(HERE / "known"))
            import known
            return known.main(pin="--pin" in flags, keep=keep)
        elif cmd == "verify":
            b = pinned()
            image = json.loads(docker("image", "inspect", tag(b["contents"])))[0]["Id"]
            if "--list" in flags:
                print(*settings(image), sep="\n")
                print(inside(image, "/usr/local/lib/kiln/contents", "--list"), end="")
                return 0
            got = verify(image)["contents"]
            if got != b["contents"]:
                raise ImageError(f"{tag(b['contents'])} holds other files than built.toml says: {got}")
            print(f"image: {tag(got)} is what built.toml says")
    except ImageError as e:
        print(f"image: {e}", file=sys.stderr)
        return 3 if cmd != "digest" else 4
    return 0


if __name__ == "__main__":
    sys.modules["image"] = sys.modules["__main__"]  # known.py and seal.py import this file: one ImageError, not two
    sys.exit(main(sys.argv[1:]))
