// Regression test for kiln#285 (big_stacks): a long skip reason (> 110 chars) keeps the remedy
// inline in the add toast (with Show all + Details), long filenames and translated reasons stay
// visible, multiple skipped files list every full reason in Details without overflowing, and a
// healthy import produces no left-out line or Details action.
import { expect, test, type Page } from "@playwright/test";

const BIG_STACKS_REASON =
  "an EMF mod without its DLL (big_stacks.dll): the source files of an EMF mod, or a copy missing its DLL. " +
  "The DLL is usually in EMF's game\\emf\\mods\\big_stacks\\ folder in the same download: add the whole download, or that folder, instead";

async function shell(page: Page) {
  await page.goto("/#/");
  await page.locator(".k-splash").waitFor({ state: "detached" });
}

test("long import rejection keeps remedy inline in toast, expands with Show all, and opens full Details", async ({ page }) => {
  await shell(page);
  await page.evaluate(async (reason) => {
    const { detailsAction, leftOutLine, staysIfDetails, summarize } = await import("/src/shell/importResult.tsx");
    const { toast } = await import("/src/ui/Toast.tsx");
    const sum = summarize({
      imported: [],
      existing: [],
      skipped: [{ path: "C:\\Downloads\\EMF\\mods\\big_stacks", reason }],
      notes: [],
      names: {},
    });
    const d = { heading: "Nothing was added", summary: sum };
    toast.info("Nothing to add", leftOutLine(sum), { actions: detailsAction(d), ...staysIfDetails(d) });
  }, BIG_STACKS_REASON);

  const item = page.locator(".k-toast", { hasText: "Nothing to add" });
  await expect(item).toBeVisible();
  const detail = item.locator(".k-toast-detail");
  await expect(detail).not.toHaveText("big_stacks was left out.");
  await expect(detail).toContainText("big_stacks: an EMF mod without its DLL (big_stacks.dll)");
  await expect(detail).toContainText("game\\emf\\mods\\big_stacks\\");
  await expect(detail).toContainText("add the whole download, or that folder, instead.");

  const collapsed = (await detail.boundingBox())!.height;
  expect(collapsed).toBeLessThan(100);
  await item.getByRole("button", { name: "Show all" }).click();
  const expanded = (await detail.boundingBox())!.height;
  expect(expanded).toBeGreaterThan(collapsed);

  await item.getByRole("button", { name: "Details" }).click();
  const dlg = page.getByRole("dialog", { name: "What was added" });
  await expect(dlg).toBeVisible();
  await expect(dlg).toContainText("big_stacks");
  await expect(dlg).toContainText("game\\emf\\mods\\big_stacks\\");
  await dlg.getByRole("button", { name: "OK" }).click();
});

test("long file names and translated reasons keep their reasons inline in toasts", async ({ page }) => {
  await shell(page);
  const longFile =
    "Enshrouded_Big_Stacks_Expanded_Inventory_Edition_v2_4_1_Final_Release_Updated_For_Hotfix_9_1234567890_NexusMods_Archive.zip";
  const zhReason =
    "缺少 DLL（big_stacks.dll）的 EMF 模组：这是源码文件夹或缺少 DLL 的副本。" +
    "该 DLL 通常位于同一下载包的 game\\emf\\mods\\big_stacks\\ 文件夹中，请改为添加整个下载包或该文件夹。";

  await page.evaluate(async ([file, reason]) => {
    const { detailsAction, leftOutLine, staysIfDetails, summarize } = await import("/src/shell/importResult.tsx");
    const { setLanguage } = await import("/src/i18n/index.ts");
    const { toast } = await import("/src/ui/Toast.tsx");
    const longSum = summarize({
      imported: [],
      existing: [],
      skipped: [{ path: `C:\\Downloads\\${file}`, reason: "No kiln.mod.json" }],
      notes: [],
      names: {},
    });
    const longData = { heading: "Nothing was added", summary: longSum };
    toast.info("Long name test", leftOutLine(longSum), { actions: detailsAction(longData), ...staysIfDetails(longData) });

    setLanguage("zh-CN");
    const zhSum = summarize({
      imported: [],
      existing: [],
      skipped: [{ path: "mods/big_stacks", reason }],
      notes: [],
      names: {},
    });
    const zhData = { heading: "Nothing was added", summary: zhSum };
    toast.info("Translated reason test", leftOutLine(zhSum), { actions: detailsAction(zhData), ...staysIfDetails(zhData) });
    setLanguage("en");
  }, [longFile, zhReason] as const);

  const longToast = page.locator(".k-toast", { hasText: "Long name test" });
  await expect(longToast.locator(".k-toast-detail")).toHaveText(`${longFile}: No kiln.mod.json.`);

  const zhToast = page.locator(".k-toast", { hasText: "Translated reason test" });
  await expect(zhToast.locator(".k-toast-detail")).toHaveText(`big_stacks：${zhReason}`);
});

test("multiple skipped files show count in toast and every full reason in Details; healthy import stays clean", async ({ page }) => {
  await shell(page);
  const healthy = await page.evaluate(async () => {
    const { detailsAction, leftOutLine, staysIfDetails, summarize } = await import("/src/shell/importResult.tsx");
    const sum = summarize({
      imported: [{ kind: "emf", id: "big_stacks", version: "1.0.0", hash: "abc" }],
      existing: [],
      skipped: [],
      notes: [],
      names: { "emf/big_stacks": "Big Stacks" },
    });
    const d = { heading: "Added and switched on", summary: sum };
    return { line: leftOutLine(sum) ?? null, actions: detailsAction(d).length, stays: staysIfDetails(d) };
  });
  expect(healthy).toEqual({ line: null, actions: 0, stays: {} });

  const longFile =
    "Enshrouded_Big_Stacks_Expanded_Inventory_Edition_v2_4_1_Final_Release_Updated_For_Hotfix_9_1234567890_NexusMods_Archive.zip";
  await page.evaluate(async ([reason, extra]) => {
    const { detailsAction, leftOutLine, staysIfDetails, summarize } = await import("/src/shell/importResult.tsx");
    const { toast } = await import("/src/ui/Toast.tsx");
    const sum = summarize({
      imported: [],
      existing: [],
      skipped: [
        { path: "C:\\Downloads\\EMF\\mods\\big_stacks", reason },
        { path: `C:\\Downloads\\${extra}`, reason: "No kiln.mod.json" },
      ],
      notes: [],
      names: {},
    });
    const d = { heading: "Nothing was added", summary: sum };
    toast.info("Nothing to add", leftOutLine(sum), { actions: detailsAction(d), ...staysIfDetails(d) });
  }, [BIG_STACKS_REASON, longFile] as const);

  const item = page.locator(".k-toast", { hasText: "Nothing to add" });
  await expect(item).toBeVisible();
  await expect(item.locator(".k-toast-detail")).toHaveText("2 files were left out.");
  await item.getByRole("button", { name: "Details" }).click();
  const dlg = page.getByRole("dialog", { name: "What was added" });
  await expect(dlg).toContainText("big_stacks");
  await expect(dlg).toContainText("game\\emf\\mods\\big_stacks\\");
  await expect(dlg).toContainText(longFile);
  await expect(dlg).toContainText("No kiln.mod.json.");
  const fitsWidth = await dlg.evaluate((el) => el.scrollWidth <= el.clientWidth + 1);
  expect(fitsWidth).toBe(true);
  await dlg.getByRole("button", { name: "OK" }).click();
});
