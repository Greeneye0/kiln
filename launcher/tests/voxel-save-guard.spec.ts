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
  await expect(badges.first()).toContainText("Needs Kiln 33.10+");
  await expect(badges.first()).toHaveAttribute("title", /0\.2\.0-dev\.33\.10/);
});
