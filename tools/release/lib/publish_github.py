#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The release on GitHub, through `gh`. Every command looks first and does only what is missing.

  publish_github.py draft   REPO TAG COMMIT TITLE NOTES FOLDER      one draft with exactly FOLDER's files
  publish_github.py publish REPO TAG COMMIT                         the draft becomes a release, the tag names COMMIT
  publish_github.py whole   REPO TAG FILE                           the release has every file that the manifest FILE offers
  publish_github.py pointers REPO TAG COMMIT FILE CHANNEL…          the channels offer the release of TAG, whose manifest is FILE
  publish_github.py save    REPO FOLDER CHANNEL…                    what the channels offer now, as FOLDER/github-<channel>.json
  publish_github.py back    REPO TAG COMMIT FOLDER CHANNEL…         the channels that offer TAG, or nothing whole, offer again what `save` found
  publish_github.py undraft REPO TAG                                the release becomes a draft again
  publish_github.py ask     REPO VERSION                            what GitHub says now, and whether this login may publish
With --look after the command: change nothing, exit 1 and say what is missing.

Where a launcher looks: dev and beta in the pre-releases updates-dev and updates-beta, which hold a latest.json; stable in the release that
GitHub itself calls the latest. So every release goes out as a pre-release, also a stable one: taking that word away is what offers it.
A channel that offers a newer build is left alone, by every command.

NOT TRIED against the real GitHub yet: a published release that becomes a draft again (undraft), a pre-release that becomes the latest one,
and the latest going back to the release before. `pipe run publish-ask` asks everything that can be asked without changing anything.
"""
import hashlib
import json
import os
import shutil
import subprocess
import sys
import time

sys.dont_write_bytecode = True
sys.path.insert(0, os.path.join(os.path.dirname(os.path.realpath(__file__)), "../../pipe"))
import release  # noqa: E402


class Fail(Exception):
    pass


class Missing(Exception):
    """--look: this is not done yet."""


def gh(*args, ok=(0,)):
    r = subprocess.run(["gh", *args], stdin=subprocess.DEVNULL, capture_output=True, text=True)
    if r.returncode not in ok:
        raise Fail(f"gh {' '.join(args[:3])} failed: {(r.stderr or r.stdout).strip()[-400:]}")
    return r.stdout


def releases(repo, tag):
    """Every release and draft of that tag. Drafts are found only in the list, never by their tag."""
    found = []
    for page in range(1, 4):  # the newest 300: a draft sorts by its commit's date
        rows = json.loads(gh("api", f"repos/{repo}/releases?per_page=100&page={page}"))
        found += [r for r in rows if r["tag_name"] == tag]
        if len(rows) < 100:
            break
    return found


def api(path):
    """GitHub's answer, or None when there is no such thing."""
    r = subprocess.run(["gh", "api", path], stdin=subprocess.DEVNULL, capture_output=True, text=True)
    if r.returncode:
        if "404" in r.stderr + r.stdout:
            return None
        raise Fail(f"gh api {path} failed: {(r.stderr or r.stdout).strip()[-300:]}")
    return json.loads(r.stdout)


def one(repo, tag):
    found = releases(repo, tag)
    if len(found) > 1:
        raise Fail(f"GitHub has {len(found)} releases or drafts of {tag} ({', '.join(r['html_url'] for r in found)}): delete the ones that are not "
                   "this release, then start again")
    return found[0] if found else None


def digest(path):
    with open(path, "rb") as f:
        return "sha256:" + hashlib.file_digest(f, "sha256").hexdigest()


def same_text(a, b):
    return (a or "").replace("\r\n", "\n").strip() == (b or "").replace("\r\n", "\n").strip()


def wrong_assets(r, want, folder):
    """(names to upload, names to remove)"""
    have = {a["name"]: a for a in r["assets"]}
    up = [n for n, d in want.items() if n not in have or have[n].get("state") != "uploaded" or have[n].get("digest") != d
          or have[n].get("size") != os.path.getsize(f"{folder}/{n}")]
    return up, [n for n in have if n not in want]


