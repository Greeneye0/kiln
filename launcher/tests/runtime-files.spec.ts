// Inbox 85 (29.18) and runtime-repair (d48795cda): an antivirus deleted <game>\kiln\plugins\kiln-greeneye.dll, or a
// receipt file was changed on disk. Missing receipt files have their own banner that names them, says an antivirus may
// have removed a DLL with a link to the docs, and offers Repair; changed files have a Changed banner that also offers
// Repair (keeping the changed copy in backups); the installed bundle row says Repair for damaged files (Reinstall is
// only for missing parts when files are intact).
import { expect, test, type Page } from "@playwright/test";

type Mock = {
  __kilnMock: {
    setMissing: (files: string[], gameId?: string, opts?: { dinput8RecycledByShroudforge?: boolean }) => void;
    setModified: (files: string[]) => void;
    opened: () => string[];
  };
};

async function runtimePage(page: Page) {
  await page.goto("/#/runtime");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  if (await page.evaluate(() => location.hash !== "#/runtime")) await page.evaluate(() => { location.hash = "#/runtime"; });
  await expect(page.getByRole("row").filter({ hasText: "0.2.0-dev+20261104.0f1ffa6" })).toBeVisible();
}

const banner = (page: Page, title: string) => page.locator(".k-banner").filter({ has: page.locator(".k-banner-title", { hasText: title }) });

test("a DLL an antivirus removed: Runtime names it, links the antivirus docs and Repair puts it back", async ({ page }) => {
  await runtimePage(page);
  await page.evaluate(() => (window as unknown as Mock).__kilnMock.setMissing(["kiln/plugins/kiln-greeneye.dll"]));
  const missing = banner(page, "Files missing");
  await expect(missing.getByTestId("runtime-missing-files")).toHaveText("1 of Kiln's files is missing: kiln/plugins/kiln-greeneye.dll");
  await expect(missing).toContainText("An antivirus may have removed it. Repair puts it back.");
  // a missing file is not also a changed one
  await expect(banner(page, "Changed")).toHaveCount(0);
  await missing.getByRole("button", { name: "Antivirus help" }).click();
  await expect.poll(() => page.evaluate(() => (window as unknown as Mock).__kilnMock.opened()))
    .toContain("https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/launcher/app.md#antivirus");
  // the installed bundle's row offers Repair for damaged files too
  const row = page.getByRole("row").filter({ hasText: "0.2.0-dev+20261104.0f1ffa6" });
  await expect(row.getByRole("button", { name: "Repair" })).toBeEnabled();
  await missing.getByRole("button", { name: "Repair" }).click();
  const dialog = page.getByRole("dialog", { name: "Install Kiln 0.2.0-dev" });
  await dialog.getByRole("button", { name: "Install" }).click();
  await expect(page.locator(".k-toast").filter({ hasText: "Kiln 0.2.0-dev+20261104.0f1ffa6 installed" })).toBeVisible({ timeout: 8000 });
  await expect(missing).toHaveCount(0);
  await expect(banner(page, "Changed")).toHaveCount(0);
});

test("a changed file offers Repair on its banner; a missing file that is no DLL names no antivirus", async ({ page }) => {
  await runtimePage(page);
  await page.evaluate(() => {
    const mock = (window as unknown as Mock).__kilnMock;
    mock.setModified(["kiln/kiln-core.dll"]);
    mock.setMissing(["kiln/sigdb/client.json", "kiln/host/Kiln.Host.deps.json"]);
  });
  const missing = banner(page, "Files missing");
  await expect(missing.getByTestId("runtime-missing-files")).toHaveText("2 of Kiln's files are missing: kiln/sigdb/client.json, kiln/host/Kiln.Host.deps.json");
  await expect(missing).toContainText("Repair puts them back.");
  await expect(missing).not.toContainText("antivirus");
  await expect(missing.getByRole("button", { name: "Antivirus help" })).toHaveCount(0);
  await expect(missing.getByRole("button", { name: "Repair" })).toBeEnabled();
  const changed = banner(page, "Changed");
  await expect(changed).toContainText("1 file changed since the install: kiln/kiln-core.dll");
  await expect(changed.getByRole("button", { name: "Repair" })).toBeEnabled();
  const row = page.getByRole("row").filter({ hasText: "0.2.0-dev+20261104.0f1ffa6" });
  await expect(row.getByRole("button", { name: "Repair" })).toBeEnabled();
});

