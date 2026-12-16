// 0.2.0-dev.33.10 Lane 2: Pre-vanilla launch warning, pre-rollback (< 0.2.0-dev.33.10) warning,
// Deck vanilla warning, and Saves page "Needs Kiln 33.10+" badge.
import { expect, test, type Page } from "@playwright/test";

interface MockWorldEnvelope {
  displayName?: string | null;
  file: string;
  path: string;
  steamId?: string | null;
  baseCount: number;
  uniqueL6Chunks: number;
  estimatedL6Mib: number;
  exceedsVanilla: boolean;
}

type MockApi = {
  __kilnMock: {
    setVoxelEnvelope: (worlds: MockWorldEnvelope[], gameId?: string) => void;
    setSaveFiles: (files: unknown[], gameId?: string) => void;
    setRuntimeBundles: (versions: string[], installed?: string, gameId?: string) => void;
    planCommand: (cmd: string, plan: unknown) => void;
    openGate: (name: string) => void;
    emit: (name: string, event: unknown) => void;
    setSwitchBack: (from: string, to: string) => void;
    calls: () => string[];
    scriptStart: (o: unknown) => void;
    stopGame: () => void;
  };
};

const OVERGROWN_WORLD: MockWorldEnvelope = {
  displayName: "Mega Citadel",
  file: "world0.ksd",
  path: "userdata/12345678/1203620/remote/world0.ksd",
  steamId: "12345678",
  baseCount: 35,
  uniqueL6Chunks: 34_000,
  estimatedL6Mib: 31.4,
  exceedsVanilla: true,
};

const mock = (page: Page) => ({
  setVoxelEnvelope: (worlds: MockWorldEnvelope[]) =>
    page.evaluate((w) => (window as unknown as MockApi).__kilnMock.setVoxelEnvelope(w), worlds),
  setSaveFiles: (files: unknown[]) =>
    page.evaluate((f) => (window as unknown as MockApi).__kilnMock.setSaveFiles(f), files),
  setRuntimeBundles: (versions: string[], installed?: string) =>
    page.evaluate(([v, cur]) => (window as unknown as MockApi).__kilnMock.setRuntimeBundles(v, cur), [versions, installed] as const),
  plan: (cmd: string, plan: unknown) =>
    page.evaluate(([c, p]) => (window as unknown as MockApi).__kilnMock.planCommand(c, p), [cmd, plan] as const),
  gamepad: (event: object) =>
    page.evaluate((e) => (window as unknown as MockApi).__kilnMock.emit("kiln://gamepad", { ...e, device: "event9" }), event),
  calls: (cmd: string) =>
    page.evaluate((c) => (window as unknown as MockApi).__kilnMock.calls().filter((x) => x === c).length, cmd),
  script: (o: unknown) =>
    page.evaluate((x) => (window as unknown as MockApi).__kilnMock.scriptStart(x), o),
  stop: () =>
    page.evaluate(() => (window as unknown as MockApi).__kilnMock.stopGame()),
});

async function open(page: Page, hash = "/#/") {
  await page.goto(hash);
  await page.locator(".k-splash").waitFor({ state: "detached" });
}

async function triggerPlayVanilla(page: Page) {
  await page.getByRole("button", { name: "Vanilla", exact: true }).click();
  await page.getByRole("dialog", { name: "Play vanilla once" }).getByRole("button", { name: "Play vanilla" }).click();
}

test("vanilla launch stays silent when no local worlds exceed vanilla limits", async ({ page }) => {
  await open(page);
  await mock(page).script({ scale: 0.02 });
  await mock(page).setVoxelEnvelope([]);
  const before = await mock(page).calls("launch_play");

  await triggerPlayVanilla(page);

  await expect(page.getByTestId("vanilla-voxel-guard")).toHaveCount(0);
  await expect(page.locator(".k-head-state")).toHaveText(/^Vanilla/, { timeout: 20_000 });
  expect(await mock(page).calls("launch_play")).toBe(before + 1);

  await mock(page).stop();
});

