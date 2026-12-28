# SPDX-License-Identifier: MIT
"""Send the binary attributes of independent meshes to Kiln. The recipe consumes them in order.

Only the numeric loops leave Python. The usual reader resolves scene nodes, files and bind matrices, chains.py plans the
swinging lines, and skin.py works out the bones of a model shaped in a pose. What such a model is said to have wrong comes
back as numbers. A zero length answer, broken pipe or unsupported primitive leaves that entire mesh to steps._bound.
"""
import hashlib
import math
import os
import struct
import subprocess
import sys
import threading
import time

from kfc import mesh as kmesh
from kfc.adding import sum

from . import chains, gltf, places, pool, skin


TIMEOUT = 120
MAX_INPUT = 128 << 20
MAX_VERTICES = 1_000_000
MAX_INDICES = 6_000_000
MAX_DELTAS = 4_000_000  # vertices times blend shapes of one model
MAX_BATCH = 16
PER_LOOK = 64 << 10  # a further RenderModel, side file, list entry and report held by the cook until it writes them
WORD = struct.Struct("<I")


def _read(stream, n):
    data = bytearray()
    while len(data) < n:
        chunk = stream.read(min(n - len(data), 1 << 20))
        if not chunk:
            raise EOFError
        data.extend(chunk)
    return data


def _exchange(exe, batch, play):
    """A bounded, time-limited exchange. The child reads all requests before it answers.
    Keep the writer separate even so: a broken executable can fill stdout without reading stdin."""
    env = os.environ.copy()
    flags = 0
    if os.name == "nt":
        flags = subprocess.CREATE_NO_WINDOW | (0 if play else subprocess.BELOW_NORMAL_PRIORITY_CLASS)
    elif play:
        env.pop("KILN_COOK_LOW", None)
    else:
        env["KILN_COOK_LOW"] = "1"
    proc = subprocess.Popen([exe, "--cook-models"], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                            stderr=subprocess.DEVNULL, creationflags=flags, env=env)
    replies = []

    def send():
        try:
            with proc.stdin as stream:
                stream.write(b"KMM3" + WORD.pack(len(batch)))
                for job in batch:
                    stream.write(struct.pack("<III", len(job.data), job.vertices, job.indices))
                    stream.write(job.data)
        except OSError:
            pass

    def receive():
        try:
            with proc.stdout as stream:
                if _read(stream, 4) != b"KMR3":
                    raise ValueError
                for job in batch:
                    n, = WORD.unpack(_read(stream, 4))
                    if n > job.limit:
                        raise ValueError
                    if n:
                        digest = _read(stream, 32)
                        result = _read(stream, n)
                        if hashlib.sha256(result).digest() != digest:
                            raise ValueError
                        replies.append(result)
                    else:
                        replies.append(None)
                if stream.read(1):
                    raise ValueError
                replies.append(True)
        except (EOFError, OSError, ValueError):
            proc.kill()

    writer = threading.Thread(target=send, daemon=True)
    reader = threading.Thread(target=receive, daemon=True)
    try:
        writer.start()
        reader.start()
        until = time.monotonic() + TIMEOUT
        reader.join(TIMEOUT)  # the end of the answer is seen at once; proc.wait looks for the end of a process every 50 ms
        code = proc.wait(timeout=max(0, until - time.monotonic()))
        if code or len(replies) != len(batch) + 1:
            raise ValueError(f"no whole answer, exit code {code}")
        return replies[:-1]
    finally:
        if proc.poll() is None:
            proc.kill()
            proc.wait(timeout=2)
        for th in (reader, writer):
            if th.is_alive():
                th.join(1)


