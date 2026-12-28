// "Open config folder" in the Configs window (kiln#349): it opens the folder the listed files are in, the loaded profile's
// or the server's. Browser mock only (src/api/mock.ts: config_open_folder keeps the path the backend would open).
import { expect, test, type Page } from "@playwright/test";

const SHOTS = process.env.KILN_SHOTS_DIR;
const opened = (page: Page) => page.evaluate(() => (window as unknown as { __kilnMock: { openedPaths: () => string[] } }).__kilnMock.openedPaths());
async function go(page: Page, route: string, query = "") {
  await page.goto(`/${query}#${route}`);
  await page.locator(".k-splash").waitFor({ state: "detached" });
}

test("the loaded profile's config folder opens from its Configs page", async ({ page }) => {
  await go(page, "/mods/configs");
  await expect(page.getByRole("listbox", { name: "Config files" })).toBeVisible();
  if (SHOTS) await page.screenshot({ path: `${SHOTS}/config-folder.png` });
  await page.getByRole("button", { name: "Open config folder" }).click();
  await expect.poll(() => opened(page)).toEqual(["/home/player/.local/share/kiln/profiles/ember-run/config"]);
});

test("a folder that does not open says why", async ({ page }) => {
  await go(page, "/mods/configs");
  await page.evaluate(() => (window as unknown as { __kilnMock: { planCommand: (cmd: string, plan: unknown) => void } }).__kilnMock
    .planCommand("config_open_folder", { error: { code: "not_found", message: "No profile 'ember-run'." } }));
  await page.getByRole("button", { name: "Open config folder" }).click();
  // what failed, then why (as the server's Open folder says it)
  await expect(page.getByText("Could not open the folder")).toBeVisible();
  await expect(page.getByText("No profile 'ember-run'.")).toBeVisible();
});

// review of kiln#385: a remote server's files are on its machine. Stopped (or not answering), its Configs page is the
// launcher's window, and config_list refuses it as commands/config.rs config_dir does: no list and no button that would
// open a folder on this PC.
test("a stopped remote server's Configs page has no folder button", async ({ page }) => {
  await page.goto("/?servers=3#/servers"); // the mock's three servers, one of them remote (Frostwood)
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await page.evaluate(async () => {
    const api = (await import("/src/api/commands.ts")) as unknown as { serverStop: (id: string) => Promise<unknown>; serverStatus: (id: string) => Promise<{ state: string }> };
    await api.serverStop("frostwood");
    for (let i = 0; i < 100 && (await api.serverStatus("frostwood")).state !== "stopped"; i++) await new Promise((r) => setTimeout(r, 100));
  });
  await page.evaluate(() => { location.hash = "#/servers/frostwood/configs"; }); // the same page: the mock keeps the stop
  await expect(page.getByText("Configs unavailable")).toBeVisible();
  await expect(page.getByText("Remote servers edit configs through the admin pages.")).toBeVisible();
  await expect(page.getByRole("button", { name: "Open config folder" })).toHaveCount(0);
});

const LANGUAGES = ["en", "de", "es", "fr", "it", "ja", "ko", "pl", "pt-BR", "ru", "zh-CN"];
async function language(page: Page, tag: string) {
  await page.evaluate(async (t) => {
    const api = (await import("/src/api/commands.ts")) as unknown as { appSettingsGet: () => Promise<Record<string, unknown>>; appSettingsSet: (s: unknown) => Promise<unknown> };
    await api.appSettingsSet({ ...(await api.appSettingsGet()), language: t });
    const i18n = (await import("/src/i18n/index.ts")) as unknown as { ensureLanguage: (p: string) => Promise<void>; setLanguage: (p: string) => void };
    await i18n.ensureLanguage(t);
    i18n.setLanguage(t);
    localStorage.setItem("kiln.language", t);
  }, tag);
  await expect.poll(() => page.evaluate(() => document.documentElement.lang.toLowerCase())).toBe(tag.toLowerCase());
}

