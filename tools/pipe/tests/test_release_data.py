# SPDX-License-Identifier: MIT
"""The two files of a release: the data file with everything a person decides, and the private file. And the places that name a version."""
import hashlib
import json
import os
import subprocess
import sys
import tempfile
import threading
import tomllib
import unittest

from tests.made_up import PIPE

import formats
import release

KILN = os.path.dirname(os.path.dirname(PIPE))
V, API = "0.2.0-dev.33.34", "0.2.79"
GOOD = f'''schema = 1
version = "{V}"
api = "{API}"
channels = ["dev", "beta"]
headline = "One line"
hold = ""
sign_off = []
[nexus]
banner = "x"
files = ["runtime"]
'''
SIGN = '[[sign_off]]\nname = "the labs"\nfile = "ok.txt"\nmust_say = ["OK"]\n'


class DataFile(unittest.TestCase):
    def wrong(self, text, needle):
        with self.assertRaises(formats.PipeError) as e:
            release.parse_data(text, V)
        self.assertIn(needle, str(e.exception))
        self.assertIn(release.data_path(V), str(e.exception))

    def test_only_a_stable_beta_versions_the_sdk_with_the_beta_number(self):
        for version, sdk, stamp in (("1.0.0-beta.12", "1.0.0-beta.12", "12"), (V + "-beta.3", V, None), (V, V, None)):
            test = "-beta." in version
            text = GOOD.replace(V, version) + '[build]\nnexus = "off"\n'
            if test:
                text = text.replace('["dev", "beta"]', '["beta"]').replace('["runtime"]', '[]') + 'after = "0.2.0-dev.33.30"\n'
            data = release.parse_data(text, version)
            values = release.build_values(data)
            self.assertEqual((sdk, stamp), (values["KILN_SDK_VERSION"], values["KILN_BUILD_BETA"]))
            self.assertFalse(data.get("sdk_site"))
            for option in ("true", '"yes"'):
                setting = f"sdk_site = {option}\n"
                if stamp and option == "true":
                    self.assertTrue(release.parse_data(setting + text, version)["sdk_site"])
                else:
                    with self.assertRaises(formats.PipeError):
                        release.parse_data(setting + text, version)

    def test_usage_counts_are_only_for_the_build_going_out(self):
        text = GOOD + '[build]\nnexus = "off"\n'
        d = release.parse_data(text, V)
        marker = "KILN_LAUNCHER_RELEASED"
        self.assertIsNone(release.build_values(d)[marker])
        self.assertEqual("1", release.build_values(d, publishing=V)[marker])
        with self.assertRaises(formats.PipeError):
            release.build_values(d, publishing="1.0.1")
        t = release.parse_data(text + '[test_keys]\nauthenticode = "-----BEGIN CERTIFICATE-----"\nupdater = "x"\n', V)
        self.assertIsNone(release.build_values(t)[marker])
        with self.assertRaises(formats.PipeError):
            release.build_values(t, publishing=V)

    def test_undo_keeps_both_runtime_sizes_also_for_a_test_build(self):
        rows = [{"path": f"runtime/kiln-runtime-{V}.{ext}", "size": n} for n, ext in enumerate(("tar.zst", "zip"), 1)]
        receipt = {"version": V + "-beta.3", "files": rows}
        self.assertEqual(rows, release.runtime_files(receipt, previous=True))
        with self.assertRaises(formats.PipeError):
            release.runtime_files({**receipt, "files": rows[:1]}, previous=True)
        self.assertEqual([], release.runtime_files({**receipt, "files": rows[1:]}, previous=True))
        with self.assertRaises(formats.PipeError):
            release.runtime_files({**receipt, "files": rows[1:]})

    def test_a_good_one(self):
        d = release.parse_data(GOOD, V)
        self.assertEqual(("", [], []), (d["summary"], d["must_say"], d["accept"]))
        by_key = {"check": "a/b", "key": 64 * "a", "finding": "exit 1", "reason": "b"}
        self.assertEqual([by_key], release.parse_data(GOOD + "[[accept]]\n" + "".join(f'{k} = "{v}"\n' for k, v in by_key.items()), V)["accept"])

    def test_the_example(self):
        with open(f"{KILN}/tools/release/release.example.toml", encoding="utf-8") as f:
            text = f.read()
        d = release.parse_data(text, tomllib.loads(text)["version"])
        self.assertEqual(set(release.DATA), set(d), "the example shows every field")

    def test_every_fault_is_named(self):
        for text, needle in ((GOOD.replace("headline", "headlin"), "unknown field 'headlin'"), (GOOD.replace('headline = "One line"\n', ""), "headline is missing"),
                             (GOOD.replace('"beta"]', '"nightly"]'), "channels must be a list out of stable, dev, beta"), (GOOD.replace("One line", "x" * 161), "has 161 characters"),
                             (GOOD.replace(f'version = "{V}"', 'version = "0.2.0-dev.33.33"'), f"the file is {V}'s"), (GOOD.replace("schema = 1", "schema = 2"), "schema must be 1"),
                             (GOOD.replace('files = ["runtime"]', 'files = ["runtimes"]'), "nexus.files names 'runtimes'"), (GOOD.replace(f'"{API}"', '"79"'), "a version like"),
                             (GOOD + '[[accept]]\ncheck = "check-*"\nfile = "a"\nfinding = "c"\nreason = "b"\n', "never a pattern"),
                             (GOOD + '[[accept]]\ncheck = "a"\nfile = "a"\nreason = "b"\n', "exactly check, file, finding and reason"),
                             (GOOD + '[[accept]]\ncheck = "a"\nfile = "a"\nkey = "' + 64 * "0" + '"\nfinding = "c"\nreason = "b"\n', "or key in place of file"),
                             (GOOD + '[[accept]]\ncheck = "a"\nkey = "0123456789ab"\nfinding = "c"\nreason = "b"\n', "is the step's, 64 digits"),
                             (GOOD.replace("sign_off = []\n", ""), "sign_off is missing: it must be [[sign_off]] tables, or []"), (GOOD.replace("sign_off = []\n", "") + SIGN.replace("must_say", "says"), "needs exactly name"),
                             (GOOD.replace("sign_off = []\n", "") + SIGN.replace("ok.txt", "/etc/ok.txt"), "is a plain name"), (GOOD.replace("sign_off = []\n", "") + 2 * SIGN, "name the same file"),
                             (GOOD.replace("sign_off = []\n", "") + SIGN.replace('["OK"]', "[]"), "needs exactly name"), ("schema = ", "not valid TOML")):
            with self.subTest(needle):
                self.wrong(text, needle)

    def test_all_faults_at_once(self):
        with self.assertRaises(formats.PipeError) as e:
            release.parse_data("schema = 1\n", V)
        self.assertGreater(str(e.exception).count("is missing"), 4)

    def test_what_is_built(self):
        nexus, off = '[build]\nnexus_client = "c"\nnexus_redirect = "r"\n', '[build]\nnexus = "off"\n'
        v = release.build_values(release.parse_data(GOOD + nexus, V))
        self.assertEqual((V, V, V, "stable,beta" if "stable" in GOOD else ",".join(release.parse_data(GOOD, V)["channels"]), "", "", "", "1", "c", "r", None),
                         tuple(v[k] for k in ("KILN_RELEASE_VERSION", "KILN_RELEASE_NAME", "KILN_RELEASE_BUILD_ID", "KILN_RELEASE_CHANNELS", "KILN_LAUNCHER_CHANNEL",
                                              "KILN_LAUNCHER_BETA", "KILN_LAUNCHER_BASE_RELEASE", "KILN_NEXUS_ENABLED", "KILN_NEXUS_OAUTH_CLIENT_ID",
                                              "KILN_NEXUS_OAUTH_REDIRECT_URI", "KILN_SECRET_FILES")))
        v = release.build_values(release.parse_data(GOOD + off, V))
        self.assertEqual(("0", None, None), (v["KILN_NEXUS_ENABLED"], v["KILN_NEXUS_OAUTH_CLIENT_ID"], v["KILN_NEXUS_OAUTH_REDIRECT_URI"]))
        with self.assertRaisesRegex(formats.PipeError, "has no .build. table"):
            release.build_values(release.parse_data(GOOD, V))
        for text, needle in ((off + 'nexus_client = "c"\n', "needs nexus_client and nexus_redirect"), ('[build]\nnexus_client = "c"\n', "needs nexus_client and nexus_redirect"),
                             ('[build]\nnexus = "on"\n', "needs nexus_client and nexus_redirect"), (off + 'after = "0.2.0-dev.1"\n', "only for a test build")):
            with self.subTest(text):
                self.wrong(GOOD + text, needle)

    def test_a_build_with_keys_made_for_a_test(self):
        """Its two signature checks get the public halves from the data file, the same on every machine. Every other build has none, whatever the shell says."""
        off, pem = '[build]\nnexus = "off"\n', "-----BEGIN CERTIFICATE-----\nQUJD\n-----END CERTIFICATE-----\n"
        keys = f"[test_keys]\nauthenticode = \'\'\'\n{pem}\'\'\'\nupdater = \"QUJD\"\n"
        both = lambda text: tuple(release.build_values(release.parse_data(text, V))[k] for k in ("KILN_TEST_SIGNER", "KILN_TEST_UPDATER"))  # noqa: E731
        self.assertEqual((pem, "QUJD"), both(GOOD + off + keys))
        self.assertEqual((None, None), both(GOOD + off))
        for text in ("[test_keys]\nauthenticode = \"-----BEGIN CERTIFICATE-----\"\n", keys.replace("CERTIFICATE", "PRIVATE KEY"), "test_keys = true\n" + GOOD):
            with self.subTest(text):
                self.wrong(text if GOOD in text else GOOD + text, "test_keys must be a table with authenticode (a certificate, PEM) and updater")

    def test_what_a_test_build_says(self):
        """Names and links carry -beta.3, the updater's signatures +beta.3, and the programs the plain version."""
        def data(build):
            return ('schema = 1\nversion = "1.0.0-beta.3"\napi = "1.0.0"\nchannels = ["beta"]\nheadline = "x"\nhold = ""\nsign_off = []\n[nexus]\nbanner = ""\nfiles = []\n'
                    f'[build]\nnexus = "off"\n{build}')
        v = release.build_values(release.parse_data(data('after = "0.2.0-dev.33.33"\n'), "1.0.0-beta.3"))
        self.assertEqual(("1.0.0", "1.0.0-beta.3", "1.0.0+beta.3", "beta", "3", "0.2.0-dev.33.33"),
                         tuple(v[k] for k in ("KILN_RELEASE_VERSION", "KILN_RELEASE_NAME", "KILN_RELEASE_BUILD_ID", "KILN_LAUNCHER_CHANNEL", "KILN_LAUNCHER_BETA", "KILN_LAUNCHER_BASE_RELEASE")))
        for build, needle in (("", "names the release that it follows"), ('after = "1.0.0"\n', "must be a release before"), ('after = "1.0.0-beta.2"\n', "and no test build")):
            with self.subTest(build), self.assertRaisesRegex(formats.PipeError, needle):
                release.parse_data(data(build), "1.0.0-beta.3")

    def test_the_notes(self):
        def faults(notes, data=GOOD):
            files = {release.data_path(V): data, release.notes_path(V): notes}
            return " | ".join(t for _, t in release.data_faults(files.get, V))
        self.assertEqual("", faults(f"# Kiln {V}\n\nGood.\n"))
        self.assertIn("first line must be", faults("# Kiln 0.2.0-dev.33.33\n"))
        self.assertIn("placeholder", faults(f"# Kiln {V}\n<!-- write this -->\n"))
        self.assertIn("lacks 'the promise'".replace("lacks", "lack"), faults(f"# Kiln {V}\n", GOOD.replace("hold", 'must_say = ["the promise"]\nhold')))
        self.assertIn("does not exist", faults(None))
        self.assertIn("a release has one data file", " ".join(t for _, t in release.data_faults(lambda _: None, V)))


