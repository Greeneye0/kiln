# SPDX-License-Identifier: MIT
"""Send the binary attributes of independent meshes to Kiln. The recipe consumes them in order.

Only the numeric loops leave Python. The usual reader resolves scene nodes, files and bind matrices.
A zero length answer, broken pipe or unsupported primitive leaves that entire mesh to steps._bound.
"""
import hashlib
import math
import os
import struct
import subprocess
import sys
import threading

from kfc.adding import sum

from . import gltf, places, pool, skin


TIMEOUT = 120
MAX_INPUT = 128 << 20
MAX_VERTICES = 1_000_000
MAX_INDICES = 6_000_000
MAX_BATCH = 16
WORD = struct.Struct("<I")


def _fallback(reason):
    try:
        print(f"modelcook: compiled helper {reason}, using Python for affected models", file=sys.stderr, flush=True)
    except (OSError, ValueError):
        pass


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
                stream.write(b"KMM1" + WORD.pack(len(batch)))
                for job in batch:
                    stream.write(struct.pack("<III", len(job.data), job.vertices, job.indices))
                    stream.write(job.data)
        except OSError:
            pass

    def receive():
        try:
            with proc.stdout as stream:
                if _read(stream, 4) != b"KMR1":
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
        if proc.wait(timeout=TIMEOUT):
            raise ValueError
        reader.join(2)
        if len(replies) != len(batch) + 1:
            raise ValueError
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
        self.reported = False
        self.todo = {}
        self.results = {}
        for args, kw, mesh in jobs:
            self.todo.setdefault(mesh, (args[0], kw))
        # A new meter would always return "idle" on its first sample.
        self.meter = places.BusyMeter()
        largest = max(sum(sizes.get(f, 0) for f in files) for files, _ in self.todo.values())
        self.each = max(pool.PER_HELPER, (100 << 20) + pool.PER_BYTE * largest)

    def take(self, mesh):
        if mesh in self.todo:
            self._fill()
        return self.results.pop(mesh, None)

    def _fallback(self, reason):
        if not self.reported:
            _fallback(reason)
            self.reported = True

    def _fill(self):
        # A mixed recipe has a single set of locks. While Python helpers are running,
        # use only the waiting cook's place. Their memory may still be warming up.
        pl = self.farm.places if self.farm else places.Places(each=self.each, busy_fn=self.meter.busy)
        extra = []
        try:
            wanted = min(MAX_BATCH, len(self.todo), self.wanted or MAX_BATCH, pl.cap(force_play=True))
            if wanted > 1 and not (self.farm and self.farm.alive):
                extra = pl.take_more(wanted - 1)
            count = 1 + len(extra)
            batch = []
            size = vertices = indices = 0
            while self.todo and len(batch) < count:
                mesh = next(iter(self.todo))
                files, kw = self.todo[mesh]
                try:
                    job = Request(self.k, self.t, mesh, files, kw)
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
                replies = _exchange(self.exe, batch, pl.is_play())
            except (OSError, ValueError, subprocess.SubprocessError, RuntimeError):
                self._fallback("did not start or finish correctly")
                self.todo.clear()  # one failed launch or timeout per recipe
                return
            for job, reply in zip(batch, replies):
                if reply:
                    try:
                        self.results[job.mesh] = job.unpack(reply)
                    except Exception:
                        self._fallback("returned an invalid model")
                else:
                    self._fallback("declined a model")
        finally:
            if self.farm:
                for fd in extra:
                    pl.release_one(fd)
            else:
                pl.close()


def needs_python(doc):
    """Cheap hints from the existing size pass. The actual reader can still decline a mesh."""
    if any("sparse" in a for a in doc.get("accessors", ())):
        return True
    prims = (p for mesh in doc.get("meshes", ()) for p in mesh.get("primitives", ()))
    vertices = indices = 0
    for p in prims:
        at = p["attributes"]
        if p.get("targets") or "JOINTS_1" in at:
            return True
        n = doc["accessors"][at["POSITION"]]["count"]
        if n > 65535:
            return True
        vertices += n
        indices += doc["accessors"][p["indices"]]["count"] if "indices" in p else n
    return vertices > MAX_VERTICES or indices > MAX_INDICES


