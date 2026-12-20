# SPDX-License-Identifier: MIT
"""Offline acceptance/rejection fixtures. These logs are never evidence of travel in a game."""
import os
from pathlib import Path
import sys
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parent))
import lab_driver as driver

JOB, SCENARIO = "a" * 32, "b" * 32


def fixture(phase, start):
    tags = driver.CHECKS[phase]
    saved = f" worker=7 job={JOB}"
    payment = f" job={JOB} owner={driver.MOD} ticket=31 step=42"
    detail = {"actors": " first=7 second=9", "pending-saved": saved, "restored": saved,
              "workers-complete": " effects=4",
              "rollback": f" job={'c' * 32} owner={driver.MOD} before=5 paid=4 refunded=5",
              "debit": payment + " before=5 after=4", "receipt": payment + " before=3 after=3"}
    for task, tag in enumerate(("walk", "follow", "return", "walk-back"), 1):
        detail[tag] = f" npc=7 task={task} before=(0,1,2) after=(8,1,2) target=(9,1,2) counters=0,0"
    return [f"RUN{phase} BEGIN scenario={SCENARIO} boot={start} pid=8",
            *(f"PASS {tag}{detail.get(tag, '')}" for tag in tags),
            f"RUN{phase} DONE pass={len(tags)} fail=0 job={JOB} worker=7"]


class DriverTests(unittest.TestCase):
    def test_checkpoint_and_restart(self):
        for append in (True, False):
            with self.subTest(append=append), tempfile.TemporaryDirectory() as temp:
                root = Path(temp)
                lab, out = root / "server", root / "evidence"
                log = lab / "kiln/logs/kiln.log"
                log.parent.mkdir(parents=True)
                out.mkdir()

                def stamp(name, seconds, text=""):
                    (out / name).write_text(text)
                    os.utime(out / name, (seconds, seconds))

                def transcript(n):
                    return "".join(f"[Info] {driver.MOD}: {row}\r\n"
                                   for row in fixture(n, driver.TICKS_AT_EPOCH + n * 20000000))

                stamp("boot1.request", 1)
                log.write_text(transcript(1))
                self.assertEqual(0, driver.run(lab, out, 1, 0))
                self.assertIn("CHECKPOINT", (out / "summary.txt").read_text())
                stamp("stop1.txt", 3, "1")
                stamp("boot2.request", 3.5)
                log.write_text((transcript(1) if append else "") + transcript(2))
                self.assertEqual(1, driver.run(lab, out, 2, 0))
                stamp("stop1.txt", 3, "0")
                self.assertEqual(1, driver.run(root, out, 2, 0))
                self.assertEqual(0, driver.run(lab, out, 2, 0))
                self.assertIn("PASS both boots", (out / "summary.txt").read_text())
                log.write_text(transcript(1))
                self.assertEqual(1, driver.run(lab, out, 2, 0))

    def test_incomplete_or_bad_first_boot(self):
        rows = fixture(1, 5)
        bad = [[], rows[:-1], rows + rows, rows + ["FAIL late"], rows[1:]]
        for a, b in (("PASS floor", "PASS walk"), ("PASS unsupported", "PASS floor"), ("npc=7", "npc=8"), ("task=2", "task=1"),
                     ("second=9", "second=7"), ("fail=0", "fail=1"), ("pass=", "pass=9"),
                     ("effects=4", "effects=3"), ("counters=0,0", "counters=0,1"), ("target=", "missing="),
                     ("(0,1,2)", "(8,1,2)"), ("(8,1,2)", "(8,3.01,2)"), ("(8,1,2)", "(4.99,1,2)"),
                     ("(8,1,2)", "(nan,1,2)"), ("counters=0,0", "counters=256,256"),
                     ("c" * 32, JOB), ("refunded=5", "refunded=6"), ("after=4", "after=5"),
                     (f"owner={driver.MOD}", "owner=kiln"), ("ticket=31", "ticket=0"),
                     ("PASS teleport-landed", "FAIL teleport-landed"), ("boot=5", "boot=1")):
            bad.append([r.replace(a, b) for r in rows])
        for sample in bad:
            with self.assertRaises(ValueError):
                driver.validate(sample, 1, 1)

    def test_same_process_or_different_save(self):
        first = driver.validate(fixture(1, 5), 1, 1)
        for a, b in (("boot=8", "boot=5"), ("worker=7", "worker=10"), (SCENARIO, JOB),
                     ("after=3", "after=2"), ("ticket=31", "ticket=32"), ("step=42", "step=43"),
                     (f"owner={driver.MOD}", "owner=kiln"), ("PASS receipt", "PASS debit"),
                     (JOB, SCENARIO), ("PASS replay-once", "PASS replay")):
            with self.assertRaises(ValueError):
                driver.validate([r.replace(a, b) for r in fixture(2, 8)], 2, 1, first)


if __name__ == "__main__":
    unittest.main()