class Batches:
    """One entry per cache miss with distinct mesh identity, never one per look.

    A synchronous batch replaces the waiting mod's own CPU work with one worker. Every
    additional worker holds a place. Redraw from the pool for each batch so that Play,
    memory pressure and other mods take effect between batches.
    """

    def __init__(self, exe, k, t, jobs, wanted, sizes):
        self.exe, self.k, self.t = exe, k, t
        self.wanted = wanted
        self.farm = None
        self.rigs = {}, {}  # what files of one skeleton share: the world matrices of its nodes, and what is sent of its bones
        self.todo = {}
        self.results = {}
        for args, kw, mesh in jobs:
            self.todo.setdefault(mesh, (args[0], kw))
        # A new meter would always return "idle" on its first sample.
        self.meter = places.BusyMeter()
        largest = max(sum(sizes.get(f, 0) for f in files) for files, _ in self.todo.values())
        # The first model is in the mesh estimate. Further looks share the request and its reply,
        # but the cook keeps their individual outputs even after the mesh has been released.
        further = len(jobs) - len(self.todo)
        self.each = max(pool.PER_HELPER, (100 << 20) + pool.PER_BYTE * largest) + PER_LOOK * further

    def take(self, mesh):
        if mesh in self.todo:
            self._fill()
        return self.results.pop(mesh, None)

    def _fill(self):
        # A mixed recipe has a single set of locks. While Python helpers are running,
        # use only the waiting cook's place. Their memory may still be warming up.
        pl = self.farm.places if self.farm else places.Places(each=self.each, busy_fn=self.meter.busy)
        extra = []
        try:
            busy = bool(self.farm and self.farm.alive)
            if not busy:
                wanted = min(MAX_BATCH, len(self.todo), self.wanted or MAX_BATCH, pl.cap(force_play=True))
                if wanted > 1:
                    extra = pl.take_more(wanted - 1)
            count = 1 + len(extra)
            batch = []
            size = vertices = indices = 0
            while self.todo and len(batch) < count:
                mesh = next(iter(self.todo))
                files, kw = self.todo[mesh]
                try:
                    job = Request(self.k, self.t, mesh, files, kw, *self.rigs)
                except Exception:
                    # Let the ordinary step diagnose a bad file at its position in the recipe.
                    del self.todo[mesh]
                    if not batch:
                        return
                    break
                if size + len(job.data) > MAX_INPUT or vertices + job.vertices > MAX_VERTICES or indices + job.indices > MAX_INDICES:
                    break
                del self.todo[mesh]
                batch.append(job)
                size += len(job.data)
                vertices += job.vertices
                indices += job.indices
            if not batch:
                return
            try:
                # With Python workers alive we skipped cap(), which normally refreshes the Play lock.
                replies = _exchange(self.exe, batch, pl.is_play(force=busy))
                answers = {}
                for job, reply in zip(batch, replies, strict=True):
                    if reply is None:  # the maker declined this mesh
                        continue
                    try:
                        answers[job.mesh] = job.unpack(reply)
                    except (skin.SkinError, chains.ChainError):
                        continue  # the reference step will diagnose the file in recipe order
                    except Exception as e:
                        raise ValueError("invalid model data in answer") from e
            except (OSError, ValueError, subprocess.SubprocessError, RuntimeError) as e:
                self.todo.clear()  # one failed launch or timeout per recipe
                why = f"no answer in {TIMEOUT:g} seconds" if isinstance(e, subprocess.TimeoutExpired) else f"{type(e).__name__}: {e}"
                pool._say(f"modelcook: compiled model maker failed ({why}): falling back to Python")
                return
            self.results.update(answers)
        finally:
            if self.farm:
                for fd in extra:
                    pl.release_one(fd)
            else:
                pl.close()


def needs_python(doc):
    """Cheap hints from the existing size pass. The actual reader can still decline a mesh."""
    sparse = {i for i, a in enumerate(doc.get("accessors", ())) if "sparse" in a}
    prims = (p for mesh in doc.get("meshes", ()) for p in mesh.get("primitives", ()))
    vertices = indices = 0
    for p in prims:
        at = p["attributes"]
        if "JOINTS_1" in at or not sparse.isdisjoint([*at.values(), p.get("indices")]):
            return True
        n = doc["accessors"][at["POSITION"]]["count"]
        if n > 65535:
            return True
        vertices += n
        indices += doc["accessors"][p["indices"]]["count"] if "indices" in p else n
    return vertices > MAX_VERTICES or indices > MAX_INDICES


