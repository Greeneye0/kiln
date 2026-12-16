// #316 RuntimePage narrow confirmed GreenEye activation/repair route (E2E):
//   Covers deliberately deselected GreenEye (greyed Installed on bundle row), cancel preserving user choices,
//   confirmed narrow activation preserving other deselected/missing parts, missing-DLL narrow repair,
//   running/steamUpdating disabled states, repairBlocked and healthy hidden states.
import { expect, test, type Page } from "@playwright/test";

type Mock = {
  __kilnMock: {
    setGreeneyeRuntime: (patch: {
      components?: string[];
      deselected?: string[];
      greeneye?: "off" | "missing" | "modified" | "unverified";
      greeneyeCanApply?: boolean;
      modified?: string[];
      missingFiles?: string[];
      repairBlocked?: string;
    }) => void;
    installCalls: () => { version: string; options: Record<string, unknown> }[];
    clearInstallCalls: () => void;
    setSteamUpdating: (on: boolean) => void;
    startOutside: (secondsAgo: number) => void;
  };
};

const INSTALLED = "0.2.0-dev+20261104.0f1ffa6";

async function openRuntime(page: Page) {
  await page.goto("/#/runtime");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  if (await page.evaluate(() => location.hash !== "#/runtime")) {
    await page.evaluate(() => { location.hash = "#/runtime"; });
  }
  await expect(page.getByRole("row").filter({ hasText: INSTALLED })).toBeVisible();
}

test("deselected GreenEye keeps bundle Installed disabled, Cancel preserves choices, Confirm installs only GreenEye and keeps other parts", async ({ page }) => {
  await openRuntime(page);
  await page.evaluate(() => {
    const m = (window as unknown as Mock).__kilnMock;
    m.clearInstallCalls();
    // Deliberately deselected greeneye + eml, and emf missing as a separate missing part
    m.setGreeneyeRuntime({
      components: ["core"],
      deselected: ["greeneye", "eml"],
      greeneye: "off",
      greeneyeCanApply: true,
    });
  });

  const partsList = page.getByRole("list", { name: "Parts" });
  await expect(partsList.getByRole("listitem", { name: "greeneye: Turned off" })).toBeVisible();
  await expect(partsList.getByRole("listitem", { name: "eml: Turned off" })).toBeVisible();
  await expect(partsList.getByRole("listitem", { name: "emf: Missing" })).toBeVisible();

  const geBtn = page.getByTestId("runtime-greeneye-action");
  await expect(geBtn).toBeEnabled();
  await expect(geBtn).toHaveText("Install GreenEye support");

  // Open confirmation dialog and Cancel -> nothing written, user choices preserved
  await geBtn.click();
  const dialog = page.getByRole("dialog", { name: "Install GreenEye support" });
  await expect(dialog).toBeVisible();
  await expect(dialog).toContainText(INSTALLED);
  await expect(dialog.getByTestId("runtime-greeneye-detail")).toContainText("kiln-greeneye.dll");
  await dialog.getByRole("button", { name: "Cancel" }).click();
  await expect(dialog).toHaveCount(0);
  expect(await page.evaluate(() => (window as unknown as Mock).__kilnMock.installCalls())).toEqual([]);
  await expect(partsList.getByRole("listitem", { name: "greeneye: Turned off" })).toBeVisible();

  // Reopen and Confirm -> calls narrow { greeneye: "off" } only; eml stays Turned off, emf stays Missing
  await geBtn.click();
  await dialog.getByTestId("runtime-greeneye-confirm").click();
  await expect(page.locator(".k-toast").filter({ hasText: "GreenEye support is ready for the next start" })).toBeVisible({ timeout: 8000 });
  const calls = await page.evaluate(() => (window as unknown as Mock).__kilnMock.installCalls());
  expect(calls).toEqual([{ version: INSTALLED, options: { greeneye: "off" } }]);
  await expect(partsList.getByRole("listitem", { name: "greeneye: Installed" })).toBeVisible();
  await expect(partsList.getByRole("listitem", { name: "eml: Turned off" })).toBeVisible();
  await expect(partsList.getByRole("listitem", { name: "emf: Missing" })).toBeVisible();
  await expect(page.getByTestId("runtime-greeneye-action")).toHaveCount(0);
});

