import io
import json
from pathlib import Path
import sys
import tempfile
import unittest
from contextlib import redirect_stdout, redirect_stderr

_REPO_ROOT = str(Path(__file__).resolve().parents[2])
if _REPO_ROOT not in sys.path:
    sys.path.insert(0, _REPO_ROOT)

from tools.status import feed


class FeedCliTests(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        self.feed_path = Path(self.tmp.name) / "status" / "feed.json"

    def tearDown(self) -> None:
        self.tmp.cleanup()

    def run_cli(self, *args: str) -> tuple[int, str, str]:
        out, err = io.StringIO(), io.StringIO()
        with redirect_stdout(out), redirect_stderr(err):
            code = feed.main(list(args))
        return code, out.getvalue(), err.getvalue()

    def read_doc(self) -> dict:
        return json.loads(self.feed_path.read_text(encoding="utf-8"))

    def test_set_release_and_packs_preserve_untouched_sections(self) -> None:
        code, _, err = self.run_cli(
            "announce",
            "add",
            str(self.feed_path),
            "--id",
            "patch-day",
            "--severity",
            "warning",
            "--title",
            "Game patched today",
            "--body",
            "Waiting for updated pack.",
            "--action-label",
            "Read notes",
            "--action-url",
            "https://frostdev.io/kiln",
            "--channels",
            "dev",
            "beta",
            "--distributions",
            "direct,nexus",
            "--starts-at",
            "2026-12-09T16:00:00Z",
            "--expires-at",
            "2026-12-10T16:00:00Z",
            "--non-dismissible",
            "--notify",
        )
        self.assertEqual(code, 0, err)

        code, _, err = self.run_cli(
            "set-release",
            str(self.feed_path),
            "--channel",
            "dev",
            "--version",
            "0.2.0-dev.32.33",
            "--published-at",
            "2026-12-09T17:00:00Z",
            "--summary",
            "Live status dock",
            "--notes-url",
            "https://github.com/frostdev-ops/kiln/releases/tag/v0.2.0-dev.32.33",
        )
        self.assertEqual(code, 0, err)

        sha = "ab" * 32
        code, _, err = self.run_cli(
            "set-packs",
            str(self.feed_path),
            "--updated-at",
            "2026-12-09T17:05:00Z",
            "--index-sha256",
            sha.upper(),
            "--latest-build",
            "18824011",
        )
        self.assertEqual(code, 0, err)

        doc = self.read_doc()
        self.assertEqual(doc["format"], 1)
        self.assertEqual(doc["pollSeconds"], {"min": 60, "max": 180})
        self.assertEqual(doc["latest"]["dev"]["version"], "0.2.0-dev.32.33")
        self.assertIsNone(doc["latest"]["stable"])
        self.assertEqual(doc["packs"]["indexSha256"], sha)
        self.assertEqual(doc["packs"]["latestBuild"], "18824011")
        self.assertEqual(len(doc["announcements"]), 1)
        ann = doc["announcements"][0]
        self.assertEqual(ann["id"], "patch-day")
        self.assertEqual(ann["channels"], ["dev", "beta"])
        self.assertEqual(ann["distributions"], ["direct", "nexus"])
        self.assertFalse(ann["dismissible"])
        self.assertTrue(ann["notify"])

        # Validate succeeds and file mode allows nginx read (0o644).
        code, out, err = self.run_cli("validate", str(self.feed_path))
        self.assertEqual(code, 0, err)
        self.assertIn("OK:", out)
        self.assertEqual(self.feed_path.stat().st_mode & 0o777, 0o644)

    def test_announce_upsert_list_remove_and_clear(self) -> None:
        self.run_cli(
            "announce",
            "add",
            str(self.feed_path),
            "--id",
            "a1",
            "--severity",
            "info",
            "--title",
            "First title",
        )
        self.run_cli(
            "announce",
            "add",
            str(self.feed_path),
            "--id",
            "a1",
            "--severity",
            "critical",
            "--title",
            "Updated title",
        )
        doc = self.read_doc()
        self.assertEqual(len(doc["announcements"]), 1)
        self.assertEqual(doc["announcements"][0]["title"], "Updated title")

        code, out, _ = self.run_cli("announce", "list", str(self.feed_path))
        self.assertEqual(code, 0)
        self.assertIn("a1\tcritical", out)

        self.run_cli("announce", "add", str(self.feed_path), "--id", "a2", "--severity", "info", "--title", "Second")
        code, _, _ = self.run_cli("announce", "remove", str(self.feed_path), "--id", "a1")
        self.assertEqual(code, 0)
        self.assertEqual([a["id"] for a in self.read_doc()["announcements"]], ["a2"])

        code, _, _ = self.run_cli("announce", "clear", str(self.feed_path))
        self.assertEqual(code, 0)
        self.assertEqual(self.read_doc()["announcements"], [])

    def test_rejects_unsafe_urls_bad_dates_and_bad_sha(self) -> None:
        code, _, err = self.run_cli(
            "announce",
            "add",
            str(self.feed_path),
            "--id",
            "bad-url",
            "--severity",
            "info",
            "--title",
            "Bad",
            "--action-label",
            "Open",
            "--action-url",
            "http://frostdev.io/insecure",
        )
        self.assertNotEqual(code, 0)
        self.assertIn("https://", err)

        code, _, _ = self.run_cli(
            "set-packs",
            str(self.feed_path),
            "--updated-at",
            "not-a-timestamp",
        )
        self.assertNotEqual(code, 0)

        code, _, _ = self.run_cli(
            "set-packs",
            str(self.feed_path),
            "--updated-at",
            "2026-12-09T12:00:00Z",
            "--index-sha256",
            "short-hex",
        )
        self.assertNotEqual(code, 0)

        # Reject action-label without action-url, invalid IDs, and inverted time windows.
        code, _, _ = self.run_cli(
            "announce",
            "add",
            str(self.feed_path),
            "--id",
            "missing-url",
            "--severity",
            "info",
            "--title",
            "Test",
            "--action-label",
            "Click",
        )
        self.assertNotEqual(code, 0)

        code, _, _ = self.run_cli(
            "announce",
            "add",
            str(self.feed_path),
            "--id",
            "bad-window",
            "--severity",
            "info",
            "--title",
            "Test",
            "--starts-at",
            "2026-12-10T12:00:00Z",
            "--expires-at",
            "2026-12-09T12:00:00Z",
        )
        self.assertNotEqual(code, 0)

    def test_null_sections_and_leading_hyphen_summary_work(self) -> None:
        self.feed_path.parent.mkdir(parents=True, exist_ok=True)
        self.feed_path.write_text(
            json.dumps({
                "format": 1,
                "updatedAt": "2026-12-09T12:00:00Z",
                "pollSeconds": None,
                "latest": None,
                "packs": None,
                "announcements": None,
            }),
            encoding="utf-8",
        )
        code, _, err = self.run_cli(
            "set-release",
            str(self.feed_path),
            "--channel",
            "dev",
            "--version",
            "0.2.0-dev.32.40",
            "--summary=- Fix 'quoted' \"summary\" $vars",
        )
        self.assertEqual(code, 0, err)
        doc = self.read_doc()
        self.assertEqual(doc["latest"]["dev"]["summary"], "- Fix 'quoted' \"summary\" $vars")
        self.assertEqual(doc["announcements"], [])
        self.assertEqual(doc["pollSeconds"], {"min": 60, "max": 180})


class WidgetsCliTests(unittest.TestCase):
    """Play's widget carousel (0.2.0-dev.33.17): the `widgets` key and the news headline."""

    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        self.feed_path = Path(self.tmp.name) / "status" / "feed.json"

    def tearDown(self) -> None:
        self.tmp.cleanup()

    def run_cli(self, *args: str) -> tuple[int, str, str]:
        out, err = io.StringIO(), io.StringIO()
        with redirect_stdout(out), redirect_stderr(err):
            code = feed.main(list(args))
        return code, out.getvalue(), err.getvalue()

    def read_doc(self) -> dict:
        return json.loads(self.feed_path.read_text(encoding="utf-8"))

    def ok(self, *args: str) -> str:
        code, out, err = self.run_cli(*args)
        self.assertEqual(code, 0, err)
        return out

    def fails(self, *args: str) -> str:
        before = self.feed_path.read_bytes() if self.feed_path.exists() else None
        code, _, err = self.run_cli(*args)
        self.assertEqual(code, 1)
        after = self.feed_path.read_bytes() if self.feed_path.exists() else None
        self.assertEqual(before, after, "a refused command leaves the file as it was")
        return err

    def slide_ids(self) -> list[str]:
        return [s["id"] for s in self.read_doc()["widgets"]["slides"]]

    def test_set_creates_defaults_tunes_rotation_and_builtins(self) -> None:
        f = str(self.feed_path)
        self.ok("widgets", "set", f)
        self.assertEqual(self.read_doc()["widgets"], {"rotateSeconds": 8, "slides": [
            {"id": "news", "type": "news"}, {"id": "lastPlayed", "type": "lastPlayed"}]})
        self.ok("widgets", "set", f, "--rotate-seconds", "12", "--builtins", "lastPlayed")
        self.assertEqual(self.read_doc()["widgets"]["rotateSeconds"], 12)
        self.assertEqual(self.slide_ids(), ["lastPlayed"])
        self.ok("widgets", "set", f, "--builtins", "news,lastPlayed")
        self.assertEqual(self.slide_ids(), ["lastPlayed", "news"])
        # no built-ins and no cards: slides [] (the slot is off)
        self.ok("widgets", "set", f, "--builtins")
        self.assertEqual(self.read_doc()["widgets"]["slides"], [])
        self.assertIn("slot is off", self.ok("widgets", "list", f))
        self.assertIn("rotate", self.fails("widgets", "set", f, "--rotate-seconds", "2"))
        self.assertIn("61", self.fails("widgets", "set", f, "--rotate-seconds", "61"))
        self.assertIn("not a built-in", self.fails("widgets", "set", f, "--builtins", "video"))

    def test_cards_add_replace_order_remove_and_clear(self) -> None:
        f = str(self.feed_path)
        self.ok("widgets", "add-card", f, "--id", "jam", "--kicker", "Event", "--title", "Build jam", "--body", "Show us\nyour base.",
                "--action-label", "Details", "--action-url", "https://frostdev.io/kiln", "--channels", "dev,beta",
                "--distributions", "direct", "--min-version", "0.2.0-dev.33.17", "--starts-at", "2026-12-19T00:00:00Z",
                "--expires-at", "2026-12-22T00:00:00Z")
        # a first card on a feed without widgets starts from the defaults
        self.assertEqual(self.slide_ids(), ["news", "lastPlayed", "jam"])
        jam = self.read_doc()["widgets"]["slides"][2]
        self.assertEqual(jam["body"], "Show us your base.", "one plain line")
        self.assertEqual(jam["channels"], ["dev", "beta"])
        self.assertEqual(jam["distributions"], ["direct"])
        self.ok("widgets", "add-card", f, "--id", "tips", "--title", "Tip", "--first")
        self.assertEqual(self.slide_ids(), ["tips", "news", "lastPlayed", "jam"])
        self.ok("widgets", "add-card", f, "--id", "jam", "--title", "Build jam moved")
        self.assertEqual(self.slide_ids(), ["tips", "news", "lastPlayed", "jam"], "replaced in place")
        self.assertNotIn("actionUrl", self.read_doc()["widgets"]["slides"][3])
        self.ok("widgets", "order", f, "jam", "news")
        self.assertEqual(self.slide_ids(), ["jam", "news", "tips", "lastPlayed"])
        self.assertIn("no widget slide", self.fails("widgets", "order", f, "nope"))
        self.ok("widgets", "remove", f, "--id", "tips")
        self.assertEqual(self.slide_ids(), ["jam", "news", "lastPlayed"])
        self.assertIn("no widget slide", self.fails("widgets", "remove", f, "--id", "tips"))
        listing = self.ok("widgets", "list", f)
        self.assertIn("jam\tcard\tBuild jam moved", listing)
        self.ok("widgets", "clear", f)
        self.assertNotIn("widgets", self.read_doc())
        self.assertIn("no widgets key", self.ok("widgets", "list", f))

    def test_cards_refuse_unsafe_links_long_text_and_bad_targets(self) -> None:
        f = str(self.feed_path)
        self.ok("widgets", "set", f)
        for bad in ("http://frostdev.io", "javascript:alert(1)", "https://localhost/x", "https://user@frostdev.io/"):
            self.fails("widgets", "add-card", f, "--id", "c", "--title", "T", "--action-label", "Go", "--action-url", bad)
        self.assertIn("go together", self.fails("widgets", "add-card", f, "--id", "c", "--title", "T", "--action-url", "https://frostdev.io"))
        self.assertIn("go together", self.fails("widgets", "add-card", f, "--id", "c", "--title", "T", "--action-label", "Go"))
        self.assertIn("at most 80", self.fails("widgets", "add-card", f, "--id", "c", "--title", "x" * 81))
        self.assertIn("at most 200", self.fails("widgets", "add-card", f, "--id", "c", "--title", "T", "--body", "x" * 201))
        self.assertIn("at most 32", self.fails("widgets", "add-card", f, "--id", "c", "--title", "T", "--kicker", "x" * 33))
        self.fails("widgets", "add-card", f, "--id", "c", "--title", "T", "--channels", "nightly")
        self.fails("widgets", "add-card", f, "--id", "c", "--title", "T", "--expires-at", "2026-12-22")
        # dates the launcher reads (RFC 3339 with seconds and a zone), versions its parser keeps (at most 64 bytes)
        for odd in ("2026-12-22T00:00Z", "2026-12-22 00:00:00Z"):
            self.assertIn("RFC 3339", self.fails("widgets", "add-card", f, "--id", "c", "--title", "T", "--starts-at", odd))
        self.fails("widgets", "add-card", f, "--id", "c", "--title", "T", "--starts-at", "2026-12-22t00:00:00z")
        self.ok("widgets", "add-card", f, "--id", "c", "--title", "T", "--starts-at", "2026-12-22T00:00:00.5+01:00")
        self.ok("widgets", "remove", f, "--id", "c")
        self.assertIn("64 bytes", self.fails("widgets", "add-card", f, "--id", "c", "--title", "T", "--min-version", "\u00e9" * 33))
        self.assertIn("later than", self.fails("widgets", "add-card", f, "--id", "c", "--title", "T",
                                               "--starts-at", "2026-12-22T00:00:00Z", "--expires-at", "2026-12-21T00:00:00Z"))
        self.assertIn("built-in", self.fails("widgets", "add-card", f, "--id", "news", "--title", "T"))
        self.fails("widgets", "add-card", f, "--id=-x", "--title", "T")
        self.fails("widgets", "add-card", f, "--id", "c", "--title", "   ")
        for i in range(6):
            self.ok("widgets", "add-card", f, "--id", f"c{i}", "--title", "T")
        self.assertIn("at most 8", self.fails("widgets", "add-card", f, "--id", "c9", "--title", "T"))

    def test_validate_rejects_bad_widgets_documents(self) -> None:
        base = feed.empty_feed()
        self.assertEqual(feed.validate_feed_doc({**base, "widgets": None}), [])
        self.assertEqual(feed.validate_feed_doc({**base, "widgets": {"slides": []}}), [])
        cases = [
            ("x", "must be an object"),
            ({"slides": "x"}, "must be a list"),
            ({"rotateSeconds": 3, "slides": []}, "rotateSeconds"),
            ({"slides": [{"id": "a", "type": "video"}]}, "type must be"),
            ({"slides": [{"id": "a", "type": "news"}, {"id": "a", "type": "lastPlayed"}]}, "duplicated"),
            ({"slides": [{"id": "n", "type": "news", "title": "Hi"}]}, "only a card carries text"),
            ({"slides": [{"id": "n", "type": "news", "actionUrl": "https://frostdev.io", "actionLabel": "x"}]}, "only a card"),
            ({"slides": [{"id": "c", "type": "card"}]}, "title is required"),
            ({"slides": [{"id": "c", "type": "card", "title": "a\u202eb"}]}, "invisible"),
            ({"slides": [{"id": "c", "type": "card", "title": "T", "distributions": ["steam"]}]}, "distributions"),
        ]
        for widgets, needle in cases:
            problems = feed.validate_feed_doc({**base, "widgets": widgets})
            self.assertTrue(any(needle in p for p in problems), (widgets, problems))
        # a hand-edited bad file is refused before anything else is changed
        self.feed_path.parent.mkdir(parents=True)
        self.feed_path.write_text(json.dumps({**base, "widgets": {"slides": [{"id": "c", "type": "card"}]}}), encoding="utf-8")
        self.assertIn("title is required", self.fails("announce", "list", str(self.feed_path)))

    def test_sponsored_slides_label_link_picture_hosts_and_one_reserved(self) -> None:
        f = str(self.feed_path)
        self.ok("widgets", "add-sponsored", f, "--id", "host-a", "--title", "Hosting by Example", "--body", "Servers from $5.",
                "--action-label", "Visit", "--action-url", "https://example-hosting.com/kiln?ref=feed",
                "--image-url", "https://cdn.frostdev.io/kiln/sponsors/a.png", "--channels", "dev", "--starts-at", "2026-12-19T00:00:00Z")
        slide = self.read_doc()["widgets"]["slides"][-1]
        self.assertEqual(self.slide_ids(), ["news", "lastPlayed", "host-a"], "news stays first by default")
        self.assertEqual(slide["type"], "sponsored")
        self.assertEqual(slide["actionUrl"], "https://example-hosting.com/kiln?ref=feed", "the link is kept exactly as given")
        self.assertEqual(slide["imageUrl"], "https://cdn.frostdev.io/kiln/sponsors/a.png")
        self.assertNotIn("reserved", slide)
        # the picture only from Frostdev's two hosts; the link from any public https host
        for bad in ("https://example-hosting.com/a.png", "https://frostdev.io.evil.example/a.png", "https://frostdev.io:8443/a.png",
                    "http://frostdev.io/a.png", "https://user@frostdev.io/a.png"):
            self.fails("widgets", "add-sponsored", f, "--id", "host-b", "--title", "T", "--image-url", bad)
        self.assertIn("frostdev.io", self.fails("widgets", "add-sponsored", f, "--id", "host-b", "--title", "T",
                                                "--image-url", "https://images.example.com/a.png"))
        self.fails("widgets", "add-sponsored", f, "--id", "host-b", "--title", "T", "--action-label", "Go", "--action-url", "http://x.example")
        self.assertIn("ASCII", self.fails("widgets", "add-sponsored", f, "--id", "host-b", "--title", "T",
                                          "--action-label", "Go", "--action-url", "https://caf\u00e9.example/"))
        # one reserved: a new reservation moves it
        self.ok("widgets", "add-sponsored", f, "--id", "host-b", "--title", "Other host", "--reserved")
        self.assertIn("no longer reserved: 'host-b'", self.ok("widgets", "add-sponsored", f, "--id", "host-c", "--title", "Third", "--reserved"))
        slides = {s["id"]: s for s in self.read_doc()["widgets"]["slides"]}
        self.assertNotIn("reserved", slides["host-b"])
        self.assertIs(slides["host-c"]["reserved"], True)
        self.assertIn("reserved", self.ok("widgets", "list", f))
        # the operator places it: order puts the sponsored slide anywhere
        self.ok("widgets", "order", f, "host-c", "news")
        self.assertEqual(self.slide_ids()[:2], ["host-c", "news"])

    def test_validate_checks_sponsored_documents(self) -> None:
        base = feed.empty_feed()
        sp = {"id": "s", "type": "sponsored", "title": "Sponsor"}
        self.assertEqual(feed.validate_feed_doc({**base, "widgets": {"slides": [sp]}}), [])
        cases = [
            ({**sp, "kicker": "Ad"}, "label is the launcher's own"),
            ({"id": "s", "type": "sponsored"}, "title is required for a sponsored"),
            ({**sp, "imageUrl": "https://cdn.example.com/a.png"}, "sponsored picture"),
            ({**sp, "reserved": "yes"}, "reserved must be a boolean"),
            ({"id": "c", "type": "card", "title": "T", "imageUrl": "https://frostdev.io/a.png"}, "only a sponsored slide carries a picture"),
            ({"id": "c", "type": "card", "title": "T", "reserved": True}, "only a sponsored slide can hold"),
        ]
        for slide, needle in cases:
            problems = feed.validate_feed_doc({**base, "widgets": {"slides": [slide]}})
            self.assertTrue(any(needle in p for p in problems), (slide, problems))
        two = [{**sp, "id": "a", "reserved": True}, {**sp, "id": "b", "reserved": True}]
        self.assertTrue(any("at most one sponsored slide is reserved" in p for p in feed.validate_feed_doc({**base, "widgets": {"slides": two}})))

    def test_widgets_survive_the_other_commands(self) -> None:
        f = str(self.feed_path)
        self.ok("widgets", "add-card", f, "--id", "jam", "--title", "Build jam")
        self.ok("announce", "add", f, "--id", "patch-day", "--severity", "info", "--title", "Patch")
        self.ok("set-release", f, "--channel", "dev", "--version", "0.2.0-dev.33.17")
        self.ok("set-packs", f, "--updated-at", "2026-12-18T20:00:00Z")
        self.assertEqual(self.slide_ids(), ["news", "lastPlayed", "jam"])

    def test_headline_option_and_derivation(self) -> None:
        f = str(self.feed_path)
        self.ok("set-release", f, "--channel", "dev", "--version", "0.2.0-dev.33.17", "--headline", "  Widgets\nabove the arch ")
        self.assertEqual(self.read_doc()["latest"]["dev"]["headline"], "Widgets above the arch")
        self.ok("set-release", f, "--channel", "dev", "--version", "0.2.0-dev.33.18")
        self.assertNotIn("headline", self.read_doc()["latest"]["dev"])
        # too long is cut at a word, never refused: the release flow passes a derived line and must not fail on it
        self.ok("set-release", f, "--channel", "dev", "--version", "v", "--headline", "word " * 60)
        cut = self.read_doc()["latest"]["dev"]["headline"]
        self.assertTrue(cut.endswith("\u2026") and len(cut) <= feed.HEADLINE_MAX, cut)
        self.ok("set-release", f, "--channel", "dev", "--version", "v", "--headline", " \u200b ")
        self.assertNotIn("headline", self.read_doc()["latest"]["dev"])
        # the notes' usual lead ("... for Kiln, the modding framework for Enshrouded: change, change"): the first change
        notes = ("# Kiln 0.2.0-dev.33.16\n\nA stability, save-protection, and **launcher** polish release for Kiln, the modding "
                 "framework for Enshrouded: stops silent deletion of `item` imprints, fixes stands. Mod API stays.\n\n## Launcher\n\n- bullet\n")
        self.assertEqual(feed.headline_from_notes(notes), "Stops silent deletion of item imprints")
        self.assertEqual(feed.headline_from_notes(
            "A fix release for Kiln, the modding framework for Enshrouded: the water memory grows when it fills (on the "
            "server, and on players' games), Detailed Settings no longer closes the game. Mod API stays."),
            "The water memory grows when it fills (on the server, and on players' games)")
        # any other lead: up to its colon or its first sentence's end
        self.assertEqual(feed.headline_from_notes("Two improvements for players and mod authors: a button, plus icons."),
                         "Two improvements for players and mod authors")
        self.assertEqual(feed.headline_from_notes("A feature release for players. Kiln now grows memory: more."),
                         "A feature release for players")
        self.assertEqual(feed.headline_from_notes("A [linked](https://x.io) `fix`. More."), "A linked fix")
        # no marker comments: a comment line is skipped like a heading, never read as the line
        self.assertEqual(feed.headline_from_notes("<!-- headline: Hidden -->\n# Kiln\n\nLong text. More."), "Long text")
        self.assertIsNone(feed.headline_from_notes("# Only a title\n\n## And headings\n"))
        long = feed.headline_from_notes("word " * 100)
        self.assertTrue(long.endswith("\u2026") and len(long) <= feed.HEADLINE_MAX, long)
        # from an update manifest (latest.json, what the release flow has)
        manifest = Path(self.tmp.name) / "latest.json"
        manifest.write_text(json.dumps({"version": "0.2.0-dev.33.17", "notes": notes}), encoding="utf-8")
        self.assertEqual(self.ok("headline", str(manifest)).strip(), "Stops silent deletion of item imprints")
        md = Path(self.tmp.name) / "notes.md"
        md.write_text(notes, encoding="utf-8")
        self.assertEqual(self.ok("headline", str(md)), self.ok("headline", str(manifest)))
        # a manifest without notes: no line, no error
        manifest.write_text(json.dumps({"version": "0.2.0-dev.33.17"}), encoding="utf-8")
        self.assertEqual(self.ok("headline", str(manifest)), "")


if __name__ == "__main__":
    unittest.main()