def start(k, t, jobs, wanted, sizes, python_files=None):
    exe = os.environ.get("KILN_COOK_MODELS")
    if not exe:
        return None

    def eligible(job):
        args, kw, _ = job
        return _known(kw) and (not python_files or python_files.isdisjoint(args[0]))

    eligible_jobs = [job for job in jobs if eligible(job)]
    if not eligible_jobs:
        return None
    if not os.path.isabs(exe) or not os.path.isfile(exe):
        pool._say("modelcook: compiled model maker is not available: falling back to Python")
        return None
    return Batches(exe, k, t, eligible_jobs, wanted, sizes)


def _known(kw):
    """Whether the compiled maker knows what the step asks for: cloth is Python's, and so is every step that steps.model refuses."""
    physics, attach, target = kw.get("physics"), kw.get("attach"), kw.get("target")
    if physics is not None and (physics.cloth or physics.chains and target is None):
        return False
    return target is not None if attach is not None or kw.get("shaped_in_pose") else True


_IDENT = skin._identity()
_SHAPES = {name.lower(): i for i, name in enumerate(kmesh.BLEND_SHAPES)}


def _matrix(m, weighted=False):
    # The first slot actually carrying weight selects the transform (skin._bind_matrix).
    if weighted and skin._diff(m, _IDENT) <= 1e-7:
        return WORD.pack(0)
    nm, det = gltf._normal_matrix(m)
    values = [v for row in m[:3] for v in row] + [v for row in nm[:3] for v in row[:3]]
    if any(type(v) not in (float, int) or not math.isfinite(v) or (type(v) is int and abs(v) > 2**53) for v in values):
        raise ValueError
    return struct.pack("<I21d", 1 if det > 0 else 2, *values)


def _bone(doc, target, joint, node, ibm):
    """What the vertices of a model shaped in a pose need of one bone (skin._to_rest): 0 for one scaled to nothing, or its matrices; 2 where only
    Python can say what comes of them."""
    try:
        got = skin._undone(doc, target, joint, node, ibm)
        if got is None:
            return WORD.pack(0)
        to_rest, to_file, size = got
        stretch = skin._stretch(doc, node, ibm) if ibm is not None else None
    except ArithmeticError:
        return WORD.pack(2)
    values = [v for m in (to_rest, to_file) for row in m[:3] for v in row] + [size]
    if stretch:
        values += [v for row in stretch for v in row[:3]]
    if not all(map(math.isfinite, values)):
        return WORD.pack(2)
    return struct.pack("<I25dI", 1, *values[:25], 0 if stretch is None else 2 if stretch else 1) + struct.pack(f"<{len(values) - 25}d", *values[25:])


def _attribute(out, doc, buffers, index, count, kinds, dims):
    if index is None:
        out.extend(WORD.pack(0))
        return
    a = doc["accessors"][index]
    n = gltf.NCOMP[a["type"]]
    if "sparse" in a or n not in dims or a["count"] != count or type(a["count"]) is not int:
        raise ValueError
    _view(out, doc, buffers, a, a["componentType"], n, count, kinds, a.get("normalized"))


def _shape(out, doc, buffers, index, count):
    """Send a blend shape, or just check its views if the model leaves it out. Python reads even those targets."""
    a = doc["accessors"][index]
    kind = a["componentType"]
    if kind != 5126 or a["type"] != "VEC3" or a["count"] != count or type(a["count"]) is not int or a.get("normalized"):
        raise ValueError
    if "bufferView" in a:
        _view(out, doc, buffers, a, kind, 3, count, (5126,))
    elif out is not None:
        out.extend(WORD.pack(0))
    if "sparse" not in a:
        if out is not None:
            out.extend(WORD.pack(0))
        return
    sparse = a["sparse"]
    changed = sparse["count"]
    if type(changed) is not int or not 0 < changed <= count:
        raise ValueError
    if out is not None:
        out.extend(WORD.pack(changed))
    index_kind = sparse["indices"]["componentType"]
    indices = _view(out, doc, buffers, sparse["indices"], index_kind, 1, changed, (5121, 5123, 5125))
    _view(out, doc, buffers, sparse["values"], kind, 3, changed, (5126,))
    if out is None:
        # No stream for Rust to check. For packed unsigned indices the built-in max can read the view directly.
        fmt, size = gltf.COMP[index_kind]
        if sys.byteorder != "little" or len(indices) != changed * size or max(indices.cast(fmt)) >= count:
            raise ValueError


