// #317 field follow-up interactive flows (Desktop, keyboard and Steam Deck):
//   (1) Removing gameplay while a declared settings companion stays behind explains what remains before confirmation
//       (single, multi-select, already-installed off pair, removing both, opt-out);
//   (2) Switching gameplay off while its declared settings stay on shows an actionable explanation and restores
//       the exact pinned version (single toggle, keyboard Space, bulk/filtered Switch off + Undo, Deck A + Dialog);
//   (3) Older undeclared same-name packages across engines are clearly distinguishable by real engine and id in
//       list rows, details, and remove dialogs without grouping, auto-switching, or inferring settings/gameplay roles.
import { expect, test, type Page } from "@playwright/test";

type Mods = Record<string, { id: string; version: string; enabled: boolean }[]>;
type Mock = { __kilnMock: { emit: (n: string, v: unknown) => void } };

const api = <T,>(page: Page, fn: string, ...args: unknown[]) =>
  page.evaluate(async ([f, a]) => {
    const m = (await import("/src/api/commands.ts")) as unknown as Record<string, (...x: unknown[]) => Promise<unknown>>;
    return m[f as string](...(a as unknown[]));
  }, [fn, args] as const) as Promise<T>;
const profileMods = async (page: Page) => (await api<{ mods: Mods }>(page, "profileGet", "ember-run")).mods;
const libraryKeys = async (page: Page) => (await api<{ kind: string; id: string }[]>(page, "libraryList")).map((e) => `${e.kind}/${e.id}`);

async function desktop(page: Page) {
  await page.goto("/?companions=1#/");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await expect(page.locator(".k-hero .k-hero-say")).toHaveText(/mods on/, { timeout: 10_000 });
}

const list = (page: Page) => page.locator(".k-hero").getByRole("list", { name: "Mods" });
const rowByKey = (page: Page, key: string) => list(page).locator(`li.k-mod:has(button.k-mod-name[data-mod-key="${key}"])`);
const selbar = (page: Page) => page.getByRole("toolbar", { name: "Selected mods" });

