// HTR Profiles UI improvements (0.2.0-dev.33.10):
// 1. Both "Copy this profile…" and "New empty profile…" are always visible (with and without an active profile).
// 2. Single self-contained guided dialog: Name, 3 clear Worlds & characters choices ("Keep using the same ones",
//    "Own copy of the current ones", "Empty slots"), automatic backup before touching saves, "Load this profile now"
//    toggle, and a readable persistent summary banner afterwards (with Open Saves & OK).
// 3. Optional "Profiles" top-bar tab (hidden by default in Settings > General > Tabs) opens /profiles cleanly.
import { expect, test, type Page } from "@playwright/test";
import type { Profile, ProfileSavesStatus, SaveBackup } from "../src/api/commands";

test.beforeEach(async ({ context }) => {
  await context.route(/^https?:\/\//, (route) =>
    ["localhost", "127.0.0.1"].includes(new URL(route.request().url()).hostname) ? route.continue() : route.abort(),
  );
});

async function open(page: Page, url: string) {
  await page.goto(url);
  await page.locator(".k-splash").waitFor({ state: "detached" });
}

const api = <T,>(page: Page, fn: string, ...args: unknown[]) =>
  page.evaluate(async ([f, a]) => {
    const m = (await import("/src/api/commands.ts")) as unknown as Record<string, (...x: unknown[]) => Promise<unknown>>;
    return m[f as string](...(a as unknown[]));
  }, [fn, args] as const) as Promise<T>;

const mainNav = (page: Page) => page.getByRole("navigation", { name: "Main" });
const tab = (page: Page, name: string) => mainNav(page).getByRole("link", { name, exact: true });

test("both Copy this profile and New empty profile stay visible with a profile loaded and with No profile", async ({ page }) => {
  await open(page, "/?mock=1#/settings/mods");
  const sec = page.getByRole("region", { name: "Profiles", exact: true });
  const copyBtn = sec.getByRole("button", { name: "Copy this profile…", exact: true });
  const emptyBtn = sec.getByRole("button", { name: "New empty profile…", exact: true });

  // Active profile ("Ember run") loaded: both actions visible and enabled
  await expect(copyBtn).toBeVisible();
  await expect(copyBtn).toBeEnabled();
  await expect(emptyBtn).toBeVisible();
  await expect(emptyBtn).toBeEnabled();

  // Create a brand-new empty profile even while Ember run is loaded
  await emptyBtn.click();
  const emptyDialog = page.getByRole("dialog", { name: "New empty profile", exact: true });
  await expect(emptyDialog).toBeVisible();
  await emptyDialog.getByLabel("Name").fill("Fresh Empty");
  await emptyDialog.getByRole("button", { name: "Save", exact: true }).click();
  await expect(emptyDialog).toHaveCount(0);
  await expect(sec.getByRole("listitem").filter({ hasText: "Fresh Empty" })).toContainText("0 mods");
  await expect(sec.getByRole("listitem").filter({ hasText: "Ember run" })).toContainText("Loaded");
  const created = await api<Profile>(page, "profileGet", "fresh-empty");
  expect(Object.values(created.mods).flat()).toEqual([]);
  expect(created.isolatedSaves).toBeFalsy();

  // Switch to "No profile": both buttons stay visible; Copy is disabled with tooltip, New empty stays enabled
  const noProfileRow = sec.getByRole("listitem").filter({ hasText: "No profile" });
  await noProfileRow.getByRole("button", { name: "Load", exact: true }).click();
  await expect(noProfileRow).toContainText("Loaded");
  await expect(copyBtn).toBeVisible();
  await expect(copyBtn).toBeDisabled();
  await expect(copyBtn).toHaveAttribute("title", "Load a profile first");
  await expect(emptyBtn).toBeVisible();
  await expect(emptyBtn).toBeEnabled();

  // Creating another empty profile still works with No profile active
  await emptyBtn.click();
  const emptyDialog2 = page.getByRole("dialog", { name: "New empty profile", exact: true });
  await emptyDialog2.getByLabel("Name").fill("Second Empty");
  await emptyDialog2.getByRole("button", { name: "Save", exact: true }).click();
  await expect(emptyDialog2).toHaveCount(0);
  await expect(sec.getByRole("listitem").filter({ hasText: "Second Empty" })).toBeVisible();
});

