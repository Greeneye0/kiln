// The step indicator (src/ui/TaskProgress.tsx, styles in src/ui/ui.css "steps"): every state at every size and in the
// places it shows, on the gallery page tests/fixtures/steps-gallery (the real pages are in servers-list.spec.ts; Play's
// boot stages are here, on the real Play page).
//   KILN_DEV_PORT=1521 bun x playwright test tests/step-track.spec.ts
// SHOTS_DIR=<dir> [SHOTS_PREFIX=before|after] keeps screenshots: <prefix>-<section>-<dark|festive>.png (sections at 3x)
// and <prefix>-gallery-<theme>.png (the whole page at 1x, the size a player sees), <prefix>-inapp-play.png (Play's boot stages).
import { expect, test, type Page } from "@playwright/test";
import { mkdirSync } from "node:fs";

const SHOTS = process.env.SHOTS_DIR;
const PREFIX = process.env.SHOTS_PREFIX ?? "after";
const SECTIONS = ["pack-normal", "pack-small", "pips", "tasks", "rows", "stages"];
const THEMES = ["dark", "festive"] as const;
type Theme = (typeof THEMES)[number];

async function open(page: Page, theme: Theme = "dark") {
  await page.goto(`/tests/fixtures/steps-gallery/index.html${theme === "festive" ? "?theme=festive" : ""}`);
  await expect(page.locator("[data-shot]")).toHaveCount(SECTIONS.length);
  await page.evaluate(() => document.fonts.ready);
}
const section = (page: Page, id: string) => page.locator(`[data-shot=${id}]`);
const WAIT = "k-step", RUN = "k-step active", DONE = "k-step done", FAIL = "k-step failed", CANCEL = "k-step canceled";

// the gallery's rows: waiting, step 1 running, step 2 running, step 3 running, all done, failed at 2, canceled at 2
const ROWS = [[WAIT, WAIT, WAIT], [RUN, WAIT, WAIT], [DONE, RUN, WAIT], [DONE, DONE, RUN], [DONE, DONE, DONE], [DONE, FAIL, WAIT], [DONE, CANCEL, WAIT]];

for (const id of ["pack-normal", "pack-small"]) {
  test(`${id}: every state, step by step`, async ({ page }) => {
    await open(page);
    const rows = section(page, id).locator(".g-row");
    await expect(rows).toHaveCount(ROWS.length);
    for (const [r, want] of ROWS.entries()) await expect(rows.nth(r).locator(".k-step")).toHaveClass(want);
  });
}

test("sizes: full size 28x8, small 10x5, and a pip stands wherever its place puts it", async ({ page }) => {
  await open(page);
  const size = async (sel: string) => { const b = await page.locator(sel).first().boundingBox(); return [Math.round(b!.width), Math.round(b!.height)]; };
  expect(await size("[data-shot=pack-normal] .k-step")).toEqual([28, 8]);
  expect(await size("[data-shot=pack-small] .k-step")).toEqual([10, 5]);
  // the wizard's list: a short bar left of the step's name; the stage track: the stage's own top bar
  expect(await size("[data-shot=pips] .k-wiz-pip .k-step")).toEqual([22, 6]);
  const stage = await section(page, "stages").locator(".k-strack li").first().boundingBox();
  const bar = await section(page, "stages").locator(".k-strack li .k-step").first().boundingBox();
  expect(Math.round(bar!.width)).toBe(Math.round(stage!.width));
  expect(Math.round(bar!.height)).toBe(6);
  // Play's boot stages: the mark runs the width of the stage's name
  const boot = section(page, "stages").locator(".k-boot li").nth(2);
  expect(Math.round((await boot.locator(".k-step").boundingBox())!.width)).toBe(Math.round((await boot.boundingBox())!.width));
});