def draft(look, repo, tag, commit, title, notes, folder):
    with open(notes, encoding="utf-8") as f:
        body = f.read()
    want = {n: digest(f"{folder}/{n}") for n in sorted(os.listdir(folder))}
    with open(f"{folder}/SHA256SUMS", encoding="utf-8") as f:
        listed = {n: f"sha256:{h}" for h, n in (line.rstrip("\n").split("  ", 1) for line in f)}
    changed = [n for n in {*want, *listed} - {"SHA256SUMS"} if want.get(n) != listed.get(n)]
    if changed:
        raise Fail(f"{changed[0]} is not the file that was laid out for GitHub ({folder}): remove that folder, then pipe run release:{tag[1:]} lays them out again")
    for row in runtime_assets(tag):
        n = os.path.basename(row["path"])
        if want.get(n) != "sha256:" + row["sha256"] or os.path.getsize(f"{folder}/{n}") != row["size"]:
            raise Fail(f"{n} is not the runtime of the receipt in the files laid out for GitHub")
    r = one(repo, tag)
    if r and not r["draft"]:
        up, extra = wrong_assets(r, want, folder)
        if up or extra or r["target_commitish"] != commit:
            raise Fail(f"{tag} is published already, with other files ({', '.join((up + extra)[:4]) or 'another commit'}): a version never gets other files. "
                       "Build the next version")
        return f"{tag} is published already, with these {len(want)} files"
    if look and not r:
        raise Missing(f"no draft of {tag}")
    if not r:
        # without files first: should this be killed, the next look finds one draft and fills it
        gh("release", "create", tag, "--repo", repo, "--draft", "--prerelease", "--target", commit, "--title", title, "--notes-file", notes)
        for _ in range(30):
            r = one(repo, tag)
            if r:
                break
            time.sleep(1)
        else:
            raise Fail(f"GitHub does not list the new draft of {tag} after 30 s: look at the repository's releases")
    if r["target_commitish"] != commit or r["name"] != title or not same_text(r["body"], body):
        if look:
            raise Missing(f"the draft of {tag} has another commit, title or text")
        gh("release", "edit", tag, "--repo", repo, "--draft", "--target", commit, "--title", title, "--notes-file", notes)
    up, extra = wrong_assets(r, want, folder)
    if look and (up or extra):
        raise Missing(f"the draft of {tag} lacks {len(up)} files and has {len(extra)} it should not have")
    for n in extra:
        gh("release", "delete-asset", tag, n, "--repo", repo, "--yes")
    if up:
        gh("release", "upload", tag, "--repo", repo, "--clobber", *(f"{folder}/{n}" for n in up))
    return f"one draft of {tag} on {commit[:10]} with {len(want)} files, every digest compared" + (f"; {len(up)} uploaded now" if up else "")


def tag_commit(repo, tag):
    """The commit the tag names, or None."""
    r = api(f"repos/{repo}/git/ref/tags/{tag}")
    return r and r["object"]["sha"]


def publish(look, repo, tag, commit):
    r = one(repo, tag)
    if not r:
        raise Missing(f"no draft of {tag}") if look else Fail(f"GitHub has no draft of {tag}: pipe run release:{tag[1:]} makes it")
    there = tag_commit(repo, tag)
    if r["draft"]:
        if look:
            raise Missing(f"{tag} is still a draft")
        if there and there != commit:
            raise Fail(f"the tag {tag} exists already and names {there[:12]}, not {commit[:12]}")
        gh("release", "edit", tag, "--repo", repo, "--draft=false", "--prerelease")
        for _ in range(15):  # GitHub makes the tag now, and may show it a moment later
            there = tag_commit(repo, tag)
            if there:
                break
            time.sleep(1)
    if there != commit:
        raise (Missing if look else Fail)(f"the tag {tag} names {(there or 'nothing')[:12]}, not {commit[:12]}")
    return f"{tag} is released, its tag names {commit[:10]}"


# ---------------------------------------------------------------- the channels

def pointer(repo, channel):
    return api(f"repos/{repo}/releases/latest" if channel == "stable" else f"repos/{repo}/releases/tags/updates-{channel}")


def manifest_of(r):
    return next((a for a in (r or {}).get("assets", []) if a["name"] == "latest.json" and a.get("state", "uploaded") == "uploaded"), None)


def offers(repo, channel, r, to=None):
    """The build that a channel offers now, "" for none. to: a path that gets the manifest."""
    if not manifest_of(r):
        return ""
    path = to or f"{os.environ.get('TMPDIR', '/tmp')}/now-{channel}.json"
    gh("release", "download", r["tag_name"], "--repo", repo, "--pattern", "latest.json", "--output", path, "--clobber")
    with open(path, encoding="utf-8") as f:
        return json.load(f)["version"]


def build_in(path):
    with open(path, encoding="utf-8") as f:
        return json.load(f)["version"]


def runtime_assets(tag):
    receipt, _ = release.load_receipt(f"{os.environ['PIPE_IN']}/{release.RECEIPT}")
    if "v" + receipt["version"] != tag:
        raise Fail(f"the receipt does not name {tag}")
    return release.runtime_files(receipt)


def whole(look, repo, tag, path):
    """Every file that the manifest offers is in the published release, with the size and the hash it says. Else a launcher would be offered
    something that it cannot get."""
    r = api(f"repos/{repo}/releases/tags/{tag}")
    if not r:
        raise Fail(f"{tag} is not published on GitHub, so no channel can offer it")
    have = {f"https://github.com/{repo}/releases/download/{tag}/{a['name']}": (a["size"], a["digest"]) for a in r["assets"] if a.get("state", "uploaded") == "uploaded"}
    with open(path, encoding="utf-8") as f:
        for kind, p in json.load(f)["platforms"].items():
            if have.get(p["url"]) != (p["size"], f"sha256:{p['sha256']}"):
                raise Fail(f"the manifest offers {p['url']} for {kind}, and the release on GitHub does not have that file, whole and with that hash")
    for row in runtime_assets(tag):
        url = f"https://github.com/{repo}/releases/download/{tag}/{os.path.basename(row['path'])}"
        if have.get(url) != (row["size"], "sha256:" + row["sha256"]):
            raise Fail(f"the release on GitHub does not have this runtime file whole: {url}")
    return f"{tag} on GitHub has both runtime files and every file that its manifest offers"


