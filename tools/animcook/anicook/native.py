# SPDX-License-Identifier: MIT
"""Compiled clip cooker (`kiln --cook-clips` / `kiln-launcher --cook-clips`, named via `KILN_COOK_CLIPS`).

One binary request (`KCC1`) goes on stdin with every float as 8 raw IEEE-754 little-endian bytes; one binary
response (`KCR1`) streams back on stdout in job order. Any clip the compiled cooker does not support (cubic
or step curves, root motion, sparse accessors, non-.glb files, invalid inputs), or any failure, timeout, or
missing/replaced executable, yields `None` so Python cooks the clip itself with the same bytes and errors.
"""
import math
import os
import struct
import subprocess
import sys
import threading
import time
from pathlib import Path

from cook import places, pool  # tools/modelcook

from .skeleton import SYNTHETIC_ROOT

ENV = "KILN_COOK_CLIPS"
ENV_LOW = "KILN_COOK_LOW"
_IS_WINDOWS = os.name == "nt"
ARG = "--cook-clips"
REQ_MAGIC = b"KCC1"
RESP_MAGIC = b"KCR1"
STATUS_FALLBACK = 0
STATUS_OK = 1
STUCK = pool.STUCK  # seconds to wait for one clip before ending the helper and falling back to Python
NATIVE_PER_THREAD = 64 << 20  # compiled clip cooker shares one GLB across threads (~100-200 MiB total)
MAX_RAW_LEN = 256 << 20  # 256 MiB cap for a single clip payload
MAX_WARNINGS = 1024
MAX_WARN_LEN = 64 << 10
READ_CHUNK = 1 << 20

_DISABLED = set()
_DISABLED_LOCK = threading.Lock()
_REAL_METER_CLS = places.BusyMeter
_REAL_METER = places.BusyMeter()

_U8 = struct.Struct("<B")
_U32 = struct.Struct("<I")
_U64 = struct.Struct("<Q")
_F64 = struct.Struct("<d")
_TRS = struct.Struct("<10d")
_JOB_TAIL = struct.Struct("<B3d")
_OUT_META = struct.Struct("<IdBII3dI")


def _say(line):
    try:
        print(line, file=sys.stderr, flush=True)
    except UnicodeEncodeError:
        print(line.encode("ascii", "replace").decode("ascii"), file=sys.stderr, flush=True)


def _disable(exe, msg, warn=None):
    with _DISABLED_LOCK:
        first = exe not in _DISABLED
        _DISABLED.add(exe)
    if first:
        (warn or _say)(msg)


def _pack_str(s):
    b = s.encode("utf-8")
    return _U32.pack(len(b)) + b


def _is_exact_f64_num(x):
    return type(x) is float or (type(x) is int and abs(x) <= (1 << 53))


def _pack_trs(trs):
    t, q, s = trs
    # Whole numbers in a quaternion (e.g. a hand-edited .skeleton.json with [1, 1e-8, 1e-8, 0]) change
    # Python 3.14's sum() when a non-zero int precedes a float; Rust only sees f64, so hand back to Python.
    if any(type(c) is not float for c in q):
        raise ValueError("non-float quaternion component")
    if any(not _is_exact_f64_num(c) for c in (*t, *s)):
        raise ValueError("non-exact numeric TRS component")
    vals = (float(t[0]), float(t[1]), float(t[2]),
            q[0], q[1], q[2], q[3],
            float(s[0]), float(s[1]), float(s[2]))
    if not all(math.isfinite(x) for x in vals):
        raise ValueError("non-finite TRS")
    return _TRS.pack(*vals)


def _pack_skel(sk):
    n = len(sk)
    parts = [_U32.pack(n), struct.pack(f"<{n}H", *sk.parents)]
    for r in sk.rest:
        parts.append(_pack_trs(r))
    return b"".join(parts)


def _read_exact(stream, n):
    if n == 0:
        return b""
    buf = bytearray()
    while len(buf) < n:
        chunk = stream.read(min(n - len(buf), READ_CHUNK))
        if not chunk:
            raise EOFError("unexpected end of compiled clip stream")
        buf.extend(chunk)
    return bytes(buf)


