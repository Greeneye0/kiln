# SPDX-License-Identifier: MIT
"""The shared store: what one machine built is taken on another, and a fault in it costs time and nothing else."""
import concurrent.futures
import json
import os
import threading
import time
import unittest

from tests.made_up_door import SeveralMachines


class WithCache(SeveralMachines):
    def cached(self, version, settings='shared_caches = ["cc"]'):
        """prog is built with a cache: a file for each version of the source, and one that changes all the time."""
        self.write("run/prog.sh", f'''
            #!/bin/bash -e
            c="$PIPE_CACHE/cc"; mkdir -p "$PIPE_OUT/bin" "$c/a" "$c/tmp"
            for v in $(seq {version}); do
              if [ -e "$c/a/$v" ]; then echo "had $v"; else echo "made $v"; head -c 1500000 /dev/urandom >"$c/a/$v"; fi
            done
            date +%N >"$c/stats"; echo half >"$c/tmp/x"; head -c 1500000 /dev/urandom >"$PIPE_CACHE/own/x"
            g++ -I"$PIPE_DEP/header" -Isrc src/main.cpp -o "$PIPE_OUT/bin/prog"
            ''')
        with open(f"{self.repo}/pipeline/steps.toml", encoding="utf-8") as f:
            text = f.read()
        if "cache" not in text:
            text = text.replace('out = ["bin/*"]', 'out = ["bin/*"]\ncache = ["cc", "own"]').replace("[settings]", f"[settings]\n{settings}")
            self.write("pipeline/steps.toml", text)
        self.commit()

    def log(self, machine, step="prog"):
        r = self.made(machine)[step]
        with open(f"{self.home}/{machine}/store/blob/{r['log'][7:9]}/{r['log'][7:]}", encoding="utf-8") as f:
            return f.read().split("\n")[:-1]


