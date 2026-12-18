// kiln#344: Play's Mod Health "N issues" (Hearth Dusk), Classic's Last boot and the mods-did-not-start strip open Logs on
// Mod Health's issues (pages/logs/ModHealthView.tsx): one item per issue Play counted (shell/modHealth.ts), each with
// the kiln.log lines behind it, and Show full log for the whole file. Browser mock (src/api/mock.ts): `?modsFailed`'s
// start has three Greeneye mods and a Kiln mod that did not start, kiln.log the Kiln mod's line and a service tick that
// threw twice, and two info lines that only mention "error".
//   bun x playwright test tests/mod-health-logs.spec.ts
import { expect, test, type Page } from "@playwright/test";

async function open(page: Page, query: string, route = "/") {
  await page.emulateMedia({ reducedMotion: "reduce" });
  await page.goto(`/${query}#${route}`);
  await page.locator(".k-splash").waitFor({ state: "detached" });
  // a goto that only changes the hash can leave the page where it was
  if (await page.evaluate((r) => location.hash !== `#${r}`, route)) await page.evaluate((r) => { location.hash = `#${r}`; }, route);
}
const healthButton = (page: Page) => page.locator(".k-d6-stat-health button.k-d6-stat-clip");
const view = (page: Page) => page.getByTestId("mod-health");
const items = (page: Page) => view(page).getByRole("list", { name: "Mod Health issues" }).getByTestId("mod-health-issue");
const item = (page: Page, text: string) => items(page).filter({ hasText: text });
/** The Kiln tab's Follow (the log well has a Follow of its own when scrolled up). */
const follow = (page: Page) => page.locator(".k-console-bar .k-seg").getByRole("button", { name: "Follow" });