def _read_one(stream):
    status = _U8.unpack(_read_exact(stream, 1))[0]
    if status == STATUS_FALLBACK:
        return None
    if status != STATUS_OK:
        raise ValueError(f"unknown status {status}")
    raw_len = _U32.unpack(_read_exact(stream, 4))[0]
    if raw_len > MAX_RAW_LEN:
        raise ValueError(f"clip payload too large ({raw_len} bytes)")
    raw = _read_exact(stream, raw_len)
    frames, duration, is_loop, segments, keys, err_rot, err_pos, err_scale, warn_count = _OUT_META.unpack(
        _read_exact(stream, _OUT_META.size)
    )
    if warn_count > MAX_WARNINGS:
        raise ValueError(f"too many warnings ({warn_count})")
    warnings = []
    for _ in range(warn_count):
        wlen = _U32.unpack(_read_exact(stream, 4))[0]
        if wlen > MAX_WARN_LEN:
            raise ValueError(f"warning too large ({wlen} bytes)")
        warnings.append(_read_exact(stream, wlen).decode("utf-8"))
    info = {
        "frames": frames,
        "duration": duration,
        "loop": bool(is_loop),
        "bytes": raw_len,
        "segments": segments,
        "keys": keys,
        "errors": {"rotationDeg": err_rot, "position": err_pos, "scale": err_scale},
        "warnings": warnings,
    }
    return raw, info, None, None


def _pack_request(path, doc, sk, rt, jobs, threads):
    src = rt.src if rt else sk
    node_of = []
    for j, name in enumerate(src.names):
        node = doc.by_name.get(name)
        if node is None and src.source == "game":
            node = next((i for i in range(len(doc.nodes)) if doc.extras_joint(i) == j), None)
        node_of.append(node)
    # Match clips.sample_animation's parent-node check: any violation falls back so Python raises the exact ClipError.
    for j, node in enumerate(node_of):
        p = src.parents[j]
        if node is None or p == 0xFFFF or src.names[p] == SYNTHETIC_ROOT:
            continue
        if node_of[p] is None or doc.parent[node] != node_of[p]:
            return None
    above = [
        None if n is None or not (src.parents[j] == 0xFFFF or node_of[src.parents[j]] is None)
        else doc.world_of_parent(n)
        for j, n in enumerate(node_of)
    ]
    hh = getattr(sk, "game_hash", None) or sk.hierarchy_hash
    buf = [REQ_MAGIC, _U32.pack(threads), _pack_str(str(path)), _U64.pack(hh), _pack_skel(src)]
    buf.append(struct.pack(f"<{len(node_of)}i", *(-1 if n is None else n for n in node_of)))
    dummy = ((0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0), (1.0, 1.0, 1.0))
    for n in node_of:
        buf.append(_pack_trs(doc.rest(n) if n is not None else dummy))
    for ab in above:
        buf.append(b"\x00" if ab is None else b"\x01" + _pack_trs(ab))
    if rt is not None:
        buf.append(b"\x01")
        buf.append(_pack_skel(sk))
        buf.append(struct.pack(f"<{len(sk)}i", *(rt.pairs.get(j, -1) for j in range(len(sk)))))
        buf.append(bytes(1 if j in rt.translate else 0 for j in range(len(sk))))
        sc = float(rt.scale)
        if not math.isfinite(sc) or sc <= 0.0:
            return None
        buf.append(_F64.pack(sc))
        for r in rt.ref:
            buf.append(_pack_trs(r))
        for r in rt.dst_rest:
            buf.append(_pack_trs(r))
    else:
        buf.append(b"\x00")
    buf.append(_U32.pack(len(jobs)))
    for anim_name, loop, tol, rm_cfg in jobs:
        if not isinstance(anim_name, str):
            return None
        raw_rot = tol.get("rotation", 0.0005)
        raw_pos = tol.get("position", 0.0002)
        raw_scl = tol.get("scale", 0.0005)
        if any(not _is_exact_f64_num(v) for v in (raw_rot, raw_pos, raw_scl)):
            return None
        rot_t = float(raw_rot)
        pos_t = float(raw_pos)
        scl_t = float(raw_scl)
        if not (math.isfinite(rot_t) and math.isfinite(pos_t) and math.isfinite(scl_t)):
            return None
        # Only clips with root_motion is None are eligible (rootMotion: false also changes loop-seam warnings).
        supported = rm_cfg is None
        flags = (1 if bool(loop) else 0) | (2 if supported else 0)
        buf.append(_pack_str(anim_name))
        buf.append(_JOB_TAIL.pack(flags, rot_t, pos_t, scl_t))
    return b"".join(buf)


