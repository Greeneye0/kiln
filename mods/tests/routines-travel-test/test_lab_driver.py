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
WORLD = "d" * 32


def fixture(phase, start):
    tags = driver.CHECKS[phase]
    saved = f" worker=7 job={JOB}"
    payment = f" job={JOB} owner={driver.MOD} ticket=31 step=42"
    detail = {"actors": " first=7 second=9", "pending-saved": saved + f" world={WORLD} generation=23",
              "restored": saved + f" world={WORLD} generation=24 match=Exact",
              "replay": saved + " invocation=0", "replay-once": " replays=1 new=0 mutations=1",
              "teleport-landed": " npc=7 task=4 counters=255,0", "teleport-refused": " task=4",
              "teleport-retry": " task=5", "simultaneous": " first=7 spot=0 second=9 spot=1",
              "effects-once": " first=2 second=2",
              "workers-complete": " effects=4",
              "rollback": f" job={'c' * 32} owner={driver.MOD} before=5 paid=4 refunded=5",
              "debit": payment + " before=5 after=4", "receipt": payment + " before=3 after=3"}
    for task, tag in ((1, "walk"), (3, "return"), (6, "walk-back")):
        detail[tag] = f" npc=7 task={task} before=(0,1,2) after=(8,1,2) target=(9,1,2) counters=0,0"
    detail["follow"] = " npc=7 task=2 before=(8,1,2) after=(20,1,2) target=(21,1,2) counters=0,0"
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
                os.utime(out / "run1.json", (2.5, 2.5))
                stamp("boot1.log", 3, transcript(1))
                stamp("stop1.log", 3, "[pc:s1] lab server stopped\n")
                stamp("stop1.txt", 3, "1")
                stamp("boot2.request", 3.5)
                log.write_text((transcript(1) if append else "") + transcript(2))
                self.assertEqual(1, driver.run(lab, out, 2, 0))
                stamp("stop1.txt", 2.25, "0")  # clean marker predates checkpoint
                self.assertEqual(1, driver.run(lab, out, 2, 0))
                stamp("stop1.txt", 3, "0")
                stamp("boot1.log", 3, transcript(1) + f"{driver.MOD}: FAIL late\n")
                self.assertEqual(1, driver.run(lab, out, 2, 0))
                stamp("boot1.log", 3, transcript(1))
                for failure in ("not running", "still running after 90 s; kill -9 99\nlab server stopped", "lab other stopped"):
                    stamp("stop1.log", 3, failure)
                    self.assertEqual(1, driver.run(lab, out, 2, 0))
                stamp("stop1.log", 3, "[pc:s1] lab server stopped\n")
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
                     ("first=2 second=2", "first=1 second=3"), ("spot=0", "spot=1"), ("task=5", "task=4"),
                     ("task=5", "task=8"), ("counters=255,0", "counters=0,0"), ("generation=23", "generation=0"),
                     ("teleport-refused task=4", "teleport-refused task=3"),
                     ("(0,1,2)", "(8,1,2)"), ("(8,1,2)", "(8,3.01,2)"), ("(8,1,2)", "(4.99,1,2)"),
                     ("(8,1,2)", "(nan,1,2)"), ("counters=0,0", "counters=256,256"),
                     ("c" * 32, JOB), ("refunded=5", "refunded=6"), ("after=4", "after=5"),
                     (f"owner={driver.MOD}", "owner=kiln"), ("ticket=31", "ticket=0"),
                     ("PASS teleport-landed", "FAIL teleport-landed"), ("boot=5", "boot=1")):
            bad.append([r.replace(a, b) for r in rows])
        bad.append([r.replace("before=(8,1,2) after=(20,1,2) target=(21,1,2)",
                              "before=(0,1,2) after=(8,1,2) target=(9,1,2)") for r in rows])
        for sample in bad:
            with self.assertRaises(ValueError):
                driver.validate(sample, 1, 1)

    def test_same_process_or_different_save(self):
        first = driver.validate(fixture(1, 5), 1, 1)
        for a, b in (("boot=8", "boot=5"), ("worker=7", "worker=10"), (SCENARIO, JOB),
                     (WORLD, SCENARIO), ("match=Exact", "match=Older"), ("generation=24", "generation=22"),
                     ("invocation=0", "invocation=1"), ("replays=1", "replays=2"), ("mutations=1", "mutations=2"),
                     ("after=3", "after=2"), ("ticket=31", "ticket=32"), ("step=42", "step=43"),
                     (f"owner={driver.MOD}", "owner=kiln"), ("PASS receipt", "PASS debit"),
                     (JOB, SCENARIO), ("PASS replay-once", "PASS replay")):
            with self.assertRaises(ValueError):
                driver.validate([r.replace(a, b) for r in fixture(2, 8)], 2, 1, first)
        driver.validate([r.replace("match=Exact", "match=Staged") for r in fixture(2, 8)], 2, 1, first)


if __name__ == "__main__":
    unittest.main()
