# SPDX-License-Identifier: MIT
"""200 planted changes to headers against the compiler launcher's cache."""
import concurrent.futures
import contextlib
import io
import os
import random
import subprocess
import unittest

import cc
from tests.test_cc import Folder


class PlantedChanges(Folder):
    """Units and headers at random, then 200 changes to headers. After each, the units that the compiler's own list says are compiled again,
    and what is taken is what the compiler makes. A new file may compile more: its name counts in every folder. A changed one may not."""
    PLANTS = 200
    UNITS = 14

    @staticmethod
    def value(n, is_):  # two headers of one name may both get into a unit
        return f"#ifndef V{n}\n#define V{n}\nstatic const int v{n} = {is_};\n#endif\n"

    def compile_all(self):
        """The units that were compiled, not taken."""
        files = cc.Files(f"{self.home}/tmp/cc")
        out = set()
        with contextlib.redirect_stdout(io.TextIOWrapper(io.BytesIO())), contextlib.redirect_stderr(io.TextIOWrapper(io.BytesIO())):
            for u in self.units:
                (call,), _, _ = cc.gnu_calls("g++", self.commands[u][1:], f"{self.home}/tmp/cc")
                self.assertEqual(0, cc.compile_one(call, cc.Cache(f"{self.home}/cache", files), f"{self.home}/tmp/cc", 0.0))
                if self.did()["did"] == "compiled":
                    out.add(u)
        return out

    def lists(self):
        def one(u):
            r = subprocess.run(["g++", "-M", *(f"-I{d}" for d in self.search), u], capture_output=True, text=True, check=True)
            return frozenset(r.stdout.replace("\\\n", " ").split()[1:])
        with concurrent.futures.ThreadPoolExecutor(4) as pool:
            return dict(zip(self.units, pool.map(one, self.units)))

    @staticmethod
    def state(paths):
        out = []
        for p in sorted(paths):
            with open(p, encoding="utf-8") as f:
                out.append((p, f.read()))
        return out

    def test_200(self):
        rnd = random.Random(4)
        self.search = ["one", "two", "three"]
        names = [f"h{n}.h" for n in range(30)]
        for d in self.search:
            os.mkdir(d)
        for n, name in enumerate(names):  # a header includes only later ones
            inner = rnd.sample(names[n + 1:], min(len(names) - n - 1, rnd.choice((0, 0, 1, 2))))
            maybe = f'#if __has_include("maybe{n}.h")\n#include "maybe{n}.h"\n#endif\n' if n % 7 == 0 else ""
            self.write(f"{rnd.choice(self.search)}/{name}", f"#pragma once\n{maybe}" + "".join(f'#include "{x}"\n' for x in inner) + self.value(n, n))
        self.units = [f"u{n}.cpp" for n in range(self.UNITS)]
        for u in self.units:
            some = rnd.sample(names, 3)
            self.write(u, "".join(f'#include "{x}"\n' for x in some) + f"int f_{u[:-4]}() {{ return {' + '.join('v' + x[1:-2] for x in some)}; }}\n")
        self.commands = {u: ["g++", "-g", *(f"-I{d}" for d in self.search), "-c", u, "-o", f"{self.home}/out/{u}.obj"] for u in self.units}
        os.makedirs(f"{self.home}/tmp/cc")
        self.settle()
        self.assertEqual(set(self.units), self.compile_all())
        before, planted, wrong, again = self.lists(), {}, [], 0
        kept = {u: [self.state(before[u])] for u in self.units}  # what the cache holds for each, the last used at the end
        for k in range(self.PLANTS):
            here = [f"{d}/{n}" for d in self.search for n in os.listdir(d)]
            kind = rnd.choice(("comment", "value", "value", "before", "maybe", "gone"))
            extra = [p for p in here if p in planted]
            if kind == "gone" and extra:
                changed = rnd.choice(extra)
                os.unlink(changed)
                del planted[changed]
            elif kind in ("before", "maybe"):
                name = rnd.choice([n for n in names]) if kind == "before" else f"maybe{rnd.randrange(0, 30, 7)}.h"
                changed = f"{rnd.choice(self.search)}/{name}"
                if os.path.exists(changed):
                    with open(changed, "a", encoding="utf-8") as f:
                        f.write(f"// {k}\n")
                else:
                    planted[changed] = k
                    self.write(changed, f"#pragma once\n{self.value(name[1:-2], k) if kind == 'before' else ''}// {k}\n")
            else:
                changed = rnd.choice(here)
                with open(changed, "a", encoding="utf-8") as f:
                    f.write(f"// {k}\n" if kind == "comment" else f"static const int w{k} = {k};\n")
            self.settle()
            after = self.lists()
            want = set()
            for u in self.units:
                now = self.state(after[u])
                if changed in before[u] | after[u] or before[u] != after[u]:
                    if now not in kept[u]:  # else a file went that came before, and all is as it was then
                        want.add(u)
                else:
                    self.assertEqual(now, kept[u][-1])
                kept[u] = [*(x for x in kept[u] if x != now), now][-cc.KEEP:]
            got = self.compile_all()
            again += len(got)
            reached = {u for u in self.units if changed in before[u] | after[u]}
            if want - got or kind in ("comment", "value") and got - reached:
                wrong.append(f"{k} {kind} {changed}: compiled {sorted(got)}, the compiler's lists say {sorted(want)}")
            before = after
        self.assertEqual([], wrong)
        self.assertGreater(again, self.PLANTS)          # the changes reached units
        self.assertLess(again, self.PLANTS * self.UNITS / 2)  # and most units were taken
        for u in self.units:  # what lies there now is what the compiler makes
            with open(f"{self.home}/out/{u}.obj", "rb") as f:
                have = f.read()
            subprocess.run(self.commands[u], check=True, capture_output=True)
            with open(f"{self.home}/out/{u}.obj", "rb") as f:
                self.assertEqual(f.read(), have, u)


if __name__ == "__main__":
    unittest.main()
