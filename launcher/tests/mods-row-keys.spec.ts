// 0.2.0-dev.33.23 (HadToRegister): after a mouse click on a mod, Up/Down go through the Mods list one mod at a time
// (Home/End to the first/last), the list scrolling to keep that row in sight, in both looks. Before, it worked only
// when the click landed on the mod's name: a click anywhere else on the row (its background, its note line, its kind
// badge, the icon of a game-folder mod) left the keyboard focus on the page, so Down scrolled the list like its scroll
// bar ("it seems to work randomly"). With the details panel open (a click on a row opens it) the panel follows the
// row the keys go to. Text fields keep their own arrows. Browser mock (src/api/mock.ts), Chromium.
import { expect, test, type Locator, type Page } from "@playwright/test";

type Mock = {
  addLibraryMod: (kind: string, m: Record<string, unknown>) => unknown;
  profileMod: (profile: string, ref: unknown, enabled?: boolean) => void;
};

/** The launcher in `look` with `count` more mods in the active profile ("Row Mod 00"...), on the Mods list. */
async function open(page: Page, look: "new" | "classic", count: number, density?: "compact") {
  if (density) await page.addInitScript((d) => localStorage.setItem("kiln.modDensity", d), density);
  await page.goto(`/?look=${look}#/about`);
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await page.waitForFunction(() => !!(window as unknown as { __kilnMock?: Mock }).__kilnMock);
  await page.evaluate((n) => {
    const m = (window as unknown as { __kilnMock: Mock }).__kilnMock;
    for (let i = 0; i < n; i++) {
      const id = String(i).padStart(2, "0");
      m.profileMod("ember-run", m.addLibraryMod("kiln", { id: `row-mod-${id}`, name: `Row Mod ${id}`, version: "1.0.0", side: "both" }));
    }
    location.hash = "#/";
  }, count);
  await expect(rowAt(page, 0)).toBeVisible({ timeout: 10_000 });
  await settle(page);
}

/** The rows' entrance (they rise in) and fades over: a point measured on a row is where the click lands. */
const settle = (page: Page) => page.evaluate(() => Promise.all(document.getAnimations()
  .filter((a) => Number.isFinite(Number(a.effect?.getComputedTiming().endTime))).map((a) => a.finished.catch(() => null))));

const list = (page: Page) => page.locator("ul.k-mods-list");
const rowAt = (page: Page, pos: number) => list(page).locator(`li.k-mod[data-pos="${pos}"]`);
const rowCount = (page: Page) => page.evaluate(() => {
  const first = document.querySelector("ul.k-mods-list li.k-mod");
  const size = Number(first?.getAttribute("aria-setsize"));
  return Number.isFinite(size) && size > 0 ? size : document.querySelectorAll("ul.k-mods-list li.k-mod").length;
});

/** Where the keyboard focus is: its row's position (null outside a row), whether that row is in sight in every scroller
 *  around it and in the window, and the row's mod name. */
const focus = (page: Page) => page.evaluate(() => {
  const li = document.activeElement?.closest<HTMLElement>("ul.k-mods-list li.k-mod");
  if (!li) return { pos: null as number | null, seen: false, name: null as string | null, tag: document.activeElement?.tagName ?? null };
  const r = li.getBoundingClientRect();
  let seen = r.top >= -1 && r.bottom <= innerHeight + 1;
  for (let p = li.parentElement; p; p = p.parentElement) {
    const o = getComputedStyle(p).overflowY;
    if (o !== "auto" && o !== "scroll" && o !== "hidden") continue;
    const v = p.getBoundingClientRect();
    if (r.top < v.top - 1 || r.bottom > v.bottom + 1) seen = false;
  }
  const name = li.querySelector("button.k-mod-name")?.textContent?.trim() ?? null;
  return { pos: Number(li.dataset.pos), seen, name, tag: document.activeElement?.tagName ?? null };
});

