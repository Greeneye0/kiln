# SPDX-License-Identifier: MIT
"""Checks every cooked sound file passes (docs/kiln/modding/sounds.md "Validation"), with tools/kfc's decoder."""
import hashlib
import math
import os
import struct
import subprocess
import sys
import threading

from kfc import sound as S
from kfc.adding import sum  # match Python 3.14 float rounding across 3.10+

from . import pcm as P
from . import res as R
from .native import _is_play, _win_creationflags

MIN_SNR_DB = 30.0       # QOA's normal range on tonal material; below this a warning (noise-like sources score lower)
FAIL_SNR_DB = 6.0       # below this fidelity is very poor (warns, does not fail)
MAX_CLIPPED = 0.001     # 0.1 % of samples: above this warns of heavy distortion (does not fail)


TIMEOUT = 30
BATCH_BYTES = 16 << 20
MAX_INPUT = 64 << 20
MAX_SOUNDS = 4096


def _check_batch(exe, jobs):
    """One synchronous worker in place of Python. Bound the reply and the wait, including blocked pipe writes."""
    size = 4 + sum(32 + 16 * j["stats"]["channels"] for j in jobs) + 32
    env = os.environ.copy()
    if os.name != "nt":
        env["KILN_COOK_LOW"] = "0" if _is_play() else "1"
    proc = subprocess.Popen([exe, "--cook-sounds"], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                            stderr=subprocess.DEVNULL, creationflags=_win_creationflags(), env=env)
    reply = []

    def exchange():
        try:
            # Kiln reads to EOF before answering. Don't retain a second copy of all the PCM in Python.
            with proc.stdout as src:
                with proc.stdin as dst:
                    dst.write(struct.pack("<4sI", b"KSC1", len(jobs)))
                    for j in jobs:
                        dst.write(struct.pack("<II", j["stats"]["frames"], j["stats"]["channels"]))
                        dst.write(j["qoa"])
                        pcm = j["pcm"]
                        if sys.byteorder == "big" and not isinstance(pcm, bytes):
                            pcm = pcm[:]
                            pcm.byteswap()
                        dst.write(pcm)
                reply.append(src.read(size + 1))
        except OSError:
            pass

    io = threading.Thread(target=exchange, daemon=True)
    try:
        io.start()
        if proc.wait(timeout=TIMEOUT):
            raise ValueError
    finally:
        if proc.poll() is None:
            proc.kill()
            proc.wait(timeout=2)
        if io.is_alive():
            io.join(2)
    if not reply or len(reply[0]) != size:
        raise ValueError
    data = reply[0]
    if data[:4] != b"KSR1" or hashlib.sha256(data[:-32]).digest() != data[-32:]:
        raise ValueError
    offset = 4
    for j in jobs:
        end = offset + 32 + 16 * j["stats"]["channels"]
        j["checked"] = list(struct.iter_unpack("<QQ", data[offset + 32:end])), data[offset:offset + 32]
        offset = end


def _fallback(reason):
    try:
        print(f"soundcook: compiled check {reason}, using Python for sound checks", file=sys.stderr, flush=True)
    except (OSError, ValueError):
        pass


def checked_sounds(jobs, workers=MAX_SOUNDS):
    """Yield in recipe order. Retain one batch, or one large sound, only while the helper works."""
    exe = os.environ.get("KILN_COOK_SOUNDS")
    if not exe or not os.path.isabs(exe) or not os.path.isfile(exe):
        if exe or os.environ.get("KILN_COOK_VERSION"):
            _fallback("unavailable")
        yield from jobs
        return
    batch, size = [], 0

    def flush():
        nonlocal exe, size
        try:
            _check_batch(exe, batch)
        except (OSError, ValueError, subprocess.SubprocessError, RuntimeError):
            _fallback("did not start or return a valid answer")
            exe = None  # this cook continues in Python, including later batches
        yield from batch
        batch.clear()
        size = 0

    for index, j in enumerate(jobs, 1):
        if not exe:
            yield j
            continue
        n, ch = j["stats"]["frames"], j["stats"]["channels"]
        pcm_size = len(j["pcm"]) * (1 if isinstance(j["pcm"], bytes) else 2)
        length = len(j["qoa"]) + pcm_size
        valid = (ch in R.CHANNEL_CONFIG and n > 0 and length <= MAX_INPUT
                 and pcm_size == 2 * n * ch and len(j["qoa"]) == S.qoa_size(n, ch))
        if batch and (not valid or size + length > BATCH_BYTES):
            yield from flush()
        if not exe or not valid:
            yield j
            continue
        batch.append(j)
        size += length
        if size >= BATCH_BYTES or len(batch) == MAX_SOUNDS or index % workers == 0:
            yield from flush()
    if batch:
        yield from flush()


def _snr(num, den):
    if num == 0:
        return None
    return float("inf") if den == 0 else 10 * math.log10(num / den)


