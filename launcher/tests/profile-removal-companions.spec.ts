// #317 single player-facing mod entry for `settingsFor` companions (Desktop, keyboard and Steam Deck):
//   (1) Paired gameplay + Kiln settings companion renders as ONE row with compact "+ Kiln settings" badge
//       and expandable details panel (version, id, independent toggle opt-out, remove settings only);
//   (2) Toggling paired entry ON/OFF toggles both together, preserves exact pinned versions, respects explicit
//       companion opt-outs across toggles and bulk/filtered switches + Undo, and never leaves companion active while off;
//   (3) Removing paired entry removes both cleanly by default (single + multi-select), warns clearly when unchecking
//       "Also remove paired Kiln settings", leaves unused-version removal untouched, and supports "Remove settings only";
//   (4) Orphan/standalone companions stay visible as their own row with a clear missing-gameplay warning (and quick
//       action to add/enable when target gameplay is in the Library, immediately collapsing into one paired entry);
//   (5) Independent non-settingsFor mods (kiln:worst-map-hd) and older undeclared same-name cross-engine entries
//       (Legacy Map) stay separate and never guess pairs by name.
import { expect, test, type Page } from "@playwright/test";

type Mods = Record<string, { id: string; version: string; enabled: boolean }[]>;
type ProfileDto = { mods: Mods; companionOptOuts?: string[] };
type Mock = { __kilnMock: { emit: (n: string, v: unknown) => void } };

const api = <T,>(page: Page, fn: string, ...args: unknown[]) =>
  page.evaluate(async ([f, a]) => {
    const m = (await import("/src/api/commands.ts")) as unknown as Record<string, (...x: unknown[]) => Promise<unknown>>;
    return m[f as string](...(a as unknown[]));
  }, [fn, args] as const) as Promise<T>;
const profileState = async (page: Page) => api<ProfileDto>(page, "profileGet", "ember-run");
const profileMods = async (page: Page) => (await profileState(page)).mods;
const libraryKeys = async (page: Page) => (await api<{ kind: string; id: string }[]>(page, "libraryList")).map((e) => `${e.kind}/${e.id}`);
const queueIdle = (page: Page) => page.evaluate(async () => (await import("/src/pages/profiles/useProfileEdit.ts")).profileQueueState("ember-run").idle);

async function desktop(page: Page) {
  await page.goto("/?companions=1#/");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await expect(page.locator(".k-hero .k-hero-say")).toHaveText(/mods on/, { timeout: 10_000 });
}

const list = (page: Page) => page.locator(".k-hero").getByRole("list", { name: "Mods" });
const rowByKey = (page: Page, key: string) => list(page).locator(`li.k-mod:has(button.k-mod-name[data-mod-key="${key}"])`);
const selbar = (page: Page) => page.getByRole("toolbar", { name: "Selected mods" });

