// Play's widget carousel above the arch (0.2.0-dev.33.17, owner request): the live status feed's `widgets` key drives
// it, so its slides change without a launcher update (shell/PlayWidgets.tsx, api/statusFeed.ts resolveWidgets). Mock
// feeds: with widgets, without (news then last played), offline, and reduced motion; it never covers the arch.
//   bun x playwright test tests/play-widgets.spec.ts   (SHOTS_DIR=... keeps screenshots)
import { expect, test, type Page } from "@playwright/test";
import { mkdirSync } from "node:fs";

const SHOTS = process.env.SHOTS_DIR;
const shot = async (page: Page, name: string) => {
  if (!SHOTS) return;
  mkdirSync(SHOTS, { recursive: true });
  await page.screenshot({ path: `${SHOTS}/${name}.png` });
};

test.use({ viewport: { width: 1440, height: 900 } });

type Feed = Record<string, unknown>;
const release = {
  version: "0.2.0-dev.33.17",
  publishedAt: "2026-12-18T22:00:00Z",
  summary: "A fix release for Kiln, the modding framework for Enshrouded: the Shroud clears again over every Flame Altar area.",
  headline: "The Shroud clears again over every Flame Altar area",
  notesUrl: "https://frostdev.io/kiln/announcements/dev-33-17",
};
const latest = { stable: release, dev: release, beta: release };

async function open(page: Page, query = "?lookChoice=new") {
  await page.goto(`/${query}#/`);
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await expect(page.getByTestId("newlook-play-btn")).toBeVisible();
}

async function setFeed(page: Page, feed: Feed | null, meta?: { lastError?: string | null }) {
  await page.evaluate(([f, m]) => {
    (window as unknown as { __kilnMock: { statusFeed: { set: (f: unknown, m?: unknown) => void } } }).__kilnMock.statusFeed.set(f, m ?? undefined);
  }, [feed, meta ?? null] as const);
}

const widgets = (page: Page) => page.getByTestId("play-widgets");
/** What the mock's app_open_url opened (the system browser in the real launcher). */
const opened = (page: Page) => page.evaluate(() => (window as unknown as { __kilnMock: { opened: () => string[] } }).__kilnMock.opened());
const current = (page: Page) => widgets(page).locator(".k-pw-slide[data-on]");

/** The slot sits wholly above the arch's drawn crown (its frame's outer ring starts 4% down the frame, as
 *  PlayWidgets measures it), inside the card. */
async function expectAboveArch(page: Page) {
  const box = (await widgets(page).boundingBox())!;
  const frame = (await page.locator(".k-d6-command .k-arch-frame").first().boundingBox())!;
  const card = (await page.locator(".k-d6-command").boundingBox())!;
  expect(box.y).toBeGreaterThanOrEqual(card.y);
  expect(box.y + box.height).toBeLessThanOrEqual(frame.y + frame.height * 0.04 + 0.5);
  expect(box.x).toBeGreaterThanOrEqual(card.x);
  expect(box.x + box.width).toBeLessThanOrEqual(card.x + card.width);
}