class Places(unittest.TestCase):
    """Every place that names the version or the API number, in small; each stale one must be found."""

    def setUp(self):
        refs = "agent/skills/kiln-modding/references"
        self.files = {
            f"{refs}/versions.md": f"**Current:** Kiln {V}, mod API {API}, MDK packs {V}.\n\n| dev.33.34 | {API} | x |\n",
            f"{refs}/setup.md": f'full MDK pack version: `{V}` for this release, SDK (`{API}`)\n<Project Sdk="Kiln.Sdk/{V}">\n',
            f"{refs}/api-index/INDEX.md": f"# Index\n- This copy is the release form for mod API {API} (`x`): y.\n",
            "managed/Kiln.Api/Mods.cs": f'const string ApiVersion = "{API}";', "managed/Kiln.Api/PublicAPI.Shipped.txt": f'const Kiln.Mods.ApiVersion = "{API}" -> string!',
            "managed/Kiln.Sdk/Sdk/Kiln.Version.props": f"<KilnModApiVersion>{API}</KilnModApiVersion>", "crates/kiln-manage/src/profile.rs": f'pub const KILN_API: &str = "{API}";',
            "tools/release/roadmap/roadmap.json": '{"upcoming": [{"version": "%s"}], "released": [{"version": "0.2.0-dev.33.33"}]}' % V}

    def test_all_in_order(self):
        self.assertEqual([], release.place_faults(self.files.get, V, API))

    def test_the_sdk_leaves_a_last_nought_out(self):
        """The SDK writes 1.0 into a mod's manifest for API 1.0.0 (apigate.py, props_form); the code and the index have all three numbers."""
        files = {p: t.replace(API, "1.0.0") for p, t in self.files.items()}
        short = [p for p in files if p.endswith(("setup.md", "Kiln.Version.props"))]
        self.assertEqual({(p, "the API number does not say 1.0") for p in short}, set(release.place_faults(files.get, V, "1.0.0")))
        files.update({p: files[p].replace("1.0.0", "1.0") for p in short})
        self.assertEqual([], release.place_faults(files.get, V, "1.0.0"))

    def test_each_stale_place_is_found(self):
        for path, text in list(self.files.items()):
            with self.subTest(path):
                stale = {**self.files, path: text.replace(API, "0.2.78").replace(V, "0.2.0-dev.33.33").replace("dev.33.34", "dev.33.33")}
                self.assertIn(path, {p for p, _ in release.place_faults(stale.get, V, API)})
                self.assertIn(path, {p for p, _ in release.place_faults({**self.files, path: None}.get, V, API)})

    def test_a_patch_that_keeps_the_api_number(self):
        """0.2.0-dev.33.35 kept 0.2.79, which 33.34 had shipped: api_index.py writes no line about a release's form then, and the engine built nothing."""
        path, ledger = "agent/skills/kiln-modding/references/api-index/INDEX.md", "managed/api-history.tsv"
        row = "kind\tproject\tentry\trelease\tmod_api\nmanaged\tKiln.Api\tKiln.X\t0.2.0-dev.33.33\t"
        said = lambda index, api: [p for p, _ in release.place_faults({**self.files, path: index, ledger: row + api + "\n"}.get, V, API)]  # noqa: E731
        plain = f"# Kiln mod API index (mod API {API})\n- More.\n"
        self.assertEqual([], said(plain, API))
        self.assertEqual([path], said(plain, "0.2.78"), "a new number: the entries it brings must not stay \"upcoming\"")
        self.assertEqual([path], said(plain.replace(API, "0.2.78"), API), "an index of another API")

    def test_the_one_that_stopped_a_release_at_publishing(self):
        """0.2.0-dev.33.33 was built with setup.md still naming the API number before. The check needs the commit alone, so it can say so before the build."""
        path = "agent/skills/kiln-modding/references/setup.md"
        self.files[path] = self.files[path].replace(f"(`{API}`)", "(`0.2.78`)")
        self.assertEqual([(path, f"the API number does not say {API}")], release.place_faults(self.files.get, V, API))
        with tempfile.TemporaryDirectory() as d:
            for p, text in [*self.files.items(), (release.data_path(V), GOOD), (release.data_path("0.2.0-dev.33.9"), "an older one")]:
                os.makedirs(os.path.dirname(f"{d}/{p}"), exist_ok=True)
                with open(f"{d}/{p}", "w", encoding="utf-8") as f:
                    f.write(text)
            def check():
                return subprocess.run([sys.executable, "-I", f"{PIPE}/release.py", "check", "places"], cwd=d, capture_output=True, text=True)
            r = check()
            self.assertEqual((1, f"the newest data file is {V}'s\n{path}: the API number does not say {API}\n"), (r.returncode, r.stdout))
            with open(f"{d}/{path}", "w", encoding="utf-8") as f:
                f.write(self.files[path].replace("0.2.78", API))
            self.assertEqual(0, check().returncode)

    def test_the_newest_data_file(self):
        def newest(*versions):
            return release.newest([release.data_path(v) for v in versions] + ["docs/kiln/release-notes/0.2.0-dev.99.md", "docs/kiln/release-notes/README.toml", "else/9.9.9.toml"])
        self.assertEqual("0.2.0-dev.33.34", newest("0.2.0-dev.33.9", "0.2.0-dev.33.34", "0.2.0-dev.4.1"))
        self.assertEqual("0.2.0-dev.34", newest("0.2.0-dev.33.9", "0.2.0-dev.34"))
        self.assertEqual("1.0.0", newest("1.0.0-dev.3", "1.0.0", "0.9.9"))
        self.assertEqual("1.0.1", newest("1.0.0", "1.0.1", "1.0.1-dev.8"))
        self.assertIsNone(newest())

    def test_a_similar_number_is_not_enough(self):
        stale = {k: v.replace(f"`{API}`", "`0.2.791`") for k, v in self.files.items()}
        self.assertEqual(["the API number does not say 0.2.79"], [t for _, t in release.place_faults(stale.get, V, API)])