test("Copy guided dialog offers 3 worlds & characters choices, auto-backup, load-now toggle, and persistent summary banner", async ({ page }) => {
  await open(page, "/?mock=1#/settings/mods");
  const sec = page.getByRole("region", { name: "Profiles", exact: true });

  // 1. Default Shared saves copy (Load now OFF)
  await sec.getByRole("button", { name: "Copy this profile…", exact: true }).click();
  let dialog = page.getByRole("dialog", { name: "Copy this profile", exact: true });
  const choiceList = dialog.getByTestId("profile-create-saves-choice");
  await expect(choiceList.locator('[data-choice="shared"]')).toContainText("Keep using the same ones");
  await expect(choiceList.locator('[data-choice="shared"]')).toContainText("Turning off a mod a world needs can affect that world in the original profile too");
  await expect(choiceList.locator('[data-choice="copy-current"]')).toContainText("Own copy of the current ones");
  await expect(choiceList.locator('[data-choice="empty"]')).toContainText("Empty slots");
  await expect(choiceList.locator('input[value="shared"]')).toBeChecked();
  await expect(dialog.getByTestId("profile-create-backup-note")).toHaveCount(0);
  await expect(dialog.getByRole("switch", { name: /Load this profile now/ })).not.toBeChecked();

  await dialog.getByLabel("Name").fill("Shared Copy");
  await dialog.getByRole("button", { name: "Save", exact: true }).click();
  await expect(dialog).toHaveCount(0);

  const sharedRow = sec.getByRole("listitem").filter({ hasText: "Shared Copy" });
  await expect(sharedRow).toBeVisible();
  await expect(sharedRow.getByTestId("own-saves-pill")).toHaveCount(0);
  expect((await api<Profile>(page, "profileGet", "shared-copy")).isolatedSaves).toBeFalsy();
  const callsAfterShared = await page.evaluate(() => (window as unknown as { __kilnMock: { calls: () => string[] } }).__kilnMock.calls());
  expect(callsAfterShared).not.toContain("saves_profile_set_isolation");

  // Summary banner stays readable and explains shared saves + untouched backup + staying on Ember run
  const summary = sec.getByTestId("profile-create-summary");
  await expect(summary).toBeVisible();
  await expect(summary).toContainText("Copied Ember run to Shared Copy");
  await expect(summary).toContainText("Copied mods, switches and configs from Ember run.");
  await expect(summary).toContainText("Shared with your other profiles");
  await expect(summary).toContainText("No save files were changed");
  await expect(summary).toContainText("Ember run stays loaded");
  await summary.getByRole("button", { name: "OK", exact: true }).click();
  await expect(summary).toHaveCount(0);

  // 2. Copy with "Own copy of the current ones" + "Load this profile now" ON -> automatic backup + loaded + summary
  const backupsBefore = (await api<SaveBackup[]>(page, "savesBackups", "client-steam")).length;
  await sec.getByRole("button", { name: "Copy this profile…", exact: true }).click();
  dialog = page.getByRole("dialog", { name: "Copy this profile", exact: true });
  await dialog.getByTestId("profile-create-saves-choice").locator('[data-choice="copy-current"]').click();
  await expect(dialog.getByTestId("profile-create-backup-note")).toContainText("Saves → Backups");
  await dialog.getByRole("switch", { name: /Load this profile now/ }).click({ force: true });
  await expect(dialog.getByRole("switch", { name: /Load this profile now/ })).toBeChecked();
  await dialog.getByLabel("Name").fill("Own Copy Now");
  await dialog.getByRole("button", { name: "Save", exact: true }).click();
  await expect(dialog).toHaveCount(0);

  const ownRow = sec.getByRole("listitem").filter({ hasText: "Own Copy Now" });
  await expect(ownRow).toBeVisible();
  await expect(ownRow.getByTestId("own-saves-pill")).toHaveText("Own saves");
  await expect(ownRow).toContainText("Loaded");
  expect((await api<Profile>(page, "profileGet", "own-copy-now")).isolatedSaves).toBe(true);
  const backupsAfter = await api<SaveBackup[]>(page, "savesBackups", "client-steam");
  expect(backupsAfter.length).toBeGreaterThan(backupsBefore);
  expect(backupsAfter.some((b) => b.reason === "profile-swap")).toBe(true);

  await expect(summary).toBeVisible();
  await expect(summary).toContainText("Copied Ember run to Own Copy Now and loaded it");
  await expect(summary).toContainText("Own copy of your current worlds and characters");
  await expect(summary).toContainText("automatic backup");
  await expect(summary).toContainText("Saves → Backups");
  await expect(summary).toContainText("Click Load next to Ember run below anytime to return to it.");

  // "Open Saves" button navigates straight to /saves
  await summary.getByRole("button", { name: "Open Saves", exact: true }).click();
  await expect(page).toHaveURL(/#\/saves$/);
});

test("New empty profile supports Empty slots + automatic backup, and running game blocks Own saves cleanly", async ({ page }) => {
  await open(page, "/?mock=1#/settings/mods");
  const sec = page.getByRole("region", { name: "Profiles", exact: true });

  // New empty profile with Empty slots (not loaded now) -> still takes an automatic backup & shows summary banner
  const backupsBefore = (await api<SaveBackup[]>(page, "savesBackups", "client-steam")).length;
  await sec.getByRole("button", { name: "New empty profile…", exact: true }).click();
  const emptyDialog = page.getByRole("dialog", { name: "New empty profile", exact: true });
  await emptyDialog.getByTestId("profile-create-saves-choice").locator('[data-choice="empty"]').click();
  await expect(emptyDialog.getByTestId("profile-create-backup-note")).toBeVisible();
  await emptyDialog.getByLabel("Name").fill("Isolated Fresh");
  await emptyDialog.getByRole("button", { name: "Save", exact: true }).click();
  await expect(emptyDialog).toHaveCount(0);

  await expect(sec.getByRole("listitem").filter({ hasText: "Isolated Fresh" }).getByTestId("own-saves-pill")).toHaveText("Own saves");
  expect((await api<Profile>(page, "profileGet", "isolated-fresh")).isolatedSaves).toBe(true);
  const st = await api<ProfileSavesStatus>(page, "savesProfileStatus", "client-steam");
  expect(st.stashedProfiles.find((s) => s.profileId === "isolated-fresh")?.files).toBe(0);
  expect((await api<SaveBackup[]>(page, "savesBackups", "client-steam")).length).toBeGreaterThan(backupsBefore);

  const summary = sec.getByTestId("profile-create-summary");
  await expect(summary).toContainText("Created empty profile Isolated Fresh");
  await expect(summary).toContainText("Created an empty profile with no mods or settings copied.");
  await expect(summary).toContainText("Own empty worlds and characters folder");
  await expect(summary).toContainText("automatic backup");
  await expect(summary).toContainText("Ember run stays loaded");

  // While game is running: Own saves options and Load-now are guarded; Shared saves still saves cleanly
  await page.evaluate(async () => {
    const { mockStartOutside } = await import("/src/api/mock.ts");
    mockStartOutside(0, "client-steam");
  });
  await sec.getByRole("button", { name: "Copy this profile…", exact: true }).click();
  const copyDialog = page.getByRole("dialog", { name: "Copy this profile", exact: true });
  await copyDialog.getByLabel("Name").fill("Running Copy");
  await expect(copyDialog.getByRole("switch", { name: /Load this profile now/ })).toBeDisabled();
  await copyDialog.getByTestId("profile-create-saves-choice").locator('[data-choice="copy-current"]').click();
  await expect(copyDialog.getByRole("button", { name: "Save", exact: true })).toBeDisabled();
  await expect(copyDialog).toContainText("Close the game before");
  await copyDialog.getByTestId("profile-create-saves-choice").locator('[data-choice="empty"]').click();
  await expect(copyDialog.getByRole("button", { name: "Save", exact: true })).toBeDisabled();
  await copyDialog.getByTestId("profile-create-saves-choice").locator('[data-choice="shared"]').click();
  await expect(copyDialog.getByRole("button", { name: "Save", exact: true })).toBeEnabled();
  await copyDialog.getByRole("button", { name: "Save", exact: true }).click();
  await expect(copyDialog).toHaveCount(0);
  await expect(sec.getByRole("listitem").filter({ hasText: "Running Copy" })).toBeVisible();
});

test("isolation failure replaces any prior summary with an honest warning banner and retry action", async ({ page }) => {
  await open(page, "/?mock=1#/settings/mods");
  const sec = page.getByRole("region", { name: "Profiles", exact: true });

  // First create a profile cleanly so a green summary banner is already visible
  await sec.getByRole("button", { name: "New empty profile…", exact: true }).click();
  let dialog = page.getByRole("dialog", { name: "New empty profile", exact: true });
  await dialog.getByLabel("Name").fill("Prior Ok");
  await dialog.getByRole("button", { name: "Save", exact: true }).click();
  await expect(dialog).toHaveCount(0);
  const summary = sec.getByTestId("profile-create-summary");
  await expect(summary).toHaveAttribute("data-tone", "ok");

  // Next create with Own saves + Load now, where saves_profile_set_isolation fails
  await sec.getByRole("button", { name: "Copy this profile…", exact: true }).click();
  dialog = page.getByRole("dialog", { name: "Copy this profile", exact: true });
  await dialog.getByLabel("Name").fill("Partial Fail");
  await dialog.getByTestId("profile-create-saves-choice").locator('[data-choice="copy-current"]').click();
  await dialog.getByRole("switch", { name: /Load this profile now/ }).click({ force: true });
  await page.evaluate(() => {
    (window as unknown as {
      __kilnMock: { planCommand: (cmd: string, plan: { error: { code: string; message: string } }) => void };
    }).__kilnMock.planCommand("saves_profile_set_isolation", {
      error: { code: "conflict", message: "Another install shares this save folder." },
    });
  });
  await dialog.getByRole("button", { name: "Save", exact: true }).click();
  await expect(dialog).toHaveCount(0);
  await expect(page.locator(".k-toast").filter({ hasText: "Created Partial Fail with shared saves" })).toBeVisible();

  // Stale green banner is replaced with a warning banner showing exact error, shared saves, and Worlds & characters retry
  await expect(summary).toHaveAttribute("data-tone", "warn");
  await expect(summary).toContainText("Created Partial Fail with shared saves, but Own saves could not be turned on yet.");
  await expect(summary.getByTestId("profile-create-issue")).toContainText("Another install shares this save folder.");
  await expect(summary).toContainText("Ember run stays loaded");
  await expect(summary.getByRole("button", { name: "Worlds & characters…", exact: true })).toBeVisible();

  const row = sec.getByRole("listitem").filter({ hasText: "Partial Fail" });
  await expect(row).toBeVisible();
  await expect(row.getByTestId("own-saves-pill")).toHaveCount(0);
  await expect(sec.getByRole("listitem").filter({ hasText: "Ember run" })).toContainText("Loaded");

  // Clicking "Worlds & characters…" on the warning banner lets the user turn on Own saves directly, clearing the warning
  await summary.getByRole("button", { name: "Worlds & characters…", exact: true }).click();
  const isoDialog = page.getByRole("dialog", { name: /Worlds & characters/ });
  await expect(isoDialog).toBeVisible();
  await isoDialog.getByRole("radio", { name: "Own saves", exact: true }).click();
  await isoDialog.getByRole("button", { name: "Apply save setting", exact: true }).click();
  await expect(isoDialog).toHaveCount(0);
  await expect(row.getByTestId("own-saves-pill")).toHaveText("Own saves");
  await expect(summary).toHaveCount(0);

  // Turning Own saves back OFF afterwards must NOT resurrect the cleared warning banner
  await row.getByLabel("More for Partial Fail").click();
  await page.getByRole("menuitem", { name: "Worlds & characters…", exact: true }).click();
  const offDialog = page.getByRole("dialog", { name: /Worlds & characters/ });
  await expect(offDialog).toBeVisible();
  await offDialog.getByRole("radio", { name: "Shared saves", exact: true }).click();
  await offDialog.getByRole("button", { name: "Apply save setting", exact: true }).click();
  await expect(offDialog).toHaveCount(0);
  await expect(row.getByTestId("own-saves-pill")).toHaveCount(0);
  await expect(summary).toHaveCount(0);
});

test("load-now failure shows an honest warning banner instead of a false ok banner", async ({ page }) => {
  await open(page, "/?mock=1#/settings/mods");
  const sec = page.getByRole("region", { name: "Profiles", exact: true });
  await sec.getByRole("button", { name: "Copy this profile…", exact: true }).click();
  const dialog = page.getByRole("dialog", { name: "Copy this profile", exact: true });
  await dialog.getByLabel("Name").fill("Load Fail");
  await dialog.getByTestId("profile-create-saves-choice").locator('[data-choice="copy-current"]').click();
  await dialog.getByRole("switch", { name: /Load this profile now/ }).click({ force: true });
  const statusCallsBefore = await page.evaluate(() =>
    (window as unknown as { __kilnMock: { calls: () => string[] } }).__kilnMock
      .calls()
      .filter((c) => c === "saves_profile_status").length,
  );
  await page.evaluate(() => {
    (window as unknown as {
      __kilnMock: { planCommand: (cmd: string, plan: { error: { code: string; message: string } }) => void };
    }).__kilnMock.planCommand("profile_activate", {
      error: { code: "game_running", message: "Quit Enshrouded before switching profiles." },
    });
  });
  await dialog.getByRole("button", { name: "Save", exact: true }).click();
  await expect(dialog).toHaveCount(0);

  await expect(page.locator(".k-toast").filter({ hasText: "Created Load Fail, but could not load it yet." })).toBeVisible();
  const summary = sec.getByTestId("profile-create-summary");
  await expect(summary).toBeVisible();
  await expect(summary).toHaveAttribute("data-tone", "warn");
  await expect(summary).toContainText("Created Load Fail, but could not load it yet.");
  await expect(summary.getByTestId("profile-create-issue")).toContainText("Quit Enshrouded before switching profiles.");
  await expect(summary).toContainText("Own copy of your current worlds and characters");
  await expect(summary).toContainText("automatic backup");
  await expect(summary).toContainText("Ember run stays loaded");
  const row = sec.getByRole("listitem").filter({ hasText: "Load Fail" });
  await expect(row.getByTestId("own-saves-pill")).toHaveText("Own saves");
  await expect(sec.getByRole("listitem").filter({ hasText: "Ember run" })).toContainText("Loaded");
  // Failed activation after Own saves setup must still invalidate saves_profile_status so cache cannot stay stale
  await expect
    .poll(async () =>
      page.evaluate(() =>
        (window as unknown as { __kilnMock: { calls: () => string[] } }).__kilnMock
          .calls()
          .filter((c) => c === "saves_profile_status").length,
      ),
    )
    .toBeGreaterThan(statusCallsBefore);

  // Loading the profile clears the warning banner cleanly
  await row.getByRole("button", { name: "Load", exact: true }).click();
  await expect(row).toContainText("Loaded");
  await expect(summary).toHaveCount(0);

  // Deleting a newly created profile also clears its summary banner
  await sec.getByRole("button", { name: "New empty profile…", exact: true }).click();
  const emptyDialog = page.getByRole("dialog", { name: "New empty profile", exact: true });
  await emptyDialog.getByLabel("Name").fill("Delete Me");
  await emptyDialog.getByRole("button", { name: "Save", exact: true }).click();
  await expect(emptyDialog).toHaveCount(0);
  await expect(summary).toBeVisible();
  const delRow = sec.getByRole("listitem").filter({ hasText: "Delete Me" });
  await delRow.getByLabel("More for Delete Me").click();
  await page.getByRole("menuitem", { name: "Delete", exact: true }).click();
  const confirm = page.getByRole("dialog", { name: "Delete Delete Me?", exact: true });
  await confirm.getByLabel(/Type/).fill("delete-me");
  await confirm.getByRole("button", { name: "Delete", exact: true }).click();
  await expect(confirm).toHaveCount(0);
  await expect(summary).toHaveCount(0);
});

test("game launching mid-dialog after enabling Load now does not trap the Save button", async ({ page }) => {
  await open(page, "/?mock=1#/settings/mods");
  const sec = page.getByRole("region", { name: "Profiles", exact: true });
  await sec.getByRole("button", { name: "Copy this profile…", exact: true }).click();
  const dialog = page.getByRole("dialog", { name: "Copy this profile", exact: true });
  await dialog.getByLabel("Name").fill("Mid Launch");
  const loadToggle = dialog.getByRole("switch", { name: /Load this profile now/ });
  const loadLabel = dialog.locator('label[for="pf-load-now"]');
  await loadLabel.click();
  await expect(loadToggle).toBeChecked();

  // Game starts while dialog is open -> Save blocks (honoring Load now) AND toggle stays enabled so user can turn it off
  await page.evaluate(async () => {
    const { mockStartOutside } = await import("/src/api/mock.ts");
    mockStartOutside(0, "client-steam");
  });
  await expect(dialog.getByRole("button", { name: "Save", exact: true })).toBeDisabled();
  await expect(loadToggle).toBeChecked();
  await expect(loadToggle).toBeEnabled();

  // Turning Load now off unblocks Save cleanly for shared saves without cancelling the dialog
  await loadLabel.click();
  await expect(loadToggle).not.toBeChecked();
  await expect(loadToggle).toBeDisabled();
  await expect(dialog.getByRole("button", { name: "Save", exact: true })).toBeEnabled();
  await dialog.getByRole("button", { name: "Save", exact: true }).click();
  await expect(dialog).toHaveCount(0);
  await expect(sec.getByRole("listitem").filter({ hasText: "Mid Launch" })).toBeVisible();
});

test("guided modal supports keyboard radio selection and narrow Deck viewport without horizontal overflow", async ({ page }) => {
  // Minimum desktop window / compact Steam Deck size (app min-width 1024x640)
  await page.setViewportSize({ width: 1024, height: 640 });
  await open(page, "/?mock=1#/profiles");
  await expect(page.getByRole("heading", { level: 1, name: "Profiles", exact: true })).toBeVisible();
  const pageOverflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
  expect(pageOverflow).toBeLessThanOrEqual(1);

  await page.getByRole("button", { name: "Copy this profile…", exact: true }).click();
  const dialog = page.getByRole("dialog", { name: "Copy this profile", exact: true });
  await expect(dialog).toBeVisible();
  const modalBox = await dialog.boundingBox();
  expect(modalBox).not.toBeNull();
  expect(modalBox!.width).toBeLessThanOrEqual(1024);
  expect(modalBox!.height).toBeLessThanOrEqual(640);

  // Keyboard: type name, Tab to radio group, ArrowDown to choose "Own copy of the current ones", Save visible & works
  await page.keyboard.type("Deck Keyboard");
  await page.keyboard.press("Tab");
  await page.keyboard.press("ArrowDown");
  await expect(dialog.getByTestId("profile-create-saves-choice").locator('input[value="copy-current"]')).toBeChecked();
  await expect(dialog.getByRole("button", { name: "Save", exact: true })).toBeVisible();
  await dialog.getByRole("button", { name: "Save", exact: true }).click();
  await expect(dialog).toHaveCount(0);
  await expect(page.getByTestId("profile-create-summary")).toBeVisible();
  const afterOverflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
  expect(afterOverflow).toBeLessThanOrEqual(1);
});

test("optional Profiles top-bar tab is hidden by default, toggles cleanly, and opens /profiles", async ({ page }) => {
  await open(page, "/?mock=1#/");
  await expect(tab(page, "Profiles")).toHaveCount(0);

  // Enable in Settings > General > Tabs at the top
  await open(page, "/?mock=1#/settings/general");
  const picker = page.getByTestId("nav-tabs");
  const profilesSwitch = picker.getByRole("switch", { name: "Profiles", exact: true });
  await expect(profilesSwitch).toHaveAttribute("aria-checked", "false");
  await expect(page.getByTestId("nav-tabs-hidden").getByRole("button", { name: "Profiles", exact: true })).toBeVisible();

  await profilesSwitch.click();
  await expect(profilesSwitch).toHaveAttribute("aria-checked", "true");
  await expect(tab(page, "Profiles")).toBeVisible();

  // Click the Profiles top-bar tab -> opens /profiles with active highlighting and full guided profile actions
  await tab(page, "Profiles").click();
  await expect(page).toHaveURL(/#\/profiles$/);
  await expect(tab(page, "Profiles")).toHaveAttribute("aria-current", "page");
  await expect(tab(page, "Profiles")).toHaveClass(/\bon\b/);
  await expect(mainNav(page).locator(".k-nav-dia .k-dia")).toBeVisible();
  await expect(page).toHaveTitle(/^Profiles\b/);
  await expect(page.getByRole("heading", { level: 1, name: "Profiles", exact: true })).toBeVisible();
  await expect(page.getByRole("button", { name: "Copy this profile…", exact: true })).toBeEnabled();
  await expect(page.getByRole("button", { name: "New empty profile…", exact: true })).toBeEnabled();

  // Create a profile directly from the /profiles page and see the summary banner there too
  await page.getByRole("button", { name: "New empty profile…", exact: true }).click();
  const dialog = page.getByRole("dialog", { name: "New empty profile", exact: true });
  await dialog.getByLabel("Name").fill("From Top Bar");
  await dialog.getByRole("button", { name: "Save", exact: true }).click();
  await expect(dialog).toHaveCount(0);
  await expect(page.getByTestId("profile-create-summary")).toContainText("Created empty profile From Top Bar");
  await expect(page.getByRole("region", { name: "Saved profiles", exact: true }).getByRole("listitem").filter({ hasText: "From Top Bar" })).toBeVisible();

  // Hide it again: tab disappears once leaving /profiles
  await page.locator(".k-head-link", { hasText: "Settings" }).click();
  await page.getByRole("link", { name: "General", exact: true }).click();
  await picker.getByRole("switch", { name: "Profiles", exact: true }).click();
  await expect(tab(page, "Profiles")).toHaveCount(0);

  // Opening via "Open a hidden page: Profiles" shows tab temporarily while on /profiles, gone on leave
  await page.getByTestId("nav-tabs-hidden").getByRole("button", { name: "Profiles", exact: true }).click();
  await expect(page).toHaveURL(/#\/profiles$/);
  await expect(tab(page, "Profiles")).toHaveAttribute("aria-current", "page");
  await tab(page, "Play").click();
  await expect(tab(page, "Profiles")).toHaveCount(0);
});
