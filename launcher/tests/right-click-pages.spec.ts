import { test, expect } from "@playwright/test";
import { join } from "node:path";

type Result = "menu" | "copy" | "selection" | "edit" | "link" | "map" | "none";
const cases: [string, string, Result, string?][] = [
  ["/", ".k-mods-list .k-mod-name", "menu"],
  ["/mods/order", ".k-order-mod .k-mod-name", "menu"],
  ["/mods/native", ".k-route .k-mono", "copy"],
  ["/mods/engines", ".k-route .k-mono", "copy"],
  ["/mods/configs", ".k-route input.k-input", "edit"],
  ["/profiles", ".k-list-item:has([data-k-menu]) .k-item-title", "menu"],
  // a card, a pack, a Deck row whose one action is its own left click: right-click repeats nothing
  ["/catalog", ".k-cat-name", "none"],
  ["/runtime", ".k-table-row:has([data-menu-action]) [role=cell]:nth-child(2)", "menu"],
  ["/logs", ".k-log-line", "copy"],
  ["/doctor", "[data-finding]:has([data-menu-action]) .k-card-title", "menu"],
  ["/conflicts", ".k-route .k-page-sub", "selection"],
  ["/saves", ".k-table-row:has([data-k-menu]) .k-table-cell:nth-child(2)", "menu"],
  ["/saves", "[data-testid=saves-backups-section] .k-table-row .k-table-cell:first-child", "menu", "save-backups"],
  ["/editor", ".ke .k-mono", "copy"],
  ["/studio", ".kst-pack-name", "none"],
  ["/studio", ".kst-pack-sub", "copy", "studio-version"],
  ["/studio/ember-run/test", ".kst-body .kst-p", "selection"],
  ["/studio/ember-run/publish", ".kst-body textarea", "edit"],
  ["/about", "[data-testid=support-kiln-link]", "link"],
  ["/community", "[data-testid=kc-post] .kc-post-title", "menu"],
  ["/servers", ".k-table-row .k-table-cell:nth-child(2)", "menu"],
  ["/servers/lab/overview", ".k-server-title", "menu"],
  ["/servers/lab/console", ".k-console-bar [data-k-menu] button", "menu"],
  ["/servers/lab/settings", ".k-server-page input.k-input:not([type=password])", "edit"],
  ["/servers/lab/mods", ".k-server-page .k-table-row .k-name-id > span:first-child", "menu"],
  ["/servers/lab/mods", ".k-lib-row [data-k-menu] button", "menu", "library"],
  ["/servers/lab/configs", ".ka-page input.k-input", "edit"],
  ["/servers/lab/backups", ".k-server-page .k-table-row .k-table-cell:nth-child(2)", "menu"],
  ["/servers/lab/logs", ".k-server-page .k-console-bar input", "edit"],
  ["/servers/lab/ticks", ".k-server-page .k-mono", "copy"],
  ["/servers/lab/characters", ".kc-character strong", "menu"],
  ["/servers/lab/modpack", ".k-server-page input.k-input", "edit"],
  ["/servers/lab/admin/players", ".ka-page .k-page-sub", "selection"],
  ["/servers/lab/admin/map", ".ka-map.leaflet-container", "map"],
  ["/servers/lab/admin/zones", ".ka-page .k-table-row [data-k-menu] button", "menu"],
  ["/deck/mods", "[data-deck-id^=mod-]", "none"],
  ["/deck/add", ".deck-path", "copy"],
  ["/deck/catalog", "[data-deck-id^=cat-]", "none"],
  ["/deck/kiln", ".deck-facts [data-menu-copy]", "copy"],
  ["/deck/editor", ".deck-title", "none"],
  ["/deck/community", "[data-deck-id=join]", "none"],
  ["/deck/add", "[data-deck-id^=file-] .deck-row-title", "none", "deck-download"],
  ["/deck/add", "[data-deck-id^=file-] .deck-row-sub", "copy", "deck-download-path"],
  ["/deck/editor", "[data-deck-id^=char-] .deck-row-title", "none", "deck-characters"],
  ["/editor", ".ke-who-pop [role=option] .k-mono", "copy", "characters"],
  ["/", "[data-testid=mod-details-id]", "copy", "mod-details"],
  ["/deck/help", ".deck-code", "copy"],
  ["/deck/settings", ".deck-screen .k-path", "copy"],
  ["/", "[data-testid=data-folder-problem-path]", "copy", "startup"],
];
for (const tab of ["general", "mods", "game", "graphics", "online", "advanced"])
  cases.push(["/settings/" + tab, ".k-st-rail input", "edit"]);
for (const tab of ["mods", "settings", "data", "order", "credits"])
  cases.push(["/studio/ember-run/" + tab, ".kst-body .kst-mono", "copy"]);
for (const tab of ["items", "spawn", "world", "combat", "creatures", "gamedata", "permissions", "content", "saves", "crashes"])
  cases.push(["/servers/lab/admin/" + tab, ".ka-page input:is(:not([type]),[type=text],[type=search],[type=number]):enabled:visible", "edit"]);