test("a changed file alone offers Repair on the Changed banner and bundle row, and keeps the changed copy in backups", async ({ page }) => {
  await runtimePage(page);
  await page.evaluate(() => (window as unknown as Mock).__kilnMock.setModified(["kiln/kiln-core.dll"]));
  const changed = banner(page, "Changed");
  await expect(changed).toContainText("1 file changed since the install: kiln/kiln-core.dll");
  await expect(banner(page, "Files missing")).toHaveCount(0);
  const row = page.getByRole("row").filter({ hasText: "0.2.0-dev+20261104.0f1ffa6" });
  await expect(row.getByRole("button", { name: "Repair" })).toBeEnabled();
  await expect(page.getByRole("button", { name: "Repair" })).toHaveCount(2);

  await changed.getByRole("button", { name: "Repair" }).click();
  const dialog = page.getByRole("dialog", { name: "Install Kiln 0.2.0-dev" });
  await dialog.getByRole("button", { name: "Install" }).click();
  await expect(page.locator(".k-toast").filter({ hasText: "Kiln 0.2.0-dev+20261104.0f1ffa6 installed" })).toContainText("1 changed file kept in backups", { timeout: 8000 });
  await expect(banner(page, "Changed")).toHaveCount(0);
  await expect(row.getByRole("button", { name: "Installed" })).toBeDisabled();
  await expect(page.getByRole("button", { name: "Repair" })).toHaveCount(0);
});

test("dinput8.dll moved by ShroudForge's Updater names ShroudForge's Updater instead of antivirus, and Repair puts it back", async ({ page }) => {
  await runtimePage(page);
  await page.evaluate(() =>
    (window as unknown as Mock).__kilnMock.setMissing(["dinput8.dll"], "client-steam", { dinput8RecycledByShroudforge: true }),
  );
  const missing = banner(page, "Files missing");
  await expect(missing.getByTestId("runtime-missing-files")).toHaveText("1 of Kiln's files is missing: dinput8.dll");
  await expect(missing).toContainText("ShroudForge's Updater moved dinput8.dll to its recycle bin. Repair puts it back.");
  await expect(missing).not.toContainText("antivirus");
  await expect(missing.getByRole("button", { name: "Antivirus help" })).toHaveCount(0);
  await missing.getByRole("button", { name: "Repair" }).click();
  await page.getByRole("dialog", { name: "Install Kiln 0.2.0-dev" }).getByRole("button", { name: "Install" }).click();
  await expect(page.locator(".k-toast").filter({ hasText: "Kiln 0.2.0-dev+20261104.0f1ffa6 installed" })).toBeVisible({ timeout: 8000 });
  await expect(missing).toHaveCount(0);
});

test("dinput8.dll moved by ShroudForge's Updater plus another missing DLL names both causes", async ({ page }) => {
  await runtimePage(page);
  await page.evaluate(() =>
    (window as unknown as Mock).__kilnMock.setMissing(["dinput8.dll", "kiln/plugins/kiln-greeneye.dll"], "client-steam", { dinput8RecycledByShroudforge: true }),
  );
  const missing = banner(page, "Files missing");
  await expect(missing).toContainText("ShroudForge's Updater moved dinput8.dll to its recycle bin.");
  await expect(missing).toContainText("ShroudForge's Updater moved dinput8.dll to its recycle bin. An antivirus may have removed the other file. Repair puts them back.");
  await expect(missing).not.toContainText("removed it");
  await expect(missing.getByRole("button", { name: "Antivirus help" })).toBeVisible();
});