class SharedStore(WithCache):
    def test_a_new_machine_builds_nothing(self):
        self.home_run()
        self.assertEqual({"header", "prog"}, {n.split("/")[1] for n in self.bucket.objects if n.startswith("rec/")})
        self.assertEqual([], [n for n in self.bucket.objects if n.startswith("incoming/")], "nothing is left behind")
        self.door.cut("")
        self.home_run(machine="two")
        took = {e["step"]: e["from"]["machine"] for e in self.lines("two") if e["ev"] == "take"}
        self.assertEqual({"header": "one", "prog": "one"}, took)
        self.assertEqual({"says": "two", "unit": "two"}, self.where("two"), "a check that says nothing of itself always runs")

    def test_a_flipped_byte_is_a_miss(self):
        self.home_run()
        prog = self.made()["prog"]["outputs"][0]["sha256"]
        good = self.bucket.objects[f"blob/{prog}"]
        self.bucket.objects[f"blob/{prog}"] = good[:100] + bytes([good[100] ^ 1]) + good[101:]
        self.door.cut("")
        self.home_run(machine="two")
        self.assertEqual("two", self.where("two").get("prog"), "it was built again")
        self.assertIn(f"ALARM: the blob {prog}", self.said("two"))
        self.assertEqual([prog], self.door.damaged, "the door knows")
        self.assertEqual(good, self.bucket.objects[f"blob/{prog}"], "and has the good one again")

    def test_a_record_that_is_not_whole_is_a_miss(self):
        self.home_run()
        name = next(n for n in self.bucket.objects if n.startswith("rec/prog/"))
        r = json.loads(self.bucket.objects[name])
        r["outputs"][0]["sha256"] = "0" * 64
        self.bucket.objects[name] = json.dumps(r).encode()
        self.door.cut("")
        self.home_run(machine="two")
        self.assertEqual("two", self.where("two").get("prog"))

    def test_without_the_door_everything_is_built_here(self):
        self.home_run(connect=False, PIPE_DOOR_FIRST_S="0.5")
        self.assertEqual({"header", "prog", "says", "unit"}, set(self.where()))
        self.assertEqual({}, self.bucket.objects)

    def test_the_door_goes_in_the_middle(self):
        self.write("run/header.sh", '#!/bin/sh -e\nsleep 2\necho "#define VALUE $(cat src/value.txt)" >"$PIPE_OUT/value.h"\n')
        self.commit()
        p = self.home_run(wait=False)
        self.until(lambda: "header" in self.where(), "the first step")
        self.door.cut("")
        self.ended(p, "one")

    def test_a_blob_that_is_bigger_than_it_was_said_to_be(self):
        self.home_run()
        name = next(n for n in self.bucket.objects if n.startswith("rec/prog/"))
        r = json.loads(self.bucket.objects[name])
        r["outputs"][0]["size"] -= 1
        self.bucket.objects[name] = json.dumps(r).encode()
        self.door.cut("")
        self.home_run(machine="two")
        self.assertEqual("two", self.where("two").get("prog"))
        self.assertIn("is bigger than the", self.said("two"))
        self.assertEqual([r["outputs"][0]["sha256"]], self.door.damaged)

    def test_no_room_for_what_is_there(self):
        from unittest import mock

        import shared
        import store
        line = mock.Mock()
        line.ask.side_effect = AssertionError("nothing is asked for")
        said = []
        s = shared.Shared(store.Store(self.store), line, said.append)
        self.addCleanup(s.close)
        self.assertFalse(s.fetch({"0" * 64: store.free_bytes(self.store)}))
        self.assertIn("do not fit on the disk", said[0])

    def test_a_fetch_is_taken_only_with_the_bytes_it_names(self):
        """Its record needs no build image, so nothing but the SHA-256 it names holds it."""
        import hashlib
        self.write("run/get.sh", '#!/bin/sh -e\nprintf right >"$PIPE_OUT/file"\n')
        with open(f"{self.repo}/pipeline/steps.toml", encoding="utf-8") as f:
            text = f.read().replace('steps = ["unit", "says"]', 'steps = ["get"]')
        self.write("pipeline/steps.toml", text + f'''
[step.get]
run = "run/get.sh"
why = "a file"
kind = "fetch"
net = true
sha256 = "{hashlib.sha256(b"right").hexdigest()}"
out = ["file"]
''')
        self.commit()
        self.home_run()
        name = next(n for n in self.bucket.objects if n.startswith("rec/get/"))
        r, wrong = json.loads(self.bucket.objects[name]), hashlib.sha256(b"wrong").hexdigest()
        self.bucket.objects[f"blob/{wrong}"] = b"wrong"
        r["outputs"][0]["sha256"] = wrong
        import formats
        r["digest"] = formats.outputs_digest(r["outputs"])
        self.bucket.objects[name] = json.dumps(r).encode()
        self.door.cut("")
        self.home_run(machine="two")
        self.assertEqual({"get": "two"}, self.where("two"))
        self.assertEqual(hashlib.sha256(b"right").hexdigest(), self.made("two")["get"]["outputs"][0]["sha256"])

    def test_a_pack_brings_only_what_a_pack_may_hold(self):
        import io
        import tarfile

        import packs
        folder, names = f"{self.home}/cache", ("a/1", "../out", "/out", "a/../../out", "tmp/x", ".hidden", ".d/x", "ccache.conf", "stats", "a/stats", "x.lock", "a/n\nl")
        os.makedirs(folder)
        with tarfile.open(f"{self.home}/pack", "w") as t:
            for n in names:
                i = tarfile.TarInfo(n)
                i.size, i.mode = 1, 0o7777
                t.addfile(i, io.BytesIO(b"x"))
            for kind in (tarfile.SYMTYPE, tarfile.LNKTYPE, tarfile.FIFOTYPE):
                i = tarfile.TarInfo(f"l{kind.decode()}")
                i.type, i.linkname = kind, "/etc/passwd"
                t.addfile(i)
        self.assertEqual(["a/1"], packs.Packs._unpack(f"{self.home}/pack", folder))
        self.assertEqual([("a", 0), ("1", 0o755)], [(n, os.stat(os.path.join(b, n)).st_mode & 0o7777 if n == "1" else 0) for b, d, f in os.walk(folder) for n in [*d, *f]])
        self.assertFalse(os.path.exists(f"{self.home}/out"))

    def test_thousands_of_files_hold_up_no_other_transfer(self):
        import shared
        s, go = shared.Shared(None, None), threading.Event()
        self.addCleanup(s.close)
        self.addCleanup(go.set)
        threading.Thread(target=s._each, args=(lambda _: go.wait(30), range(shared.MANY + 1)), daemon=True).start()
        with concurrent.futures.ThreadPoolExecutor(1) as one:
            self.assertEqual([0, 2, 4], one.submit(s._each, lambda x: 2 * x, range(3)).result(10))

    def test_the_bucket_is_away(self):
        self.bucket.shutdown()
        self.bucket.server_close()
        self.home_run()
        self.assertEqual({"header", "prog", "says", "unit"}, set(self.where()))

    def test_a_machine_gets_addresses_for_incoming_only(self):
        self.home_run()
        wrote = {n.split("/")[0] for method, n in self.bucket.asked if method == "PUT"}
        self.assertEqual({"incoming"}, wrote)

    def test_a_door_that_comes_a_moment_later(self):
        self.home_run()
        self.door.cut("")
        p = self.home_run(machine="two", connect=False, wait=False)
        time.sleep(1)
        self.door.connect("", self.box("two"))
        self.ended(p, "two")
        self.assertEqual({"says", "unit"}, set(self.where("two")))

    def test_a_door_that_never_comes(self):
        self.home_run(connect=False, PIPE_DOOR_FIRST_S="0.5")
        self.assertIn("goes on alone", self.said("one"))
        self.home_run("all", "--cold", machine="two", connect=False, want=3, PIPE_DOOR_FIRST_S="0.5")
        self.assertIn("the proof needs the release's results", self.said("two"))
        self.assertNotIn("Traceback", self.said("two"))

    def test_anew_takes_it_from_no_store(self):
        self.home_run()
        self.write("docs/notes.md", "another commit\n")
        self.commit()
        self.home_run("all", "--anew", "prog", connect=False)
        self.assertIn("prog", self.where())
        self.assertNotIn("header", self.where())

    def test_a_new_machine_gets_the_object_cache(self):
        self.cached(2)
        self.home_run()
        self.assertEqual(["made 1", "made 2"], self.log("one"))
        self.door.cut("")
        self.cached(3)
        self.home_run(machine="two")
        self.assertEqual(["had 1", "had 2", "made 3"], self.log("two"))
        self.assertEqual(["cc", "cc"], [p["name"] for p in self.door.packs], "the second pack holds only what is new, and the other cache stays at home")
        self.assertLess(self.door.packs[1]["size"], 2_000_000)
        self.door.cut("")
        self.cached(4)
        self.home_run(machine="one")
        self.assertEqual(["had 1", "had 2", "had 3", "made 4"], self.log("one"))
        folder = next(e.path for e in os.scandir(f"{self.home}/two/store/cache/cc") if e.is_dir())
        self.assertEqual({"1", "2", "3"}, set(os.listdir(f"{folder}/a")))

    def test_a_damaged_pack_costs_only_time(self):
        self.cached(2)
        self.home_run()
        sha = self.door.packs[0]["sha256"]
        self.bucket.objects[f"blob/{sha}"] = b"x" * len(self.bucket.objects[f"blob/{sha}"])
        self.door.cut("")
        self.cached(3)
        self.home_run(machine="two")
        self.assertEqual(["made 1", "made 2", "made 3"], self.log("two"))

    def test_ahead_leaves_out_what_sees_the_commit(self):
        self.write("run/stamped.sh", '#!/bin/sh -e\necho "$PIPE_COMMIT" >"$PIPE_OUT/stamp"\n')
        self.write("run/after.sh", '#!/bin/sh -e\ncp "$PIPE_DEP/stamped/stamp" "$PIPE_OUT/after"\n')
        with open(f"{self.repo}/pipeline/steps.toml", encoding="utf-8") as f:
            text = f.read().replace('unnamed_paths = "off"', 'unnamed_paths = "off"\nstamped = ["stamped"]').replace('steps = ["unit", "says"]', 'steps = ["unit", "says", "after"]')
        self.write("pipeline/steps.toml", text + '''
[step.stamped]
run = "run/stamped.sh"
why = "the commit"
kind = "build"
stamp = true
out = ["stamp"]

[step.after]
run = "run/after.sh"
why = "a copy"
kind = "pack"
deps = ["stamped"]
out = ["after"]
''')
        self.commit()
        self.home_run("all", "--ahead")
        self.assertEqual({"header", "prog"}, set(self.where()))
        self.write("docs/notes.md", "the release's commit\n")
        self.commit()
        self.door.cut("")
        self.home_run(machine="two")
        self.assertEqual({"stamped", "after", "says", "unit"}, set(self.where("two")))

    def test_plan_knows_the_shared_store_and_the_times(self):
        self.home_run()
        self.door.known = {"unit": 33.0}
        self.door.cut("")
        self.door.connect("", self.box("two"))
        self.until(lambda: os.path.exists(f"{self.box('two')}/door"), "the door")
        p = self.start("two", "plan", "all", "--post", self.box("two"), "--machines", "2", "--json", "--cores", "2", "--ram-gb", "0.4")
        self.ended(p, "two")
        plan = json.loads(self.said("two"))
        self.assertEqual({"header": "take", "prog": "take", "says": "run", "unit": "run"}, {s["step"]: s["action"] for s in plan["steps"]})
        self.assertEqual({"1": 43.0, "2": 33.0}, plan["seconds"], "the two checks of 0.25 GB fit side by side only on two machines")
        self.assertFalse(os.path.exists(f"{self.home}/two/store"), "plan builds and changes nothing")


