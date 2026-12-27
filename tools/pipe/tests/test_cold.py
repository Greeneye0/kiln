# SPDX-License-Identifier: MIT
"""The proof from nothing: a released commit is built again with an empty store and held against the release."""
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


if __name__ == "__main__":
    unittest.main()