def upload(repo, channel, commit, path, r):
    """updates-<channel> holds this file as latest.json; it is made when there is none."""
    asset = os.path.join(os.environ.get("TMPDIR", "/tmp"), "pointer", "latest.json")  # gh names the asset after the file
    os.makedirs(os.path.dirname(asset), exist_ok=True)
    shutil.copyfile(path, asset)
    if not r:
        gh("release", "create", f"updates-{channel}", "--repo", repo, "--prerelease", "--target", commit, "--title", f"Kiln Launcher {channel} channel", "--notes",
           f"The {channel} channel's update manifest (latest.json), for the launcher's self-update. Not a release: the builds are in the v* releases.")
    gh("release", "upload", f"updates-{channel}", "--repo", repo, "--clobber", asset)


def pointers(look, repo, tag, commit, path, *channels):
    want, mine, said = digest(path), release.order(build_in(path)), []
    if not look:
        whole(look, repo, tag, path)
    for ch in channels:
        r = pointer(repo, ch)
        if (manifest_of(r) or {}).get("digest") == want and (ch != "stable" or r["tag_name"] == tag):
            continue
        there = offers(repo, ch, r)
        if there and release.order(there) > mine:
            said.append(f"{ch} offers {there}, which is newer: it stays")
        elif look:
            raise Missing(f"the channel {ch} on GitHub offers {there or 'nothing'}, not this release")
        elif ch == "stable":
            gh("release", "edit", tag, "--repo", repo, "--prerelease=false", "--latest")
        else:
            upload(repo, ch, commit, path, r)
    return "; ".join([f"looked at {' and '.join(channels)} on GitHub", *said])


def save(look, repo, folder, *channels):
    for ch in channels:
        offers(repo, ch, pointer(repo, ch), f"{folder}/github-{ch}.json")
    return "saved"


def back(look, repo, tag, commit, folder, *channels):
    said = []
    for ch in channels:
        r, before = pointer(repo, ch), f"{folder}/github-{ch}.json"
        there = offers(repo, ch, r)
        # killed in the middle: the file was being replaced and the channel has none, or GitHub itself chose an older release as the latest
        half = os.path.exists(before) and (not there or ch == "stable" and release.order(there) < release.order(build_in(before)))
        if release.named(there) != tag[1:] and not half:
            said.append(f"{ch} offers {there or 'nothing'}")
            continue
        if look:
            raise Missing(f"the channel {ch} on GitHub offers {there or 'nothing'}, not the build from before {tag}")
        if ch == "stable":
            gh("release", "edit", tag, "--repo", repo, "--prerelease")
            if os.path.exists(before):
                gh("release", "edit", f"v{release.named(build_in(before))}", "--repo", repo, "--latest")
        elif os.path.exists(before):
            upload(repo, ch, commit, before, r)
        else:  # the channel was new with this release
            gh("release", "delete-asset", f"updates-{ch}", "latest.json", "--repo", repo, "--yes")
        said.append(f"{ch} is as it was before {tag}")
    return "GitHub: " + "; ".join(said)


def undraft(look, repo, tag):
    r = one(repo, tag)
    if r and not r["draft"]:
        if look:
            raise Missing(f"{tag} is still released")
        gh("release", "edit", tag, "--repo", repo, "--draft=true")
    return f"{tag} is a draft" if r else f"GitHub has no {tag}"


def ask(look, repo, version):
    """For `pipe run publish-ask`: everything the other commands read, once. Nothing is changed."""
    if not (api(f"repos/{repo}") or {}).get("permissions", {}).get("push"):
        raise Fail(f"this login of gh may not publish in {repo}")
    out = []
    for ch in release.CHANNELS:
        r = pointer(repo, ch)
        a = manifest_of(r)
        if a and not (a.get("digest") or "").startswith("sha256:"):
            raise Fail(f"GitHub gives no digest for latest.json of {ch}: the steps compare digests")
        there = offers(repo, ch, r)
        out.append(f"{ch}: {there or 'nothing'}" + (f" ({r['tag_name']})" if r else ""))
        if there and not tag_commit(repo, f"v{release.named(there)}"):
            raise Fail(f"{ch} offers {there}, and GitHub has no tag v{release.named(there)}")
    r = one(repo, f"v{version}")
    return "\n".join([*out, f"v{version}: " + ("nothing yet" if not r else "a draft" if r["draft"] else "released")])


def main(argv):
    what, *a = argv
    look = "--look" in a
    a = [x for x in a if x != "--look"]
    print({"draft": draft, "publish": publish, "whole": whole, "pointers": pointers, "save": save, "back": back, "undraft": undraft, "ask": ask}[what](look, *a))


if __name__ == "__main__":
    try:
        main(sys.argv[1:])
    except Missing as e:
        print(e)
        sys.exit(1)
    except Fail as e:
        release.report("FAIL", str(e))
        print(f"REFUSE: {e}")
        sys.exit(1)