test("deselected-only GreenEye (no missing parts) still lets user turn it on while bundle Installed stays disabled", async ({ page }) => {
  await openRuntime(page);
  await page.evaluate(() => {
    const m = (window as unknown as Mock).__kilnMock;
    m.setGreeneyeRuntime({
      components: ["core", "emf", "eml"],
      deselected: ["greeneye"],
      greeneye: "off",
      greeneyeCanApply: true,
    });
  });
  const row = page.getByRole("row").filter({ hasText: INSTALLED });
  await expect(row.getByRole("button", { name: "Installed" })).toBeDisabled();
  await expect(page.getByTestId("runtime-greeneye-action")).toBeEnabled();
  await expect(page.getByTestId("runtime-greeneye-action")).toHaveText("Install GreenEye support");

  // Steam updating and running game disable the narrow button
  await page.evaluate(() => (window as unknown as Mock).__kilnMock.setSteamUpdating(true));
  await expect(page.getByTestId("runtime-greeneye-action")).toBeDisabled();
  await page.evaluate(() => (window as unknown as Mock).__kilnMock.setSteamUpdating(false));
  await expect(page.getByTestId("runtime-greeneye-action")).toBeEnabled();

  await page.evaluate(() => (window as unknown as Mock).__kilnMock.startOutside(5));
  await expect(page.getByTestId("runtime-greeneye-action")).toBeDisabled();
});

test("missing kiln-greeneye.dll offers narrow Repair with quarantine hint; blocked and healthy hide it", async ({ page }) => {
  await openRuntime(page);
  await page.evaluate(() => {
    const m = (window as unknown as Mock).__kilnMock;
    m.clearInstallCalls();
    m.setGreeneyeRuntime({
      components: ["core", "emf", "eml", "greeneye"],
      deselected: [],
      greeneye: "missing",
      greeneyeCanApply: true,
      modified: ["kiln/plugins/kiln-greeneye.dll"],
      missingFiles: ["kiln/plugins/kiln-greeneye.dll"],
    });
  });

  const btn = page.getByTestId("runtime-greeneye-action");
  await expect(btn).toBeEnabled();
  await expect(btn).toHaveText("Repair GreenEye support");
  await btn.click();
  const dialog = page.getByRole("dialog", { name: "Repair GreenEye support" });
  await expect(dialog.getByTestId("runtime-greeneye-detail")).toContainText("quarantined");
  await dialog.getByTestId("runtime-greeneye-confirm").click();
  await expect(page.locator(".k-toast").filter({ hasText: "GreenEye support is ready for the next start" })).toBeVisible({ timeout: 8000 });
  expect(await page.evaluate(() => (window as unknown as Mock).__kilnMock.installCalls())).toEqual([
    { version: INSTALLED, options: { greeneye: "missing" } },
  ]);
  // Healthy now -> hidden
  await expect(page.getByTestId("runtime-greeneye-action")).toHaveCount(0);

  // Blocked -> hidden even when off + greeneyeCanApply
  await page.evaluate(() => {
    (window as unknown as Mock).__kilnMock.setGreeneyeRuntime({
      components: ["core", "emf", "eml"],
      deselected: ["greeneye"],
      greeneye: "off",
      greeneyeCanApply: true,
      repairBlocked: "Another file occupies dinput8.dll",
    });
  });
  await expect(page.getByTestId("runtime-greeneye-action")).toHaveCount(0);
});