test("Hearth Dusk: N issues opens Logs on exactly those N issues, each with its kiln.log lines", async ({ page }) => {
  await open(page, "?look=new&modsFailed");
  const health = healthButton(page);
  // 4 mods did not start (the Kiln mod's "not loaded" line is its own issue, not one more) and one kind of error line
  await expect(health).toHaveText("5 issues");
  const n = Number((await health.textContent())?.match(/\d+/)?.[0]);
  await health.click();
  // the one-shot ask leaves the address
  await expect(page).toHaveURL(/#\/logs$/);
  const strip = view(page).getByRole("status");
  await expect(strip.getByTestId("mod-health-chip")).toHaveText("Mod Health · 5 issues at the last start");
  await expect(page.getByRole("tab", { name: "Kiln", exact: true })).toHaveAttribute("aria-selected", "true");
  await expect(items(page)).toHaveCount(n);
  // the file bar is not there while it shows
  await expect(follow(page)).toHaveCount(0);

  // the Kiln mod: its cause, its line and the stack trace under it (dimmed)
  const xhl = item(page, "xhl-vein-mining");
  await expect(xhl).toContainText("Failed while starting (see Logs).");
  await expect(xhl.getByTestId("mod-health-line")).toHaveCount(1);
  await expect(xhl.getByTestId("mod-health-line")).toContainText("[host] mod xhl-vein-mining 1.0.0 not loaded");
  await expect(xhl.locator(".k-health-more")).toHaveText("   at Xhl.Core.Library.Start()");
  // the repeated tick: one issue, logged 2 times, both lines
  const tick = item(page, "kiln creature brains");
  await expect(tick.locator(".k-health-times")).toHaveText("logged 2 times");
  await expect(tick.getByTestId("mod-health-line")).toHaveCount(2);
  await expect(tick.getByTestId("mod-health-line").first()).toHaveClass(/l-err/);
  await expect(tick.locator(".k-health-more")).toHaveText("   at Kiln.Creatures.Brains.Tick() in Brains.cs:line 88");
  // a Greeneye mod no kiln.log line names: what the start's record says
  const hollow = item(page, "Hollow Halls Progression");
  await expect(hollow.getByTestId("mod-health-line")).toHaveCount(0);
  await expect(hollow.getByTestId("mod-health-summary")).toContainText("Greeneye Loader · hollow-halls-progression · did not start: 2 of its 12 signatures");
  await expect(hollow.getByTestId("mod-health-summary")).toContainText("From Kiln's record of the last start");
  await expect(hollow).toContainText("Needs an update from its author for this game build.");
  // info lines that only mention "error" are no issue
  await expect(view(page)).not.toContainText("0 error(s)");
  await expect(view(page)).not.toContainText("error popup on");
  await expect(view(page).getByTestId("mod-health-line")).toHaveCount(3);

  // Show full log: the whole kiln.log, noise and all, with its bar back
  await strip.getByRole("button", { name: "Show full log", exact: true }).click();
  await expect(view(page)).toHaveCount(0);
  const log = page.getByRole("log", { name: "kiln/logs/kiln.log" });
  await expect(log).toContainText("services: 0 error(s), 2 warning(s)");
  await expect(log).toContainText("game ui: error popup on");
  await expect(log).toContainText("kiln creature brains' threw (2x)");
  await expect(follow(page)).toBeVisible();
});

test("the chip's ✕ leaves Mod Health; with Kiln Doctor's findings too, issues still open Logs, which links Doctor", async ({ page }) => {
  await open(page, "?look=new&modsFailed");
  await healthButton(page).click();
  let strip = view(page).getByRole("status");
  // no Doctor scan yet: no link
  await expect(strip.getByRole("button", { name: "Kiln Doctor" })).toHaveCount(0);
  await strip.getByRole("button", { name: "Leave Mod Health and show the full log" }).click();
  await expect(view(page)).toHaveCount(0);
  await expect(page.getByRole("log", { name: "kiln/logs/kiln.log" })).toBeVisible();

  // Kiln Doctor found problems at its scan (the mock's example): Mod Health's issues still open Logs, and Logs links Doctor
  await page.evaluate(() => { location.hash = "#/doctor"; });
  await expect(page.locator("[data-finding]").first()).toBeVisible();
  await page.evaluate(() => { location.hash = "#/"; });
  await healthButton(page).click();
  await expect(page).toHaveURL(/#\/logs$/);
  strip = view(page).getByRole("status");
  await strip.getByRole("button", { name: "Kiln Doctor" }).click();
  await expect(page).toHaveURL(/#\/doctor/);
});

test("Classic: Last boot says the same issues and opens them; so does the strip's Logs", async ({ page }) => {
  await open(page, "?modsFailed");
  const last = page.getByRole("button", { name: /^Last boot: .*4 mods failed, 1 error since start\. Open the logs\.$/ });
  await expect(last).toBeVisible();
  await expect(last).toHaveAttribute("title", /kiln creature brains' threw \(1x\).*\(logged 2 times\)/);
  await last.click();
  await expect(page).toHaveURL(/#\/logs$/);
  await expect(view(page).getByTestId("mod-health-chip")).toHaveText("Mod Health · 5 issues at the last start");
  await expect(items(page)).toHaveCount(5);

  await open(page, "?modsFailed");
  await page.getByTestId("mod-start-notice").waitFor();
  await page.locator(".k-banner", { has: page.getByTestId("mod-start-notice") }).getByRole("button", { name: "Logs", exact: true }).click();
  await expect(page).toHaveURL(/#\/logs$/);
  await expect(items(page)).toHaveCount(5);
});

test("the example start without failures: one issue, logged twice; a plain /logs shows kiln.log as before", async ({ page }) => {
  await open(page, "?look=new");
  await expect(healthButton(page)).toHaveText("1 issue");
  await healthButton(page).click();
  await expect(view(page).getByTestId("mod-health-chip")).toHaveText("Mod Health · 1 issue at the last start");
  await expect(items(page)).toHaveCount(1);
  await expect(items(page).first().locator(".k-health-times")).toHaveText("logged 2 times");
  // the address no longer asks for it: Logs opened again shows kiln.log
  await page.reload();
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await expect(page).toHaveURL(/#\/logs$/);
  await expect(follow(page)).toBeVisible();
  await expect(view(page)).toHaveCount(0);
});

test("in another language the strip and the items keep their layout", async ({ page }) => {
  await page.setViewportSize({ width: 1024, height: 700 });
  await open(page, "?look=new&modsFailed");
  await page.evaluate(async () => { (await import("/src/i18n/index.ts")).setLanguage("ru"); });
  await healthButton(page).click();
  const chip = view(page).getByTestId("mod-health-chip");
  await expect(chip).toHaveText("Моды · 5 проблем при последнем запуске");
  const strip = view(page).getByRole("status");
  await expect(strip.getByRole("button", { name: "Показать весь журнал", exact: true })).toBeVisible();
  // the list is named in Russian too
  const ru = view(page).getByRole("list", { name: "Проблемы модов" }).getByTestId("mod-health-issue");
  await expect(ru).toHaveCount(5);
  await expect(ru.filter({ hasText: "kiln creature brains" }).locator(".k-health-times")).toHaveText("записано 2 раза");
  // nothing runs past the page's width: the chip wraps, long lines wrap inside their item
  const overflow = await page.evaluate(() => {
    const v = document.querySelector<HTMLElement>("[data-testid=mod-health]")!;
    const r = v.getBoundingClientRect();
    return [...v.querySelectorAll<HTMLElement>(".k-chip, .k-health-issue, .k-health-title, .k-health-detail, .k-health-bar button")]
      .filter((el) => { const b = el.getBoundingClientRect(); return b.right > r.right + 1 || b.left < r.left - 1; }).map((el) => el.className);
  });
  expect(overflow).toEqual([]);
  const chipBox = await chip.boundingBox();
  const showBox = await strip.getByRole("button", { name: "Показать весь журнал", exact: true }).boundingBox();
  expect(chipBox && showBox && chipBox.height < 80 && showBox.height < 60).toBeTruthy();
});