def _view(out, doc, buffers, a, kind, n, count, kinds, normalized=False):
    """`count` rows of n numbers of a buffer view. a: what names the view and where in it they begin."""
    if kind not in kinds:
        raise ValueError
    view = doc["bufferViews"][a["bufferView"]]
    data = buffers[view["buffer"]]
    size = n * gltf.COMP[kind][1]
    stride = view.get("byteStride") or size
    start, offset = view.get("byteOffset", 0), a.get("byteOffset", 0)
    base = start + offset
    end = base + (count - 1) * stride + size
    if stride < size or start < 0 or offset < 0 or end > len(data) or end - start > view["byteLength"]:
        raise ValueError
    if out is None:
        return memoryview(data)[base:end]
    if 16 + end - base + len(out) > MAX_INPUT:
        raise ValueError
    out.extend(struct.pack("<4I", kind, n, bool(normalized), stride))
    out.extend(memoryview(data)[base:end])


class Request:
    def __init__(self, k, t, mesh, files, kw, worlds=None, skins=None):
        from . import steps
        self.mesh, self.read, self.docs = mesh, set(), []
        self.target = target = kw.get("target")
        attach, physics = kw.get("attach"), kw.get("physics")
        self.shaped = bool(kw.get("shaped_in_pose"))
        if not _known(kw) or (self.shaped and attach is not None):
            raise ValueError
        self.plan = chains.plan(physics, target, physics.where) if physics is not None and physics.chains else None
        self.joint = steps.attach_joint(k, t, target, attach) if attach is not None else None
        self.data = out = bytearray(WORD.pack(len(target) if target else 0))
        if target is not None:
            if not 0 < len(target) <= 65535:
                raise ValueError
            for b in target.bind:
                out.extend(struct.pack("<3d", b[0][3], b[1][3], b[2][3]))
        lines = self.plan.chains if self.plan else ()
        out.extend(struct.pack("<II", self.shaped, len(lines)))
        for c, path, anchor in lines:
            out.extend(struct.pack(f"<{3 + len(path)}I", bool(c.from_set), anchor, len(path), *path))
        self.limit = 2048
        self.vertices = self.indices = self.deltas = 0
        self.shapes = set()  # the model's blend shapes, by their place in kfc's list
        self._skin_headers, self._skins = {}, skins
        self.flat = set()  # (document, skin, slot) of the bones scaled to nothing where the model was shaped
        for li, path in enumerate(files):
            layouts = []
            doc = gltf.read(path, sources=self.read, layouts=layouts, worlds=worlds)
            self.docs.append(doc)
            for prim, layout in zip(doc["primitives"], layouts):
                self._primitive(li, doc, prim, *layout)
        self._skin_headers = self._skins = None
        self.limit += 6 * self.deltas + 4 * len(self.shapes)
        if len(out) > MAX_INPUT or not self.vertices:
            raise ValueError

    def _primitive(self, li, doc, prim, raw, buffers, mesh, p, m, sk):
        out = self.data
        at = p["attributes"]
        if "JOINTS_1" in at or ("indices" in p and p["indices"] is None):
            raise ValueError
        n = raw["accessors"][at["POSITION"]]["count"]
        ni = raw["accessors"][p["indices"]]["count"] if "indices" in p else n
        self.vertices += n
        self.indices += ni
        if not 0 < n <= 65535 or ni <= 0 or ni % 3 or self.vertices > MAX_VERTICES or self.indices > MAX_INDICES:
            raise ValueError
        prim.update(n=n, ni=ni)
        out.extend(struct.pack("<III", li, n, ni))
        self.limit += 256 + n * 168 + ni * 2  # the streams, and at worst each vertex among the farthest: once for the model, once for its pose, in three ranks
        if sk is not None:
            if self.target is None or self.joint is not None:
                raise ValueError
            prim["skin"] = sk
            spec = doc["skins"][sk]
            joints = spec["joints"]
            if not 0 < len(joints) <= 65535:
                raise ValueError
            self.limit += (20 if self.shaped else 4) * min(len(joints), 4 * n)
            skin_key = (id(doc), sk)
            header = self._skin_headers.get(skin_key)
            if header is None:
                hb = bytearray(WORD.pack(len(joints)))
                ibm = spec["ibm"]
                if self.shaped and not ibm:
                    raise ValueError
                world = doc["world"]
                turned = () if self.shaped else gltf.kept(self._skins, [ibm, [world[node] for node in joints]], lambda: [
                    _matrix(gltf._mat_mul(world[node], ibm[i] if ibm else _IDENT), True) for i, node in enumerate(joints)])
                for i, node in enumerate(joints):
                    j = self.target.joint_of(doc, node)
                    hb.extend(WORD.pack(j if j is not None else 0xffffffff))
                    if self.shaped:
                        bone = _bone(doc, self.target, j, node, ibm[i]) if j is not None else WORD.pack(2)
                        if bone == WORD.pack(0):
                            self.flat.add((id(doc), sk, i))
                        hb.extend(bone)
                    else:
                        hb.extend(turned[i])
                header = bytes(hb)
                self._skin_headers[skin_key] = header
            if len(out) + len(header) > MAX_INPUT:
                raise ValueError
            out.extend(header)
            _attribute(out, raw, buffers, at["JOINTS_0"], n, (5121, 5123), (4,))
            _attribute(out, raw, buffers, at["WEIGHTS_0"], n, (5121, 5123, 5126), (4,))
        else:
            out.extend(WORD.pack(0))
            out.extend(_matrix(m))
            if self.target is not None:
                j = self.joint
                if j is None:
                    j, node = skin._nearest_joint(doc, prim, self.target)
                    prim["parent"] = (j, node)
                out.extend(struct.pack("<II", j, self.joint is not None))
                if self.shaped:
                    out.extend(_bone(doc, self.target, j, node, None))
        for name, dims, kinds in (("POSITION", (3,), (5126,)), ("NORMAL", (3,), (5126,)), ("TANGENT", (4,), (5126,)),
                                  ("TEXCOORD_0", (2,), (5121, 5123, 5126)), ("COLOR_0", (3, 4), (5121, 5123, 5126))):
            if name in at and at[name] is None:
                raise ValueError
            _attribute(out, raw, buffers, at.get(name), n, kinds, dims)
        _attribute(out, raw, buffers, p.get("indices"), ni, (5121, 5123, 5125), (1,))
        prim["morphs"] = {}  # what skin.morph_names asks: which there are
        shapes = {}
        for name, accessor in gltf.morph_accessors(mesh, p):
            if name in prim["morphs"]:
                raise ValueError
            prim["morphs"][name] = True
            i = _SHAPES.get(name.lower()) if self.target is not None else None
            if i is not None:
                if i in shapes:
                    raise ValueError
                shapes[i] = accessor
            else:
                _shape(None, raw, buffers, accessor, n)
        # Even a level missing a shape gets a full stream of zeros for it.
        self.shapes.update(shapes)
        self.deltas = self.vertices * len(self.shapes)
        if self.deltas > MAX_DELTAS:
            raise ValueError
        out.extend(WORD.pack(len(shapes)))
        for i in sorted(shapes):
            out.extend(WORD.pack(i))
            _shape(out, raw, buffers, shapes[i], n)

    def _posed(self, doc, pi, p, slots, squashed, far, furthest):
        """What skin._to_rest says of a primitive with weight on these slots of its skin."""
        nodes = {}
        if "skin" in p:
            joints = doc["skins"][p["skin"]]["joints"]
            for s in slots:
                nodes.setdefault(self.target.joint_of(doc, joints[s]), (joints[s], s))
        else:
            j, node = p["parent"]
            nodes[j] = node, None
        flat = sorted(j for j, (_, s) in nodes.items() if (id(doc), p.get("skin"), s) in self.flat)
        called = {j: doc["node_names"][node] for j, (node, _) in nodes.items()}
        return skin._pose_said(f"{doc['file']}, primitive {pi}", called, flat, squashed, far, furthest)

    def unpack(self, data):
        from . import steps
        view = memoryview(data)
        at = 0

        def take(n):
            nonlocal at
            if n < 0 or at + n > len(view):
                raise ValueError
            at += n
            return view[at - n:at]

        def get(fmt):
            fmt = "<" + fmt
            return struct.unpack(fmt, take(struct.calcsize(fmt)))

        def tally():
            n, joints = get("II")
            return n, dict(struct.iter_unpack("<II", take(8 * joints)))

        self.data = None
        self.lo, self.hi, self.off, self.scale, center = (get("3d") for _ in range(5))
        self.sphere = (center, get("d")[0])
        weighted, palette = (list(get(f"{get('I')[0]}H")) for _ in range(2))
        nj = len(weighted)
        if nj > 256 or bool(nj) != bool(self.target) or weighted != sorted(set(weighted)) or (nj and weighted[-1] >= len(self.target)):
            raise ValueError
        self.weighted = self.smap = weighted
        plan = steps.taken_chains(self.plan, set(weighted)) if self.plan else None
        if plan:  # the palette the chain data is written for (steps._chains), which has to be the one the stream was
            self.smap, index = steps.chain_palette(weighted, plan)
            if palette != sorted(index, key=index.get):
                raise ValueError
        elif palette:
            raise ValueError
        shapes = get(f"{get('I')[0]}I")
        if list(shapes) != sorted(self.shapes):
            raise ValueError
        self.warnings = []
        self.checked_streams = []
        for doc in self.docs:
            level = []
            self.checked_streams.append(level)
            rest = {}
            for pi, p in enumerate(doc["primitives"]):
                p["sphere"] = (get("3d"), get("d")[0])
                count, = get("I")
                if count > 65535:
                    raise ValueError
                if self.shaped:
                    if bool(count) != ("skin" in p):
                        raise ValueError
                    slots = get(f"{count}I")
                    said = [tally(), tally()]
                    furthest = max((math.dist(v, (0., 0., 0.)) for v in struct.iter_unpack("<3d", take(24 * get("I")[0]))), default=0.)
                    self.warnings += self._posed(doc, pi, p, slots, *said, furthest)
                elif "skin" in p:
                    slots = get(f"{count}I")
                    # Run the reference bind-pose consistency checks on the exact set of
                    # slots used, including influences which rounded to zero in the stream.
                    skin._bind_matrix(doc, dict(p, influences=[[(s, 1.) for s in slots]]), doc["file"])
                    for s in slots:
                        node = doc["skins"][p["skin"]]["joints"][s]
                        joint = self.target.joint_of(doc, node)
                        if joint is None:
                            raise ValueError
                        rest.setdefault(joint, node)
                elif count:
                    raise ValueError
                elif "parent" in p:
                    j, node = p["parent"]
                    rest.setdefault(j, node)
                n = p["n"]
                start = at
                p["vb"] = bytes(take(24 * n))
                p["sb"] = bytes(take(8 * n)) if nj else b""
                p["mb"] = bytes(take(6 * n * len(shapes)))
                p["ib"] = bytes(take(2 * p["ni"]))
                # Keep the identity of the streams checked against this source primitive, before build groups them.
                level.append((n, p["ni"], hashlib.sha256(view[start:at]).digest()))
            if rest:
                self.warnings += skin._check_rest(doc, self.target, rest)
        self.errors = get("4d")
        total, agree, away = get("III")
        if agree > total or away > total:
            raise ValueError
        rc, = get("I")
        if rc == 0:
            raise ValueError
        self.radius = max((x ** 2 + y ** 2 + z ** 2) ** .5 for x, y, z in struct.iter_unpack("<3d", take(24 * rc)))
        if nj:
            def pick_quantile():
                local_rank, uniq = get("II")
                if uniq == 0:
                    raise ValueError
                items = [(math.dist((x, y, z), (0., 0., 0.)), cnt)
                         for cnt, x, y, z in struct.iter_unpack("<I3d", take(28 * uniq))]
                items.sort(key=lambda it: it[0])
                acc = 0
                for d, cnt in items:
                    acc += cnt
                    if acc > local_rank:
                        return d
                raise ValueError
            self._distance_report = {"median": pick_quantile(), "p95": pick_quantile(), "max": pick_quantile()}
        if at != len(data):
            raise ValueError
        w = agree / total if total else None
        away_frac = away / total if total else None
        first = self.docs[0]["primitives"]
        self.lod0 = (w, away_frac, sum(p["n"] for p in first), sum(p["ni"] // 3 for p in first))
        return self

    def distances(self, meshes):
        return self._distance_report
