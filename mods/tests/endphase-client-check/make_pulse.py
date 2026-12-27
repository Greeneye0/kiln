# SPDX-License-Identifier: MIT
"""Add one positional test pulse to the deployed test mod. Read reflection data from a client copy."""
import argparse
import sys
import uuid
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "audio-test" / "fixtures"))
import make_tones as tones  # noqa: E402


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--exe", required=True, type=Path)
    parser.add_argument("--out", required=True, type=Path)
    args = parser.parse_args()
    if not (args.out / "EndphaseClientCheck.dll").is_file() or (args.out / "assets").exists():
        parser.error("use a clean deployment of endphase-client-check")
    tones.NAMESPACE = uuid.UUID("293d118e-547b-4af3-8948-8ac1c0746803")
    cook = tones.Cook(args.exe, args.out)
    cook.index["mod"] = "endphase-client-check"
    pulse = cook.sound("loop_pulse", [tones.tone([330], 1.0, pulse_hz=2.0)])
    cook.cue("loop_pulse", [pulse], loop=True, positional=(2, 40))
    cook.finish()


if __name__ == "__main__":
    main()