class ImageTags(unittest.TestCase):
    def test_a_release_for_beta_alone_is_not_latest(self):
        self.assertEqual(["dev", "beta", "latest"], release.image_tags(["dev", "beta"], ""))
        self.assertEqual(["dev", "beta"], release.image_tags(["dev", "beta"], "1.0.0"), "who runs latest got the stable one, and keeps it")
        self.assertEqual(["beta"], release.image_tags(["beta"], ""), "who runs latest gets no beta")
        self.assertEqual(["stable", "latest"], release.image_tags(["stable"], "1.0.0"))


class Versions(unittest.TestCase):
    ORDER = ["0.2.0-dev.33.9", "0.2.0-dev.33.34", "0.2.0-dev.34", "1.0.0-dev.2", "1.0.0-dev.10-beta.1", "1.0.0-dev.10", "1.0.0-beta.2", "1.0.0-beta.10", "1.0.0", "1.0.1-beta.1", "1.0.1"]

    def test_the_order(self):
        self.assertEqual(self.ORDER, sorted(reversed(self.ORDER), key=release.order))
        self.assertEqual(self.ORDER, sorted(reversed(self.ORDER), key=lambda v: release.order(release.build_id(v))))
        for v in ("1.0", "1.0.0-rc.1", "1.0.0-beta.0", "", "latest"):
            self.assertFalse(release.is_version(v), v)
            with self.assertRaises(formats.PipeError):
                release.order(v)

    def test_the_two_names_of_a_test_build(self):
        self.assertEqual(("1.0.0+beta.2", "1.0.0-beta.2"), (release.build_id("1.0.0-beta.2"), release.named("1.0.0+beta.2")))
        self.assertEqual(V, release.build_id(V))

    def test_a_test_build_goes_to_beta_and_nowhere_else(self):
        v = "1.0.0-beta.2"
        good = GOOD.replace(V, v).replace('["dev", "beta"]', '["beta"]').replace('files = ["runtime"]', "files = []").replace('banner = "x"', 'banner = ""')
        d = release.parse_data(good, v)
        left = release.left_alone(d)
        for step in ("publish-api", "publish-mcp", "publish-site-stage", "publish-site", "publish-main", "publish-site-source", "publish-tidy", "publish-nexus-page", "publish-nexus-sdk"):
            self.assertIn(step, left)
        for step in ("publish-manifests", "publish-github", "publish-image", "publish-feed", "publish-folder", "publish-symbols"):
            self.assertNotIn(step, left)
        for text, needle in ((good.replace('["beta"]', '["dev", "beta"]'), 'channels must be ["beta"]'), (good.replace("files = []", 'files = ["sdk"]').replace('banner = ""', 'banner = "x"'), "never goes to Nexus")):
            with self.assertRaisesRegex(formats.PipeError, needle.replace("[", r"\[").replace("]", r"\]")):
                release.parse_data(text, v)

    def test_stable_is_for_versions_without_a_suffix(self):
        with self.assertRaisesRegex(formats.PipeError, "only a version without -dev or -beta goes to stable"):
            release.parse_data(GOOD.replace('["dev", "beta"]', '["stable", "dev"]'), V)
        with self.assertRaisesRegex(formats.PipeError, "and it always does"):
            release.parse_data(GOOD.replace(V, "1.0.0"), "1.0.0")