test("vanilla launch warns on overgrown worlds, supports backup, cancel, and explicit confirm", async ({ page }) => {
  await open(page);
  await mock(page).script({ scale: 0.02 });
  await mock(page).setVoxelEnvelope([OVERGROWN_WORLD]);
  const playsBefore = await mock(page).calls("launch_play");
  const backupsBefore = await mock(page).calls("saves_backup");

  await triggerPlayVanilla(page);

  // Dialog appears naming the overgrown world with altars and chunks.
  const guard = page.getByTestId("vanilla-voxel-guard");
  await expect(guard).toBeVisible();
  await expect(guard).toContainText("Mega Citadel (35 altars, ~34,000 chunks)");
  await expect(guard).toContainText("0.2.0-dev.33.10");

  // One-click backup inside the dialog works, marks itself saved, and keeps focus inside the modal.
  await page.getByTestId("voxel-guard-backup").click();
  await expect(page.getByTestId("voxel-guard-backup-done")).toBeVisible();
  expect(await mock(page).calls("saves_backup")).toBe(backupsBefore + 1);
  await expect(page.getByTestId("voxel-guard-cancel")).toBeFocused();

  // Escape cancels safely with zero launch_play calls.
  await page.keyboard.press("Escape");
  await expect(guard).toHaveCount(0);
  expect(await mock(page).calls("launch_play")).toBe(playsBefore);

  // Re-trigger and explicitly confirm "Launch vanilla anyway".
  await triggerPlayVanilla(page);
  await expect(page.getByTestId("vanilla-voxel-guard")).toBeVisible();
  await page.getByTestId("voxel-guard-continue").click();

  await expect(page.getByTestId("vanilla-voxel-guard")).toHaveCount(0);
  await expect(page.locator(".k-head-state")).toHaveText(/^Vanilla/, { timeout: 20_000 });
  expect(await mock(page).calls("launch_play")).toBe(playsBefore + 1);

  await mock(page).stop();
});

test("Deck Play once -> Vanilla also warns when an overgrown world exists", async ({ page }) => {
  await open(page, "/#/deck");
  await mock(page).setVoxelEnvelope([OVERGROWN_WORLD]);
  const playsBefore = await mock(page).calls("launch_play");

  // Open Deck Play once dialog via X action button or keyboard, then choose Vanilla.
  await page.getByRole("button", { name: /Play once/i }).click();
  await page.locator('[data-deck-id="once-vanilla"]').click();

  const guard = page.getByTestId("vanilla-voxel-guard");
  await expect(guard).toBeVisible();
  await expect(guard).toContainText("Mega Citadel (35 altars, ~34,000 chunks)");

  // One-click backup on Deck works and restores focus to Cancel instead of dropping to document.body.
  const backupsBefore = await mock(page).calls("saves_backup");
  const deckDlg = page.locator('[data-deck-dialog="vanilla-voxel-guard"]');
  await deckDlg.locator('[data-deck-id="voxel-guard-backup"]').click();
  await expect(page.getByTestId("voxel-guard-backup-done")).toBeVisible();
  expect(await mock(page).calls("saves_backup")).toBe(backupsBefore + 1);
  await expect(deckDlg.locator('[data-deck-id="voxel-guard-cancel"]')).toBeFocused();

  // B (Escape on Deck) aborts cleanly without calling launch_play.
  await page.keyboard.press("Escape");
  await expect(guard).toHaveCount(0);
  expect(await mock(page).calls("launch_play")).toBe(playsBefore);
});