// review of kiln#385: the button is as wide as the file list (240 px). A 1080p screen at 150 % UI is a 1280 x 720
// window; with 140 % text the words are 1.4 times as wide. In every language they stay inside the button (a long one
// on two lines) instead of running out of it into the editor beside the list.
test("the button's words stay inside it in every language, also with 140 % text", async ({ page }) => {
  test.setTimeout(90_000);
  await page.setViewportSize({ width: 1280, height: 720 });
  await go(page, "/mods/configs");
  await expect(page.locator(".k-list[role=listbox]")).toBeVisible();
  const outside: string[] = [];
  for (const lang of LANGUAGES) {
    await language(page, lang);
    for (const text of [1, 1.4]) {
      const r = await page.evaluate((k) => {
        // the button above the file list: the first one in the column that holds the list's card
        const el = [...document.querySelectorAll(".k-card [role=listbox]")].map((l) => l.closest(".k-card")!.parentElement!.querySelector(":scope > button"))
          .find(Boolean) as HTMLElement;
        el.style.fontSize = "";
        el.style.fontSize = `${parseFloat(getComputedStyle(el).fontSize) * k}px`;
        const range = document.createRange();
        range.selectNodeContents(el);
        const words = range.getBoundingClientRect(), box = el.getBoundingClientRect();
        const list = el.parentElement!.querySelector("[role=listbox]")!.getBoundingClientRect(); // the list under it
        return { label: el.textContent, words: [words.left, words.right], box: [box.left, box.right], list: [list.left, list.right] };
      }, text);
      const inside = r.words[0] >= r.box[0] - 1 && r.words[1] <= r.box[1] + 1 && r.box[0] >= r.list[0] - 1 && r.box[1] <= r.list[1] + 1;
      if (!inside) outside.push(`${lang} at ${text * 100} %: "${r.label}" ${JSON.stringify(r)}`);
    }
  }
  expect(outside).toEqual([]);
});

const folderButton = (page: Page) => page.getByRole("button", { name: "Open config folder" });

test("a server on this PC has the button running and stopped, and it opens the server's folder", async ({ page }) => {
  await go(page, "/servers/lab/configs");
  await expect(page.locator(".ka-page")).toBeVisible();  // the live page, over the server's admin connection
  await expect(folderButton(page)).toHaveCount(1);
  if (SHOTS) await page.screenshot({ path: `${SHOTS}/server-running.png` });
  // the button names the server and the backend opens its kiln/config (config_open_folder), as on the stopped page
  await folderButton(page).click();
  await expect.poll(() => opened(page)).toEqual(["/home/player/srv/enshrouded/lab/kiln/config"]);
  await page.evaluate(() => (window as unknown as { __kilnMock: { setServer: (s: { running: boolean }) => void } }).__kilnMock.setServer({ running: false }));
  await expect(page.getByRole("listbox", { name: "Config files" })).toBeVisible({ timeout: 15_000 });
  await expect(folderButton(page)).toHaveCount(1);
  await folderButton(page).click();
  await expect.poll(() => opened(page)).toEqual(["/home/player/srv/enshrouded/lab/kiln/config", "/home/player/srv/enshrouded/lab/kiln/config"]);
});

// review of kiln#390: one rule, in the backend. The running server's button names the server (config_open_folder), never a
// path, so the backend's refusal of a server on another machine (commands/config.rs server_config_dir) holds without the
// page's own check, and a refusal reads as on the stopped page: what failed, then why.
test("a running server's button asks the backend for the server's folder, and a refusal says why", async ({ page }) => {
  await go(page, "/servers/lab/configs");
  await expect(page.locator(".ka-page")).toBeVisible();
  await page.evaluate(() => (window as unknown as { __kilnMock: { planCommand: (cmd: string, plan: unknown) => void } }).__kilnMock
    .planCommand("config_open_folder", { error: { code: "unsupported", message: "Remote servers edit configs through the admin pages." } }));
  await folderButton(page).click();
  await expect(page.getByText("Could not open the folder")).toBeVisible();
  await expect(page.getByText("Remote servers edit configs through the admin pages.")).toBeVisible();
  expect(await opened(page)).toEqual([]);
});