class Updates(unittest.TestCase):
    """The manifests against the files they offer, one fault at a time."""

    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.at = tmp.name
        self.write("linux/a.AppImage", "launcher")
        self.write("linux/a.AppImage.sig", "signed\n")
        for path, url in (("updates/frostdev.io/dev/latest.json", f"https://web.invalid/kiln/downloads/{V}/linux/a.AppImage"),
                          ("updates/github/latest.json", f"https://github.com/x/y/releases/download/v{V}/a.AppImage")):
            self.write(path, json.dumps({"version": V, "platforms": {"linux": {"url": url, "size": 8, "sha256": hashlib.sha256(b"launcher").hexdigest(), "signature": "signed"}}}))

    def write(self, path, text):
        os.makedirs(os.path.dirname(f"{self.at}/{path}"), exist_ok=True)
        with open(f"{self.at}/{path}", "w", encoding="utf-8") as f:
            f.write(text)

    def faults(self, channels=("dev",)):
        return " | ".join(f"{p}: {t}" for p, t in release.update_faults(self.at, V, channels))

    def test_each_fault(self):
        self.assertEqual("", self.faults())
        self.assertIn("updates/frostdev.io/beta/latest.json: it does not exist", self.faults(("dev", "beta")))
        for path in ("updates/frostdev.io/dev/latest.json", "updates/github/latest.json"):
            with open(f"{self.at}/{path}", encoding="utf-8") as f:
                good = f.read()
            for old, new, needle in ((f'"version": "{V}"', '"version": "0.2.0-dev.33.33"', "it names 0.2.0-dev.33.33"), (f"{V}/", "0.2.0-dev.33.33/", "is not where this version's files will be"),
                                     ('"size": 8', '"size": 9', "are not those of linux/a.AppImage"), ('"signature": "signed"', '"signature": "other"', "are not those of"),
                                     ("a.AppImage", "b.AppImage", "is not in the folder"), ('"platforms"', '"platform"', "it is no manifest")):
                with self.subTest(f"{path}: {needle}"):
                    self.write(path, good.replace(old, new))
                    self.assertIn(f"{path}: ", self.faults())
                    self.assertIn(needle, self.faults())
                    self.write(path, good)
        self.write("linux/a.AppImage", "launchex")
        self.assertEqual(2, self.faults().count("are not those of"))


