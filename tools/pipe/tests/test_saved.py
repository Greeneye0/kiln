# SPDX-License-Identifier: MIT
"""The build image in the shared store, with a made-up Docker: what `docker load` gets is what `docker save` gave, or nothing."""
import hashlib
import os
import threading
import types
import unittest
from unittest import mock

from tests.made_up import MadeUp
import execute
import saved
from formats import PipeError
from post import Away
from store import Store

CONTENTS = "cd" * 32


class Shared:
    """A bucket without a network: hash -> bytes, and the list of what lies there."""

    def __init__(self, store):
        self.store, self.blobs, self.packs, self.away, self.left = store, {}, [], False, 0
        self.line = types.SimpleNamespace(ask=self._ask)
        self.idle = threading.Condition()

    def _ask(self, what, name, image):
        if self.away:
            raise Away("nobody")
        return {"packs": [p for p in self.packs if (p["name"], p["image"]) == (name, image)]}

    def fetch(self, blobs):
        for sha in blobs:
            if hashlib.sha256(self.blobs[sha]).hexdigest() != sha:
                return False
            self.store.put_bytes(self.blobs[sha])
        return True

    def give(self, blobs, pack):
        self.blobs.update({s: self.store.read(s) for s in blobs})
        self.packs.append(pack)
        return []

    def busy(self, n):
        with self.idle:
            self.left += n
            self.idle.notify_all()


@unittest.skipUnless(saved.shutil.which("zstd"), "no zstd here")
class TheImage(MadeUp):
    def setUp(self):
        super().setUp()
        self.said = []
        self.shared = Shared(Store(self.store))
        self.saved = saved.Saved(self.shared, self.shared.store, self.said.append)
        os.makedirs(f"{self.home}/bin")
        self.write("../bin/docker", f"""
            #!/bin/sh
            case "$1" in
              save) [ "$2" = kiln-build:x ] && cat "{self.home}/layers" ;;
              load) cat >"{self.home}/loaded" ;;
            esac
            """, 0o755)
        # image.py: finds what was loaded, or builds
        self.write("../image/image.py", f"""
            import os, sys
            loaded = "{self.home}/loaded"
            if os.path.exists(loaded) and open(loaded, "rb").read() == b"the layers":
                sys.exit(0)
            open("{self.home}/built", "a").write("x")
            sys.exit(1 if os.path.exists("{self.home}/broken") else 0)
            """)
        with open(f"{self.home}/layers", "wb") as f:
            f.write(b"the layers")
        self.here = False

        class ImageError(Exception):
            pass

        def ready():
            if not self.here:
                raise ImageError("not here")
        images = types.SimpleNamespace(ready=ready, ImageError=ImageError, HERE=f"{self.home}/image", tag=lambda c: "kiln-build:x")
        for p in (mock.patch.object(saved.seal, "images", lambda: images), mock.patch.object(saved.seal, "digest", lambda: CONTENTS), mock.patch.object(saved, "ROOM", 0),
                  mock.patch.dict(os.environ, PATH=f"{self.home}/bin:{os.environ['PATH']}")):
            p.start()
            self.addCleanup(p.stop)

    def bring(self):
        self.saved.bring()
        with self.shared.idle:
            self.assertTrue(self.shared.idle.wait_for(lambda: not self.shared.left, 20))

    def built(self):
        return os.path.exists(f"{self.home}/built")

    def test_a_machine_without_docker_says_so(self):
        with mock.patch.object(saved.shutil, "which", return_value=None), self.assertRaisesRegex(PipeError, "no Docker on this machine.*--need docker"):
            self.saved.bring()
        self.assertFalse(self.built())

    def test_the_first_machine_builds_it_and_the_next_one_gets_it(self):
        self.bring()
        self.assertTrue(self.built())
        self.assertEqual([(saved.NAME, CONTENTS)], [(p["name"], p["image"]) for p in self.shared.packs])
        os.unlink(f"{self.home}/built")
        self.bring()
        self.assertFalse(self.built(), self.said)
        self.assertEqual(1, len(self.shared.packs), "it is saved once")
        self.assertEqual([], [n for _, _, f in os.walk(f"{self.store}/blob") for n in f], "and does not lie here twice")
        self.assertEqual([], os.listdir(f"{self.store}/tmp"))

    def test_what_is_damaged_never_gets_to_docker(self):
        self.bring()
        sha = self.shared.packs[0]["sha256"]
        self.shared.blobs[sha] = self.shared.blobs[sha][:-1] + b"x"
        os.unlink(f"{self.home}/built")
        self.bring()
        self.assertTrue(self.built())
        self.assertFalse(os.path.exists(f"{self.home}/loaded"))

    def test_another_image_under_its_name_is_built_here(self):
        with open(f"{self.home}/layers", "wb") as f:
            f.write(b"other layers")
        self.bring()
        os.unlink(f"{self.home}/built")
        self.bring()
        self.assertTrue(self.built())

    def test_it_is_here(self):
        self.here = True
        self.bring()
        self.assertFalse(self.built())
        self.assertEqual(1, len(self.shared.packs), "and the shared store gets it")

    def test_nobody_answers_and_it_cannot_be_built(self):
        self.shared.away = True
        self.bring()
        self.assertTrue(self.built())
        self.assertEqual([], self.shared.packs)
        with open(f"{self.home}/broken", "w", encoding="utf-8"):
            pass
        with self.assertRaisesRegex(PipeError, "could not be made") as e:
            self.saved.bring()
        self.assertEqual("INFRA", e.exception.verdict)

    def test_a_docker_that_fails(self):
        self.write("../bin/docker", "#!/bin/sh\necho part; echo no space >&2; exit 1\n", 0o755)
        self.bring()
        self.assertEqual([], self.shared.packs, "half of an image is not kept")
        self.assertIn("no space", self.said[-1])


class WhoGetsIt(unittest.TestCase):
    def test_a_check_of_the_image_itself_and_every_sealed_step(self):
        """A machine that had only checks to run never got the image, and the tests of the image and the seal ran no test there."""
        def brought(**step):
            image = mock.Mock()
            engine = types.SimpleNamespace(sealing=threading.Lock(), saved=image, _seal=None, tree=types.SimpleNamespace(files={}))
            engine._bring_image = lambda: execute.Engine._bring_image(engine)
            with mock.patch("seal.Seal"):
                for _ in range(2):
                    execute.Engine._runner(engine, types.SimpleNamespace(**{"kind": "check", "needs": (), "src": (), "fix": (), **step}))
            return image.bring.call_count
        with mock.patch.dict(os.environ, {"PIPE_SEAL": "auto"}):
            self.assertEqual(1, brought(needs=("docker",), src=("pipeline/image/**",)))
            self.assertEqual(1, brought(kind="build"))
            self.assertEqual(0, brought(needs=("docker",), src=("docker/**",)), "one that only starts containers of its own")
            self.assertEqual(0, brought(src=("pipeline/image/**",)), "one that only reads the files")


if __name__ == "__main__":
    unittest.main()