/** A real mouse click at a point of `row` where `pick` says the element under the pointer is right (scanned on a grid). */
async function clickWhere(page: Page, row: Locator, pick: string) {
  // the pointer over the row first: its checkbox shows on hover
  await row.hover({ position: { x: 4, y: 4 } });
  await settle(page);
  if (!["background", "text", "sub", "kind"].includes(pick)) {
    // a control: the middle of its box (the checkbox sits in the gutter, outside the row's box)
    const box = await row.locator(pick).first().boundingBox();
    expect(box, `the row's ${pick}`).not.toBeNull();
    await page.mouse.click(box!.x + box!.width / 2, box!.y + box!.height / 2);
    return;
  }
  const at = await row.evaluate((li, how) => {
    const r = li.getBoundingClientRect();
    for (let y = r.top + 2; y < r.bottom - 1; y += 2) {
      for (let x = r.left + 2; x < r.right - 2; x += 4) {
        const el = document.elementFromPoint(x, y) as HTMLElement | null;
        if (!el || !li.contains(el)) continue;
        const ok = how === "background" ? el === li
          : how === "text" ? el.matches(".k-mod-text")
          : how === "sub" ? !!el.closest(".k-d6-mod-sub, .k-mod-ver") && !el.closest("button, a")
          : !!el.closest(".k-mod-kind");
        if (ok) return { x, y };
      }
    }
    return null;
  }, pick);
  expect(at, `a point on the row for ${pick}`).not.toBeNull();
  await page.mouse.click(at!.x, at!.y);
}

const press = async (page: Page, key: string, times = 1) => { for (let i = 0; i < times; i++) await page.keyboard.press(key); };
const detailTitle = (page: Page) => page.getByTestId("mod-details").locator(".k-mod-detail-title");

