# SPDX-License-Identifier: MIT
"""The PCM pipeline in pure Python: what kiln-soundcook's `cook` does, for 48 kHz WAV sources when the native helper
is not available (no resampling, no FLAC/Ogg/MP3 here). Written to give the same bytes as the native helper: the
same decode to doubles (integer samples / 2^31, float WAV through float32), the same order of double operations and
the same dither (splitmix64, TPDF of two uniforms), so a cook does not depend on which path ran.
"""
import array
import math
import struct
import sys
from pathlib import Path

RATE = 48000
MASK64 = (1 << 64) - 1
GAME_CHANNELS = (1, 2, 4, 6, 8)


class PcmError(Exception):
    pass


def fnv1a64(text):
    h = 0xCBF29CE484222325
    for c in text.encode():
        h = ((h ^ c) * 0x100000001B3) & MASK64
    return h


class Prng:
    """splitmix64, as kiln-soundcook's prng."""

    def __init__(self, seed):
        self.s = seed & MASK64

    def next(self):
        self.s = (self.s + 0x9E3779B97F4A7C15) & MASK64
        z = self.s
        z = ((z ^ (z >> 30)) * 0xBF58476D1CE4E5B9) & MASK64
        z = ((z ^ (z >> 27)) * 0x94D049BB133111EB) & MASK64
        return z ^ (z >> 31)

    def unit(self):
        return (self.next() >> 11) * (1.0 / 9007199254740992.0)


_SUBFORMAT_TAIL = bytes.fromhex("000000001000800000aa00389b71")


def read_wav(path):
    """WAV (PCM 8/16/24/32-bit, IEEE float 32/64, WAVE_FORMAT_EXTENSIBLE) -> dict with interleaved doubles."""
    b = Path(path).read_bytes()
    if len(b) < 12 or b[:4] not in (b"RIFF", b"RF64") or b[8:12] != b"WAVE":
        raise PcmError(f"{path}: not a WAV file")
    pos, fmt, data = 12, None, None
    while pos + 8 <= len(b):
        cid, size = b[pos:pos + 4], struct.unpack_from("<I", b, pos + 4)[0]
        body = b[pos + 8:pos + 8 + size]
        if cid == b"fmt ":
            tag, ch, rate, _, align, bits = struct.unpack_from("<HHIIHH", body, 0)
            if tag == 0xFFFE and len(body) >= 40:
                if body[26:40] != _SUBFORMAT_TAIL:
                    raise PcmError(f"{path}: unknown WAVE_FORMAT_EXTENSIBLE subformat")
                tag = struct.unpack_from("<H", body, 24)[0]
            fmt = (tag, ch, rate, align, bits)
        elif cid == b"data":
            data = body
        pos += 8 + size + (size & 1)
    if fmt is None or data is None:
        raise PcmError(f"{path}: no fmt or data chunk")
    tag, ch, rate, align, bits = fmt
    if not 1 <= ch <= 8:
        raise PcmError(f"{path}: {ch} channels")
    frames = len(data) // align if align else 0
    if frames == 0:
        raise PcmError(f"{path}: no audio frames")
    n = frames * ch
    if tag == 1 and bits in (8, 16, 24, 32):
        if bits == 8:
            vals = [((x - 128) << 24) / 2147483648.0 for x in data[:n]]
        elif bits == 16:
            vals = [(x << 16) / 2147483648.0 for x in struct.unpack_from(f"<{n}h", data)]
        elif bits == 24:
            vals = [(int.from_bytes(data[3 * i:3 * i + 3], "little", signed=True) << 8) / 2147483648.0 for i in range(n)]
        else:
            vals = [x / 2147483648.0 for x in struct.unpack_from(f"<{n}i", data)]
        kind = "wav-pcm"
    elif tag == 3 and bits == 32:
        vals = list(struct.unpack_from(f"<{n}f", data))
        kind = "wav-float"
    elif tag == 3 and bits == 64:
        # through float32, as dr_wav's f32 reader
        vals = [struct.unpack("<f", struct.pack("<f", x))[0] for x in struct.unpack_from(f"<{n}d", data)]
        kind = "wav-float"
    else:
        raise PcmError(f"{path}: WAV format tag {tag}, {bits}-bit: needs kiln-soundcook")
    return {"rate": rate, "channels": ch, "frames": frames, "bits": bits if tag == 1 else 0,
            "exact16": tag == 1 and bits == 16, "format": kind, "data": vals}