test("without a widgets key: the release on the player's channel, then the world played last", async ({ page }) => {
  await open(page);
  // the arch's size before any feed: the slot must not change it
  const archBefore = (await page.locator(".k-d6-command .k-d6-arch").boundingBox())!;
  await setFeed(page, { latest });
  await expect(widgets(page)).toBeVisible();
  await expect(widgets(page)).toHaveAttribute("aria-roledescription", "carousel");
  // news leads the list; the slide already showing (last played, from before the feed came) stays until the next turn
  await expect(widgets(page).locator(".k-pw-slide").nth(0)).toHaveAttribute("data-kind", "news");
  await widgets(page).locator(".k-pw-dot").nth(0).click();
  await expect(current(page)).toHaveAttribute("data-kind", "news");
  await expect(current(page)).toContainText("Kiln news");
  await expect(current(page)).toContainText("Kiln 0.2.0-dev.33.17");
  await expect(current(page)).toContainText("The Shroud clears again over every Flame Altar area");
  await expect(widgets(page).locator(".k-pw-slide")).toHaveCount(2);
  await expect(widgets(page).locator('[data-kind="lastPlayed"] .k-pw-line-dated')).toHaveText(/^Last played: World slot 1 - \S/);
  await expect(widgets(page).locator('[data-kind="lastPlayed"] .k-pw-line')).toHaveAttribute("title", /^World slot 1\nPlayed .+/);
  // one slide for screen readers at a time: the other is aria-hidden and not visible
  await expect(widgets(page).locator('.k-pw-slide[aria-hidden="true"]')).toHaveCount(1);
  await expect(widgets(page).locator('[data-kind="lastPlayed"]')).toBeHidden();
  await expectAboveArch(page);
  const archAfter = (await page.locator(".k-d6-command .k-d6-arch").boundingBox())!;
  expect(archAfter).toEqual(archBefore);
  await page.mouse.move(2, 2);
  await shot(page, "play-widgets-news");
  // What's new opens the notes in the system browser
  await current(page).getByRole("button", { name: "What's new" }).click();
  await expect.poll(() => opened(page)).toContain("https://frostdev.io/kiln/announcements/dev-33-17");
  // the dots pick a slide, arrow keys move between them; Saves opens Saves
  const dots = widgets(page).locator(".k-pw-dot");
  await expect(dots).toHaveCount(2);
  await dots.nth(1).click();
  await expect(current(page)).toHaveAttribute("data-kind", "lastPlayed");
  await expect(dots.nth(1)).toHaveAttribute("aria-current", "true");
  await page.keyboard.press("ArrowLeft");
  await expect(current(page)).toHaveAttribute("data-kind", "news");
  await expect(dots.nth(0)).toBeFocused();
  await page.keyboard.press("ArrowRight");
  await expect(current(page)).toHaveAttribute("data-kind", "lastPlayed");
  await shot(page, "play-widgets-last-played");
  await current(page).getByRole("button", { name: "Saves" }).click();
  await expect(page).toHaveURL(/#\/saves/);
});

test("the feed's widgets: its order, its cards, its targets, and it turns by itself", async ({ page }) => {
  await open(page);
  await setFeed(page, {
    latest,
    widgets: {
      rotateSeconds: 4,
      slides: [
        { id: "jam", type: "card", kicker: "Event", title: "Build jam this weekend", body: "Show us your best base in #showcase.",
          actionLabel: "Details", actionUrl: "https://frostdev.io/kiln" },
        { id: "nexus-only", type: "card", title: "Only for Nexus builds", distributions: ["nexus"] },
        { id: "later", type: "card", title: "Not yet", startsAt: "2099-01-01T00:00:00Z" },
        { id: "unsafe", type: "card", title: "A card with a bad link", actionLabel: "Open", actionUrl: "http://example.com" },
        { id: "video", type: "video", title: "Unknown type" },
        { id: "news", type: "news" },
      ],
    },
  });
  await expect(widgets(page).locator(".k-pw-slide")).toHaveCount(3);
  await expect(current(page)).toHaveAttribute("data-kind", "card");
  await expect(current(page)).toContainText("Event");
  await expect(current(page)).toContainText("Build jam this weekend");
  await expect(current(page)).toContainText("Show us your best base");
  // no lastPlayed slide in this feed's list: the feed decides
  await expect(widgets(page).locator('[data-kind="lastPlayed"]')).toHaveCount(0);
  // a link that is not https is no button at all
  await expect(widgets(page).locator(".k-pw-slide").nth(1)).toContainText("A card with a bad link");
  await expect(widgets(page).locator(".k-pw-slide").nth(1).getByRole("button")).toHaveCount(0);
  await expectAboveArch(page);
  await shot(page, "play-widgets-card");
  await current(page).getByRole("button", { name: "Details" }).click();
  await page.mouse.move(2, 2);
  await page.locator("body").evaluate(() => (document.activeElement as HTMLElement | null)?.blur());
  await expect.poll(() => opened(page)).toContain("https://frostdev.io/kiln");
  test.skip(!(await page.evaluate(() => document.hasFocus())), "the page has no focus in this browser (rotation waits for it)");
  // it turns by itself every rotateSeconds, with the live region off while it turns
  await expect(widgets(page).locator(".k-pw-track")).toHaveAttribute("aria-live", "off");
  await expect(current(page)).toContainText("A card with a bad link", { timeout: 8000 });
  // hover holds it, and the region speaks again while it holds
  await widgets(page).hover();
  await expect(widgets(page).locator(".k-pw-track")).toHaveAttribute("aria-live", "polite");
  const held = await current(page).getAttribute("data-kind");
  await page.waitForTimeout(5000);
  expect(await current(page).getAttribute("data-kind")).toBe(held);
});

/** A 1 x 1 PNG: the sponsored picture, served by the test (no network). */
const PNG = Buffer.from("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==", "base64");

test("a sponsored slide: labelled, its link's domain shown, a Frostdev picture only, the link opened as given", async ({ page }) => {
  // every picture request is recorded: Frostdev's CDN answers here, any other host would be a third party contacted
  const asked: string[] = [];
  await page.route("https://cdn.frostdev.io/**", (route) => { asked.push(route.request().url()); return route.fulfill({ status: 200, contentType: "image/png", body: PNG }); });
  await page.route("https://images.example.com/**", (route) => { asked.push(route.request().url()); return route.abort(); });
  await open(page);
  const sponsor = { id: "host-a", type: "sponsored", title: "Hosting by Example", body: "Kiln servers from $5 a month.", actionLabel: "Visit",
    actionUrl: "https://example-hosting.com/kiln?ref=feed", imageUrl: "https://cdn.frostdev.io/kiln/sponsors/a.png", reserved: true };
  await setFeed(page, { latest, widgets: { rotateSeconds: 30, slides: [
    { id: "news", type: "news" },
    { id: "host-b", type: "sponsored", title: "Second sponsor", imageUrl: "https://images.example.com/b.png" },
    sponsor,
  ] } });
  // news stays first; one sponsored slide only, the reserved one
  await expect(widgets(page).locator(".k-pw-slide")).toHaveCount(2);
  await expect(widgets(page).locator(".k-pw-slide").nth(0)).toHaveAttribute("data-kind", "news");
  await widgets(page).locator(".k-pw-dot").nth(1).click();
  const sp = current(page);
  await expect(sp).toHaveAttribute("data-kind", "sponsored");
  await expect(sp.locator(".k-pw-sp-label")).toHaveText("Sponsored");
  await expect(sp.locator(".k-pw-sp-domain")).toHaveText("example-hosting.com");
  await expect(sp).toContainText("Hosting by Example");
  await expect(sp).toContainText("Kiln servers from $5 a month.");
  await expect(widgets(page)).toHaveAttribute("data-current", "sponsored");
  await expect(sp.getByTestId("play-widget-sponsored-image")).toBeVisible();
  await expectAboveArch(page);
  await page.mouse.move(2, 2);
  await page.waitForTimeout(450); // the cross-fade (0.38 s) settles before the picture
  await shot(page, "play-widgets-sponsored");
  // no tracking: the link opens exactly as the feed gave it, nothing added
  await sp.getByRole("button", { name: "Visit" }).click();
  await expect.poll(async () => (await opened(page)).filter((u) => u.includes("example-hosting"))).toEqual(["https://example-hosting.com/kiln?ref=feed"]);
  // a picture on another host is never asked for: the other sponsor shows without one
  await setFeed(page, { latest, widgets: { rotateSeconds: 30, slides: [
    { id: "news", type: "news" },
    { id: "host-b", type: "sponsored", title: "Second sponsor", imageUrl: "https://images.example.com/b.png" },
  ] } });
  await widgets(page).locator(".k-pw-dot").nth(1).click();
  await expect(current(page)).toContainText("Second sponsor");
  await expect(current(page).locator(".k-pw-sp-label")).toHaveText("Sponsored");
  await expect(current(page).getByTestId("play-widget-sponsored-image")).toHaveCount(0);
  // no link: no domain, no button
  await expect(current(page).locator(".k-pw-sp-domain")).toHaveCount(0);
  await expect(current(page).getByRole("button")).toHaveCount(0);
  await page.waitForTimeout(300);
  expect(asked.filter((u) => !u.startsWith("https://cdn.frostdev.io/"))).toEqual([]);
  // no sponsored slide in the feed: nothing in its place
  await setFeed(page, { latest, widgets: { rotateSeconds: 30, slides: [{ id: "news", type: "news" }] } });
  await expect(widgets(page).locator('[data-kind="sponsored"]')).toHaveCount(0);
  await expect(widgets(page).locator(".k-pw-slide")).toHaveCount(1);
});

test("slides: [] turns the slot off, and a list with nothing for this player collapses it", async ({ page }) => {
  await open(page);
  await setFeed(page, { latest, widgets: { rotateSeconds: 8, slides: [] } });
  await expect(widgets(page)).toHaveCount(0);
  await setFeed(page, { latest, widgets: { rotateSeconds: 8, slides: [{ id: "n", type: "card", title: "Nexus", distributions: ["nexus"] }] } });
  await expect(widgets(page)).toHaveCount(0);
  await setFeed(page, { latest, widgets: { rotateSeconds: 8, slides: [{ id: "news", type: "news" }] } });
  await expect(widgets(page)).toBeVisible();
  // one slide: no dots, nothing turns
  await expect(widgets(page).locator(".k-pw-dot")).toHaveCount(0);
});

test("offline or before the first fetch: no release to show, so last played alone; nothing to say: no box", async ({ page }) => {
  await open(page);
  await setFeed(page, null, { lastError: "network unreachable" });
  await expect(widgets(page)).toBeVisible();
  await expect(widgets(page).locator(".k-pw-slide")).toHaveCount(1);
  await expect(current(page)).toHaveAttribute("data-kind", "lastPlayed");
  await expect(widgets(page).locator(".k-pw-dot")).toHaveCount(0);
  await expectAboveArch(page);
  await shot(page, "play-widgets-offline");
  // the feed lists only news and has no release: nothing to say, so no empty box
  await setFeed(page, { widgets: { rotateSeconds: 8, slides: [{ id: "news", type: "news" }] } });
  await expect(widgets(page)).toHaveCount(0);
});

test("reduced motion: the slides stay put until the player picks one", async ({ page }) => {
  await page.emulateMedia({ reducedMotion: "reduce" });
  await open(page);
  await setFeed(page, { latest, widgets: { rotateSeconds: 4, slides: [{ id: "news", type: "news" }, { id: "lastPlayed", type: "lastPlayed" },
    { id: "sp", type: "sponsored", title: "A sponsor" }] } });
  await widgets(page).locator(".k-pw-dot").nth(0).click();
  await expect(current(page)).toHaveAttribute("data-kind", "news");
  // away from the slot (hover and focus hold it anyway): only reduced motion keeps it still now
  await page.mouse.move(2, 2);
  await page.locator("body").evaluate(() => (document.activeElement as HTMLElement | null)?.blur());
  await page.waitForTimeout(5500);
  await expect(current(page)).toHaveAttribute("data-kind", "news");
  expect(await current(page).evaluate((el) => getComputedStyle(el).transitionDuration)).toBe("0s");
  await widgets(page).locator(".k-pw-dot").nth(1).click();
  await expect(current(page)).toHaveAttribute("data-kind", "lastPlayed");
  // the sponsored slide too: labelled, and its plaque changes without a transition
  await widgets(page).locator(".k-pw-dot").nth(2).click();
  await expect(current(page).locator(".k-pw-sp-label")).toHaveText("Sponsored");
  expect(await widgets(page).evaluate((el) => getComputedStyle(el).transitionDuration.split(",").every((d) => d.trim() === "0s"))).toBe(true);
});

test("short and narrow windows: compact or out of the way, never over the arch", async ({ page }) => {
  await open(page);
  await setFeed(page, { latest });
  for (const size of [{ width: 1920, height: 1080 }, { width: 1280, height: 800 }, { width: 1024, height: 768 }, { width: 1280, height: 720 }, { width: 1024, height: 640 }]) {
    await page.setViewportSize(size);
    const w = widgets(page);
    await expect.poll(async () => (await w.count()) > 0 && (await w.getAttribute("data-size"))).toBeTruthy();
    const fit = await w.getAttribute("data-size");
    if (fit === "none") {
      await expect(w).toBeHidden();
    } else {
      await expect(w).toBeVisible();
      await expectAboveArch(page);
      // last played is one line at every size, and nothing else moves with the box: not the arch, not the dots
      const arch = page.locator(".k-d6-command .k-d6-arch");
      const [before, dot] = [await arch.boundingBox(), await w.locator(".k-pw-dot").nth(0).boundingBox()];
      await w.locator(".k-pw-dot").nth(1).click();
      await expect.poll(async () => Math.round((await w.boundingBox())!.height)).toBe(34);
      expect(await lastLine(page)).toMatchObject({ rows: 1, lineCut: false, savesCut: false });
      expect(await arch.boundingBox()).toEqual(before);
      expect(await w.locator(".k-pw-dot").nth(0).boundingBox()).toEqual(dot);
      await w.locator(".k-pw-dot").nth(0).click();
    }
    await shot(page, `play-widgets-${size.width}x${size.height}-${fit}`);
  }
});

const LAST: Record<string, RegExp> = { en: /^Last played: World slot 1 - \S/, de: /^Zuletzt gespielt: Weltplatz 1/ };
async function language(page: Page, lang: string) {
  await page.evaluate(() => { location.hash = "#/settings"; });
  await page.locator("#st-lang").selectOption(lang);
  await expect.poll(() => page.evaluate(() => document.documentElement.lang)).toBe(lang);
  await page.evaluate(() => { location.hash = "#/"; });
  await expect(page.getByTestId("newlook-play-btn")).toBeVisible();
}
/** The line shown (with the date, or without), and how its parts sit. */
const lastLine = (page: Page) => current(page).locator(".k-pw-line").evaluate((el) => {
  const line = [...el.children].find((c) => getComputedStyle(c).display !== "none") as HTMLElement;
  const name = line.querySelector<HTMLElement>(".k-pw-line-name")!;
  const saves = el.parentElement!.querySelector<HTMLElement>(".k-pw-action > span")!;
  return {
    text: line.textContent!, dated: !!line.querySelector(".k-pw-line-date"), title: (el as HTMLElement).title,
    nameCut: name.scrollWidth > name.clientWidth + 1, nameWidth: name.clientWidth,
    lineCut: line.scrollWidth > el.clientWidth + 1, savesCut: saves.scrollWidth > saves.clientWidth + 1,
    rows: Math.round(line.getBoundingClientRect().height / 22),
  };
});

// 1.0 brought a fourth row (Memory): without the room for it, no box was left above the arch at these two sizes (the
// usual one and the launcher's own first window).
for (const lang of ["en", "de"]) {
  test(`${lang}: the box, the whole arch, Play, the profiles and four rows fit at 1440x900 and 1280x800`, async ({ page }) => {
    await open(page);
    if (lang !== "en") await language(page, lang);
    await setFeed(page, { latest });
    for (const size of [{ width: 1440, height: 900 }, { width: 1280, height: 800 }]) {
      await page.setViewportSize(size);
      await expect(widgets(page)).toHaveAttribute("data-size", /full|compact/);
      for (const [dot, kind] of [[0, "news"], [1, "lastPlayed"]] as const) {
        await widgets(page).locator(".k-pw-dot").nth(dot).click();
        await expect(current(page)).toHaveAttribute("data-kind", kind);
        await expect(widgets(page)).toBeVisible();
        const fit = await widgets(page).getAttribute("data-size");
        await expect.poll(async () => Math.round((await widgets(page).boundingBox())!.height)).toBe(kind === "lastPlayed" ? 34 : fit === "full" ? 80 : 54);
        await expectAboveArch(page);
        const at = await page.locator(".k-d6-command").evaluate((card) => {
          const box = (s: string) => card.querySelector(s)!.getBoundingClientRect();
          const rows = [...card.querySelectorAll<HTMLElement>(".k-d6-stats > *")];
          return {
            cardTop: card.getBoundingClientRect().top, cardBottom: card.getBoundingClientRect().bottom,
            crown: box(".k-arch-frame").top, foot: box(".k-arch-frame").bottom, play: box(".k-d6-launch").top,
            rows: rows.map((r) => Math.round(r.getBoundingClientRect().height)), end: rows.at(-1)!.getBoundingClientRect().bottom,
            memoryLast: !!rows.at(-1)!.matches('[data-testid="play-memory-stat"]'),
            font: parseFloat(getComputedStyle(rows.at(-1)!).fontSize),
            cut: rows.flatMap((r) => [...r.querySelectorAll<HTMLElement>(".k-d6-stat-label, .k-d6-stat-clip")]).filter((e) => e.scrollWidth > e.clientWidth + 1).length,
          };
        });
        expect(at).toMatchObject({ memoryLast: true, cut: 0 });
        expect(at.rows).toHaveLength(4);
        expect(Math.min(...at.rows)).toBeGreaterThanOrEqual(34);
        expect(at.font).toBeGreaterThanOrEqual(14);
        expect(at.crown).toBeGreaterThanOrEqual(at.cardTop);
        expect(at.foot).toBeLessThanOrEqual(at.play + 1);
        expect(at.end).toBeLessThanOrEqual(at.cardBottom);
      }
      const line = await lastLine(page);
      expect(line.text).toMatch(LAST[lang]);
      expect(line).toMatchObject({ rows: 1, lineCut: false, savesCut: false, nameCut: false });
    }
    await page.getByTestId("play-memory-stat").click();
    await expect(page.getByTestId("memory-dialog")).toBeVisible();
  });
}

test("last played with a long world name: the name ends in an ellipsis, with too little room the date goes, label and Saves stay whole", async ({ page }) => {
  const name = "The Grand Embervale Restoration Company of the Northern Highlands";
  await page.goto(`/?lookChoice=new&worldNames=${encodeURIComponent(name)}#/`);
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await setFeed(page, { latest });
  await widgets(page).locator(".k-pw-dot").nth(1).click();
  await expect(current(page)).toHaveAttribute("data-kind", "lastPlayed");
  const wide = await lastLine(page);
  expect(wide.text).toMatch(/^Last played: The Grand .+ - \S/);
  expect(wide).toMatchObject({ dated: true, nameCut: true, lineCut: false, savesCut: false, rows: 1 });
  expect(wide.title).toContain(name);
  // less room (a narrower box stands for a narrow card, a long language or large text): the date goes, the name stays
  await widgets(page).evaluate((el) => { el.style.right = "auto"; el.style.width = "330px"; });
  await expect.poll(async () => (await lastLine(page)).dated).toBe(false);
  const narrow = await lastLine(page);
  expect(narrow.text).toBe(`Last played: ${name}`);
  expect(narrow).toMatchObject({ nameCut: true, lineCut: false, savesCut: false, rows: 1 });
  expect(narrow.nameWidth).toBeGreaterThan(60);
  // and it comes back with the room
  await widgets(page).evaluate((el) => { el.style.right = ""; el.style.width = ""; });
  await expect.poll(async () => (await lastLine(page)).dated).toBe(true);
});

test("a game picker that turns up over the arch (a second install added from Play) is never covered", async ({ page }) => {
  await open(page);
  await setFeed(page, { latest });
  await expect(widgets(page)).toBeVisible();
  // the picker as PlayPage draws it for two installs (absolute at the hero's top right), added without any resize
  await page.locator(".k-d6-command .k-d6-hero").evaluate((hero) => {
    const pick = document.createElement("div");
    pick.className = "k-d6-install-pick";
    pick.innerHTML = "<select aria-label=\"Game\"><option>a</option><option>b</option></select>";
    hero.prepend(pick);
  });
  const pick = page.locator(".k-d6-command .k-d6-install-pick");
  await expect.poll(async () => {
    const w = widgets(page);
    if (await w.isHidden()) return true;
    const a = (await w.boundingBox())!;
    const b = (await pick.boundingBox())!;
    return a.y + a.height <= b.y;
  }).toBe(true);
});