test("a remote server's folder is not on this PC: no button", async ({ page }) => {
  await go(page, "/servers/frostwood/configs", "?servers=3");
  await expect(page.locator(".ka-page")).toBeVisible();
  await expect(page.getByRole("heading", { name: "Configs" })).toBeVisible();
  await expect(folderButton(page)).toHaveCount(0);
});

test("a running remote server whose record names a folder has no button: that folder is the other machine's", async ({ page }) => {
  await go(page, "/servers");
  await page.evaluate(async () => {
    const api = (await import("/src/api/commands.ts")) as unknown as { serverGet: (id: string) => Promise<Record<string, unknown>> };
    const lab = await api.serverGet("lab");
    const mock = (window as unknown as { __kilnMock: { planCommand: (cmd: string, plan: unknown) => void } }).__kilnMock;
    for (let i = 0; i < 12; i++) mock.planCommand("server_get", { result: { ...lab, runner: "remote" } });
    location.hash = "#/servers/lab/configs";
  });
  await expect(page.locator(".ka-page")).toBeVisible();
  await expect(page.locator(".k-server-page").getByRole("tab").first()).toBeVisible();  // the page has its files
  await expect(folderButton(page)).toHaveCount(0);
});

// review of kiln#390: on a running server the button sits in the page's head, beside Settings | Locked for players. At the
// launcher's smallest window (1024 x 640) and with 140 % text (every font in the head 1.4 times as big), in every language
// its words stay inside it, the head stays inside the page and the window, and the title does not run under the actions.
test("a running server's head keeps the button whole in every language, also with 140 % text", async ({ page }) => {
  test.setTimeout(90_000);
  await page.setViewportSize({ width: 1024, height: 640 });
  await go(page, "/servers/lab/configs");
  await expect(folderButton(page)).toBeVisible();
  await expect(page.locator(".ka-page .k-page-actions [role=tablist], .ka-page .k-page-actions [role=radiogroup]")).toHaveCount(1);
  const outside: string[] = [];
  for (const lang of LANGUAGES) {
    await language(page, lang);
    for (const text of [1, 1.4]) {
      const r = await page.evaluate((k) => {
        const head = document.querySelector(".ka-page .k-page-head") as HTMLElement;
        const els = [head, ...head.querySelectorAll<HTMLElement>("*")];
        for (const el of els) el.style.fontSize = "";
        const sizes = els.map((el) => parseFloat(getComputedStyle(el).fontSize));
        els.forEach((el, i) => { el.style.fontSize = `${sizes[i] * k}px`; });
        const box = (el: Element) => { const b = el.getBoundingClientRect(); return [Math.round(b.left), Math.round(b.right)]; };
        const words = (el: Element) => { const range = document.createRange(); range.selectNodeContents(el); return box(range); };
        const button = head.querySelector(".k-page-actions > .k-btn")!;
        const title = document.createRange();
        title.selectNodeContents(head.firstElementChild!);
        return {
          label: button.textContent, words: words(button), button: box(button), actions: box(head.querySelector(".k-page-actions")!),
          title: words(head.firstElementChild!), head: box(head), page: box(head.closest(".ka-page")!), window: document.documentElement.clientWidth,
          // long words at 140 %: the actions go on a line of their own under the title, and may then begin left of its end
          below: head.querySelector(".k-page-actions")!.getBoundingClientRect().top >= title.getBoundingClientRect().bottom - 1,
        };
      }, text);
      const inside = r.words[0] >= r.button[0] - 1 && r.words[1] <= r.button[1] + 1 && r.actions[1] <= r.head[1] + 1 && r.head[1] <= r.page[1] + 1
        && r.page[1] <= r.window && (r.below || r.title[1] <= r.actions[0] + 1);
      if (!inside) outside.push(`${lang} at ${text * 100} %: "${r.label}" ${JSON.stringify(r)}`);
    }
  }
  expect(outside).toEqual([]);
});