test("a track with a label is a progress bar that says its step; one without is decoration", async ({ page }) => {
  await open(page);
  // decoration: hidden from assistive technology, no role
  for (const id of ["pack-normal", "pack-small", "stages"]) await expect(section(page, id).locator(".k-steps").first()).toHaveAttribute("aria-hidden", "true");
  await expect(section(page, "pack-normal").getByRole("progressbar")).toHaveCount(0);
  await expect(section(page, "rows").getByRole("progressbar")).toHaveCount(2);
  const row = section(page, "rows").getByRole("progressbar");
  await expect(row.first()).toHaveAttribute("aria-label", "Install Kiln 0.2.0-dev.30.4");
  await expect(row.first()).toHaveAttribute("aria-valuetext", "Step 2 of 3");
  await expect(row.first()).toHaveAttribute("aria-valuenow", "1");
  await expect(row.first()).toHaveAttribute("aria-valuemax", "3");
  await expect(row.nth(1)).toHaveAttribute("aria-valuetext", "Step 1 of 5");
  // the tooltip is on a presentational wrapper: a title on the bar itself would be read after its value, which says the same
  await expect(row.first()).not.toHaveAttribute("title");
  const tip = section(page, "rows").locator(".k-steps-tip").first();
  await expect(tip).toHaveAttribute("title", "Step 2 of 3");
  await expect(tip).toHaveAttribute("role", "presentation");
  // the tray button's and the activity head's tracks sit inside text and a button: decoration
  await expect(section(page, "rows").locator(".k-tray-btn [role=progressbar]")).toHaveCount(0);
});

test("a task's track follows its progress and its end: failed and canceled keep the step they stopped at", async ({ page }) => {
  await open(page);
  const tasks = section(page, "tasks").locator(".k-task");
  await expect(tasks).toHaveCount(6);
  // 15%, 55%, no progress yet (the steps walk along: one of them runs), done, failed at 55%, canceled at 30%
  await expect(tasks.nth(0).locator(".k-step")).toHaveClass([RUN, WAIT, WAIT]);
  await expect(tasks.nth(1).locator(".k-step")).toHaveClass([DONE, RUN, WAIT]);
  await expect(tasks.nth(2).locator(".k-step.active")).toHaveCount(1);
  await expect(tasks.nth(3).locator(".k-step")).toHaveClass([DONE, DONE, DONE]);
  await expect(tasks.nth(4).locator(".k-step")).toHaveClass([DONE, FAIL, WAIT]);
  await expect(tasks.nth(5).locator(".k-step")).toHaveClass([CANCEL, WAIT, WAIT]);
  // tasks have a fraction, not real steps: named by the task, no "step n of m" claimed
  const bar = tasks.nth(1).getByRole("progressbar");
  await expect(bar).toHaveAttribute("aria-label", "Cooking mods");
  // ... but the task's own fraction is the bar's value
  await expect(bar).toHaveAttribute("aria-valuenow", "55");
  await expect(bar).toHaveAttribute("aria-valuemax", "100");
  for (const a of ["aria-valuetext", "title"]) await expect(bar).not.toHaveAttribute(a);
  await expect(tasks.nth(1).locator(".k-steps-tip")).toHaveCount(0);
  // no fraction yet: no value at all (an indeterminate bar)
  await expect(tasks.nth(2).getByRole("progressbar")).not.toHaveAttribute("aria-valuenow");
  await expect(tasks.nth(4)).toHaveAttribute("aria-label", "Installing Kiln: Failed");
});