test.describe("desktop", () => {
  test("paired single-entry rendering, toggle on/off, explicit opt-out, bulk/filtered Undo, and independent Worst Map HD", async ({ page }) => {
    await desktop(page);

    // Paired Map renders as ONE entry (no separate worst-map-controls row, no .k-mod-pair wrapper).
    const mapRow = rowByKey(page, "greeneye/unlock-map-markers");
    await expect(mapRow).toBeVisible();
    await expect(rowByKey(page, "kiln/worst-map-controls")).toHaveCount(0);
    await expect(page.locator(".k-mod-pair")).toHaveCount(0);
    await expect(mapRow.getByTestId("paired-companion-badge")).toHaveText("+ Kiln settings");

    // Paired Radiance (off in Library) also renders as ONE entry; opting out ("Keep off") and re-including ("Include again")
    // while Radiance is NOT yet in the profile keeps it ONE paired row (never orphans radiance-controls), and pill stays dimmed while off.
    const radRow = rowByKey(page, "greeneye/radiance");
    await expect(radRow).toBeVisible();
    await expect(rowByKey(page, "kiln/radiance-controls")).toHaveCount(0);
    await expect(radRow.getByTestId("paired-companion-badge")).toHaveText("+ Kiln settings");
    await expect(radRow.getByTestId("paired-companion-badge")).toHaveClass(/\boff\b/);
    await radRow.getByTestId("paired-companion-badge").click();
    await page.getByTestId("companion-detail-toggle").click();
    await expect(radRow.getByTestId("paired-companion-badge")).toHaveText("Kiln settings off");
    await page.getByTestId("companion-detail-toggle").click();
    await expect(radRow.getByTestId("paired-companion-badge")).toHaveText("+ Kiln settings");
    await expect(rowByKey(page, "kiln/radiance-controls")).toHaveCount(0);
    await page.keyboard.press("Escape");
    // Toggling Radiance ON adds & enables BOTH together, and badge lights up (no .off class).
    await radRow.getByRole("switch", { name: "Radiance" }).click();
    await expect.poll(async () => {
      const m = await profileMods(page);
      return [
        m.greeneye.find((x) => x.id === "radiance")?.enabled ?? false,
        m.kiln.find((x) => x.id === "radiance-controls")?.enabled ?? false,
      ];
    }).toEqual([true, true]);
    await expect(radRow.getByTestId("paired-companion-badge")).not.toHaveClass(/\boff\b/);

    // Independent kiln:worst-map-hd stays its own completely separate entry without a settings badge.
    const hdRow = rowByKey(page, "kiln/worst-map-hd");
    await expect(hdRow).toBeVisible();
    await expect(hdRow.getByTestId("paired-companion-badge")).toHaveCount(0);

    // Toggling paired Map OFF via keyboard Space switches BOTH halves off together (never leaves companion active) and preserves pinned v1.0.0.
    const mapSw = mapRow.getByRole("switch", { name: "Map" });
    await mapSw.focus();
    await page.keyboard.press("Space");
    await expect(page.getByTestId("companion-off-notice")).toHaveCount(0);
    await expect.poll(async () => {
      const m = await profileMods(page);
      return [
        m.greeneye.find((x) => x.id === "unlock-map-markers"),
        m.kiln.find((x) => x.id === "worst-map-controls"),
      ];
    }).toEqual([
      expect.objectContaining({ version: "1.0.0", enabled: false }),
      expect.objectContaining({ version: "1.0.0", enabled: false }),
    ]);
    await expect(rowByKey(page, "kiln/worst-map-controls")).toHaveCount(0);

    // Toggling paired Map back ON switches BOTH halves back on together (still pinned v1.0.0).
    await mapSw.click();
    await expect.poll(async () => {
      const m = await profileMods(page);
      return [
        m.greeneye.find((x) => x.id === "unlock-map-markers"),
        m.kiln.find((x) => x.id === "worst-map-controls"),
      ];
    }).toEqual([
      expect.objectContaining({ version: "1.0.0", enabled: true }),
      expect.objectContaining({ version: "1.0.0", enabled: true }),
    ]);

    // Clicking "+ Kiln settings" badge opens ModDetails showing companion id, version, and independent opt-out toggle.
    await mapRow.getByTestId("paired-companion-badge").click();
    const details = page.getByTestId("mod-details");
    const compSec = details.getByTestId("mod-details-companion");
    await expect(compSec).toBeVisible();
    await expect(compSec.getByTestId("mod-details-companion-id")).toHaveText("worst-map-controls");
    await expect(compSec.getByTestId("mod-details-companion-version")).toHaveText("1.0.0");

    // Explicit opt-out: turn off ONLY Kiln settings companion -> gameplay stays ON, badge updates to "Kiln settings off", opt-out persisted.
    await compSec.getByTestId("companion-detail-toggle").click();
    await expect(mapRow.getByTestId("paired-companion-badge")).toHaveText("Kiln settings off");
    await expect.poll(async () => {
      const st = await profileState(page);
      return {
        gameOn: st.mods.greeneye.find((x) => x.id === "unlock-map-markers")?.enabled,
        compOn: st.mods.kiln.find((x) => x.id === "worst-map-controls")?.enabled,
        optOuts: st.companionOptOuts ?? [],
      };
    }).toEqual({ gameOn: true, compOn: false, optOuts: ["kiln/worst-map-controls"] });

    // Toggling the paired Map OFF and back ON respects the explicit companion opt-out (companion stays OFF!).
    await mapSw.click();
    await expect.poll(async () => (await profileMods(page)).greeneye.find((x) => x.id === "unlock-map-markers")?.enabled).toBe(false);
    await mapSw.click();
    await expect.poll(async () => {
      const m = await profileMods(page);
      return [
        m.greeneye.find((x) => x.id === "unlock-map-markers")?.enabled,
        m.kiln.find((x) => x.id === "worst-map-controls")?.enabled,
      ];
    }).toEqual([true, false]);
    await expect(mapRow.getByTestId("paired-companion-badge")).toHaveText("Kiln settings off");

    // Explicitly turning Kiln settings back ON clears opt-out and restores "+ Kiln settings".
    await compSec.getByTestId("companion-detail-toggle").click();
    await expect(mapRow.getByTestId("paired-companion-badge")).toHaveText("+ Kiln settings");
    await expect.poll(async () => {
      const st = await profileState(page);
      return [st.mods.kiln.find((x) => x.id === "worst-map-controls")?.enabled, st.companionOptOuts ?? []];
    }).toEqual([true, []]);
    await page.keyboard.press("Escape");

    // Filtered Shown off (Kind = Greeneye) switches off paired gameplay AND companion cleanly; Undo restores both pinned v1.0.0!
    await page.getByRole("combobox", { name: "Kind" }).selectOption({ label: "Greeneye" });
    await page.locator(".k-mods-more").click();
    await page.getByRole("menuitem", { name: /^Shown off \(/ }).click();
    await expect(page.getByTestId("companion-off-notice")).toHaveCount(0);
    await expect.poll(async () => {
      const m = await profileMods(page);
      return [
        m.greeneye.find((x) => x.id === "unlock-map-markers")?.enabled,
        m.kiln.find((x) => x.id === "worst-map-controls")?.enabled,
      ];
    }).toEqual([false, false]);
    await expect.poll(() => queueIdle(page)).toBe(true);
    await page.locator(".k-mods-undo").getByRole("button", { name: "Undo" }).click();
    await expect.poll(async () => {
      const m = await profileMods(page);
      return [
        m.greeneye.find((x) => x.id === "unlock-map-markers"),
        m.kiln.find((x) => x.id === "worst-map-controls"),
      ];
    }).toEqual([
      expect.objectContaining({ version: "1.0.0", enabled: true }),
      expect.objectContaining({ version: "1.0.0", enabled: true }),
    ]);
    await page.getByRole("combobox", { name: "Kind" }).selectOption({ label: "Every kind" });
  });

  test("paired removal removes both cleanly by default, warns if keeping companion, handles unused version & remove settings only", async ({ page }) => {
    await desktop(page);

    const mapRow = rowByKey(page, "greeneye/unlock-map-markers");

    // Removing unused version 2.0.0 while 1.0.0 is pinned: no companion checkbox, no companion warning.
    await mapRow.getByRole("button", { name: "More for Map" }).click();
    await page.getByRole("menuitem", { name: "Remove 2.0.0", exact: true }).click();
    let dlg = page.getByRole("dialog", { name: "Remove Map 2.0.0?" });
    await expect(dlg).toBeVisible();
    await expect(dlg.getByTestId("remove-include-companion")).toHaveCount(0);
    await expect(dlg.getByTestId("remove-companion-warning")).toHaveCount(0);
    await dlg.getByRole("button", { name: "Cancel" }).click();

    // Removing paired Radiance (both in Library, off, with an explicit opt-out): checked by default to remove both with NO warning;
    // unchecking warns cleanly, and confirming cleans up BOTH packages AND the persisted companionOptOuts entry!
    const radRow = rowByKey(page, "greeneye/radiance");
    await radRow.getByTestId("paired-companion-badge").click();
    await page.getByTestId("companion-detail-toggle").click();
    await expect.poll(async () => (await profileState(page)).companionOptOuts ?? []).toContain("kiln/radiance-controls");
    await page.keyboard.press("Escape");
    await radRow.getByRole("button", { name: "More for Radiance" }).click();
    await page.getByRole("menuitem", { name: "Remove", exact: true }).click();
    dlg = page.getByRole("dialog", { name: "Remove Radiance?" });
    const includeCb = dlg.getByTestId("remove-include-companion").locator("input[type='checkbox']");
    await expect(includeCb).toBeChecked();
    await expect(dlg.getByTestId("remove-companion-warning")).toHaveCount(0);
    await includeCb.uncheck();
    await expect(dlg.getByTestId("remove-companion-warning")).toContainText("radiance-controls");
    // Re-check and confirm: removes BOTH radiance AND radiance-controls AND clears stale companionOptOuts!
    await includeCb.check();
    await expect(dlg.getByTestId("remove-companion-warning")).toHaveCount(0);
    await dlg.getByRole("button", { name: "Remove", exact: true }).click();
    await expect(dlg).toBeHidden();
    await expect.poll(() => libraryKeys(page)).not.toContain("greeneye/radiance");
    await expect.poll(() => libraryKeys(page)).not.toContain("kiln/radiance-controls");
    await expect.poll(async () => (await profileState(page)).companionOptOuts ?? []).not.toContain("kiln/radiance-controls");

    // Multi-select Remove on paired Map + independent Worst Map HD expands to remove Map, worst-map-controls, and worst-map-hd with no warning.
    await list(page).getByRole("checkbox", { name: "Select Map" }).click();
    await list(page).getByRole("checkbox", { name: "Select Worst Map HD" }).click();
    await selbar(page).getByRole("button", { name: "Remove…" }).click();
    dlg = page.getByRole("dialog", { name: "Remove 3 mods?" });
    await expect(dlg.getByRole("list", { name: "Mods to remove" })).toContainText("Map (Greeneye · unlock-map-markers)");
    await expect(dlg.getByRole("list", { name: "Mods to remove" })).toContainText("Settings · Map (Kiln · worst-map-controls)");
    await expect(dlg.getByRole("list", { name: "Mods to remove" })).toContainText("Worst Map HD");
    await expect(dlg.getByTestId("remove-companion-warning")).toHaveCount(0);
    await dlg.getByRole("button", { name: "Cancel" }).click();
    await selbar(page).getByRole("button", { name: "Clear" }).click();

    // Unchecking "Also remove paired Kiln settings" on Map and confirming removes ONLY gameplay, leaving worst-map-controls visible as an orphan warning row!
    await mapRow.getByRole("button", { name: "More for Map" }).click();
    await page.getByRole("menuitem", { name: "Remove", exact: true }).click();
    dlg = page.getByRole("dialog", { name: "Remove Map?" });
    await dlg.getByTestId("remove-include-companion").locator("input[type='checkbox']").uncheck();
    await expect(dlg.getByTestId("remove-companion-warning")).toContainText("Settings · Map (Kiln · worst-map-controls) stays switched on");
    await dlg.getByRole("button", { name: "Remove", exact: true }).click();
    await expect(dlg).toBeHidden();
    await expect.poll(() => libraryKeys(page)).not.toContain("greeneye/unlock-map-markers");
    expect(await libraryKeys(page)).toContain("kiln/worst-map-controls");
    const orphanMapCtrl = rowByKey(page, "kiln/worst-map-controls");
    await expect(orphanMapCtrl).toBeVisible();
    await expect(orphanMapCtrl).toContainText("Settings only");
  });

  test("orphan companion shows missing-gameplay warning & quick action to pair, while undeclared Legacy Map stays separate", async ({ page }) => {
    await desktop(page);

    // 1. Standalone orphan without gameplay in Library (deshrouded-controls): visible with warning naming greeneye:deshrouded, no fake restore button.
    const orphanMissing = rowByKey(page, "kiln/deshrouded-controls");
    await expect(orphanMissing).toBeVisible();
    await expect(orphanMissing).toContainText("Settings · Deshrouded");
    await expect(orphanMissing).toContainText("Settings only. Import or enable greeneye:deshrouded for gameplay.");
    await expect(orphanMissing.getByTestId("companion-restore")).toHaveCount(0);

    // 2. Orphan companion whose target gameplay IS in Library (teleport-controls): visible with warning + Turn on quick action;
    //    clicking Turn on adds & enables greeneye:embervale-teleport and immediately collapses both into ONE paired entry!
    const orphanInLib = rowByKey(page, "kiln/teleport-controls");
    await expect(orphanInLib).toBeVisible();
    await expect(orphanInLib).toContainText("Settings only");
    const quickBtn = orphanInLib.getByTestId("companion-restore");
    await expect(quickBtn).toContainText("Turn on Embervale Teleport (Greeneye · embervale-teleport)");
    await quickBtn.click();

    await expect(rowByKey(page, "kiln/teleport-controls")).toHaveCount(0);
    const pairedTp = rowByKey(page, "greeneye/embervale-teleport");
    await expect(pairedTp).toBeVisible();
    await expect(pairedTp.getByTestId("paired-companion-badge")).toHaveText("+ Kiln settings");
    await expect.poll(async () => {
      const m = await profileMods(page);
      return [
        m.greeneye.find((x) => x.id === "embervale-teleport")?.enabled,
        m.kiln.find((x) => x.id === "teleport-controls")?.enabled,
      ];
    }).toEqual([true, true]);

    // Power-user "Remove settings only" from Details removes ONLY teleport-controls, leaves embervale-teleport intact,
    // and keeps keyboard focus inside ModDetails instead of dropping to document.body.
    await pairedTp.getByTestId("paired-companion-badge").click();
    await page.getByTestId("companion-detail-remove").click();
    const rmOnlyDlg = page.getByRole("dialog", { name: /Remove Settings · Embervale Teleport/ });
    await expect(rmOnlyDlg).toBeVisible();
    await expect(rmOnlyDlg.getByTestId("remove-companion-warning")).toHaveCount(0);
    await rmOnlyDlg.getByRole("button", { name: "Remove", exact: true }).click();
    await expect(rmOnlyDlg).toBeHidden();
    await expect.poll(() => libraryKeys(page)).not.toContain("kiln/teleport-controls");
    expect(await libraryKeys(page)).toContain("greeneye/embervale-teleport");
    await expect(pairedTp.getByTestId("paired-companion-badge")).toHaveCount(0);
    await expect(page.getByTestId("mod-details-close")).toBeFocused();

    // 3. Older undeclared same-name entries across engines (Legacy Map): stay two separate rows, clearly distinguishable without inferring roles.
    const geRow = rowByKey(page, "greeneye/legacy-map-core");
    const kilnRow = rowByKey(page, "kiln/legacy-map-ui");
    await expect(geRow).toContainText("Legacy Map");
    await expect(geRow).toContainText("Greeneye · legacy-map-core");
    await expect(kilnRow).toContainText("Legacy Map");
    await expect(kilnRow).toContainText("Kiln · legacy-map-ui");
    await expect(geRow.getByTestId("paired-companion-badge")).toHaveCount(0);
    await expect(kilnRow.getByTestId("paired-companion-badge")).toHaveCount(0);

    await geRow.getByRole("switch", { name: "Legacy Map (Greeneye · legacy-map-core)" }).click();
    await expect(page.getByTestId("companion-off-notice")).toHaveCount(0);
    await expect.poll(async () => (await profileMods(page)).kiln.find((m) => m.id === "legacy-map-ui")?.enabled).toBe(true);

    await geRow.getByRole("button", { name: "More for Legacy Map (Greeneye · legacy-map-core)" }).click();
    await page.getByRole("menuitem", { name: "Remove", exact: true }).click();
    const dlg = page.getByRole("dialog", { name: "Remove Legacy Map (Greeneye · legacy-map-core)?" });
    await expect(dlg.getByTestId("remove-companion-warning")).toHaveCount(0);
    const sameNote = dlg.getByTestId("remove-same-name-note");
    await expect(sameNote).toContainText("Legacy Map (Kiln · legacy-map-ui)");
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

  test("Deck Mods collapses paired entries, toggles both on A, manages opt-out on Y, removes cleanly on X, and restores orphan companions", async ({ page }) => {
    await page.goto("/?deck=steamdeck&companions=1#/deck/mods");
    await expect(page.locator('[data-deck-screen="mods"]')).toBeVisible();

    const geMap = page.locator('[data-deck-id="mod-greeneye-unlock-map-markers"]');
    const kilnLegacy = page.locator('[data-deck-id="mod-kiln-legacy-map-ui"]');
    const geLegacy = page.locator('[data-deck-id="mod-greeneye-legacy-map-core"]');
    await expect(geMap).toBeVisible();
    await expect(geMap).toContainText("+ Kiln settings");
    await expect(page.locator('[data-deck-id="mod-kiln-worst-map-controls"]')).toHaveCount(0);
    await expect(page.locator('[data-deck-id="mod-kiln-worst-map-hd"]')).toBeVisible();
    await expect(geLegacy).toContainText("Legacy Map (Greeneye · legacy-map-core)");
    await expect(kilnLegacy).toContainText("Legacy Map (Kiln · legacy-map-ui)");

    // Pressing A on paired Map toggles BOTH off together (preserving pinned 1.0.0) and back on together!
    // (its button takes no focus until the profile has loaded, which a fast machine is ahead of)
    await expect(geMap).toBeEnabled();
    await geMap.focus();
    await expect(geMap).toBeFocused();
    await pad(page, "a");
    await expect(page.locator('[data-deck-dialog="notice"]')).toHaveCount(0);
    await expect.poll(async () => {
      const m = await profileMods(page);
      return [
        m.greeneye.find((x) => x.id === "unlock-map-markers"),
        m.kiln.find((x) => x.id === "worst-map-controls"),
      ];
    }).toEqual([
      expect.objectContaining({ version: "1.0.0", enabled: false }),
      expect.objectContaining({ version: "1.0.0", enabled: false }),
    ]);
    await pad(page, "a");
    await expect.poll(async () => {
      const m = await profileMods(page);
      return [
        m.greeneye.find((x) => x.id === "unlock-map-markers")?.enabled,
        m.kiln.find((x) => x.id === "worst-map-controls")?.enabled,
      ];
    }).toEqual([true, true]);

    // Pressing Y on paired Map opens Kiln settings dialog; toggling companion opts out cleanly and survives toggle off/on!
    await geMap.focus();
    await pad(page, "y");
    const compDlg = page.locator('[data-deck-dialog="companion"]');
    await expect(compDlg).toBeVisible();
    await compDlg.locator('[data-deck-id="companion-toggle"]').focus();
    await pad(page, "a");
    await expect(geMap).toContainText("Kiln settings off");
    await pad(page, "b");
    await expect(compDlg).toHaveCount(0);

    // Pressing X on paired Map removes both by default (no warning); toggling off "Also remove paired Kiln settings"
    // shows warning AND keeps focus on the toggle instead of jumping back to destructive Remove!
    await geMap.focus();
    await pad(page, "x");
    const rmDlg = page.locator('[data-deck-dialog="remove"]');
    await expect(rmDlg).toBeVisible();
    await expect(rmDlg.getByTestId("remove-companion-warning")).toHaveCount(0);
    const rmCompToggle = rmDlg.locator('[data-deck-id="remove-companion-toggle"]');
    await rmCompToggle.focus();
    await pad(page, "a");
    await expect(rmDlg.getByTestId("remove-companion-warning")).toContainText("worst-map-controls");
    await expect(rmCompToggle).toBeFocused();
    await pad(page, "b");
    await expect(rmDlg).toHaveCount(0);

    // Off paired Radiance: opening Y companion dialog never shows lit "On" while gameplay is off;
    // then pressing A (without moving focus) + X removes BOTH from profile & library cleanly (live focusKey).
    const geRad = page.locator('[data-deck-id="mod-greeneye-radiance"]');
    await geRad.focus();
    await pad(page, "y");
    await expect(compDlg).toBeVisible();
    await expect(compDlg.locator('[data-deck-id="companion-toggle"] .deck-row-end')).not.toHaveText("On");
    await pad(page, "b");
    await expect(compDlg).toHaveCount(0);
    await geRad.focus();
    await pad(page, "a");
    await expect.poll(async () => (await profileMods(page)).greeneye.find((x) => x.id === "radiance")?.enabled).toBe(true);
    await pad(page, "x");
    await expect(rmDlg).toBeVisible();
    await expect(rmDlg.locator('[data-deck-id="remove-confirm"]')).toBeFocused();
    await pad(page, "a");
    await expect(rmDlg).toHaveCount(0);
    await expect.poll(() => libraryKeys(page)).not.toContain("greeneye/radiance");
    await expect.poll(() => libraryKeys(page)).not.toContain("kiln/radiance-controls");
    await expect.poll(async () => (await profileMods(page)).greeneye.some((x) => x.id === "radiance")).toBe(false);
    await expect.poll(async () => (await profileMods(page)).kiln.some((x) => x.id === "radiance-controls")).toBe(false);

    // Orphan teleport-controls shows controller-focusable Turn on button above list; pressing A pairs them into one row!
    const restoreBtn = page.locator('[data-deck-id="restore-greeneye-embervale-teleport"]');
    await expect(restoreBtn).toBeVisible();
    await restoreBtn.focus();
    await pad(page, "a");
    await expect(restoreBtn).toHaveCount(0);
    await expect(page.locator('[data-deck-id="mod-kiln-teleport-controls"]')).toHaveCount(0);
    await expect(page.locator('[data-deck-id="mod-greeneye-embervale-teleport"]')).toContainText("+ Kiln settings");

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
  });
});