def _measure(x, frames, ch, gain):
    block, floor_ms = 2400, math.pow(10.0, -50.0 / 10.0)
    pk, act_sum, act_n = 0.0, 0.0, 0
    for b0 in range(0, frames, block):
        b1 = min(b0 + block, frames)
        s = 0.0
        for i in range(b0 * ch, b1 * ch):
            v = x[i] * gain
            av = abs(v)
            if av > pk:
                pk = av
            s += v * v
        n = (b1 - b0) * ch
        if s / n > floor_ms:
            act_sum += s
            act_n += n
    return pk, (math.sqrt(act_sum / act_n) if act_n else 0.0)


def _dbfs(v):
    return 20.0 * math.log10(v) if v > 0 else float("-inf")


def cook(path, channels="keep", gain=None, normalize=None, start=0.0, end=0.0, seed=0):
    """Source file -> (interleaved int16 list, stats like kiln-soundcook cook's JSON). 48 kHz WAV only."""
    a = read_wav(path)
    if a["rate"] != RATE:
        raise PcmError(f"{path}: {a['rate']} Hz: resampling to 48000 Hz needs kiln-soundcook")
    src = {"format": a["format"], "rate": a["rate"], "channels": a["channels"], "frames": a["frames"], "bits": a["bits"]}
    x, ch, frames = a["data"], a["channels"], a["frames"]
    if start > 0 or end > 0:
        s0 = math.floor(start * a["rate"] + 0.5)
        s1 = min(math.floor(end * a["rate"] + 0.5), frames) if end > 0 else frames
        if s0 >= s1:
            raise PcmError("start/end leave no audio")
        x = x[s0 * ch:s1 * ch]
        frames = s1 - s0
    mixed = False
    target = {"mono": 1, "stereo": 2, "keep": ch}.get(channels)
    if target is None:
        raise PcmError("channels: mono, stereo or keep")
    if target == 1 and ch > 1:
        out = []
        for f in range(frames):
            s = 0.0
            for c in range(ch):
                s += x[f * ch + c]
            out.append(s / ch)
        x, ch, mixed = out, 1, True
    elif target == 2 and ch == 1:
        x = [v for v in x for _ in (0, 1)]
        ch = 2
    elif target == 2 and ch > 2:
        raise PcmError("stereo from more than 2 channels is not supported: use mono or keep")
    if ch not in GAME_CHANNELS:
        raise PcmError("the game plays 1, 2, 4, 6 or 8 channels")
    if gain is not None and normalize is not None:
        raise PcmError("gain and normalize exclude each other")
    g, limited = 1.0, False
    if gain is not None and gain != 0:
        g = math.pow(10.0, gain / 20.0)
    if normalize is not None:
        peak, rms = _measure(x, frames, ch, 1.0)
        if rms <= 0:
            raise PcmError("normalize: the sound is silent (no 50 ms block above -50 dBFS)")
        g = math.pow(10.0, (normalize - _dbfs(rms)) / 20.0)
        ceiling = math.pow(10.0, -1.0 / 20.0)
        if peak * g > ceiling:
            g, limited = ceiling / peak, True
    peak, rms = _measure(x, frames, ch, g)
    exact = a["exact16"] and not mixed and g == 1.0
    pr = Prng(seed)
    pcm, clipped = [], 0
    for v in x:
        if exact:
            q = int(v * 32768.0)
        else:
            u1 = pr.unit()
            u2 = pr.unit()
            q = math.floor(v * g * 32768.0 + (u1 - u2) + 0.5)
        if q > 32767:
            q, clipped = 32767, clipped + 1
        elif q < -32768:
            q, clipped = -32768, clipped + 1
        pcm.append(q)
    stats = {"ok": True, "source": src, "rate": RATE, "channels": ch, "frames": frames, "resampled": False,
             "mixed": mixed, "exact": exact, "gain_db": _dbfs(g), "normalize_limited": limited,
             "peak_dbfs": _dbfs(peak), "rms_active_dbfs": _dbfs(rms), "clipped": clipped}
    return pcm, stats


def split(pcm, channels):
    return [pcm[c::channels] for c in range(channels)]


def to_bytes(pcm):
    return struct.pack(f"<{len(pcm)}h", *pcm)


def from_bytes(b):
    return list(struct.unpack(f"<{len(b) // 2}h", b))


def samples(pcm):
    """The same samples (bytes or a list) in two bytes each: a list of ints takes about 36 a sample, and a minute of
    stereo music has 5.8 million."""
    if not isinstance(pcm, (bytes, bytearray)):
        return array.array("h", pcm)
    a = array.array("h")
    a.frombytes(pcm)
    if sys.byteorder == "big":
        a.byteswap()
    return a


def _trim_frames(frames, rate, start, end):
    if frames is None or rate <= 0:
        return None
    if start > 0 or end > 0:
        s0 = math.floor(start * rate + 0.5)
        s1 = min(math.floor(end * rate + 0.5), frames) if end > 0 else frames
        if s0 >= s1:
            raise PcmError("start/end leave no audio")
        frames = s1 - s0
    return int(round(frames * RATE / rate))