for (const theme of THEMES) {
  test(`the colours are the launcher's own tokens, and failed is a strong red, not the salmon of the text (${theme})`, async ({ page }) => {
    await open(page, theme);
    const fill = (cls: string) => section(page, "pack-normal").locator(`.${cls.split(" ").join(".")} > i`).first().evaluate((el) => getComputedStyle(el).backgroundColor);
    // the season's look re-tints ember and gold (festive.css); the rest comes from tokens.css
    expect(await fill("k-step active")).toBe(theme === "festive" ? "rgb(255, 127, 60)" : "rgb(255, 143, 69)");
    expect(await fill("k-step done")).toBe("rgb(233, 169, 28)");
    // failed: a strong red, far from the error red the words use (#ff7d66, a light salmon next to the ember)
    expect(await fill("k-step failed")).toBe("rgb(224, 48, 31)");
    const rgb = (c: string) => c.match(/\d+/g)!.map(Number);
    const [r, g, b] = rgb(await fill("k-step failed"));
    expect(r - Math.max(g, b)).toBeGreaterThan(150); // red, not orange or salmon
    expect(g / r).toBeLessThan(0.25);
    // canceled has no fill, and no red anywhere: its edge and its dash are the muted grey of secondary text
    const canceled = section(page, "pack-normal").locator(".k-step.canceled").first();
    expect(await canceled.locator("> i").evaluate((el) => el.getBoundingClientRect().width)).toBe(0);
    expect(await canceled.evaluate((el) => getComputedStyle(el, "::before").backgroundColor)).toBe("rgb(171, 150, 130)");
    expect(await canceled.evaluate((el) => getComputedStyle(el, "::after").boxShadow)).toContain("rgb(171, 150, 130)");
  });
}

// the five states of one pip, in the gallery's "One step" section: pending, active, done, failed, canceled
const PIP_STATES = ["pending", "active", "done", "failed", "canceled"] as const;
const pipOf = (page: Page, state: (typeof PIP_STATES)[number]) => section(page, "pips").locator(".g-pips .k-step").nth(PIP_STATES.indexOf(state));

test("the states differ by shape, not only by hue: the same in greyscale and to a colour-blind eye", async ({ page }) => {
  await open(page);
  // what a pip shows: how much of the channel is filled, and the mark on it (a cross, a dash, none)
  const look = (state: (typeof PIP_STATES)[number]) => pipOf(page, state).evaluate((el) => {
    const w = el.getBoundingClientRect().width, fill = el.querySelector("i")!.getBoundingClientRect().width;
    const mark = getComputedStyle(el, "::before");
    return { fill: Math.round((fill / w) * 100) / 100, mark: mark.content === "none" || mark.content === "normal" ? "none" : mark.backgroundImage !== "none" ? "cross" : "dash" };
  });
  const looks = Object.fromEntries(await Promise.all(PIP_STATES.map(async (s) => [s, await look(s)])));
  expect(looks).toEqual({
    pending: { fill: 0, mark: "none" },
    active: { fill: 0.58, mark: "none" },
    done: { fill: 1, mark: "none" },
    failed: { fill: 1, mark: "cross" },
    canceled: { fill: 0, mark: "dash" },
  });
  expect(new Set(Object.values(looks).map((l) => `${l.fill} ${l.mark}`)).size).toBe(5);
  // the two fills that are alike in grey (ember and gold, both bright) differ by length; the failed one is dark besides
  const lum = (state: (typeof PIP_STATES)[number]) => pipOf(page, state).locator("> i").evaluate((el) => {
    const [r, g, b] = getComputedStyle(el).backgroundColor.match(/\d+/g)!.map((v) => Number(v) / 255);
    return 0.2126 * r + 0.7152 * g + 0.0722 * b;
  });
  const [ember, gold, red] = [await lum("active"), await lum("done"), await lum("failed")];
  expect(Math.abs(red - ember)).toBeGreaterThan(0.2);
  expect(Math.abs(red - gold)).toBeGreaterThan(0.2);
  // the cross is a light mark on the red, and sits whole inside the pip at every size
  for (const id of ["pack-normal", "pack-small"]) {
    const failed = section(page, id).locator(".k-step.failed").first();
    const [pip, cross] = await failed.evaluate((el) => {
      const box = el.getBoundingClientRect(), m = getComputedStyle(el, "::before");
      return [{ w: box.width, h: box.height }, { w: parseFloat(m.width), h: parseFloat(m.height) }];
    });
    expect(cross.w).toBe(cross.h);
    expect(cross.h).toBeLessThanOrEqual(pip.h);
    expect(cross.h).toBeGreaterThanOrEqual(pip.h - 3);
  }
});