class Moved(unittest.TestCase):
    """What the release stands on outside, then and now."""

    def test_each_ground(self):
        was = {"main": "a" * 40, "site": "b" * 40, "live": "c" * 40, "public": "d" * 40, "channels": {"web-dev": "0.2.0-dev.33.33", "github-dev": "0.2.0-dev.33.33", "web-stable": ""}}
        today = release.new_york_day()
        def moved(day=today, ever_public=False, channels=None, **now):
            return release.moved(was, {**was, **now, "channels": {**was["channels"], **(channels or {})}}, V, day, ever_public, ["dev", "beta"])
        self.assertEqual([], moved())
        for k, name in (("main", "Kiln's main"), ("site", "the private site's main"), ("live", "what is live on the site"), ("public", "the public site's main")):
            self.assertEqual([f"{name} moved from {was[k][:12]} to {'e' * 12}"], moved(**{k: "e" * 40}))
            self.assertEqual([], moved(**{k: ""}), "blank: it is this release's own")
        self.assertEqual(["the channel manifest web-dev named 0.2.0-dev.33.33 and names 0.2.0-dev.33.40 now"], moved(channels={"web-dev": "0.2.0-dev.33.40"}))
        self.assertEqual([], moved(channels={"web-dev": V}), "this release's own")
        self.assertEqual([], moved(channels={"web-stable": "1.0.0"}), "a channel that this release does not go to")
        self.assertIn("the pages were made for 2026-01-01", moved(day="2026-01-01")[0])
        self.assertEqual([], moved(day="2026-01-01", ever_public=True))