def _is_glb(path):
    try:
        with open(path, "rb") as f:
            return f.read(4) == b"glTF"
    except OSError:
        return False


class Native:
    """Drives one `<kiln> --cook-clips` process for a clips step, with the same `result(n)` / `close()` shape as `pool.Farm`."""

    def __init__(self, proc, req, count, exe="", warn=None, held_places=None, play=False):
        self.proc = proc
        self.req = req
        self.count = count
        self.exe = exe
        self.warn = warn or _say
        self.places = held_places
        self._play = play
        self._places_lock = threading.Lock()
        self.cond = threading.Condition()
        self.done = {}
        self.want = 0
        self.alive = True
        self.closed = False
        self.warned = False
        self.completed = False
        # Write stdin in a dedicated thread so a misbehaving child that writes stdout without reading stdin
        # cannot deadlock the reader thread while the request fills the OS pipe buffer.
        self.writer = threading.Thread(target=self._write_stdin, daemon=True)
        self.writer.start()
        self.thread = threading.Thread(target=self._drive, daemon=True)
        self.thread.start()

    def _release_places(self):
        with self._places_lock:
            pl = self.places
            self.places = None
        if pl is not None:
            pl.close()

    def _write_stdin(self):
        try:
            self.proc.stdin.write(self.req)
        except OSError:
            pass
        finally:
            try:
                self.proc.stdin.close()
            except OSError:
                pass

    def _drive(self):
        try:
            magic = _read_exact(self.proc.stdout, 4)
            if magic != RESP_MAGIC:
                raise ValueError(f"unexpected header {magic!r}")
            for i in range(self.count):
                with self.cond:
                    while len(self.done) >= 32 and i > self.want and not self.closed:
                        self.cond.wait(0.5)
                    if self.closed:
                        break
                made = _read_one(self.proc.stdout)
                with self.cond:
                    self.done[i] = made
                    self.cond.notify_all()
            with self.cond:
                if not self.closed:
                    self.completed = True
        except Exception as e:
            with self.cond:
                say = not (self.closed or self.warned)
                self.warned = True
                self._kill_locked()
            if say:
                msg = f"animcook: compiled clip helper failed ({type(e).__name__}: {e}): falling back to Python"
                if self.exe:
                    _disable(self.exe, msg, self.warn)
                else:
                    self.warn(msg)
        finally:
            with self.cond:
                self.alive = False
                for i in range(self.count):
                    self.done.setdefault(i, None)
                self.cond.notify_all()
            self._release_places()

    def _kill_locked(self):
        try:
            self.proc.kill()
        except OSError:
            pass

    def result(self, n):
        """Return `(raw, info, None, None)` for job `n`, or `None` so Python cooks it."""
        with self.cond:
            if n > self.want:
                self.want = n
                self.cond.notify_all()
            waited = 0.0
            while n not in self.done:
                if not self.alive or self.closed:
                    return None
                t = time.monotonic()
                self.cond.wait(0.5)
                waited += min(time.monotonic() - t, 1.0)
                if _IS_WINDOWS and not self._play and self.places is not None and self.places.is_play():
                    self._play = True
                    places.set_priority(self.proc, True)
                if n in self.done or waited < STUCK:
                    continue
                say = not (self.closed or self.warned)
                self.warned = True
                self.closed = True
                self._kill_locked()
                if say:
                    msg = f"animcook: compiled clip helper did not answer for {STUCK:.0f} seconds: falling back to Python"
                    if self.exe:
                        _disable(self.exe, msg, self.warn)
                    else:
                        self.warn(msg)
                return None
            made = self.done.pop(n)
            self.cond.notify_all()
            return made

    def close(self):
        """End the helper immediately if it has not finished, close its pipes, and return promptly."""
        with self.cond:
            self.closed = True
            completed = self.completed
            if not completed:
                self._kill_locked()
            self.cond.notify_all()
        if completed:
            try:
                self.proc.wait(timeout=1.0)
            except subprocess.TimeoutExpired:
                try:
                    self.proc.kill()
                except OSError:
                    pass
                try:
                    self.proc.wait(timeout=2.0)
                except subprocess.TimeoutExpired:
                    pass
        else:
            try:
                self.proc.wait(timeout=2.0)
            except subprocess.TimeoutExpired:
                pass
        until = time.monotonic() + 2.0
        self.thread.join(timeout=max(0.0, until - time.monotonic()))
        self.writer.join(timeout=max(0.0, until - time.monotonic()))
        if not self.writer.is_alive() and self.proc.stdin:
            try:
                self.proc.stdin.close()
            except OSError:
                pass
        if not self.thread.is_alive() and self.proc.stdout:
            try:
                self.proc.stdout.close()
            except OSError:
                pass
        self._release_places()