test("Runtime rollback below 0.2.0-dev.33.10 warns on overgrown worlds while >= 33.10 stays silent", async ({ page }) => {
  await open(page, "/#/");
  await mock(page).setVoxelEnvelope([OVERGROWN_WORLD]);
  await mock(page).setRuntimeBundles(
    ["0.2.0-dev.33.11", "0.2.0-dev.33.10", "0.2.0-dev.33.9"],
    "0.2.0-dev.33.10",
  );
  await page.evaluate(() => { window.location.hash = "#/runtime"; });

  // Wait for bundles table to reflect the seeded versions.
  const row339 = page.locator('[role="row"]').filter({ hasText: "0.2.0-dev.33.9" });
  await expect(row339).toBeVisible();
  const rollbacksBefore = await mock(page).calls("runtime_rollback");
  const installsBefore = await mock(page).calls("runtime_install");

  // Trigger rollback to 0.2.0-dev.33.9 -> InstallModal -> confirm -> rollback voxel guard appears.
  await row339.getByRole("button", { name: "Roll back" }).click();
  const installModal = page.getByRole("dialog");
  await expect(installModal).toBeVisible();
  await installModal.getByRole("button", { name: "Install", exact: true }).click();

  const guard = page.getByTestId("rollback-voxel-guard");
  await expect(guard).toBeVisible();
  await expect(guard).toContainText("0.2.0-dev.33.9");
  await expect(guard).toContainText("Mega Citadel (35 altars, ~34,000 chunks)");

  // Cancel aborts rollback with zero backend calls.
  await page.getByTestId("voxel-guard-cancel").click();
  await expect(guard).toHaveCount(0);
  expect(await mock(page).calls("runtime_rollback")).toBe(rollbacksBefore);
  expect(await mock(page).calls("runtime_install")).toBe(installsBefore);

  // Updating to 0.2.0-dev.33.11 (>= 33.10) stays silent with zero voxel warning dialog.
  const row3311 = page.locator('[role="row"]').filter({ hasText: "0.2.0-dev.33.11" });
  await row3311.getByRole("button", { name: "Update" }).click();
  await page.getByRole("dialog").getByRole("button", { name: "Install", exact: true }).click();
  await expect(page.getByTestId("rollback-voxel-guard")).toHaveCount(0);
  await expect.poll(() => mock(page).calls("runtime_install")).toBe(installsBefore + 1);

  // Now roll back to 0.2.0-dev.33.9 and confirm "Continue rollback anyway".
  await row339.getByRole("button", { name: "Roll back" }).click();
  await page.getByRole("dialog").getByRole("button", { name: "Install", exact: true }).click();
  await expect(page.getByTestId("rollback-voxel-guard")).toBeVisible();
  await page.getByTestId("voxel-guard-continue").click();
  await expect(page.getByTestId("rollback-voxel-guard")).toHaveCount(0);
  await expect.poll(async () => (await mock(page).calls("runtime_rollback")) + (await mock(page).calls("runtime_install"))).toBeGreaterThan(rollbacksBefore + installsBefore + 1);
});

test("Saves page displays Needs Kiln 33.10+ badge only on overgrown worlds", async ({ page }) => {
  await open(page, "/#/");
  await mock(page).setSaveFiles([
    {
      kind: "world",
      file: "world0.ksd",
      path: "userdata/12345678/1203620/remote/world0.ksd",
      modified: "2026-12-16T09:00:00Z",
      size: 28_500_000,
      steamId: "12345678",
    },
    {
      kind: "world",
      file: "world1.ksd",
      path: "userdata/12345678/1203620/remote/world1.ksd",
      modified: "2026-12-16T08:00:00Z",
      size: 2_400_000,
      steamId: "12345678",
    },
    {
      kind: "character",
      file: "character0.ksd",
      path: "userdata/12345678/1203620/remote/character0.ksd",
      modified: "2026-12-16T09:00:00Z",
      size: 120_000,
      steamId: "12345678",
    },
  ]);
  await mock(page).setVoxelEnvelope([OVERGROWN_WORLD]);
  await page.evaluate(() => { window.location.hash = "#/saves"; });

  const badges = page.getByTestId("saves-needs-kiln-badge");
  await expect(badges).toHaveCount(1);
  await expect(badges).toHaveAttribute("tabindex", "0");
  expect(await badges.evaluate((b) => {
    const cell = b.closest('[role="cell"]')!.getBoundingClientRect();
    const badge = b.getBoundingClientRect();
    return badge.left >= cell.left && badge.right <= cell.right && badge.bottom <= cell.bottom;
  })).toBe(true);
  await expect(badges.first()).toContainText("Needs Kiln 33.10+");
  await expect(badges.first()).toHaveAttribute("title", /0\.2\.0-dev\.33\.10/);
});