class PrivateFile(unittest.TestCase):
    def private(self, text):
        with tempfile.NamedTemporaryFile("w", suffix=".toml", delete=False) as f:
            f.write(text)
        self.addCleanup(os.unlink, f.name)
        return release.Private(f.name)

    def test_the_example_shows_every_value(self):
        p = release.Private(f"{KILN}/tools/release/private.example.toml")
        self.assertEqual({k for k, v in release.PRIVATE.items() if not v[1].startswith("for a test: ")}, set(p.values))

    def test_a_home_folder_is_the_one_of_the_machine_that_reads_it(self):
        p = self.private('schema = 1\n[host]\ntidy = "~/bin/tidy"\ntidy_left = "~/bin/tidy --left"\n[site]\nrepo = "~/site"\nlive = "~/bin/live"\nstaged = "~/bin/staged $1"\n')
        self.assertEqual(os.path.expanduser("~/site"), p["site.repo"])
        self.assertEqual(["~/bin/tidy", "~/bin/tidy --left", "~/bin/live", "~/bin/staged $1"], [p[k] for k in ("host.tidy", "host.tidy_left", "site.live", "site.staged")])

    def test_the_example_is_made_up(self):
        with open(f"{KILN}/tools/release/private.example.toml", encoding="utf-8") as f:
            text = f.read()
        import re
        self.assertEqual([], [x for x in re.findall(r"[\w.-]+\.(?:com|io|org|net|dev|nexus)\b", text)])

    def test_faults(self):
        for text, needle in (("schema = 2\n", "must begin with schema = 1"), ("schema = 1\nhoste = \"x\"\n", "hoste, which nothing reads"), ("schema = 1\n[host]\nname = 5\n", "host.name must be one line"),
                             ("schema = 1\n[words]\nbanned = \"x\"\n", "words.banned must be a list"), ("schema = 1\n[words]\nbanned = [\"(\"]\n", "entry 1 of words.banned is not a pattern"),
                             *((f"schema = 1\n[site]\nfolder = \"{x}\"\n", "site.folder must be a folder inside") for x in ("/web", "../web", "web/", "a/../b", "")),
                             ("schema = 1\nstanding_go = \"always\"\n", "standing_go can only be"), ("schema = \n", "not valid TOML")):
            with self.subTest(needle):
                with self.assertRaises(formats.PipeError) as e:
                    self.private(text)
                self.assertIn(needle, str(e.exception))

    def test_a_value_that_is_missing_says_what_it_is(self):
        with self.assertRaisesRegex(formats.PipeError, "has no host.root: its folder with downloads/"):
            self.private("schema = 1\n")["host.root"]
        with self.assertRaises(formats.PipeError) as e:
            release.Private("/nowhere/private.toml")
        self.assertEqual("INFRA", e.exception.verdict)