def _probe_wav(path, start, end):
    with open(path, "rb") as f:
        head = f.read(12)
        if len(head) < 12 or head[:4] not in (b"RIFF", b"RF64") or head[8:12] != b"WAVE":
            return None
        rate = ch = align = None
        data_size = None
        rf64_data = None
        while True:
            chdr = f.read(8)
            if len(chdr) < 8:
                break
            cid, size = chdr[:4], struct.unpack_from("<I", chdr, 4)[0]
            if cid == b"ds64" and size >= 24:
                body = f.read(24)
                f.seek(size - 24, 1)
                if len(body) >= 24:
                    rf64_data = struct.unpack_from("<Q", body, 8)[0]
                if size & 1:
                    f.seek(1, 1)
            elif cid == b"fmt " and size >= 16:
                body = f.read(16)
                f.seek(size - 16, 1)
                if len(body) >= 16:
                    _, ch, rate, _, align, _ = struct.unpack_from("<HHIIHH", body, 0)
                if size & 1:
                    f.seek(1, 1)
            elif cid == b"data":
                data_size = rf64_data if (head[:4] == b"RF64" and size == 0xFFFFFFFF and rf64_data is not None) else size
                break
            else:
                f.seek(size + (size & 1), 1)
        if not rate or not ch or not align or data_size is None:
            return None
        frames = data_size // align
        if frames <= 0:
            return None
        return _trim_frames(frames, rate, start, end), ch, {"format": "wav", "rate": rate, "channels": ch, "frames": frames}


def _probe_flac(path, start, end):
    with open(path, "rb") as f:
        hdr = f.read(42)
    if len(hdr) < 42 or hdr[:4] != b"fLaC" or (hdr[4] & 0x7F) != 0:
        return None
    # STREAMINFO: bytes 8..42 (34 bytes); offset +10 has 20-bit sample rate, 3-bit channels-1, 5-bit bps-1, 36-bit total samples
    val = int.from_bytes(hdr[18:26], "big")
    rate = (val >> 44) & 0xFFFFF
    ch = ((val >> 41) & 0x7) + 1
    frames = val & 0xFFFFFFFFF
    if rate <= 0 or frames <= 0:
        return None
    return _trim_frames(frames, rate, start, end), ch, {"format": "flac", "rate": rate, "channels": ch, "frames": frames}


def _probe_ogg(path, start, end):
    p = Path(path)
    size = p.stat().st_size
    with open(p, "rb") as f:
        head = f.read(min(size, 4096))
        if len(head) < 28 or head[:4] != b"OggS":
            return None
        nsegs = head[26]
        body_off = 27 + nsegs
        if len(head) < body_off + 16:
            return None
        payload = head[body_off:]
        rate = ch = None
        pre_skip = 0
        fmt = "ogg"
        if payload[:7] == b"\x01vorbis" and len(payload) >= 16:
            ch = payload[11]
            rate = struct.unpack_from("<I", payload, 12)[0]
            fmt = "ogg-vorbis"
        elif payload[:8] == b"\x4f\x70\x75\x73Head" and len(payload) >= 16:
            # RFC 7845 Ogg audio header (48 kHz granule clock)
            ch = payload[9]
            pre_skip = struct.unpack_from("<H", payload, 10)[0]
            rate = 48000
            fmt = "ogg-48k"
        else:
            return None
        tail_off = max(0, size - 65536)
        f.seek(tail_off)
        tail = f.read(size - tail_off)
    granule = None
    pos = tail.rfind(b"OggS")
    while pos >= 0:
        if pos + 14 <= len(tail) and tail[pos + 4] == 0:
            g = struct.unpack_from("<q", tail, pos + 6)[0]
            if g >= 0:
                granule = g
                break
        pos = tail.rfind(b"OggS", 0, pos)
    if granule is None or rate <= 0:
        return None
    frames = max(0, granule - pre_skip)
    if frames <= 0:
        return None
    return _trim_frames(frames, rate, start, end), ch, {"format": fmt, "rate": rate, "channels": ch, "frames": frames}


def probe_duration_frames(path, start=0.0, end=0.0):
    """Best-effort pure-Python duration probe (48 kHz frames, channels, source dict) for dedicated servers without
    kiln-soundcook. Reads headers only; returns (None, None, source) when format duration cannot be determined."""
    p = Path(path)
    for fn in (_probe_wav, _probe_flac, _probe_ogg):
        try:
            got = fn(p, start, end)
            if got is not None:
                return got
        except PcmError:
            raise
        except OSError:
            break
        except (ValueError, struct.error):
            continue
    return None, None, {"format": p.suffix.lstrip(".").lower() or "audio"}