test("a waiting step's edge has 3:1 of contrast on the surfaces it stands on (WCAG 1.4.11)", async ({ page }) => {
  await open(page);
  const lin = (v: number) => { v /= 255; return v <= 0.03928 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4; };
  const lum = ([r, g, b]: number[]) => 0.2126 * lin(r) + 0.7152 * lin(g) + 0.0722 * lin(b);
  const over = (fg: number[], a: number, bg: number[]) => fg.map((c, i) => c * a + bg[i] * (1 - a));
  const ratio = (a: number[], b: number[]) => { const [x, y] = [lum(a), lum(b)].sort((p, q) => q - p); return (x + 0.05) / (y + 0.05); };
  const nums = (css: string) => (css.match(/[\d.]+/g) ?? []).map(Number);
  const info = await pipOf(page, "pending").evaluate((el) => {
    const root = getComputedStyle(document.documentElement);
    return { rim: getComputedStyle(el, "::after").boxShadow, well: getComputedStyle(el).backgroundImage,
      surfaces: { "Soot 2": root.getPropertyValue("--k-bg-2"), "Soot 3": root.getPropertyValue("--k-bg-3"), warm: root.getPropertyValue("--k-warm-2") } };
  });
  const [rr, rg, rb, ra] = nums(info.rim.split(")")[0]);
  const wellStops = [...info.well.matchAll(/rgba?\([^)]*\)/g)].map((m) => nums(m[0]));
  const hex = (h: string) => { const t = h.trim().replace("#", ""); return [0, 2, 4].map((i) => parseInt(t.slice(i, i + 2), 16)); };
  const soot2 = hex(info.surfaces["Soot 2"]), soot3 = hex(info.surfaces["Soot 3"]);
  const [wr, wg, wb, wa] = nums(info.surfaces.warm);
  const surfaces = { "Soot 2": soot2, "Soot 3": soot3, "the hover tint on Soot 3": over([wr, wg, wb], wa, soot3) };
  for (const [name, surface] of Object.entries(surfaces)) {
    // the rim is drawn over the channel's own well (a dark glass over the surface)
    const well = wellStops.map(([r, g, b, a]) => over([r, g, b], a, surface));
    const wellMid = well[0].map((v, i) => (v + well[well.length - 1][i]) / 2);
    const rim = over([rr, rg, rb], ra, wellMid);
    expect(ratio(rim, surface), `the waiting step's edge on ${name}`).toBeGreaterThanOrEqual(3);
  }
});

test("forced colours: a box-shadow is not drawn there, so every step keeps its edge as a border, and failed and canceled keep their mark", async ({ page }) => {
  await open(page);
  await page.emulateMedia({ forcedColors: "active" });
  for (const state of PIP_STATES) {
    const pip = pipOf(page, state);
    expect(await pip.evaluate((el) => getComputedStyle(el).borderTopWidth), state).toBe("1px");
    expect(await pip.evaluate((el) => getComputedStyle(el).boxShadow), state).toBe("none");
  }
  expect(await pipOf(page, "failed").evaluate((el) => getComputedStyle(el, "::before").content)).toContain("\u00d7");
  expect(await pipOf(page, "canceled").evaluate((el) => getComputedStyle(el, "::before").backgroundColor)).not.toBe("rgba(0, 0, 0, 0)");
  // a running step is part-filled, a done one whole, as without forced colours
  const frac = (state: (typeof PIP_STATES)[number]) => pipOf(page, state).evaluate((el) => el.querySelector("i")!.getBoundingClientRect().width / (el.clientWidth || 1));
  expect(await frac("active")).toBeLessThan(0.7);
  expect(await frac("done")).toBeGreaterThanOrEqual(0.99);
});