test.use({ reducedMotion: "reduce", viewport: { width: 1280, height: 800 } });
for (const look of ["new", "classic"]) {
  const home: typeof cases[number] = look === "new"
    ? ["/deck", "[data-deck-id^=home-mod-] .deck-d6-row-name", "none"]
    : ["/deck", "[data-deck-id=mouth]", "none"];
  for (const [route, selector, result, id] of [...cases, home]) {
    const name = look + "-" + (id || route.slice(1).replaceAll("/", "-") || "play");
    test(name + " " + result, async ({ page }) => {
      await page.goto("/?mock=1&discord=in&look=" + look + (id === "startup" ? "&df=broken" : "") + "#" + route);
      await page.locator(".k-splash").waitFor({ state: "detached" });
      if (id === "deck-characters") await page.locator("[data-deck-id=ed-characters]").click();
      if (id === "characters") await page.locator(".ke-who-btn").click();
      if (id === "mod-details") await page.locator(".k-mods-list .k-mod-name").first().click();
      const target = page.locator(selector).first();
      await expect(target).toBeVisible();
      await page.evaluate(async () => {
        await document.fonts.ready;
        window.addEventListener("contextmenu", e => {
          document.documentElement.dataset.prevented = String(e.defaultPrevented);
        }, true);
      });
      if (result === "selection") {
        await target.evaluate(el => {
          window.getSelection()!.selectAllChildren(el);
          const rect = el.getBoundingClientRect();
          el.dispatchEvent(new MouseEvent("contextmenu", { bubbles: true, cancelable: true, button: 2, clientX: rect.left, clientY: rect.bottom }));
        });
      } else await target.click({ button: "right", timeout: 10000 });
      await expect(page.locator("html")).toHaveAttribute("data-prevented", "true");
      const menu = page.locator(".k-action-menu[role=menu]");
      if (result === "none" || result === "map") {
        await expect(menu).toHaveCount(0);
        if (result === "map") await expect(page.locator(".ka-map-menu")).toBeVisible();
      } else {
        await expect(menu).toBeVisible();
        const items = menu.getByRole("menuitem");
        await expect(items.first()).toBeVisible();
        if (result === "link") await expect(items).toHaveText(["Open in browser", "Copy link"]);
        if (result === "edit") await expect(items).toHaveText(["Cut", "Copy", "Paste", "Select all"]);
        if (result === "copy" || result === "selection") await expect(items).toHaveText(["Copy"]);
        expect(await menu.locator("button:disabled").evaluateAll(nodes => nodes.filter(n => !(n as HTMLElement).title).map(n => n.textContent))).toEqual([]);
        const rect = (await menu.boundingBox())!;
        expect(rect.x >= 0 && rect.y >= 0 && rect.x + rect.width <= 1280 && rect.y + rect.height <= 800).toBeTruthy();
      }
      await page.screenshot({ path: join(import.meta.dirname, "../../.out/right-click", name + ".png"), animations: "disabled" });
      await page.keyboard.press("Escape");
      // Even a blank spot with no useful action consumes the webview event.
      expect(await page.evaluate(() => {
        window.getSelection()?.removeAllRanges();
        return document.body.dispatchEvent(new MouseEvent("contextmenu", { bubbles: true, cancelable: true }));
      })).toBe(false);
      await expect(menu).toHaveCount(0);
    });
  }
}

for (const look of ["new", "classic"]) for (const kind of ["control", "rented"]) {
  test(look + " " + kind + " server", async ({ page }) => {
    const menu = page.locator(".k-action-menu");
    const shot = (id: string) => page.screenshot({ path: join(import.meta.dirname, "../../.out/right-click", look + "-" + kind + "-" + id + ".png"), animations: "disabled" });
    await page.goto("/?mock=1&look=" + look + "#/servers");
    await page.locator(".k-splash").waitFor({ state: "detached" });
    await page.getByTestId(kind + "-open").click();
    const dialog = page.getByRole("dialog");
    if (kind === "rented") {
      await dialog.getByTestId("rented-name").fill("GTX Ember");
      await dialog.getByTestId("rented-protocol").selectOption("ftps-explicit");
    }
    await dialog.getByTestId(kind + "-host").fill(kind === "rented" ? "203.0.113.7" : "srv1.example.com:15637");
    await dialog.getByTestId(kind + "-user").fill(kind === "rented" ? "u123" : "owner");
    const pass = dialog.getByTestId(kind + "-password");
    await pass.fill("s3cret-pass-word");
    await pass.click({ button: "right" });
    await expect(menu.getByRole("menuitem")).toHaveText(["Paste", "Select all"]);
    await page.keyboard.press("Escape");
    await dialog.getByTestId(kind === "rented" ? "rented-link" : "control-connect").click();
    const pin = page.getByTestId(kind === "rented" ? "rented-fingerprint" : "control-pin");
    await pin.click({ button: "right" });
    await expect(menu.getByRole("menuitem")).toHaveText(["Copy"]);
    await shot("pin");
    await page.keyboard.press("Escape");
    if (kind === "rented") await page.getByTestId("rented-trust").click();
    await dialog.getByTestId(kind + "-link").click();
    await page.getByTestId(kind === "rented" ? "rented-connection" : "control-address").click({ button: "right" });
    await expect(menu.getByRole("menuitem")).toHaveText(["Copy"]);
    await shot("server");
    await page.keyboard.press("Escape");
    const more = page.locator(kind === "rented" ? "li[data-folder] [data-k-menu] button" : "[data-testid=control-backups] [data-k-menu] button").first();
    await more.click({ button: "right", timeout: 10000 });
    await expect(menu.getByRole("menuitem").first()).toBeVisible();
    await shot("actions");
  });
}