test("Saves still warns when a world in an extra Steam folder has no archive row", async ({ page }) => {
  await open(page);
  const m = mock(page);
  await m.setVoxelEnvelope([OVERGROWN_WORLD]);
  await m.plan("saves_slots", { result: [] });
  await page.evaluate(() => { window.location.hash = "#/saves"; });
  await expect(page.getByTestId("voxel-guard-unlisted")).toContainText("Mega Citadel");
  await expect(page.getByTestId("voxel-guard-unlisted")).toContainText("0.2.0-dev.33.10");
});

test("failed scan gives an uncertainty warning and Enter cancels by default", async ({ page }) => {
  await open(page);
  const m = mock(page);
  await m.setSaveFiles([{ kind: "character", file: "character0.ksd", path: "remote/character0.ksd", size: 512 }]);
  await m.plan("saves_voxel_envelope", { error: { code: "io", message: "Synthetic scan failure" } });
  await triggerPlayVanilla(page);
  await expect(page.getByTestId("voxel-guard-incomplete")).toContainText("0.2.0-dev.33.10");
  await expect(page.getByTestId("voxel-guard-worlds")).toHaveCount(0);
  await expect(page.getByTestId("voxel-guard-cancel")).toBeFocused();
  await page.getByTestId("voxel-guard-backup").click();
  await expect(page.getByTestId("voxel-guard-backup-error")).toBeVisible();
  await expect(page.getByTestId("voxel-guard-cancel")).toBeFocused();
  await page.keyboard.press("Enter");
  await expect(page.getByTestId("vanilla-voxel-guard")).toHaveCount(0);
  expect(await m.calls("launch_play")).toBe(0);
});

test("backup cannot claim success when an unchecked slot disappeared after a partial scan", async ({ page }) => {
  await open(page);
  const m = mock(page);
  await m.setVoxelEnvelope([OVERGROWN_WORLD]);
  const unchecked = "userdata/12345678/1203620/remote/world1.ksd";
  await m.plan("saves_voxel_envelope", { result: {
    worlds: [OVERGROWN_WORLD], incomplete: true, uncheckedWorlds: [unchecked],
    minSafeKilnVersion: "0.2.0-dev.33.10", chunkThreshold: 25000, mibThreshold: 26,
  } });
  await triggerPlayVanilla(page);
  await expect(page.getByTestId("voxel-guard-incomplete")).toBeVisible();
  await page.getByTestId("voxel-guard-backup").click();
  await expect(page.getByTestId("voxel-guard-backup-error")).toContainText("save list changed");
  await expect(page.getByTestId("voxel-guard-backup-done")).toHaveCount(0);
  await page.getByTestId("voxel-guard-cancel").click();
  expect(await m.calls("launch_play")).toBe(0);
});

test("backup stays modal while pending, exposes errors and verifies the world on retry", async ({ page }) => {
  await open(page);
  const m = mock(page);
  await m.setVoxelEnvelope([OVERGROWN_WORLD]);
  await m.plan("saves_backup", { gate: "backup", error: { code: "io", message: "Synthetic disk full" } });
  await triggerPlayVanilla(page);
  const cancel = page.getByTestId("voxel-guard-cancel");
  const backup = page.getByTestId("voxel-guard-backup");
  const done = page.getByTestId("voxel-guard-backup-done");
  const error = page.getByTestId("voxel-guard-backup-error");
  await expect(cancel).toBeFocused();
  await page.keyboard.press("Shift+Tab");
  await expect(backup).toBeFocused();
  await page.keyboard.press("Enter");
  await expect(page.getByTestId("voxel-guard-continue")).toBeDisabled();
  await page.keyboard.press("Escape");
  await page.keyboard.press("Tab");
  await expect(cancel).toBeDisabled();
  expect(await page.getByRole("dialog").evaluate(d => d.contains(document.activeElement))).toBe(true);
  await page.evaluate(() => (window as unknown as MockApi).__kilnMock.openGate("backup"));
  await expect(error).toContainText("Synthetic disk full");
  await expect(done).toHaveCount(0);
  await expect(cancel).toBeFocused();
  await m.setSaveFiles([]);
  await backup.click();
  await expect(error).toContainText("save list changed");
  await expect(done).toHaveCount(0);
  await m.setVoxelEnvelope([OVERGROWN_WORLD]);
  await backup.click();
  await expect(done).toBeVisible();
  await expect(error).toHaveCount(0);
  await expect(cancel).toBeFocused();
  await page.keyboard.press("Enter");
  expect(await m.calls("saves_backup")).toBe(3);
  expect(await m.calls("launch_play")).toBe(0);
});