def start(path, doc, sk, rt, jobs, wanted=0, warn=None, folder=None):
    """Start the compiled clip helper for a step if `KILN_COOK_CLIPS` points to a usable binary and at least one
    job is eligible; otherwise return `None` so the caller uses Python.

    When `wanted == 0`, draws its worker thread count and locks from `cook.places` so compiled clips share places
    with other cooks, expand to `threads - 1` at normal priority during Play, and cap to <= 2 when another game runs."""
    exe = os.environ.get(ENV, "").strip()
    if not exe or not jobs:
        return None
    with _DISABLED_LOCK:
        if exe in _DISABLED:
            return None
    if not os.path.isfile(exe):
        _disable(exe, "animcook: compiled clip helper is not available: falling back to Python", warn)
        return None
    if not any(rm_cfg is None for _, _, _, rm_cfg in jobs):
        return None
    path = Path(path)
    if not _is_glb(path):
        return None
    pl = None
    if wanted > 0:
        threads = min(wanted, len(jobs))
        play = places.is_play(folder)
    else:
        busy_fn = _REAL_METER.busy if places.BusyMeter is _REAL_METER_CLS else None
        pl = places.Places(
            folder=folder,
            each=NATIVE_PER_THREAD,
            min_each=NATIVE_PER_THREAD,
            threads_fn=pool.threads,
            free_memory_fn=pool.free_memory,
            busy_fn=busy_fn,
        )
        cap = pl.cap(force_play=True)
        play = pl.is_play()
        fds = pl.take_more(min(cap, len(jobs)), force_play=True)
        threads = max(1, len(fds))
    try:
        req = _pack_request(path, doc, sk, rt, jobs, threads)
    except (TypeError, ValueError, struct.error, UnicodeEncodeError):
        if pl is not None:
            pl.close()
        return None
    if req is None:
        if pl is not None:
            pl.close()
        return None
    kw = {}
    if _IS_WINDOWS:
        # CREATE_NO_WINDOW | (normal at Play, BELOW_NORMAL in background)
        low = 0 if play else getattr(subprocess, "BELOW_NORMAL_PRIORITY_CLASS", 0)
        kw["creationflags"] = 0x08000000 | low
    else:
        env = dict(os.environ)
        if play:
            env.pop(ENV_LOW, None)
        else:
            env[ENV_LOW] = "1"
        kw["env"] = env
    try:
        proc = subprocess.Popen([exe, ARG], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, **kw)
    except OSError as e:
        if pl is not None:
            pl.close()
        _disable(exe, f"animcook: compiled clip helper could not start ({type(e).__name__}: {e}): falling back to Python", warn)
        return None
    return Native(proc, req, len(jobs), exe=exe, warn=warn, held_places=pl, play=play)