class Ledger(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.s = release.State(tmp.name, V)
        self.at = tmp.name

    def test_what_a_go_did(self):
        s, go = self.s, {"receipt": "a" * 64, "by": "x", "checkout": self.at, "steps": ["one", "two"]}
        s.note("receipt", receipt="a" * 64)
        s.note("ready", receipt="a" * 64)
        s.note("go", **go)
        s.note("step", receipt="a" * 64, step="one", verdict="PASS")
        self.assertEqual(["two"], s.now()["open"])
        s.note("step", receipt="a" * 64, step="two", verdict="FAIL")
        self.assertEqual(["two"], s.now()["open"])
        s.note("step", receipt="a" * 64, step="two", verdict="PASS")
        self.assertEqual([], s.now()["open"])
        s.note("receipt", receipt="b" * 64)
        n = s.now()
        self.assertEqual((None, "", ["b" * 64, "a" * 64]), (n["go"], n["ready"], [n["receipt"], n["went"]]))

    def test_the_hold_ends_where_the_manifests_begin(self):
        s = self.s
        os.makedirs(f"{self.at}/docs/kiln/release-notes")
        path = f"{self.at}/{release.data_path(V)}"
        with open(path, "w", encoding="utf-8") as f:
            f.write(GOOD)
        self.assertEqual("", s.stopped(self.at))
        s.note("hold", reason="wait", by="x")
        self.assertEqual("on hold: wait (x)", s.stopped(self.at))
        s.note("lift", by="x")
        with open(path, "w", encoding="utf-8") as f:
            f.write(GOOD.replace('hold = ""', 'hold = "not yet"'))
        self.assertEqual("on hold: not yet", s.stopped(self.at))
        os.unlink(path)
        self.assertIn("cannot be read", s.stopped(self.at))
        s.note("public", receipt="a" * 64)
        self.assertEqual("", s.stopped(self.at))
        s.note("undo", receipt="a" * 64, by="x")
        self.assertIn("takes this release back", s.stopped(self.at))

    def test_a_hold_and_the_first_manifest_at_the_same_moment(self):
        """Whoever is first has the ledger for itself: the question "is it on hold" and the line "public" are one."""
        s, said = self.s, []
        with s._alone():
            t = threading.Thread(target=lambda: said.append(s.go_public("a" * 64)))
            t.start()
            t.join(0.3)
            self.assertEqual([], said, "it asked while somebody else was writing")
            s._write("hold", reason="wait", by="x")
        t.join()
        self.assertEqual((["on hold: wait (x)"], False), (said, s.now()["public"]))
        s.note("lift", by="x")
        self.assertEqual(("", True), (s.go_public("a" * 64), s.now()["public"]))

    def test_a_sign_off_is_a_file_that_says_the_right_thing(self):
        wanted, build = [{"name": "the labs", "file": "ok.txt", "must_say": ["OK by", "{commit}"]}], "0123456789abcdef"
        def lacks():
            return self.s.signs(wanted, build)[0][1]
        self.assertIn("ok.txt is not written yet; it must say 'OK by', '0123456789'", lacks())
        os.makedirs(self.s.path)
        for text, needle in (("", "does not say 'OK by', '0123456789'"), ("OK by x, build 9999999999", "does not say '0123456789'"), ("not yet: 0123456789", "does not say 'OK by'"), ("OK by x, build 0123456789", "")):
            with open(f"{self.s.path}/ok.txt", "w", encoding="utf-8") as f:
                f.write(text)
            self.assertIn(needle, lacks())
            self.assertEqual(bool(needle), bool(lacks()))
        self.assertEqual([], self.s.signs([], build))

    def test_a_torn_line_is_skipped(self):
        self.s.note("hold", reason="wait", by="x")
        with open(self.s.ledger, "ab") as f:
            f.write(b'{"schema": 1, "ev": "li')
        self.assertIn("wait", self.s.now()["held"])
        self.s.note("lift", by="x")
        self.assertEqual("", self.s.now()["held"])

    def test_which_versions_a_standing_permission_covers(self):
        for v, yes in (("0.2.0-dev.33.34", True), ("0.2.0-dev.34", False), ("1.0.0", False), ("1.0.1", True), ("1.1.0", False), ("0.2.0-dev.34.0", False)):
            self.assertEqual(yes, bool(release.PATCH.fullmatch(v)), v)


if __name__ == "__main__":
    unittest.main()
