// Play's widget carousel (0.2.0-dev.33.17): which slides the feed's `widgets` key gives this player now (statusFeed.ts
// resolveWidgets, the live notices' own target rules), the defaults without it, the size that fits above the arch, and
// what "last played" names (shell/PlayWidgets.tsx).
import { describe, expect, test } from "bun:test";
import type { FeedAnnouncement, LastServer, LogicalSaveSlot, StatusFeed, WidgetSlide } from "../src/api/commands";
import { emptyStatusFeed } from "../src/api/mockStatusFeed";
import {
  DEFAULT_WIDGET_SLIDES,
  WIDGET_ROTATE,
  filterAnnouncements,
  isSponsoredImageUrl,
  matchesTarget,
  nextWidgetChangeMs,
  resolveWidgets,
} from "../src/api/statusFeed";
import { WIDGET_SIZES, lastPlayedFrom, plainSummary, widgetSizeFor } from "../src/shell/PlayWidgets";

const NOW = Date.parse("2026-12-20T12:00:00Z");
const ctx = { nowMs: NOW, channel: "dev", distribution: "direct" as const, version: "0.2.0-dev.33.17" };

function feedWith(slides: WidgetSlide[] | unknown, rotateSeconds: unknown = 8): StatusFeed {
  return { ...emptyStatusFeed(), widgets: { rotateSeconds, slides } as StatusFeed["widgets"] };
}
const ids = (r: { slides: WidgetSlide[] }) => r.slides.map((s) => s.id);