test("Deck gamepad scrolls, cancels or backs up and confirms a switch back before Play", async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 800 });
  await open(page, "/?deck=steamdeck#/deck");
  const m = mock(page);
  const press = async (button: string) => {
    for (const pressed of [true, false]) await m.gamepad({ kind: "button", button, pressed, repeat: false });
  };
  await m.script({ scale: 0.02 });
  await m.setVoxelEnvelope(Array.from({ length: 14 }, (_, i) => ({
    ...OVERGROWN_WORLD, file: "world" + i + ".ksd", path: "remote/world" + i + ".ksd",
    displayName: i === 0 ? "X".repeat(120) : "Citadel " + i,
  })));
  await m.setRuntimeBundles(["0.2.0-dev.33.10", "0.2.0-dev.33.9"], "0.2.0-dev.33.10");
  await page.evaluate(() => (window as unknown as MockApi).__kilnMock.setSwitchBack("0.2.0-dev.33.10", "0.2.0-dev.33.9"));
  const mouth = page.locator('[data-deck-id="mouth"]');
  const guard = page.getByTestId("rollback-voxel-guard");
  const cancel = page.locator('[data-deck-id="voxel-guard-cancel"]');
  await mouth.click();
  await expect(guard).toContainText("0.2.0-dev.33.9");
  await expect(guard).toContainText("The next autosave can make missing blocks permanent.");
  await expect(cancel).toBeFocused();
  expect(await page.locator(".deck-dialog-buttons button").evaluateAll(buttons =>
    buttons.length === 3 && buttons.every(b => b.scrollWidth <= b.clientWidth + 1))).toBe(true);
  await m.gamepad({ kind: "axis", axis: "ry", value: 1 });
  await expect.poll(() => guard.evaluate(el => el.scrollTop)).toBeGreaterThan(0);
  await m.gamepad({ kind: "axis", axis: "ry", value: 0 });
  await press("b");
  await expect(guard).toHaveCount(0);
  expect(await m.calls("runtime_install")).toBe(0);
  expect(await m.calls("launch_play")).toBe(0);
  await mouth.click();
  await expect(cancel).toBeFocused();
  await press("right");
  await expect(page.locator('[data-deck-id="voxel-guard-backup"]')).toBeFocused();
  await press("a");
  await expect(page.getByTestId("voxel-guard-backup-done")).toBeVisible();
  await expect(cancel).toBeFocused();
  await press("right");
  await expect(page.locator('[data-deck-id="voxel-guard-continue"]')).toBeFocused();
  await press("a");
  await expect.poll(() => m.calls("runtime_install")).toBe(1);
  await expect.poll(() => m.calls("launch_play"), { timeout: 15_000 }).toBe(1);
  await m.stop();
});

test("Doctor names affected worlds locally and the report preview only shows generic slots", async ({ page }) => {
  await open(page);
  await mock(page).setVoxelEnvelope([OVERGROWN_WORLD]);
  await page.evaluate(() => { window.location.hash = "#/doctor"; });
  await expect(page.locator('[data-finding="voxel-store-over-vanilla"]')).toContainText("Mega Citadel");
  await page.evaluate(() => { window.location.hash = "#/logs"; });
  await page.getByTestId("support-report").getByRole("button", { name: "Save report..." }).click();
  await page.getByTestId("krc-view").click();
  const summary = page.getByTestId("krc-summary");
  await expect(summary).toContainText("world0.ksd (35 bases, 34000 L6 chunks, 31.4 MiB)");
  await expect(summary).not.toContainText("Mega Citadel");
  await expect(summary).not.toContainText("userdata/12345678");
});