test("the track takes no room of its own: the tray button is as tall as its label", async ({ page }) => {
  await open(page);
  const btn = await section(page, "rows").locator(".k-tray-btn").boundingBox();
  const label = await section(page, "rows").locator(".k-tray-btn .k-sc").boundingBox();
  // the button's padding is 4 px above and below its label
  expect(btn!.height).toBeLessThanOrEqual(label!.height + 8 + 1);
});

test("the running step animates (a sheen); reduced motion stops it and the fills' transitions", async ({ page }) => {
  await open(page);
  const sheen = (p: Page) => section(p, "pack-normal").locator(".k-step.active > i").first().evaluate((el) => getComputedStyle(el, "::after").animationName);
  const fade = (p: Page) => section(p, "pack-normal").locator(".k-step.done > i").first().evaluate((el) => getComputedStyle(el).transitionDuration);
  expect(await sheen(page)).toBe("k-step-sheen");
  expect(await fade(page)).toContain("0.6");
  await page.emulateMedia({ reducedMotion: "reduce" });
  expect(await sheen(page)).toBe("none");
  expect(await fade(page)).toMatch(/^0s/);
  // still told apart without motion: the running step is lit (glow), the done one is not
  const glow = (cls: string) => section(page, "pack-normal").locator(`.${cls}`).first().evaluate((el) => getComputedStyle(el).boxShadow);
  expect(await glow("k-step.active")).not.toBe(await glow("k-step.done"));
});

test("Play's boot stages: the steps before the running one are done, the ones after wait (the real Play page)", async ({ page }) => {
  await page.goto("/#/");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await expect(page.locator(".k-head-state")).toHaveText("Stopped");
  await page.getByRole("button", { name: "Without mods", exact: true }).click();
  // the stages show from the press until the game has booted (the mock's game takes a second or two): wait for the game's
  // stage (Steam is over, Kiln and the mods are still to come), and read everything at that instant
  const boot = page.locator(".k-boot");
  await expect(boot.locator("li").nth(1).locator(".k-step.active")).toBeVisible({ timeout: 4000 });
  const now = await boot.evaluate((ol) => [...ol.querySelectorAll("li")].map((li) => {
    const bar = li.querySelector(".k-step")!.getBoundingClientRect();
    return { state: li.querySelector(".k-step")!.className.replace("k-step", "").trim() || "pending", current: li.getAttribute("aria-current"), barW: Math.round(bar.width), liW: Math.round(li.getBoundingClientRect().width) };
  }));
  if (SHOTS) {
    mkdirSync(SHOTS, { recursive: true });
    await page.locator(".k-hero-state").screenshot({ path: `${SHOTS}/${PREFIX}-inapp-play.png` });
  }
  expect(now).toHaveLength(4);
  // one step each: the one before the running stage done, the running one lit and marked for a screen reader, the rest waiting
  expect(now.map((n) => n.state)).toEqual(["done", "active", "pending", "pending"]);
  expect(now.map((n) => n.current)).toEqual([null, "step", null, null]);
  // each mark runs the width of its stage's name
  for (const n of now) expect(n.barW).toBe(n.liW);
});

if (SHOTS) {
  for (const theme of THEMES) {
    test.describe(`screenshots, ${theme}`, () => {
      test.use({ viewport: { width: 1700, height: 1000 } });
      test(`1x`, async ({ page }) => {
        mkdirSync(SHOTS, { recursive: true });
        await open(page, theme);
        await page.waitForTimeout(500);
        await page.locator(".g-root").screenshot({ path: `${SHOTS}/${PREFIX}-gallery-${theme}.png` });
      });
    });
    test.describe(`screenshots of the sections, ${theme}`, () => {
      test.use({ viewport: { width: 1700, height: 1000 }, deviceScaleFactor: 3 });
      test(`3x`, async ({ page }) => {
        mkdirSync(SHOTS, { recursive: true });
        await open(page, theme);
        await page.waitForTimeout(500);
        for (const s of SECTIONS) await section(page, s).screenshot({ path: `${SHOTS}/${PREFIX}-${s}-${theme}.png` });
      });
    });
  }
}
