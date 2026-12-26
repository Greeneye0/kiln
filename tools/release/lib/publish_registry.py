#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The server image in the registry, with oci_push.py's own client.

  publish_registry.py IMAGE URL ENV_FILE push TAR TAG…       the tags name the image in TAR
  publish_registry.py IMAGE URL ENV_FILE look TAR TAG…       exit 1 when one of them does not
  publish_registry.py IMAGE URL ENV_FILE save FILE TAG…      what the tags name now: {tag: {digest, type, manifest}}
  publish_registry.py IMAGE URL ENV_FILE back FILE VERSION [--look]  the tags that name VERSION's image name again what FILE says
URL may be "" (https://<host of IMAGE>). The token stays in this process.
"""
import base64
import hashlib
import json
import os
import re
import sys
import tarfile
import urllib.parse
from pathlib import Path

sys.dont_write_bytecode = True
HERE = os.path.dirname(os.path.realpath(__file__))
sys.path[:0] = [f"{HERE}/../../pipe", f"{HERE}/../../../docker/server/scripts"]
import formats  # noqa: E402
import oci_push  # noqa: E402
import release  # noqa: E402

TYPES = ", ".join(("application/vnd.oci.image.index.v1+json", "application/vnd.oci.image.manifest.v1+json",
                   "application/vnd.docker.distribution.manifest.list.v2+json", "application/vnd.docker.distribution.manifest.v2+json"))


def login(path):
    """The two values of registry.env, read as push.sh reads them: never run, never printed."""
    out = {}
    try:
        with open(path, encoding="utf-8") as f:
            for line in f:
                m = re.fullmatch(r"\s*(?:export\s+)?(REGISTRY_PUSH_USER|REGISTRY_PUSH_TOKEN)\s*=\s*(.*?)\s*", line)
                if m:
                    v = m[2]
                    out[m[1]] = v[1:-1] if len(v) >= 2 and v[0] == v[-1] and v[0] in "\"'" else v
    except OSError as e:
        raise oci_push.OciPushError(f"the registry's login file cannot be read: {e.strerror}") from None
    if not out.get("REGISTRY_PUSH_TOKEN"):
        raise oci_push.OciPushError("the registry's login file has no REGISTRY_PUSH_TOKEN")
    return out.get("REGISTRY_PUSH_USER"), out["REGISTRY_PUSH_TOKEN"]


def digest_of(tar):
    """The digest a push of this archive gives its tags: that of the one manifest its index.json names."""
    with tarfile.open(tar) as t:
        index = json.load(t.extractfile("index.json"))
    found = {m["digest"] for m in index["manifests"]}
    if len(found) != 1:
        raise oci_push.OciPushError(f"the image archive names {len(found)} images, not one")
    return found.pop()


class Registry:
    def __init__(self, image, url, env):
        self.image, self.url = image, url or None
        target = oci_push.parse_target_ref(f"{image}:x", registry_override=self.url)
        self.user, self.token = login(env)
        self.client = oci_push.RegistryClient(target.base_url, target.repo, self.user, self.token, quiet=True)
        self.client.authenticate()

    def manifest(self, tag):
        """(digest, type, bytes) or None"""
        c = self.client
        status, headers, body = c._request("GET", f"{c.base_url}/v2/{c.repo}/manifests/{urllib.parse.quote(tag, safe=':')}", headers={"Accept": TYPES},
                                           allow_404=True)
        if status == 404:
            return None
        return "sha256:" + hashlib.sha256(body).hexdigest(), oci_push._header_ci(headers, "Content-Type"), body


def main(argv):
    look = "--look" in argv
    image, url, env, what, path, *tags = [x for x in argv if x != "--look"]
    r = Registry(image, url, env)
    if what in ("push", "look"):
        want = digest_of(path)
        wrong = [t for t in tags if (r.manifest(t) or ("",))[0] != want]
        if wrong and what == "look":
            print(f"not this release's image: {', '.join(wrong)}")
            return 1
        if wrong:
            targets = [oci_push.parse_target_ref(f"{image}:{t}", registry_override=r.url) for t in wrong]
            oci_push.push_image(targets, oci_tar=Path(path), username=r.user, password=r.token)
        print(f"{', '.join(tags)} name {want}")
    elif what == "save":
        out = {}
        for t in tags:
            m = r.manifest(t)
            out[t] = {"digest": m[0], "type": m[1], "manifest": base64.b64encode(m[2]).decode()} if m else None
        formats.write_atomic(path, json.dumps(out, indent=1).encode())
        print(", ".join(f"{t} {(v or {}).get('digest', 'is not there')}" for t, v in out.items()))
    elif what == "back":
        with open(path, encoding="utf-8") as f:
            saved = json.load(f)
        mine = (r.manifest(tags[0]) or ("",))[0]  # its own tag is pushed first: without it no other tag names this release's image
        for t, v in saved.items():
            there = (r.manifest(t) or ("",))[0]
            if not mine or there != mine or (v and v["digest"] == mine):
                print(f"{t} does not name {tags[0]}'s image{', it stays' if there else ''}")
                continue
            if v is None:
                print(f"THE TAG {t} IS NEW WITH THIS RELEASE AND STILL NAMES IT: a registry forgets no tag by itself, remove it by hand")
                continue
            if look:
                print(f"{t} still names {tags[0]}'s image")
                return 1
            r.client.upload_manifest(t, v["type"], base64.b64decode(v["manifest"]))
        print(f"no tag that was there before names {tags[0]}'s image")
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main(sys.argv[1:]))
    except oci_push.OciPushError as e:
        release.report("FAIL", f"the registry: {e}")
        print(f"REFUSE: the registry: {e}")
        sys.exit(1)