describe("resolveWidgets", () => {
  test("no widgets key, no feed, or a feed from before 33.17: news then last played", () => {
    for (const feed of [null, undefined, emptyStatusFeed(), { ...emptyStatusFeed(), widgets: null }]) {
      const r = resolveWidgets(feed, ctx);
      expect(r.source).toBe("default");
      expect(r.rotateSeconds).toBe(WIDGET_ROTATE.default);
      expect(r.slides).toEqual([...DEFAULT_WIDGET_SLIDES]);
      expect(r.slides.map((s) => s.type)).toEqual(["news", "lastPlayed"]);
    }
  });

  test("the feed's slides in its order; an explicit empty list turns the slot off", () => {
    const r = resolveWidgets(feedWith([
      { id: "jam", type: "card", title: "Build jam" },
      { id: "last", type: "lastPlayed" },
      { id: "news", type: "news" },
    ], 12), ctx);
    expect(r.source).toBe("feed");
    expect(r.rotateSeconds).toBe(12);
    expect(ids(r)).toEqual(["jam", "last", "news"]);
    expect(resolveWidgets(feedWith([]), ctx).slides).toEqual([]);
  });

  test("rotation is clamped like the launcher's parser", () => {
    expect(resolveWidgets(feedWith([], 1), ctx).rotateSeconds).toBe(WIDGET_ROTATE.min);
    expect(resolveWidgets(feedWith([], 600), ctx).rotateSeconds).toBe(WIDGET_ROTATE.max);
    expect(resolveWidgets(feedWith([], "x"), ctx).rotateSeconds).toBe(WIDGET_ROTATE.default);
  });

  test("unknown types, cards without a title and repeated ids are skipped", () => {
    const r = resolveWidgets(feedWith([
      { id: "v", type: "video" as WidgetSlide["type"] },
      { id: "c0", type: "card", title: "  " },
      { id: "c1", type: "card" },
      { id: "n", type: "news" },
      { id: "n", type: "lastPlayed" },
      { id: "", type: "news" },
    ]), ctx);
    expect(ids(r)).toEqual(["n"]);
  });

  test("at most one sponsored slide: the reserved one when it is for the player, else the first that is", () => {
    const sp = (id: string, o: Partial<WidgetSlide> = {}): WidgetSlide => ({ id, type: "sponsored", title: `Sponsor ${id}`, ...o });
    expect(ids(resolveWidgets(feedWith([{ id: "news", type: "news" }, sp("a"), sp("b"), sp("c", { reserved: true })]), ctx)))
      .toEqual(["news", "c"]);
    // the reserved one is for other players (or not yet): the first one that is for this player, in its own place
    expect(ids(resolveWidgets(feedWith([sp("a", { channels: ["stable"] }), { id: "news", type: "news" }, sp("b"),
      sp("c", { reserved: true, startsAt: "2027-01-01T00:00:00Z" })]), ctx))).toEqual(["news", "b"]);
    // cards are never limited; a sponsored slide without a title is skipped like a card without one
    expect(ids(resolveWidgets(feedWith([{ id: "c1", type: "card", title: "A" }, { id: "c2", type: "card", title: "B" },
      { id: "s0", type: "sponsored", title: " " }, sp("s1")]), ctx))).toEqual(["c1", "c2", "s1"]);
    // no sponsored slide in the feed: nothing in its place
    expect(ids(resolveWidgets(feedWith([{ id: "news", type: "news" }]), ctx))).toEqual(["news"]);
  });

  test("a sponsored picture only from Frostdev's two hosts", () => {
    for (const ok of ["https://frostdev.io/kiln/sponsors/a.png", "https://cdn.frostdev.io/a.webp", "https://CDN.frostdev.io/a.png"]) {
      expect(isSponsoredImageUrl(ok)).toBe(true);
    }
    for (const bad of ["https://example.com/a.png", "https://frostdev.io.evil.example/a.png", "https://evilfrostdev.io/a.png",
      "https://frostdev.io:8443/a.png", "http://frostdev.io/a.png", "https://user@frostdev.io/a.png", "data:image/png;base64,AA",
      "//frostdev.io/a.png", null, undefined, ""]) {
      expect(isSponsoredImageUrl(bad)).toBe(false);
    }
  });

  test("channel, distribution, version and dates pick the player's slides", () => {
    const slides: WidgetSlide[] = [
      { id: "all", type: "card", title: "Everyone" },
      { id: "stable", type: "card", title: "Stable", channels: ["stable"] },
      { id: "dev", type: "card", title: "Dev", channels: ["dev", "beta"] },
      { id: "nexus", type: "card", title: "Nexus", distributions: ["nexus"] },
      { id: "newer", type: "card", title: "Needs 33.18", minVersion: "0.2.0-dev.33.18" },
      { id: "older", type: "card", title: "Up to 33.16", maxVersion: "0.2.0-dev.33.16" },
      { id: "range", type: "card", title: "33.17 only", minVersion: "0.2.0-dev.33.17", maxVersion: "0.2.0-dev.33.17" },
      { id: "badver", type: "card", title: "Bad version", minVersion: "soon" },
      { id: "later", type: "card", title: "Tomorrow", startsAt: "2026-12-21T00:00:00Z" },
      { id: "ended", type: "card", title: "Over", expiresAt: "2026-12-20T11:59:59Z" },
      { id: "now", type: "card", title: "On now", startsAt: "2026-12-20T00:00:00Z", expiresAt: "2026-12-21T00:00:00Z" },
      { id: "baddate", type: "card", title: "Bad date", expiresAt: "next week" },
    ];
    expect(ids(resolveWidgets(feedWith(slides), ctx))).toEqual(["all", "dev", "range", "now"]);
    expect(ids(resolveWidgets(feedWith(slides), { ...ctx, channel: "stable", distribution: "nexus", version: "0.2.0-dev.33.16" })))
      .toEqual(["all", "stable", "nexus", "older", "now"]);
    // the start comes while the launcher runs: the slide shows from then, and goes at its end
    expect(ids(resolveWidgets(feedWith(slides), { ...ctx, nowMs: Date.parse("2026-12-21T00:00:00Z") }))).toContain("later");
    expect(ids(resolveWidgets(feedWith(slides), { ...ctx, nowMs: Date.parse("2026-12-21T00:00:00Z") }))).not.toContain("now");
    expect(nextWidgetChangeMs(feedWith(slides), NOW)).toBe(Date.parse("2026-12-21T00:00:00Z"));
    expect(nextWidgetChangeMs(emptyStatusFeed(), NOW)).toBeNull();
  });

  test("the live notices keep their rules through the shared matcher", () => {
    const ann = (o: Partial<FeedAnnouncement>): FeedAnnouncement => ({ id: "a", severity: "info", title: "T", ...o });
    const list = [
      ann({ id: "ok" }),
      ann({ id: "stable", channels: ["stable"] }),
      ann({ id: "future", startsAt: "2026-12-21T00:00:00Z" }),
      ann({ id: "old", maxVersion: "0.2.0-dev.33.16" }),
      ann({ id: "gone", dismissible: true }),
      ann({ id: "pinned", dismissible: false }),
    ];
    const out = filterAnnouncements(list, { ...ctx, dismissedIds: new Set(["gone", "pinned"]) });
    expect(out.map((a) => a.id).sort()).toEqual(["ok", "pinned"]);
    expect(matchesTarget({}, ctx)).toBe(true);
    expect(matchesTarget({ distributions: ["direct"] }, { ...ctx, distribution: null })).toBe(false);
  });
});

