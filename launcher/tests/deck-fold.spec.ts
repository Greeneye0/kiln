// The Deck's focus (src/deck/focus.ts) in a window whose text is longer than the screen: with up and down alone, every
// control in it is reached, also one that lies under the fold.
import { expect, test, type Page } from "@playwright/test";

type Dir = "up" | "down" | "left" | "right";

/** A window with a scrolling body and two buttons below it. `body`: a control's name, or a text's height in pixels. */
async function open(page: Page, body: (string | number)[]) {
  await page.setViewportSize({ width: 1280, height: 800 });
  await page.goto("/?deck=steamdeck#/");
  await expect(page.locator('[data-deck-screen="home"]')).toBeVisible();
  await page.evaluate((body) => {
    const box = document.createElement("div");
    box.id = "fold";
    box.style.cssText = "position:fixed;left:240px;top:100px;width:800px;height:500px;display:flex;flex-direction:column;gap:20px;z-index:99";
    const button = (name: string) => `<button data-name="${name}" style="height:60px;flex:none">${name}</button>`;
    box.innerHTML = `<div style="flex:1;min-height:0;overflow-y:auto;display:flex;flex-direction:column;gap:12px">${
      body.map((x) => (typeof x === "string" ? button(x) : `<p style="margin:0;height:${x}px;flex:none">Text</p>`)).join("")
    }</div><div style="display:flex;justify-content:flex-end;gap:16px">${button("close")}${button("go")}</div>`;
    document.body.append(box);
  }, body);
}

/** Presses from the control `start` on, and where the focus is after each; a step that leads nowhere says so. All in one
 *  go: the page under this window takes the focus back as soon as it can. */
const walk = (page: Page, start: string, ...dirs: Dir[]) => page.evaluate(async ({ start, dirs }) => {
  const { move } = await import("/src/deck/focus.ts");
  const box = document.getElementById("fold")!;
  box.querySelector<HTMLElement>(`[data-name="${start}"]`)!.focus({ preventScroll: true });
  return dirs.map((d) => (move(box, d) ? (document.activeElement as HTMLElement).dataset.name : "nowhere"));
}, { start, dirs });

const inSight = (page: Page, name: string) => page.evaluate((name) => {
  const el = document.querySelector<HTMLElement>(`#fold [data-name="${name}"]`)!, r = el.getBoundingClientRect(), v = el.parentElement!.getBoundingClientRect();
  return r.top >= v.top - 1 && r.bottom <= v.bottom + 1;
}, name);

test("a window's only control, under the fold: up from the buttons, and down again", async ({ page }) => {
  await open(page, [900, "tick"]);
  expect(await walk(page, "go", "up")).toEqual(["tick"]);
  expect(await inSight(page, "tick")).toBe(true);
  expect(await walk(page, "tick", "down", "right", "up")).toEqual(["close", "go", "tick"]);
});

test("a long text between two controls: down comes to the second before the buttons", async ({ page }) => {
  await open(page, ["first", 900, "tick"]);
  expect(await walk(page, "first", "down")).toEqual(["tick"]);
  expect(await inSight(page, "tick")).toBe(true);
  expect(await walk(page, "tick", "down", "up", "up", "down", "down")).toEqual(["close", "tick", "first", "tick", "close"]);
});

test("from the buttons, the control in sight comes first and leads to the one under the fold", async ({ page }) => {
  await open(page, ["first", 900, "tick"]);
  expect(await walk(page, "close", "up", "down", "down")).toEqual(["first", "tick", "close"]);
});

test("a list goes row by row, and at an edge nothing moves", async ({ page }) => {
  await open(page, ["a", "b", "c", "d", "e", "f", "g", "h", "i"]);
  expect(await walk(page, "a", "up", ...Array<Dir>(9).fill("down"), "down", "right", "right"))
    .toEqual(["nowhere", "b", "c", "d", "e", "f", "g", "h", "i", "close", "nowhere", "go", "nowhere"]);
});