test("open confirmation dialog reacts to steamUpdating/idle/unavailable/issue-change transitions, and modified DLL repairs cleanly with backup", async ({ page }) => {
  await openRuntime(page);
  await page.evaluate(() => {
    const m = (window as unknown as Mock).__kilnMock;
    m.clearInstallCalls();
    m.setGreeneyeRuntime({
      components: ["core", "emf", "eml"],
      deselected: ["greeneye"],
      greeneye: "off",
      greeneyeCanApply: true,
    });
  });

  // Open confirmation dialog while idle, then transition to steamUpdating -> Confirm disables with Runtime copy, then back to idle -> re-enables.
  await page.getByTestId("runtime-greeneye-action").click();
  const dialog = page.getByRole("dialog", { name: "Install GreenEye support" });
  const confirm = dialog.getByTestId("runtime-greeneye-confirm");
  await expect(confirm).toBeEnabled();

  await page.evaluate(() => (window as unknown as Mock).__kilnMock.setSteamUpdating(true));
  await expect(confirm).toBeDisabled();
  await expect(dialog.getByTestId("runtime-greeneye-detail")).toContainText("Steam is updating");
  await expect(dialog.getByTestId("runtime-greeneye-detail")).not.toContainText("retry in Mods");

  await page.evaluate(() => (window as unknown as Mock).__kilnMock.setSteamUpdating(false));
  await expect(confirm).toBeEnabled();

  // Issue changes underneath open dialog ("off" -> "modified") -> dialog closes automatically instead of silently mutating.
  await page.evaluate(() => {
    (window as unknown as Mock).__kilnMock.setGreeneyeRuntime({
      components: ["core", "emf", "eml", "greeneye"],
      deselected: [],
      greeneye: "modified",
      greeneyeCanApply: true,
      modified: ["kiln/plugins/kiln-greeneye.dll"],
      missingFiles: [],
    });
  });
  await expect(dialog).toHaveCount(0);

  // Reopen for modified DLL narrow repair -> confirms { greeneye: "modified" }, backs up changed DLL, and becomes healthy.
  const btn = page.getByTestId("runtime-greeneye-action");
  await expect(btn).toHaveText("Repair GreenEye support");
  await btn.click();
  const repairDialog = page.getByRole("dialog", { name: "Repair GreenEye support" });
  await repairDialog.getByTestId("runtime-greeneye-confirm").click();
  await expect(page.locator(".k-toast").filter({ hasText: "GreenEye support is ready for the next start" })).toContainText("1 changed file kept in backups", { timeout: 8000 });
  expect(await page.evaluate(() => (window as unknown as Mock).__kilnMock.installCalls())).toEqual([
    { version: INSTALLED, options: { greeneye: "modified" } },
  ]);
  await expect(page.getByTestId("runtime-greeneye-action")).toHaveCount(0);
});