class NotSealed(WithCache):
    sealed = False

    def test_what_was_built_outside_the_image_stays_here(self):
        self.home_run()
        self.assertEqual([], [n for n in self.bucket.objects if n.startswith("rec/")])
        self.door.cut("")
        self.home_run(machine="two")
        self.assertEqual({"header", "prog", "says", "unit"}, set(self.where("two")))

    def test_a_cache_stays_here_too_unless_it_is_named_for_that(self):
        self.cached(2)
        self.home_run()
        self.assertEqual([], self.door.packs)
        self.door.cut("")
        self.home_run(machine="two")
        self.assertEqual(["made 1", "made 2"], self.log("two"))

    def test_a_cache_that_knows_its_compilers_travels(self):
        self.cached(2, 'unsealed_caches = ["cc"]')
        self.home_run()
        self.assertEqual([("cc", "unsealed")], [(p["name"], p["image"]) for p in self.door.packs])
        self.door.cut("")
        self.cached(3)
        self.home_run(machine="two")
        self.assertEqual(["had 1", "had 2", "made 3"], self.log("two"))

    def test_but_never_for_a_release(self):
        """What a release's checks run is made on its own machine: no object comes there from another one, and none goes away from it."""
        self.cached(2, 'unsealed_caches = ["cc"]')
        self.home_run()
        self.assertEqual(1, len(self.door.packs))
        self.door.cut("")
        self.home_run(machine="two", PIPE_TRUST="release")
        self.assertEqual(["made 1", "made 2"], self.log("two"))
        self.door.cut("")
        self.cached(3)
        self.home_run(machine="two", PIPE_TRUST="release")
        self.assertEqual(["had 1", "had 2", "made 3"], self.log("two"), "its own lane on its own machine")
        self.assertEqual(1, len(self.door.packs))


if __name__ == "__main__":
    unittest.main()
