# SPDX-License-Identifier: MIT
"""The proof from nothing: a released commit is built again with an empty store and held against the release."""
import fcntl
import json
import unittest

from tests.made_up_door import EFFECT, Several


class Cold(Several):
    def release(self):
        self.home_run()
        self.door.before = self.made()
        self.door.cut("")

    def test_the_same_again(self):
        self.release()
        self.home_run("all", "--cold", machine="two")
        self.assertEqual({"header", "prog", "says", "unit"}, set(self.where("two")), "nothing came from a store")
        self.assertEqual({"same"}, {e["answer"] for e in self.lines("two") if e["ev"] == "cold"})
        state = json.loads(self.pipe("status", "--json", want=0, PIPE_RUNS=f"{self.home}/two/runs").stdout)
        self.assertNotIn("same_bytes", state)

    def test_a_wrong_stored_result_is_found(self):
        self.write("run/header.sh", f'#!/bin/sh -e\necho "#define VALUE 42 /* $(cat "{self.home}/undeclared") */" >"$PIPE_OUT/value.h"\n')
        self.commit()
        for text in ("before", "after"):
            with open(f"{self.home}/undeclared", "w", encoding="utf-8") as f:
                f.write(text)
            if text == "before":
                self.release()
        self.home_run("all", "--cold", machine="two", want=1)
        cold = {e["step"]: (e["answer"], e["message"]) for e in self.lines("two") if e["ev"] == "cold"}
        self.assertEqual(("different", "value.h"), cold["header"])
        self.assertEqual("same", cold["prog"][0], "a remark in the header does not reach the program")
        self.assertIn("not as in the release: header", self.said("two"))

    def test_effects_are_not_run_but_taken_from_the_release(self):
        self.slow(0, EFFECT, '"after"')
        self.write("run/sign.sh", f'#!/bin/sh -e\necho x >>"{self.home}/ran-sign"\n"$PIPE_DEP/prog/bin/prog" >"$PIPE_OUT/signed"\n')
        self.write("run/after.sh", '#!/bin/sh -e\ngrep -q 42 "$PIPE_DEP/sign/signed"\n')
        self.commit()
        self.helper("pc", "all", "--kinds", "effect", "--has", "pc")
        self.release()
        self.assertEqual(2, self.ran("sign"), "once, and once more to verify\n" + self.said("one") + self.said("pc"))
        self.home_run("all", "--cold", machine="two")
        self.assertEqual(2, self.ran("sign"))
        self.assertEqual("two", self.where("two")["after"])

        del self.door.before["sign"]
        self.door.cut("")
        self.home_run("all", "--cold", machine="three")
        self.assertEqual(2, self.ran("sign"))
        self.assertEqual({"header": "same", "prog": "same", "after": "unknown"}, {e["step"]: e["answer"] for e in self.lines("three") if e["ev"] == "cold"})

    # what a check makes and an effect gives out, like the server image: from a package of the day, or from the one its list names
    ARCHIVE = """#!/bin/sh -e
        took=$(cat "%(home)s/offered")
        [ -z "$PIPE_AGAIN" ] || [ "$(cat "$PIPE_AGAIN")" = "$took" ] || { echo '{"verdict": "INFRA", "message": "it is no longer offered"}' >"$PIPE_REPORT"; exit 1; }
        echo "$took" >"$PIPE_OUT/ingredients.txt"
        echo "made of $took$(cat "%(home)s/slip" 2>/dev/null)" >"$PIPE_OUT/image.tar"
        date +%%N >"$PIPE_OUT/times.txt"
        """
    ARCHIVES = """
[step.image]
run = "run/image.sh"
why = "an archive"
kind = "check"
deps = ["prog"]
out = ["image.tar", "ingredients.txt"]

[step.table]
run = "run/table.sh"
why = "a table of times, which nobody takes"
kind = "check"
deps = ["prog"]
out = ["times.txt"]

[step.give]
run = "run/give.sh"
verify = "run/give.sh --verify"
why = "gives it out"
kind = "effect"
needs = ["pc"]
deps = ["image"]
"""

    def offered(self, text, name="offered"):
        with open(f"{self.home}/{name}", "w", encoding="utf-8") as f:
            f.write(text)

    def archive(self):
        """A release with such an archive, delivered."""
        lines = [x.strip() for x in (self.ARCHIVE % {"home": self.home}).splitlines()]
        self.write("run/image.sh", "\n".join(x for x in lines if not x.startswith("date")) + "\n")
        self.write("run/table.sh", "\n".join([lines[0], lines[-2]]) + "\n")
        self.write("run/give.sh", "#!/bin/sh -e\ngrep -q 'made of' \"$PIPE_DEP/image/image.tar\"\n")
        self.slow(0, self.ARCHIVES, '"image", "table", "give"')
        self.commit()
        self.offered("libc 1")
        self.helper("pc", "all", "--kinds", "effect", "--has", "pc")
        self.release()

    def proof(self, *words, machine, want):
        self.home_run("all", "--cold", *words, machine=machine, want=want)
        return {e["step"]: (e["answer"], e["message"]) for e in self.lines(machine) if e["ev"] == "cold"}

    def test_the_same_bytes_or_nothing(self):
        self.archive()
        answers = self.proof("--same-bytes", machine="two", want=0)
        self.assertEqual(("same", ""), answers["image"])
        self.assertEqual(("same", "the same answer"), answers["table"], "its files go nowhere")
        self.door.cut("")
        self.offered(", and one byte more", "slip")
        self.assertEqual(("same", "the same answer"), self.proof(machine="three", want=0)["image"], "without the word it is asked as before")
        self.door.cut("")
        self.assertEqual(("different", "image.tar"), self.proof("--same-bytes", machine="four", want=1)["image"])
        self.assertIn("not as in the release: image  image.tar", self.said("four"))

    def test_an_altered_archive_in_the_release_is_refused(self):
        import formats
        self.archive()
        self.proof("--same-bytes", machine="two", want=0)
        self.door.cut("")
        r = self.door.before["image"]
        next(o for o in r["outputs"] if o["path"] == "image.tar")["sha256"] = "0" * 64
        r["digest"] = formats.outputs_digest(r["outputs"])
        # A proof against another release of this commit has answered but has not let go of its lock yet.
        runs = f"{self.home}/two/runs"
        with open(f"{runs}/{self.newest_run(runs)}/lock", "rb") as lock:
            fcntl.flock(lock, fcntl.LOCK_EX)
            self.assertEqual(("different", "image.tar"), self.proof("--same-bytes", machine="two", want=1)["image"])

    def test_without_the_releases_list_do_not_ask_for_todays_ingredients(self):
        import formats
        self.archive()
        r = self.door.before["image"]
        r["outputs"] = [o for o in r["outputs"] if o["path"] != "ingredients.txt"]
        r["digest"] = formats.outputs_digest(r["outputs"])
        self.home_run("all", "--cold", "--same-bytes", machine="two", want=3)
        self.assertIn("ingredients.txt", self.said("two"))
        self.assertNotIn("image", self.where("two"))

    def test_what_is_no_longer_offered_is_no_difference_and_no_proof(self):
        self.archive()
        self.offered("libc 2")
        self.assertEqual(("unknown", "it could not be made here: it is no longer offered"), self.proof("--same-bytes", machine="two", want=1)["image"])
        self.assertIn("not the same bytes as in the release: image  it could not be made here", self.said("two"))

    def test_alike_is_not_the_same(self):
        self.write("tools/release/lib/compare_release.py", "")   # it finds nothing that matters
        self.write("run/header.sh", f'#!/bin/sh -e\necho "#define VALUE 42 /* $(cat "{self.home}/offered") */" >"$PIPE_OUT/value.h"\n')
        self.commit()
        self.offered("signed at 9")
        self.release()
        self.offered("signed at 10")
        self.assertEqual("alike", self.proof(machine="two", want=0)["header"][0])
        self.door.cut("")
        self.assertEqual("alike", self.proof("--same-bytes", machine="three", want=1)["header"][0])
        self.assertIn("not the same bytes as in the release: header", self.said("three"))


if __name__ == "__main__":
    unittest.main()
