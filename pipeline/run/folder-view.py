#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""For release-folder.sh texts.
    folder-view.py FOLDER PART...               FOLDER: a link to every file of the parts, each at its path. Two parts with one path are an error
    folder-view.py --fill TEMPLATE OUT [FOLDER] the template with @KEY@ from the R_KEY variables, and @FILES@ = the list of FOLDER's files
(The lists are release.sh's, "9. README, sums".)"""
import os
import re
import sys


def view(to, *parts):
    for part in parts:
        for d, _, names in os.walk(part):
            for n in names:
                path = os.path.join(d, n)
                link = os.path.join(to, os.path.relpath(path, part))
                os.makedirs(os.path.dirname(link), exist_ok=True)
                if os.path.lexists(link):
                    sys.exit(f"folder-view: {os.path.relpath(link, to)} comes from two steps: {os.readlink(link)} and {path}")
                os.symlink(os.path.abspath(path), link)


def rows(root):
    """The downloads, not nexus/ (its own README) or sdk/api/ and sdk/feed/ (built, not published by default)."""
    for d, dirs, files in os.walk(root):
        dirs.sort()
        folder = os.path.relpath(d, root)
        if folder == "sdk":
            dirs[:] = [n for n in dirs if n not in ("api", "feed")]
        for n in sorted(files):
            rel, size = os.path.normpath(os.path.join(folder, n)), os.path.getsize(os.path.join(d, n))
            if not rel.startswith("nexus/"):
                yield f"  {rel:<64} {size / 1048576:8.1f} MB" if size >= 1048576 else f"  {rel:<64} {size / 1024:8.1f} KB"
    yield f"  {'README.txt':<64}"
    yield f"  {'SHA256SUMS':<64}"


def fill(template, out, root=None):
    with open(template, encoding="utf-8") as f:
        text = f.read()
    for k, v in os.environ.items():
        if k.startswith("R_"):
            text = text.replace(f"@{k[2:]}@", v)
    if root:
        text = text.replace("@FILES@", "\n".join(rows(root)))
    left = sorted(set(re.findall(r"@[A-Z_]+@", text)))
    if left:
        sys.exit(f"folder-view: {template}: nothing was given for {', '.join(left)}")
    with open(out, "w", encoding="utf-8") as f:
        f.write(text)


if __name__ == "__main__":
    a = sys.argv[1:]
    if len(a) < 2 or a[0] == "--fill" and len(a) not in (3, 4):
        sys.exit(__doc__)
    fill(*a[1:]) if a[0] == "--fill" else view(*a)
