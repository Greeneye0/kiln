# SPDX-License-Identifier: MIT
"""One copy of equal render data (recipe.py). Model steps with the same glTF files, skeleton, "attach" and "shapedInPose" make the same vertex and index
data byte for byte, whatever materials they draw it with (but for which of them are transparent, mesh_key), so their entries in assets.json
name one .blob file. kiln.assets reads a resource's blob by the file its entry names and serves it by its content
(native/services/assets/assets.cpp), so every release loads a manifest that does this.

A manifest that already names a model in a way that loads the same mesh is left as it is: a mod cooked before 0.2.0-dev.33.28 names a copy
per model, and a player's cook may not rewrite it (the mod would differ from the server's). Only a model the cook has to write the entry of
is pointed at the shared blob, and only in its author's project (cookpaths.installed): a mod that ships without those entries gets them from
each machine's cook, and an older cook names a copy per model."""
import os


class Model:
    """A model step's two entries (steps.model_entries), what its mesh follows from and, where one was made, its render data."""

    def __init__(self, entries, key, data=None, report=None):
        self.blob_entry, self.resource = entries
        self.fb, self.fo = self.resource["file"], self.blob_entry["file"]
        self.key, self.data, self.report = key, data, report
        self.blob = self.fo  # the blob file its resource names


def mesh_key(base_dir, st, transparent=()):
    """What a model step's render data follows from, as a server knows it too (it makes none). transparent: which of its materials are the mod's
    transparent blocks (recipe._transparent): their surfaces have vertex data of another format."""
    files = tuple(os.path.normcase(os.path.abspath(base_dir / f)) for f in [st["gltf"], *st.get("lods", [])])
    return files, st.get("skeleton"), str(st.get("attach")), st.get("bones"), transparent, bool(st.get("shapedInPose"))


def _named(have, want):
    """The blob a manifest's entry of a model names, when the entry is `want` but for that name (and a "side": "client" mark)."""
    patch = (have or {}).get("patch")
    if not isinstance(patch, list) or len(patch) != 1 or not isinstance(patch[0], dict) or not isinstance(patch[0].get("blob"), str):
        return None
    blob = patch[0]["blob"]
    have = dict(have)
    if have.get("side") == "client" and "side" not in want:
        del have["side"]
    return blob if have == _naming(want, blob) else None


def _naming(resource, blob):
    return dict(resource, patch=[dict(resource["patch"][0], blob=blob)])


def place(models, manifest_entries, installed=False):
    """Says which blob each model names (Model.blob): always one a model of this cook makes, since every player's cook begins with an empty
    assets/cooked. installed: the mod is a player's or a server's copy: what its manifest names stays wherever it can, and nothing new is
    shared."""
    listed = {e.get("file") for e in manifest_entries if e.get("kind") == "blob"}
    have = {e.get("file"): e for e in manifest_entries if e.get("kind") == "resource"}
    made = {m.fo: m for m in models}

    def loads(m, blob):
        """Whether `blob` holds m's render data: by its bytes, or on a server, which makes none, by what the other model is made from (in an
        installed mod the author's cook has compared the bytes, also of two files that hold the same mesh)."""
        other = made.get(blob)
        if other is None:
            return False  # its look was taken out of the recipe: the file on this disk is an earlier cook's, and nobody else gets one
        if m.data is None:
            return installed or other.key == m.key
        return other.data == m.data

    kept = {}
    for m in models:
        blob = _named(have.get(m.fb), m.resource)
        if blob == m.fo or blob in listed and loads(m, blob):
            kept[m.fb] = blob
    group = {}
    for m in models:
        if m.fb in kept:
            group.setdefault(m.key, kept[m.fb])
    for m in models:
        m.blob = kept.get(m.fb) or (m.fo if installed else group.setdefault(m.key, m.fo))
        if m.blob != m.fo and not loads(m, m.blob):
            m.blob = m.fo
        if m.blob != m.fo and m.report is not None:
            m.report["sharedBlob"] = m.blob


def entries(all_entries, models):
    """`all_entries` with the models' own two replaced by what `place` said: each blob's entry once, before the first model that names it."""
    theirs = {id(m.blob_entry) for m in models}
    by_resource = {id(m.resource): m for m in models}
    out, listed = [], set()
    for e in all_entries:
        if id(e) in theirs:
            continue
        m = by_resource.get(id(e))
        if m is None:
            out.append(e)
            continue
        if m.blob not in listed:
            listed.add(m.blob)
            out.append(dict(m.blob_entry, file=m.blob))
        out.append(_naming(e, m.blob))
    return out


def named_blobs(manifest_entries):
    """Every blob file the entries name, by a "blob" entry or a patch."""
    out = set()
    for e in manifest_entries:
        if e.get("kind") == "blob":
            out.add(e.get("file"))
        for p in e.get("patch") or []:
            if isinstance(p, dict):
                out.add(p.get("blob"))
    out.discard(None)
    return out


def unnamed(models, files, last_outputs, manifest_entries):
    """The .blob files to delete: a model's own, or one the last cook wrote and this one does not, that no entry names. Where names ignore
    case (Windows), "Sword.blob" of the last cook is the file this one wrote as "sword.blob": such a name is in use too."""
    ours = {m.fo for m in models} | {f for f in last_outputs if isinstance(f, str) and f.endswith(".blob") and f not in files}
    used = {f.casefold() for f in named_blobs(manifest_entries)}
    return {f for f in ours if f.casefold() not in used}


def without_unused(manifest_entries, models):
    """The entries without the "blob" entry of a model's own file when no resource names that file any more."""
    patched = {p.get("blob") for e in manifest_entries for p in e.get("patch") or [] if isinstance(p, dict)}
    unused = {m.fo for m in models} - patched
    return [e for e in manifest_entries if not (e.get("kind") == "blob" and e.get("file") in unused)]