test("Change parts lets players re-enable turned-off parts (greeneye or eml) and toggle parts off on the installed version while keeping other choices intact", async ({ page }) => {
  // Seed the bundle with the greeneye part before RuntimePage queries runtime_list.
  await page.goto("/");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await page.evaluate(() => {
    const m = (window as unknown as Mock).__kilnMock;
    m.clearInstallCalls();
    // Both greeneye and eml are turned off, and greeneyeCanApply is false (no narrow GreenEye shortcut).
    m.setGreeneyeRuntime({
      components: ["core", "emf"],
      deselected: ["greeneye", "eml"],
      greeneye: "off",
      greeneyeCanApply: false,
    });
    location.hash = "#/runtime";
  });
  await expect(page.getByRole("row").filter({ hasText: INSTALLED })).toBeVisible();

  const partsList = page.getByRole("list", { name: "Parts" });
  await expect(partsList.getByRole("listitem", { name: "greeneye: Turned off" })).toBeVisible();
  await expect(partsList.getByRole("listitem", { name: "eml: Turned off" })).toBeVisible();
  await expect(page.getByTestId("runtime-greeneye-action")).toHaveCount(0);

  const changeBtn = page.getByTestId("runtime-change-parts");
  await expect(changeBtn).toBeEnabled();
  await expect(changeBtn).toHaveText("Change parts");
  await changeBtn.click();

  const dialog = page.getByRole("dialog", { name: "Change parts of Kiln 0.2.0-dev" });
  await expect(dialog).toBeVisible();
  const applyBtn = dialog.getByTestId("runtime-parts-apply");
  // Nothing changed yet -> Apply disabled.
  await expect(applyBtn).toBeDisabled();

  // Checkboxes reflect actual installed parts (core/emf checked, greeneye/eml unchecked).
  const geSwitch = dialog.getByRole("switch", { name: /^greeneye\b/ });
  const emlSwitch = dialog.getByRole("switch", { name: /^eml\b/ });
  const emfSwitch = dialog.getByRole("switch", { name: /^emf\b/ });
  await expect(geSwitch).not.toBeChecked();
  await expect(emlSwitch).not.toBeChecked();
  await expect(emfSwitch).toBeChecked();

  // Turn greeneye ON while keeping eml OFF -> Apply enables and updates only greeneye.
  await dialog.getByText("greeneye", { exact: true }).click();
  await expect(geSwitch).toBeChecked();
  await expect(applyBtn).toBeEnabled();
  await applyBtn.click();

  await expect(page.locator(".k-toast").filter({ hasText: `Kiln ${INSTALLED} installed` })).toBeVisible({ timeout: 8000 });
  const calls = await page.evaluate(() => (window as unknown as Mock).__kilnMock.installCalls());
  expect(calls).toHaveLength(1);
  expect(calls[0].version).toBe(INSTALLED);
  expect(calls[0].options.components).toEqual(["core", "emf", "greeneye"]);
  expect(calls[0].options.without).toContain("eml");
  expect(calls[0].options.without).not.toContain("greeneye");

  await expect(partsList.getByRole("listitem", { name: "greeneye: Installed" })).toBeVisible();
  await expect(partsList.getByRole("listitem", { name: "eml: Turned off" })).toBeVisible();

  // Now turn greeneye OFF via Change parts -> greeneye becomes Turned off again, emf stays Installed.
  await page.evaluate(() => (window as unknown as Mock).__kilnMock.clearInstallCalls());
  await changeBtn.click();
  await expect(dialog).toBeVisible();
  await dialog.getByText("greeneye", { exact: true }).click();
  await dialog.getByTestId("runtime-parts-apply").click();
  await expect(partsList.getByRole("listitem", { name: "greeneye: Turned off" })).toBeVisible({ timeout: 8000 });
  await expect(partsList.getByRole("listitem", { name: "emf: Installed" })).toBeVisible();
  await expect(partsList.getByRole("listitem", { name: "eml: Turned off" })).toBeVisible();
  const offCalls = await page.evaluate(() => (window as unknown as Mock).__kilnMock.installCalls());
  expect(offCalls).toHaveLength(1);
  expect(offCalls[0].version).toBe(INSTALLED);
  expect(offCalls[0].options.components).toEqual(["core", "emf"]);
  expect(offCalls[0].options.without).toContain("greeneye");
  expect(offCalls[0].options.without).toContain("eml");

  // Open Change parts, then block repair -> modal closes and stays closed even after the block clears.
  await changeBtn.click();
  await expect(dialog).toBeVisible();
  await page.evaluate(() => {
    (window as unknown as Mock).__kilnMock.setGreeneyeRuntime({ repairBlocked: "Another file occupies dinput8.dll" });
  });
  await expect(dialog).toHaveCount(0);
  await page.evaluate(() => {
    (window as unknown as Mock).__kilnMock.setGreeneyeRuntime({ repairBlocked: undefined });
  });
  await expect(changeBtn).toBeVisible();
  await expect(dialog).toHaveCount(0);
});