def sound(t, data, blob, pcm16, frames, channels, stats, native=None, checked=None, original=None):
    """data = SoundResource bytes, blob = streamed bytes or None, pcm16 = the interleaved int16 the encoder got."""
    checks, warnings, info = {}, [], {}
    v = R.decode(t, R.SOUND, data)
    checks["reencodes_byte_exact"] = R.encode(t, R.SOUND, v) == data
    checks["rate_48000"] = v["framesPerSecond"] == R.RATE
    checks["format_framelessqoa"] = v["format"] == "FramelessQOA"
    checks["frames"] = v["frameCount"] == frames
    checks["channels"] = S.CHANNELS.get(v["channelConfiguration"]) == channels
    checks["duration"] = v["duration"]["value"] == R.duration_ns(frames)
    inline_bytes = bytes.fromhex(v["data"]["bytes"]) if isinstance(v["data"], dict) and v["data"].get("bytes") else b""
    inline = bool(inline_bytes)
    checks["inline_iff_1s"] = inline == (frames <= R.INLINE_MAX_FRAMES)
    qoa = inline_bytes if inline else (blob or b"")
    checks["qoa_size"] = len(qoa) == S.qoa_size(frames, channels)
    if inline:
        checks["no_stream_reference"] = v["streamedData"]["hash"]["size"] == 0
    else:
        checks["content_hash"] = v["streamedData"]["hash"] == R.content_hash(qoa)
        checks["stream_category"] = v["streamedData"]["category"]["value"] == R.STREAM_CATEGORY
    clipped = stats.get("clipped", 0)
    if checks["qoa_size"]:
        # The check is of the bytes read back from the resource, even if packaging changed them.
        if qoa != original:
            checked = None
        if native is not None and frames * channels > 120 * R.RATE:
            raw = native.decode(qoa, frames, channels)
            info["decoder"] = "kiln-soundcook"
            # The report names the original decoder. Reuse the independent sums only on exact agreement.
            if not checked or hashlib.sha256(raw).digest() != checked[1]:
                checked = None
                per = P.split(P.samples(raw), channels)
        else:
            info["decoder"] = "tools/kfc"
            if not checked:
                per = S.decode_qoa(qoa, frames, channels)
        if checked:
            sums = checked[0]
        else:
            pcm = P.samples(pcm16) if isinstance(pcm16, bytes) else pcm16
            sums = []
            for c, decoded in enumerate(per):
                ref = pcm[c::channels]
                signal = sum(x * x for x in ref)
                error = sum((x - y) * (x - y) for x, y in zip(ref, decoded)) if signal else 0
                sums.append((signal, error))
        snrs = [_snr(num, den) for num, den in sums]
        snrs = [s for s in snrs if s is not None]
        snr = min(snrs) if snrs else None
        info["snr_db"] = None if snr is None else (round(snr, 2) if math.isfinite(snr) else "inf")
        if snr is None:
            warnings.append("the sound is digital silence")
        elif snr < FAIL_SNR_DB:
            warnings.append(f"QOA SNR {snr:.1f} dB < {FAIL_SNR_DB:.0f} dB (very low fidelity; listen to it: "
                            "soundcook.py wav)")
        elif snr < MIN_SNR_DB:
            warnings.append(f"QOA SNR {snr:.1f} dB < {MIN_SNR_DB:.0f} dB (normal for noise-like sources; listen to it: "
                            "soundcook.py wav)")
    if stats.get("normalize_limited"):
        warnings.append("normalize was limited by the peak (-1 dBFS ceiling): the sound is quieter than the target")
    total_samples = max(1, frames * channels)
    if clipped > MAX_CLIPPED * total_samples:
        pct = 100.0 * clipped / total_samples
        warnings.append(f"{clipped} samples clipped ({pct:.2f}% > 0.1%; lower the gain)")
    elif clipped:
        warnings.append(f"{clipped} samples clipped (lower the gain)")
    return checks, warnings, info, v


def cue(t, data, known_sounds):
    """known_sounds: {guid: True (exists) | None (cannot check: no game)}."""
    checks, warnings = {}, []
    v = R.decode(t, R.CUE, data)
    checks["reencodes_byte_exact"] = R.encode(t, R.CUE, v) == data
    checks["has_takes"] = len(v["entries"]) > 0
    missing = [e["value"]["sound"] for e in v["entries"] if known_sounds.get(e["value"]["sound"]) is False]
    unknown = [e["value"]["sound"] for e in v["entries"] if e["value"]["sound"] not in known_sounds]
    checks["takes_exist"] = not missing and not unknown
    if any(known_sounds.get(e["value"]["sound"]) is None and e["value"]["sound"] in known_sounds for e in v["entries"]):
        warnings.append("vanilla takes not checked (no installed client)")
    checks["distances"] = 0 <= v["minDistance"] <= v["maxDistance"]
    for k in ("volume", "pitchRandomness", "volumeRandomness"):
        if v[k] < 0 or v[k] > 1:
            warnings.append(f"{k} {v[k]:g} is outside 0..1 (values in 0..1 are known to work)")
    if v["avoidRepeatingLastX"] >= max(1, len(v["entries"])) and len(v["entries"]) > 1:
        warnings.append(f"avoidRepeatingLastX {v['avoidRepeatingLastX']} >= takes {len(v['entries'])}")
    return checks, warnings, v


def voiceover(t, data, cue_guids):
    checks = {}
    v = R.decode(t, R.VO, data)
    checks["reencodes_byte_exact"] = R.encode(t, R.VO, v) == data
    checks["slots_name_cues"] = all(g == R.NULL_GUID or g in cue_guids for g in v["languages"])
    checks["durations_u16"] = all(0 <= d < 65536 for d in v["durations"])
    return checks, v