def start(k, t, jobs, wanted, sizes, python_files=None):
    exe = os.environ.get("KILN_COOK_MODELS")
    if not exe or not os.path.isabs(exe) or not os.path.isfile(exe):
        if exe or os.environ.get("KILN_COOK_VERSION"):
            _fallback("unavailable")
        return None

    def eligible(job):
        args, kw, _ = job
        if kw.get("physics") is not None or (kw.get("attach") is not None and kw.get("target") is None):
            return False
        return not python_files or python_files.isdisjoint(args[0])

    eligible_jobs = [job for job in jobs if eligible(job)]
    return Batches(exe, k, t, eligible_jobs, wanted, sizes) if eligible_jobs else None


_IDENT = skin._identity()


def _matrix(m, weighted=False):
    # The first slot actually carrying weight selects the transform (skin._bind_matrix).
    if weighted and skin._diff(m, _IDENT) <= 1e-7:
        return WORD.pack(0)
    nm, det = gltf._normal_matrix(m)
    values = [v for row in m[:3] for v in row] + [v for row in nm[:3] for v in row[:3]]
    if any(type(v) not in (float, int) or not math.isfinite(v) or (type(v) is int and abs(v) > 2**53) for v in values):
        raise ValueError
    return struct.pack("<I21d", 1 if det > 0 else 2, *values)


def _attribute(out, doc, buffers, index, count, kinds, dims):
    if index is None:
        out.extend(WORD.pack(0))
        return
    a = doc["accessors"][index]
    kind, n = a["componentType"], gltf.NCOMP[a["type"]]
    if "sparse" in a or kind not in kinds or n not in dims or a["count"] != count or type(a["count"]) is not int:
        raise ValueError
    view = doc["bufferViews"][a["bufferView"]]
    data = buffers[view["buffer"]]
    size = n * gltf.COMP[kind][1]
    stride = view.get("byteStride") or size
    base = view.get("byteOffset", 0) + a.get("byteOffset", 0)
    end = base + (count - 1) * stride + size
    if stride < size or base < 0 or end > len(data) or end - base + len(out) > MAX_INPUT:
        raise ValueError
    out.extend(struct.pack("<4I", kind, n, bool(a.get("normalized")), stride))
    out.extend(memoryview(data)[base:end])