test.describe("Mods list: Up/Down after a mouse click (HadToRegister, 33.23)", () => {
  // the headline: a plain click on a mod, then Down, with no other key first (HadToRegister had to press Right Arrow
  // before Up/Down went mod by mod)
  test("click a mod, then Down: the name has the keyboard and Down goes to the next mod; the keys are the list's", async ({ page }) => {
    await open(page, "new", 12);
    // the keys the list handles are default-prevented (nothing else, a caret or the scroller, moves with them)
    await page.evaluate(() => {
      const w = window as unknown as { keyLog: { key: string; prevented: boolean }[] };
      w.keyLog = [];
      window.addEventListener("keydown", (e) => w.keyLog.push({ key: e.key, prevented: e.defaultPrevented }));
    });
    await clickWhere(page, rowAt(page, 2), "button.k-mod-name");
    expect(await page.evaluate(() => (document.activeElement as HTMLElement).matches('li.k-mod[data-pos="2"] button.k-mod-name'))).toBe(true);
    await press(page, "ArrowDown");
    await expect.poll(async () => (await focus(page)).pos).toBe(3);
    await clickWhere(page, rowAt(page, 5), "background");
    expect(await page.evaluate(() => (document.activeElement as HTMLElement).matches('li.k-mod[data-pos="5"] button.k-mod-name'))).toBe(true);
    await press(page, "ArrowDown");
    await press(page, "ArrowUp");
    await press(page, "End");
    await press(page, "Home");
    await press(page, "ArrowUp"); // held on the first row
    await expect.poll(async () => (await focus(page)).pos).toBe(0);
    const log = await page.evaluate(() => (window as unknown as { keyLog: { key: string; prevented: boolean }[] }).keyLog);
    expect(log.length).toBe(6);
    expect(log.every((k) => k.prevented)).toBe(true);
    // nothing in a row takes a text caret or the focus but its controls: no editable text, no tabindex on a non-control,
    // and the row itself is not focusable (its outline is :focus-within, from the control that has the focus)
    expect(await list(page).evaluate((ul) => ({
      editable: ul.querySelectorAll("[contenteditable]:not([contenteditable='false'])").length,
      tabbable: [...ul.querySelectorAll("[tabindex]")].filter((el) => !el.matches("button, a, input, select, textarea")).length,
      rowFocusable: [...ul.querySelectorAll("li.k-mod")].some((li) => li.hasAttribute("tabindex")),
    }))).toEqual({ editable: 0, tabbable: 0, rowFocusable: false });
  });

  test("where a click does not focus a button (WebKit on Linux and macOS), a click still gives the row the keyboard", async ({ page }) => {
    await open(page, "new", 12);
    // WebKit's rule, in Chromium: a pointer press never moves the focus
    await page.evaluate(() => document.addEventListener("mousedown", (e) => e.preventDefault(), true));
    await clickWhere(page, rowAt(page, 1), "button.k-mod-name");
    expect(await page.evaluate(() => (document.activeElement as HTMLElement).matches('li.k-mod[data-pos="1"] button.k-mod-name'))).toBe(true);
    await expect(page.getByTestId("mod-details")).toBeVisible();
    await press(page, "ArrowDown", 2);
    await expect.poll(async () => (await focus(page)).pos).toBe(3);
    await expect(detailTitle(page)).toHaveText((await focus(page)).name!);
    await clickWhere(page, rowAt(page, 6), "button.k-mod-switch");
    expect(await page.evaluate(() => (document.activeElement as HTMLElement).matches('li.k-mod[data-pos="6"] button.k-mod-switch'))).toBe(true);
    await press(page, "ArrowUp");
    await expect.poll(async () => (await focus(page)).pos).toBe(5);
    // (the kind badge is hidden beside the open panel: the version text is the click outside a control here)
    await clickWhere(page, rowAt(page, 8), "sub");
    await press(page, "ArrowDown");
    await expect.poll(async () => (await focus(page)).pos).toBe(9);
  });

  // every kind of place a click can land on a row: the arrows go on from that row
  for (const [what, pick] of [
    ["the name", "button.k-mod-name"],
    ["the row's background", "background"],
    ["the row's text column, beside the name", "text"],
    ["the version line", "sub"],
    ["the kind badge", "kind"],
    ["the switch", "button.k-mod-switch"],
    ["the checkbox", "button.k-mod-check"],
  ] as const) {
    test(`Hearth Dusk: a click on ${what}, then Down ×3 and Up`, async ({ page }) => {
      await open(page, "new", 12);
      await clickWhere(page, rowAt(page, 2), pick);
      await press(page, "ArrowDown", 3);
      await expect.poll(async () => (await focus(page)).pos).toBe(5);
      expect((await focus(page)).seen).toBe(true);
      await press(page, "ArrowUp");
      await expect.poll(async () => (await focus(page)).pos).toBe(4);
      expect((await focus(page)).seen).toBe(true);
      // the details panel (opened by a click on the row) shows the row the keys went to
      if (await page.getByTestId("mod-details").count()) await expect(detailTitle(page)).toHaveText((await focus(page)).name!);
    });
  }

  test("Hearth Dusk: Home and End after a click on the row, and the list scrolls to them", async ({ page }) => {
    await open(page, "new", 40);
    const size = await rowCount(page);
    await clickWhere(page, rowAt(page, 1), "background");
    await press(page, "End");
    await expect.poll(async () => (await focus(page)).pos).toBe(size - 1);
    expect((await focus(page)).seen).toBe(true);
    await press(page, "Home");
    await expect.poll(async () => (await focus(page)).pos).toBe(0);
    expect((await focus(page)).seen).toBe(true);
  });

  test("the details panel a click opened follows the keys; its own buttons hand Up/Down back to the list", async ({ page }) => {
    await open(page, "new", 12, "compact");
    await clickWhere(page, rowAt(page, 1), "button.k-mod-name");
    await expect(page.getByTestId("mod-details")).toBeVisible();
    const first = (await focus(page)).name!;
    await expect(detailTitle(page)).toHaveText(first);
    await press(page, "ArrowDown", 4);
    await expect.poll(async () => (await focus(page)).pos).toBe(5);
    const now = await focus(page);
    expect(now.seen).toBe(true);
    await expect(detailTitle(page)).toHaveText(now.name!);
    await expect(rowAt(page, 5).locator("button.k-mod-name")).toHaveAttribute("aria-expanded", "true");
    await expect(rowAt(page, 1).locator("button.k-mod-name")).toHaveAttribute("aria-expanded", "false");
    await press(page, "Home");
    await expect.poll(async () => (await focus(page)).pos).toBe(0);
    await expect(detailTitle(page)).toHaveText((await focus(page)).name!);

    // a click on the row background opens the panel the same way
    await clickWhere(page, rowAt(page, 3), "background");
    await expect(detailTitle(page)).toHaveText((await rowAt(page, 3).locator("button.k-mod-name").textContent())!.trim());
    await press(page, "ArrowDown", 2);
    await expect.poll(async () => (await focus(page)).pos).toBe(5);
    await expect(detailTitle(page)).toHaveText((await focus(page)).name!);

    // from a button of the panel (no arrows of its own): Down goes to the row after the one the panel shows
    await page.getByTestId("mod-details-toggle").focus();
    await press(page, "ArrowDown");
    await expect.poll(async () => (await focus(page)).pos).toBe(6);
    await expect(detailTitle(page)).toHaveText((await focus(page)).name!);

    // Escape closes the panel and the focus stays on the row
    await press(page, "Escape");
    await expect(page.getByTestId("mod-details")).toHaveCount(0);
    expect((await focus(page)).pos).toBe(6);
  });

  test("a text field keeps its arrows: the search box, and a field in the details panel", async ({ page }) => {
    await open(page, "new", 12);
    await clickWhere(page, rowAt(page, 2), "background");
    await expect(page.getByTestId("mod-details")).toBeVisible();
    const shown = await detailTitle(page).textContent();
    // a field inside the panel (the panel has none of its own today: one is put there, the list's key handling is the
    // same for every field)
    await page.getByTestId("mod-details").evaluate((panel) => {
      const input = document.createElement("input");
      input.id = "probe-field";
      input.value = "abcdef";
      panel.appendChild(input);
    });
    const field = page.locator("#probe-field");
    await field.focus();
    await press(page, "End");
    await press(page, "ArrowDown");
    await press(page, "Home");
    await press(page, "ArrowUp");
    await expect(field).toBeFocused();
    expect(await field.evaluate((el: HTMLInputElement) => el.selectionStart)).toBe(0);
    await expect(detailTitle(page)).toHaveText(shown!);

    // the search box: typing and its caret keys stay in it
    const search = page.getByPlaceholder("Search mods");
    if (!(await search.isVisible())) await page.locator(".k-d6-search-open").click();
    await search.click();
    await page.keyboard.type("Row");
    await press(page, "Home");
    await press(page, "ArrowDown");
    await press(page, "ArrowUp");
    await page.keyboard.type("x");
    await expect(search).toBeFocused();
    await expect(search).toHaveValue("xRow");
  });

  test("Classic: a click on the row, then Down/Up/Home/End go row by row, and Up/Down outside the list still scroll", async ({ page }) => {
    await open(page, "classic", 30);
    const size = await rowCount(page);
    // Classic rows show no bare background: the version text (no control) is the click outside the name
    await clickWhere(page, rowAt(page, 2), "sub");
    await press(page, "ArrowDown", 3);
    await expect.poll(async () => (await focus(page)).pos).toBe(5);
    expect((await focus(page)).seen).toBe(true);
    await press(page, "ArrowUp");
    await expect.poll(async () => (await focus(page)).pos).toBe(4);
    await press(page, "End");
    await expect.poll(async () => (await focus(page)).pos).toBe(size - 1);
    expect((await focus(page)).seen).toBe(true);
    await press(page, "Home");
    await expect.poll(async () => (await focus(page)).pos).toBe(0);
    expect((await focus(page)).seen).toBe(true);
    // a click on the name too (Classic had no row keys at all)
    await clickWhere(page, rowAt(page, 6), "button.k-mod-name");
    await press(page, "ArrowDown", 2);
    await expect.poll(async () => (await focus(page)).pos).toBe(8);

    // focus outside the list: the arrows are the page's (nothing in the list takes them, none is default-prevented)
    await page.evaluate(() => {
      (document.activeElement as HTMLElement | null)?.blur();
      const w = window as unknown as { keyLog: { key: string; prevented: boolean }[] };
      w.keyLog = [];
      window.addEventListener("keydown", (e) => w.keyLog.push({ key: e.key, prevented: e.defaultPrevented }));
    });
    await press(page, "ArrowDown");
    await press(page, "End");
    expect((await focus(page)).pos).toBeNull();
    const log = await page.evaluate(() => (window as unknown as { keyLog: { key: string; prevented: boolean }[] }).keyLog);
    expect(log).toEqual([{ key: "ArrowDown", prevented: false }, { key: "End", prevented: false }]);
  });

  test("a long virtual list: fast repeated keys lose none, and the row is scrolled in and focused", async ({ page }) => {
    await open(page, "new", 80, "compact");
    const size = await rowCount(page);
    expect(size).toBeGreaterThan(80);
    await expect(list(page).locator(".k-mods-virtual")).toHaveCount(1);
    await clickWhere(page, rowAt(page, 1), "background");
    for (let i = 0; i < 45; i++) await page.keyboard.press("ArrowDown", { delay: 0 });
    await expect.poll(async () => (await focus(page)).pos).toBe(46);
    expect((await focus(page)).seen).toBe(true);
    await expect(detailTitle(page)).toHaveText((await focus(page)).name!);
    for (let i = 0; i < 20; i++) await page.keyboard.press("ArrowUp", { delay: 0 });
    await expect.poll(async () => (await focus(page)).pos).toBe(26);
    expect((await focus(page)).seen).toBe(true);
    await press(page, "End");
    await expect.poll(async () => (await focus(page)).pos).toBe(size - 1);
    expect((await focus(page)).seen).toBe(true);
  });

  test("a virtual list scrolled away from the clicked row keeps its focus: Down goes on from that row", async ({ page }) => {
    await open(page, "new", 80, "compact");
    await clickWhere(page, rowAt(page, 3), "button.k-mod-name");
    await press(page, "Escape"); // the panel closed: the list has its full height
    expect((await focus(page)).pos).toBe(3);
    // the wheel takes the list far from the row (the virtual list would recycle its node)
    await list(page).hover();
    for (let i = 0; i < 6; i++) await page.mouse.wheel(0, 900);
    await expect.poll(() => list(page).evaluate((el) => el.scrollTop)).toBeGreaterThan(1500);
    await expect.poll(async () => (await focus(page)).pos).toBe(3);
    await press(page, "ArrowDown");
    await expect.poll(async () => (await focus(page)).pos).toBe(4);
    expect((await focus(page)).seen).toBe(true);
  });

  test("a held Down: the focus moves with every repeat, and the panel catches up once, when the key is let go", async ({ page }) => {
    await open(page, "new", 12);
    await clickWhere(page, rowAt(page, 1), "button.k-mod-name");
    await expect(page.getByTestId("mod-details")).toBeVisible();
    await press(page, "ArrowDown");
    await expect.poll(async () => (await focus(page)).pos).toBe(2);
    await expect(detailTitle(page)).toHaveText((await focus(page)).name!);
    // the key's repeats, as a held key sends them (one every few ms, each in its own task)
    const held = await page.evaluate(async () => {
      const panel = document.querySelector<HTMLElement>('[data-testid="mod-details"]')!;
      let swaps = 0;
      const mo = new MutationObserver(() => { swaps++; });
      mo.observe(panel, { attributes: true, attributeFilter: ["data-mod-key"] });
      let prevented = true;
      for (let i = 0; i < 6; i++) {
        const ev = new KeyboardEvent("keydown", { key: "ArrowDown", code: "ArrowDown", repeat: true, bubbles: true, cancelable: true });
        (document.activeElement as HTMLElement).dispatchEvent(ev);
        prevented &&= ev.defaultPrevented;
        await new Promise((r) => setTimeout(r, 15));
      }
      const during = swaps;
      await new Promise((r) => setTimeout(r, 400));
      mo.disconnect();
      return { prevented, during, after: swaps };
    });
    expect(held.prevented).toBe(true);
    await expect.poll(async () => (await focus(page)).pos).toBe(8);
    await expect(detailTitle(page)).toHaveText((await focus(page)).name!);
    // not once per repeat (6): the panel waits for the key to be let go (a loaded runner may let one through early)
    expect(held.during).toBeLessThan(3);
    expect(held.after).toBeLessThan(4);
    await expect(rowAt(page, 8).locator("button.k-mod-name")).toHaveAttribute("aria-expanded", "true");
  });

  test("selecting a row's text with the mouse keeps the selection: the click neither takes the focus nor opens the panel", async ({ page }) => {
    await open(page, "new", 12);
    await clickWhere(page, rowAt(page, 1), "button.k-mod-name");
    await expect(page.getByTestId("mod-details")).toBeVisible();
    const first = (await detailTitle(page).textContent())!;
    const ver = rowAt(page, 3).locator(".k-d6-mod-sub code").first();
    const box = (await ver.boundingBox())!;
    await page.mouse.move(box.x + 1, box.y + box.height / 2);
    await page.mouse.down();
    await page.mouse.move(box.x + box.width - 1, box.y + box.height / 2, { steps: 5 });
    await page.mouse.up();
    expect(await page.evaluate(() => window.getSelection()?.toString() ?? "")).not.toBe("");
    expect((await focus(page)).pos).not.toBe(3);
    await expect(detailTitle(page)).toHaveText(first);
  });
});
