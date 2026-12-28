#!/usr/bin/env bash
# kiln carries the cook tools: with no checkout it unpacks its own copy and cooks a made-up game (tools/modelcook/tests/fakegame.py:
# nothing of the real one) with this machine's python3. soundcook's helper is in the copy, runs, and needs no newer glibc than the rest.
set -euo pipefail
kiln=$PIPE_IN/release/sdk/kiln d=$TMPDIR/cook
mkdir -p "$d/data" "$d/out" "$d/glibc"
PYTHONDONTWRITEBYTECODE=1 python3 tools/modelcook/tests/fakegame.py "$d/client" --side client --mod "$d/mod" --kiln-out "$d/out"
# KILN_OUT: the made-up game's exe is no PE file; its type table is the cache fakegame.py wrote there
export KILN_DATA_DIR=$d/data KILN_OUT=$d/out
"$kiln" cook "$d/mod" --game "$d/client"
[[ -d $d/mod/assets/cooked ]] || { echo "no assets/cooked after the cook"; exit 1; }
copy=$(find "$d/data/cooktools" -mindepth 1 -maxdepth 1 -type d | head -1)
[[ -f $copy/tools/modelcook/modelcook.py && -f $copy/.complete ]] || { echo "the tools were not unpacked under $d/data/cooktools"; exit 1; }
[[ ! -e $copy/tools/modelcook/tests ]] || { echo "the shipped tools hold tests"; exit 1; }
helper=$copy/bin/kiln-soundcook
[[ -x $helper ]] || { echo "soundcook's helper is not in the shipped copy"; exit 1; }
python3 -I tools/release/lib/release.py glibc "$copy/bin" --max 2.35 --tmp "$d/glibc"
# the helper works: it says its version, and cooks a made-up 44.1 kHz stereo WAV, which only it can (the tools'
# own Python path takes 48 kHz only): decoded, resampled to 48 kHz, encoded
"$helper" version
python3 -I -c 'import math, struct, sys, wave
w = wave.open(sys.argv[1], "wb"); w.setnchannels(2); w.setsampwidth(2); w.setframerate(44100)
w.writeframes(b"".join(struct.pack("<hh", int(12000 * math.sin(i / 20)), int(12000 * math.sin(i / 31))) for i in range(8820))); w.close()' "$d/tone.wav"
"$helper" cook "$d/tone.wav" --pcm "$d/tone.pcm" --qoa "$d/tone.qoa"
[[ -s $d/tone.pcm && -s $d/tone.qoa ]] || { echo "the helper cooked nothing"; exit 1; }
"$kiln" cook "$d/mod" --game "$d/client" --check
# The Python-only checks have no built kiln. Exercise the staged model maker against the same sources.
KILN_TEST_MODELS="$kiln" python3.14 -B tools/modelcook/tests/test_compiled_looks.py