describe("the slot's size above the arch", () => {
  test("full with its line of text, compact without it, else nothing", () => {
    expect(widgetSizeFor(200)).toBe("full");
    expect(widgetSizeFor(10 + WIDGET_SIZES.full + 2)).toBe("full");
    expect(widgetSizeFor(10 + WIDGET_SIZES.full + 1)).toBe("compact");
    expect(widgetSizeFor(10 + WIDGET_SIZES.compact + 2)).toBe("compact");
    expect(widgetSizeFor(10 + WIDGET_SIZES.compact + 1)).toBe("none");
    expect(widgetSizeFor(0)).toBe("none");
    expect(widgetSizeFor(-40)).toBe("none");
  });
});

describe("last played", () => {
  const slot = (o: Partial<LogicalSaveSlot>): LogicalSaveSlot => ({
    id: "s", kind: "world", format: "ksd", slotKey: "k", slotIndex: 0, primaryFile: "3ad85aea", primaryPath: "p", files: [],
    fileCount: 1, size: 1, modified: "2026-12-19T10:00:00Z", dirLabel: "steam-1", subdir: "", steamCloud: true,
    hasKilnData: false, kilnDataFiles: 0, ...o,
  });
  const server = (o: Partial<LastServer>): LastServer => ({
    format: 1, written: "2026-12-20T09:00:00Z", outcome: "welcome", server: { id: "srv", name: "Ember Isles", address: "203.0.113.7:15636" },
    required: [], truncated: false, missing: [], ...o,
  });

  test("the newest world slot; characters and unreadable dates never count", () => {
    const r = lastPlayedFrom([
      slot({ id: "a", modified: "2026-12-18T10:00:00Z" }),
      slot({ id: "b", modified: "2026-12-19T10:00:00Z" }),
      slot({ id: "c", kind: "character", modified: "2026-12-20T10:00:00Z" }),
      slot({ id: "d", modified: "not a date" }),
    ], null);
    expect(r.world?.id).toBe("b");
    expect(r.server).toBeNull();
    expect(lastPlayedFrom([], null)).toEqual({ world: null, server: null });
    expect(lastPlayedFrom(undefined, undefined)).toEqual({ world: null, server: null });
  });

  test("a server joined, never a refused join, the game's own hosted world or a nameless one", () => {
    expect(lastPlayedFrom([], server({}))?.server?.server.name).toBe("Ember Isles");
    expect(lastPlayedFrom([], server({ outcome: "vanilla" })).server).not.toBeNull();
    expect(lastPlayedFrom([], server({ outcome: "rejected" })).server).toBeNull();
    expect(lastPlayedFrom([], server({ hosted: true })).server).toBeNull();
    expect(lastPlayedFrom([], server({ server: { name: " ", address: null } })).server).toBeNull();
    expect(lastPlayedFrom([], server({ server: { address: "203.0.113.7:15636" } })).server).not.toBeNull();
    expect(lastPlayedFrom([], server({ written: "garbage" })).server).toBeNull();
  });
});

describe("the news line without a headline", () => {
  test("the release summary as plain text: link words kept, ** and backticks gone, one line", () => {
    expect(plainSummary("A **launcher** polish release: improves `/instances` recovery, see [the notes](https://frostdev.io/kiln).\n"))
      .toBe("A launcher polish release: improves /instances recovery, see the notes.");
    expect(plainSummary("  ")).toBeNull();
    expect(plainSummary(null)).toBeNull();
    expect(plainSummary(undefined)).toBeNull();
  });
});