test.describe("desktop", () => {
  test("gap 1: removing gameplay warns before confirmation (single, already-installed off pair, multi-select); removing both or settings-only has no companion warning", async ({ page }) => {
    await desktop(page);

    // Single remove of enabled gameplay (Map · Greeneye · unlock-map-markers) while Settings · Map stays on.
    await rowByKey(page, "greeneye/unlock-map-markers").getByRole("button", { name: "More for Map (Greeneye · unlock-map-markers)" }).click();
    await page.getByRole("menuitem", { name: "Remove", exact: true }).click();
    let dlg = page.getByRole("dialog", { name: "Remove Map (Greeneye · unlock-map-markers)?" });
    await expect(dlg).toBeVisible();
    await expect(dlg.getByTestId("remove-companion-warning")).toContainText(
      "Settings · Map (Kiln · worst-map-controls) stays switched on as settings only and will not provide gameplay after Map (Greeneye · unlock-map-markers) is removed.",
    );
    // Cancel leaves everything untouched.
    await dlg.getByRole("button", { name: "Cancel" }).click();
    await expect(dlg).toBeHidden();
    expect(await libraryKeys(page)).toContain("greeneye/unlock-map-markers");

    // Removing ONLY unused version 2.0.0 while 1.0.0 is pinned: no companion warning.
    await rowByKey(page, "greeneye/unlock-map-markers").getByRole("button", { name: "More for Map (Greeneye · unlock-map-markers)" }).click();
    await page.getByRole("menuitem", { name: "Remove 2.0.0", exact: true }).click();
    dlg = page.getByRole("dialog", { name: "Remove Map (Greeneye · unlock-map-markers) 2.0.0?" });
    await expect(dlg).toBeVisible();
    await expect(dlg.getByTestId("remove-companion-warning")).toHaveCount(0);
    await dlg.getByRole("button", { name: "Cancel" }).click();

    // Already-installed off pair (Radiance): removing gameplay still explains settings stays in list.
    await rowByKey(page, "greeneye/radiance").getByRole("button", { name: "More for Radiance (Greeneye · radiance)" }).click();
    await page.getByRole("menuitem", { name: "Remove", exact: true }).click();
    dlg = page.getByRole("dialog", { name: "Remove Radiance (Greeneye · radiance)?" });
    await expect(dlg.getByTestId("remove-companion-warning")).toContainText(
      "Settings · Radiance (Kiln · radiance-controls) stays in your list as settings only and will have no gameplay mod after Radiance (Greeneye · radiance) is removed.",
    );
    await dlg.getByRole("button", { name: "Cancel" }).click();

    // Removing ONLY declared settings companion (deliberate opt-out): no companion warning.
    await rowByKey(page, "kiln/worst-map-controls").getByRole("button", { name: "More for Settings · Map (Kiln · worst-map-controls)" }).click();
    await page.getByRole("menuitem", { name: "Remove", exact: true }).click();
    dlg = page.getByRole("dialog", { name: "Remove Settings · Map (Kiln · worst-map-controls)?" });
    await expect(dlg).toBeVisible();
    await expect(dlg.getByTestId("remove-companion-warning")).toHaveCount(0);
    await dlg.getByRole("button", { name: "Cancel" }).click();

    // Multi-select removing gameplay + unrelated mod warns about left-behind settings.
    await list(page).getByRole("checkbox", { name: "Select Map (Greeneye · unlock-map-markers)" }).click();
    await list(page).getByRole("checkbox", { name: "Select Big Stacks" }).click();
    await selbar(page).getByRole("button", { name: "Remove…" }).click();
    dlg = page.getByRole("dialog", { name: "Remove 2 mods?" });
    await expect(dlg.getByRole("list", { name: "Mods to remove" })).toContainText("Map (Greeneye · unlock-map-markers)");
    await expect(dlg.getByTestId("remove-companion-warning")).toContainText("Settings · Map (Kiln · worst-map-controls) stays switched on");
    await dlg.getByRole("button", { name: "Cancel" }).click();

    // Multi-select removing BOTH gameplay and declared settings: no left-behind warning.
    await list(page).getByRole("checkbox", { name: "Select Big Stacks" }).click(); // unselect Big Stacks
    await list(page).getByRole("checkbox", { name: "Select Settings · Map (Kiln · worst-map-controls)" }).click();
    await selbar(page).getByRole("button", { name: "Remove…" }).click();
    dlg = page.getByRole("dialog", { name: "Remove 2 mods?" });
    await expect(dlg.getByRole("list", { name: "Mods to remove" })).toContainText("Map (Greeneye · unlock-map-markers)");
    await expect(dlg.getByRole("list", { name: "Mods to remove" })).toContainText("Settings · Map (Kiln · worst-map-controls)");
    await expect(dlg.getByTestId("remove-companion-warning")).toHaveCount(0);
    await dlg.getByRole("button", { name: "Cancel" }).click();
    await selbar(page).getByRole("button", { name: "Clear" }).click();

    // Confirming single removal of gameplay removes ONLY gameplay; declared settings stays and warns.
    await rowByKey(page, "greeneye/unlock-map-markers").getByRole("button", { name: "More for Map (Greeneye · unlock-map-markers)" }).click();
    await page.getByRole("menuitem", { name: "Remove", exact: true }).click();
    dlg = page.getByRole("dialog", { name: "Remove Map (Greeneye · unlock-map-markers)?" });
    await dlg.getByRole("button", { name: "Remove", exact: true }).click();
    await expect(dlg).toBeHidden();
    await expect.poll(() => libraryKeys(page)).not.toContain("greeneye/unlock-map-markers");
    expect(await libraryKeys(page)).toContain("kiln/worst-map-controls");
    await expect(rowByKey(page, "kiln/worst-map-controls")).toContainText("Settings only");
  });

  test("gap 2: switching pinned gameplay off shows actionable explanation and restores exact pinned version (keyboard, inline restore, deliberate opt-out, bulk Undo)", async ({ page }) => {
    await desktop(page);

    // Keyboard Space on gameplay switch turns it off while leaving Settings · Map on.
    const sw = rowByKey(page, "greeneye/unlock-map-markers").getByRole("switch", { name: "Map (Greeneye · unlock-map-markers)" });
    await sw.focus();
    await page.keyboard.press("Space");

    const notice = page.getByTestId("companion-off-notice");
    await expect(notice).toBeVisible();
    await expect(notice).toContainText("Map (Greeneye · unlock-map-markers) is off");
    await expect(notice).toContainText("Settings · Map (Kiln · worst-map-controls) is still on as settings only");
    await expect.poll(async () => (await profileMods(page)).greeneye.find((m) => m.id === "unlock-map-markers")).toMatchObject({ version: "1.0.0", enabled: false });

    // Restore via Turn back on preserves exact pinned 1.0.0 (not 2.0.0) and dismisses the strip.
    await notice.getByTestId("companion-off-restore").click();
    await expect(notice).toHaveCount(0);
    await expect.poll(async () => (await profileMods(page)).greeneye.find((m) => m.id === "unlock-map-markers")).toMatchObject({ version: "1.0.0", enabled: true });

    // Deliberate opt-out: switch off, click OK to dismiss strip -> gameplay stays off, settings row keeps inline Turn on button.
    await sw.click();
    await expect(notice).toBeVisible();
    await notice.getByTestId("companion-off-dismiss").click();
    await expect(notice).toHaveCount(0);
    const inlineRestore = rowByKey(page, "kiln/worst-map-controls").getByTestId("companion-restore");
    await expect(inlineRestore).toContainText("Turn on Map (Greeneye · unlock-map-markers)");
    await inlineRestore.click();
    await expect(inlineRestore).toHaveCount(0);
    await expect.poll(async () => (await profileMods(page)).greeneye.find((m) => m.id === "unlock-map-markers")).toMatchObject({ version: "1.0.0", enabled: true });

    // Multi-select Switch off on gameplay only -> strip explains settings left behind; resolving via inline Turn on clears the stale persistent strip!
    await list(page).getByRole("checkbox", { name: "Select Map (Greeneye · unlock-map-markers)" }).click();
    await selbar(page).getByRole("button", { name: "Switch off" }).click();
    await expect(notice).toBeVisible();
    await expect(notice).toContainText("Switched 1 mod off");
    await expect(notice).toContainText("Settings · Map (Kiln · worst-map-controls) is still on as settings only");
    await expect.poll(async () => page.evaluate(async () => (await import("/src/pages/profiles/useProfileEdit.ts")).profileQueueState("ember-run").idle)).toBe(true);
    await rowByKey(page, "kiln/worst-map-controls").getByTestId("companion-restore").click();
    await expect(notice).toHaveCount(0);
    await expect.poll(async () => (await profileMods(page)).greeneye.find((m) => m.id === "unlock-map-markers")).toMatchObject({ version: "1.0.0", enabled: true });

    // Multi-select Switch off of gameplay + another mod -> resolving ONLY the gameplay companion drops the stale companion warning while keeping plain Undo for the other mod.
    await list(page).getByRole("checkbox", { name: "Select More Hotbars" }).click();
    await selbar(page).getByRole("button", { name: "Switch off" }).click();
    await expect(notice).toBeVisible();
    await expect(notice).toContainText("Switched 2 mods off");
    await expect(notice).toContainText("Settings · Map (Kiln · worst-map-controls) is still on as settings only");
    await expect.poll(async () => page.evaluate(async () => (await import("/src/pages/profiles/useProfileEdit.ts")).profileQueueState("ember-run").idle)).toBe(true);
    // Turning gameplay back on via inline button clears the stale companion warning (data-testid="companion-off-notice" gone) while Undo stays for More Hotbars.
    await rowByKey(page, "kiln/worst-map-controls").getByTestId("companion-restore").click();
    await expect(notice).toHaveCount(0);
    const plainUndo = page.locator(".k-mods-undo").filter({ hasText: "Switched 2 mods off" });
    await expect(plainUndo).toBeVisible();
    await expect(plainUndo).not.toContainText("settings only");
    await expect.poll(async () => page.evaluate(async () => (await import("/src/pages/profiles/useProfileEdit.ts")).profileQueueState("ember-run").idle)).toBe(true);
    await plainUndo.getByRole("button", { name: "Undo" }).click();
    await expect.poll(async () => (await profileMods(page)).kiln.find((m) => m.id === "more-hotbars")?.enabled).toBe(true);
    await selbar(page).getByRole("button", { name: "Clear" }).click();

    // Filtered Shown off (Kind = Greeneye hides Kiln Settings · Map) still catches hidden settings companion and Undo restores exact pinned v1.0.0.
    await page.getByRole("combobox", { name: "Kind" }).selectOption({ label: "Greeneye" });
    await page.locator(".k-mods-more").click();
    await page.getByRole("menuitem", { name: /^Shown off \(/ }).click();
    await expect(notice).toBeVisible();
    await expect(notice).toContainText("Settings · Map (Kiln · worst-map-controls) is still on as settings only");
    await expect.poll(async () => page.evaluate(async () => (await import("/src/pages/profiles/useProfileEdit.ts")).profileQueueState("ember-run").idle)).toBe(true);
    await notice.getByTestId("companion-off-restore").click();
    await expect(notice).toHaveCount(0);
    await expect.poll(async () => (await profileMods(page)).greeneye.find((m) => m.id === "unlock-map-markers")).toMatchObject({ version: "1.0.0", enabled: true });
    await page.getByRole("combobox", { name: "Kind" }).selectOption({ label: "Every kind" });

    // Switching declared settings off (deliberate opt-out of settings): no warning strip.
    await rowByKey(page, "kiln/worst-map-controls").getByRole("switch", { name: "Settings · Map (Kiln · worst-map-controls)" }).click();
    await expect(notice).toHaveCount(0);
  });

  test("gap 3: older undeclared same-name entries across engines are clearly distinguishable without inferring roles or dependencies", async ({ page }) => {
    await desktop(page);

    const geRow = rowByKey(page, "greeneye/legacy-map-core");
    const kilnRow = rowByKey(page, "kiln/legacy-map-ui");
    await expect(geRow).toContainText("Legacy Map");
    await expect(geRow).toContainText("Greeneye · legacy-map-core");
    await expect(kilnRow).toContainText("Legacy Map");
    await expect(kilnRow).toContainText("Kiln · legacy-map-ui");
    await expect(geRow).not.toContainText("Settings");
    await expect(kilnRow).not.toContainText("Settings");

    // Not visually grouped in a .k-mod-pair container.
    await expect(page.locator(".k-mod-pair", { hasText: "Legacy Map" })).toHaveCount(0);

    // Switching Greeneye Legacy Map off shows NO companion warning and leaves Kiln Legacy Map untouched.
    await geRow.getByRole("switch", { name: "Legacy Map (Greeneye · legacy-map-core)" }).click();
    await expect(page.getByTestId("companion-off-notice")).toHaveCount(0);
    await expect.poll(async () => (await profileMods(page)).kiln.find((m) => m.id === "legacy-map-ui")?.enabled).toBe(true);

    // Details panel shows real engine + id.
    await geRow.locator("button.k-mod-name").click();
    const details = page.getByTestId("mod-details");
    await expect(details).toContainText("Legacy Map (Greeneye · legacy-map-core)");
    await page.keyboard.press("Escape");

    // Single Remove shows factual engine/id and same-name note (never claiming settings/gameplay).
    await geRow.getByRole("button", { name: "More for Legacy Map (Greeneye · legacy-map-core)" }).click();
    await page.getByRole("menuitem", { name: "Remove", exact: true }).click();
    const dlg = page.getByRole("dialog", { name: "Remove Legacy Map (Greeneye · legacy-map-core)?" });
    await expect(dlg.getByTestId("remove-companion-warning")).toHaveCount(0);
    const sameNote = dlg.getByTestId("remove-same-name-note");
    await expect(sameNote).toContainText("Legacy Map (Kiln · legacy-map-ui)");
    await expect(sameNote).toContainText("Legacy Map (Greeneye · legacy-map-core)");
    expect((await sameNote.innerText()).toLowerCase()).not.toMatch(/settings|gameplay/);
    await page.keyboard.press("Escape");
    await expect(dlg).toBeHidden();
  });
});

test.describe("Deck", () => {
  test.use({ viewport: { width: 1280, height: 800 } });
  const pad = async (page: Page, button: string) => {
    for (const pressed of [true, false]) {
      await page.evaluate(([b, p]) => (window as unknown as Mock).__kilnMock
        .emit("kiln://gamepad", { kind: "button", button: b, pressed: p, repeat: false, device: "event9" }), [button, pressed] as const);
    }
    await page.waitForTimeout(60);
  };

  test("Deck Mods distinguishes same-name entries, warns on remove before confirm, and offers controller notice + restore on switch-off", async ({ page }) => {
    await page.goto("/?deck=steamdeck&companions=1#/deck/mods");
    await expect(page.locator('[data-deck-screen="mods"]')).toBeVisible();

    const geMap = page.locator('[data-deck-id="mod-greeneye-unlock-map-markers"]');
    const kilnLegacy = page.locator('[data-deck-id="mod-kiln-legacy-map-ui"]');
    const geLegacy = page.locator('[data-deck-id="mod-greeneye-legacy-map-core"]');
    await expect(geMap).toContainText("Map (Greeneye · unlock-map-markers)");
    await expect(geLegacy).toContainText("Legacy Map (Greeneye · legacy-map-core)");
    await expect(kilnLegacy).toContainText("Legacy Map (Kiln · legacy-map-ui)");

    // Pressing A on gameplay opens controller notice dialog with Turn back on focused; pressing A restores pinned 1.0.0.
    await geMap.focus();
    await pad(page, "a");
    const notice = page.locator('[data-deck-dialog="notice"]');
    await expect(notice).toBeVisible();
    await expect(notice).toContainText("Settings · Map (Kiln · worst-map-controls) is still on as settings only");
    await expect(notice.getByRole("button", { name: "Turn back on" })).toBeFocused();
    await expect.poll(async () => page.evaluate(async () => (await import("/src/pages/profiles/useProfileEdit.ts")).profileQueueState("ember-run").idle)).toBe(true);
    await pad(page, "a");
    await expect(notice).toHaveCount(0);
    await expect.poll(async () => (await profileMods(page)).greeneye.find((m) => m.id === "unlock-map-markers")).toMatchObject({ version: "1.0.0", enabled: true });

    // Deliberate opt-out with B keeps gameplay off and shows restore DeckButton above the list.
    await geMap.focus();
    await pad(page, "a");
    await expect(notice).toBeVisible();
    await pad(page, "b");
    await expect(notice).toHaveCount(0);
    const restoreBtn = page.locator('[data-deck-id="restore-greeneye-unlock-map-markers"]');
    await expect(restoreBtn).toContainText("Turn on Map (Greeneye · unlock-map-markers)");
    await restoreBtn.focus();
    await pad(page, "a");
    await expect(restoreBtn).toHaveCount(0);
    await expect.poll(async () => (await profileMods(page)).greeneye.find((m) => m.id === "unlock-map-markers")).toMatchObject({ version: "1.0.0", enabled: true });

    // Pressing X on gameplay shows declared settings-left-behind warning BEFORE confirmation; B cancels cleanly.
    await geMap.focus();
    await pad(page, "x");
    const rmDlg = page.locator('[data-deck-dialog="remove"]');
    await expect(rmDlg).toBeVisible();
    await expect(rmDlg).toContainText("Remove Map (Greeneye · unlock-map-markers)?");
    await expect(rmDlg.getByTestId("remove-companion-warning")).toContainText("Settings · Map (Kiln · worst-map-controls) stays switched on");
    await pad(page, "b");
    await expect(rmDlg).toHaveCount(0);

    // Pressing X on undeclared Legacy Map shows factual same-name note with no settings/gameplay claim.
    await geLegacy.focus();
    await pad(page, "x");
    await expect(rmDlg).toBeVisible();
    await expect(rmDlg.getByTestId("remove-companion-warning")).toHaveCount(0);
    const sameNote = rmDlg.getByTestId("remove-same-name-note");
    await expect(sameNote).toContainText("Legacy Map (Kiln · legacy-map-ui)");
    expect((await sameNote.innerText()).toLowerCase()).not.toMatch(/settings|gameplay/);
    await pad(page, "b");
    await expect(rmDlg).toHaveCount(0);

    // Deck multi-select (L2 + R2): Switch off gameplay warns in persistent notice with Undo; Remove… warns before confirm.
    await geMap.focus();
    await pad(page, "lt");
    await pad(page, "rt");
    const selMenu = page.locator('[data-deck-dialog="selected"]');
    await expect(selMenu).toBeVisible();
    await selMenu.locator('[data-deck-id="sel-off"]').focus();
    await pad(page, "a");
    await expect(notice).toBeVisible();
    await expect(notice).toContainText("Settings · Map (Kiln · worst-map-controls) is still on as settings only");
    await expect.poll(async () => page.evaluate(async () => (await import("/src/pages/profiles/useProfileEdit.ts")).profileQueueState("ember-run").idle)).toBe(true);
    await notice.getByRole("button", { name: "Undo" }).focus();
    await pad(page, "a");
    await expect(notice).toHaveCount(0);
    await expect.poll(async () => (await profileMods(page)).greeneye.find((m) => m.id === "unlock-map-markers")).toMatchObject({ version: "1.0.0", enabled: true });

    await pad(page, "rt");
    await expect(selMenu).toBeVisible();
    await selMenu.locator('[data-deck-id="sel-remove"]').focus();
    await pad(page, "a");
    const rmMany = page.locator('[data-deck-dialog="remove-many"]');
    await expect(rmMany).toBeVisible();
    await expect(rmMany.getByTestId("remove-companion-warning")).toContainText("Settings · Map (Kiln · worst-map-controls) stays switched on");
    await pad(page, "b");
    await expect(rmMany).toHaveCount(0);
  });
});
