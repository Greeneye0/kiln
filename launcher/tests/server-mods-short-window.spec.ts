// A server's Mods page on this PC in a short window (0.2.0-dev.33.18, found reviewing peter's rented-page fix). Side by
// side, the panes took what was left under the page's head, and the Library's search and filters pushed its list past
// the page's bottom edge, where nothing scrolled (Hearth Dusk at 1280 x 720: the whole list; Classic: its last row).
// Now each pane keeps its head and its list's 140 px, and the page scrolls when it is shorter than that.
//   bun x playwright test tests/server-mods-short-window.spec.ts
import { expect, test } from "@playwright/test";

for (const [look, label] of [["new", "Hearth Dusk"], ["classic", "Classic"]] as const) {
  test(`${label} 1280 x 720: the wheel reaches the Library's last row on a server's Mods page`, async ({ page }) => {
    await page.setViewportSize({ width: 1280, height: 720 });
    await page.goto(`/?look=${look}#/servers/ember-isles/mods`);
    await page.locator(".k-splash").waitFor({ state: "detached" });
    const lib = page.getByTestId("library-pane");
    const last = lib.locator(".k-lib-list > li").last();
    await expect(last).toBeAttached();
    // what a player does: the wheel over the page's head, then over the Library's list
    await expect.poll(async () => {
      const head = await page.locator(".k-server-page .k-page-head").boundingBox();
      if (head) { await page.mouse.move(head.x + 20, head.y + 10); for (let i = 0; i < 6; i++) await page.mouse.wheel(0, 400); }
      const list = await lib.locator(".k-lib-list").boundingBox();
      if (list && list.y + 20 < 720) { await page.mouse.move(list.x + 30, list.y + Math.min(20, list.height / 2)); for (let i = 0; i < 12; i++) await page.mouse.wheel(0, 400); }
      return last.evaluate((el) => {
        const r = el.getBoundingClientRect();
        const hit = (y: number) => { const at = document.elementFromPoint(r.left + 40, y); return !!at && el.contains(at); };
        return hit(r.top + 4) && hit(r.bottom - 4);
      });
    }, { message: "the Library's last row comes into view, its top and bottom edges not cut off" }).toBe(true);
    // the list keeps its 140 px (it scrolls inside), and the page's head is not what is left
    expect(await lib.locator(".k-lib-list").evaluate((el) => el.clientHeight)).toBeGreaterThanOrEqual(139);
  });
}

test("a tall window (1920 x 1080) is laid out as before: the Mods page does not scroll, the Library's list fills its pane, also with a mod's details open", async ({ page }) => {
  await page.setViewportSize({ width: 1920, height: 1080 });
  await page.goto("/?look=new#/servers/ember-isles/mods");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await expect(page.getByTestId("library-pane").locator(".k-lib-list > li").first()).toBeVisible();
  const look = () => page.locator(".k-server-page .k-page-fill").evaluate((el) => ({
    over: el.scrollHeight - el.clientHeight, list: el.querySelector("[data-testid=library-pane] .k-lib-list")!.clientHeight,
  }));
  const open = await look();
  expect(open.over, "the page has nothing to scroll").toBeLessThanOrEqual(1);
  expect(open.list, "the list fills the pane").toBeGreaterThan(300);
  // a click on the row's version (its switch and menu sit in the same row) selects it
  await page.getByTestId("server-pane").getByRole("row").filter({ hasText: "isle-icons" }).locator(".k-srv-mod-ver").click();
  await expect(page.locator(".k-srv-detail")).toBeVisible();
  expect((await look()).over, "a mod's details fit as before").toBeLessThanOrEqual(1);
});