class Request:
    def __init__(self, k, t, mesh, files, kw):
        from . import steps
        self.mesh, self.read, self.docs = mesh, set(), []
        self.target = target = kw.get("target")
        attach = kw.get("attach")
        if kw.get("physics") is not None or (attach is not None and target is None):
            raise ValueError
        self.joint = steps.attach_joint(k, t, target, attach) if attach is not None else None
        self.data = out = bytearray(WORD.pack(len(target) if target else 0))
        if target is not None:
            if not 0 < len(target) <= 65535:
                raise ValueError
            for b in target.bind:
                out.extend(struct.pack("<3d", b[0][3], b[1][3], b[2][3]))
        self.limit = 1024
        self.vertices = self.indices = 0
        self._skin_headers = {}
        for li, path in enumerate(files):
            layouts = []
            doc = gltf.read(path, sources=self.read, layouts=layouts)
            self.docs.append(doc)
            for prim, layout in zip(doc["primitives"], layouts):
                self._primitive(li, doc, prim, *layout)
        self._skin_headers = None
        if len(out) > MAX_INPUT or not self.vertices:
            raise ValueError

    def _primitive(self, li, doc, prim, raw, buffers, p, m, sk):
        out = self.data
        at = p["attributes"]
        if p.get("targets") or "JOINTS_1" in at or ("indices" in p and p["indices"] is None):
            raise ValueError
        n = raw["accessors"][at["POSITION"]]["count"]
        ni = raw["accessors"][p["indices"]]["count"] if "indices" in p else n
        self.vertices += n
        self.indices += ni
        if not 0 < n <= 65535 or ni <= 0 or ni % 3 or self.vertices > MAX_VERTICES or self.indices > MAX_INDICES:
            raise ValueError
        prim.update(n=n, ni=ni)
        out.extend(struct.pack("<III", li, n, ni))
        self.limit += 128 + n * 80 + ni * 2
        if sk is not None:
            if self.target is None or self.joint is not None:
                raise ValueError
            prim["skin"] = sk
            spec = doc["skins"][sk]
            joints = spec["joints"]
            self.limit += 4 * len(joints)
            skin_key = (id(doc), sk)
            header = self._skin_headers.get(skin_key)
            if header is None:
                hb = bytearray(WORD.pack(len(joints)))
                ibm = spec["ibm"]
                world = doc["world"]
                for i, node in enumerate(joints):
                    j = self.target.joint_of(doc, node)
                    hb.extend(WORD.pack(j if j is not None else 0xffffffff))
                    inverse = ibm[i] if ibm else _IDENT
                    hb.extend(_matrix(gltf._mat_mul(world[node], inverse), True))
                header = bytes(hb)
                self._skin_headers[skin_key] = header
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
        for name, dims, kinds in (("POSITION", (3,), (5126,)), ("NORMAL", (3,), (5126,)), ("TANGENT", (4,), (5126,)),
                                  ("TEXCOORD_0", (2,), (5121, 5123, 5126)), ("COLOR_0", (3, 4), (5121, 5123, 5126))):
            if name in at and at[name] is None:
                raise ValueError
            _attribute(out, raw, buffers, at.get(name), n, kinds, dims)
        _attribute(out, raw, buffers, p.get("indices"), ni, (5121, 5123, 5125), (1,))

    def unpack(self, data):
        from . import validate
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
            values = struct.unpack(fmt, take(struct.calcsize(fmt)))
            if fmt.endswith("d") and not all(map(math.isfinite, values)):
                raise ValueError
            return values

        self.data = None
        self.lo, self.hi, self.off, self.scale, center = (get("3d") for _ in range(5))
        self.sphere = (center, get("d")[0])
        if self.sphere[1] < 0 or min(self.scale) < 0 or any(a > b for a, b in zip(self.lo, self.hi)):
            raise ValueError
        nj, = get("I")
        if nj > 256 or bool(nj) != bool(self.target):
            raise ValueError
        self.smap = list(get(f"{nj}H"))
        if self.smap != sorted(set(self.smap)) or (nj and self.smap[-1] >= len(self.target)):
            raise ValueError
        self.warnings = []
        self.radius = 0.
        for doc in self.docs:
            rest = {}
            for p in doc["primitives"]:
                p["sphere"] = (get("3d"), get("d")[0])
                count, = get("I")
                if p["sphere"][1] < 0 or count > 65535:
                    raise ValueError
                if "skin" in p:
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
                p["vb"] = bytes(take(24 * n))
                p["sb"] = bytes(take(8 * n)) if nj else b""
                p["ib"] = bytes(take(2 * p["ni"]))
                if nj:
                    p["deltas"] = bytes(take(24 * n))
                self.radius = max(self.radius, max((x ** 2 + y ** 2 + z ** 2) ** .5 for x, y, z in struct.iter_unpack("<3d", take(24 * n))))
            if rest:
                self.warnings += skin._check_rest(doc, self.target, rest)
        self.errors = get("3d")
        total, agree = get("II")
        if at != len(data) or agree > total:
            raise ValueError
        w = agree / total if total else None
        first = self.docs[0]["primitives"]
        # Only a model above the warning threshold needs the much larger twin-face check.
        self.lod0 = None if w is not None and w >= validate.AWAY else (
            w, w, sum(p["n"] for p in first), sum(p["ni"] // 3 for p in first))
        return self

    def distances(self, meshes):
        if hasattr(self, "_distance_report"):
            return self._distance_report
        seen, dist = set(), []
        for p, desc in zip((p for doc in self.docs for p in doc["primitives"]), meshes):
            offset = desc["vertexDataByteOffset"]
            data = p.pop("deltas")
            if offset not in seen:
                seen.add(offset)
                dist.extend(math.dist(delta, (0., 0., 0.)) for delta in struct.iter_unpack("<3d", data))
        dist.sort()
        self._distance_report = {"median": dist[len(dist) // 2], "p95": dist[int(len(dist) * .95)], "max": dist[-1]}
        return self._distance_report
