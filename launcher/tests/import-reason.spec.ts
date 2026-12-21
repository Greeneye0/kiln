// Regression test for kiln#285 (big_stacks): a long skip reason (> 110 chars) keeps the remedy
// inline in the add toast (with Show all + Details), long filenames wrap cleanly without clipping
// in both toasts and Details, localized recovery works end-to-end, mixed results stay visible
// alongside Undo/Details and recover via Last adds, multiple skipped files list every full reason
// without horizontal overflow, and a healthy import stays clean.
import { expect, test, type Locator, type Page } from "@playwright/test";

const BIG_STACKS_REASON =
  "an EMF mod without its DLL (big_stacks.dll): the source files of an EMF mod, or a copy missing its DLL. " +
  "The DLL is usually in EMF's game\\emf\\mods\\big_stacks\\ folder in the same download: add the whole download, or that folder, instead";

const LONG_FILE =
  "Enshrouded_Big_Stacks_Expanded_Inventory_Edition_v2_4_1_Final_Release_Updated_For_Hotfix_9_1234567890_NexusMods_Archive.zip";

async function shell(page: Page) {
  await page.goto("/#/");
  await page.locator(".k-splash").waitFor({ state: "detached" });
}

async function expectNoHorizontalOverflow(loc: Locator) {
  const fits = await loc.evaluate((el) => el.scrollWidth <= el.clientWidth + 1);
  expect(fits).toBe(true);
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
  await expectNoHorizontalOverflow(item);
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
  await item.getByRole("button", { name: "Show less" }).click();
  expect((await detail.boundingBox())!.height).toBeLessThan(100);

  await item.getByRole("button", { name: "Details" }).click();
  const dlg = page.getByRole("dialog", { name: "What was added" });
  await expect(dlg).toBeVisible();
  await expect(dlg).toContainText("big_stacks");
  await expect(dlg).toContainText("game\\emf\\mods\\big_stacks\\");
  await expectNoHorizontalOverflow(dlg.locator(".k-modal-body"));
  await dlg.getByRole("button", { name: "OK" }).click();
});

test("long file names wrap without clipping in toasts and Details, and localized recovery works end-to-end", async ({ page }) => {
  await shell(page);
  const zhReason =
    "缺少 DLL（big_stacks.dll）的 EMF 模组：这是源码文件夹或缺少 DLL 的副本。" +
    "该 DLL 通常位于同一下载包的 game\\emf\\mods\\big_stacks\\ 文件夹中，请改为添加整个下载包或该文件夹。";

  await page.evaluate(async ([file, reason]) => {
    const { detailsAction, leftOutLine, staysIfDetails, summarize } = await import("/src/shell/importResult.tsx");
    const { toast } = await import("/src/ui/Toast.tsx");
    const longSum = summarize({
      imported: [],
      existing: [],
      skipped: [{ path: `C:\\Downloads\\${file}`, reason }],
      notes: [],
      names: {},
    });
    const longData = { heading: "Nothing was added", summary: longSum };
    toast.info("Long name test", leftOutLine(longSum), { actions: detailsAction(longData), ...staysIfDetails(longData) });
  }, [LONG_FILE, BIG_STACKS_REASON] as const);

  const longToast = page.locator(".k-toast", { hasText: "Long name test" });
  await expect(longToast.locator(".k-toast-detail")).toHaveText(`${LONG_FILE}: ${BIG_STACKS_REASON}.`);
  await expectNoHorizontalOverflow(longToast);
  await longToast.getByRole("button", { name: "Show all" }).click();
  await expectNoHorizontalOverflow(longToast.locator(".k-toast-detail"));

  await longToast.getByRole("button", { name: "Details" }).click();
  const longDlg = page.getByRole("dialog", { name: "What was added" });
  await expect(longDlg).toBeVisible();
  const fileLabel = longDlg.locator(".k-mono", { hasText: LONG_FILE });
  await expect(fileLabel).toBeVisible();
  await expectNoHorizontalOverflow(fileLabel);
  expect((await fileLabel.boundingBox())!.height).toBeGreaterThan(28);
  await expectNoHorizontalOverflow(longDlg.locator(".k-modal-body"));
  await longDlg.getByRole("button", { name: "OK" }).click();

  try {
    // at a phone's width (toast 294 px) the zh line is past the toast's four lines whatever the CJK font: at 1280 it fits
    // in four on the runners and there is no "显示全部" to test
    await page.setViewportSize({ width: 390, height: 844 });
    await page.evaluate(async (reason) => {
      const { detailsAction, leftOutLine, staysIfDetails, summarize } = await import("/src/shell/importResult.tsx");
      const { ensureLanguage, setLanguage } = await import("/src/i18n/index.ts");
      const { toast } = await import("/src/ui/Toast.tsx");
      // locale tables load on demand (12d5f937e7): the toast's line is a string made now, so zh-CN must be in first
      await ensureLanguage("zh-CN");
      setLanguage("zh-CN");
      const zhSum = summarize({
        imported: [],
        existing: [],
        skipped: [{ path: "mods/big_stacks", reason }],
        notes: [],
        names: {},
      });
      const zhData = { heading: "未添加任何内容", summary: zhSum };
      toast.info("无法添加", leftOutLine(zhSum), { actions: detailsAction(zhData), ...staysIfDetails(zhData) });
    }, zhReason);

    const zhToast = page.locator(".k-toast", { hasText: "无法添加" });
    const zhDetail = zhToast.locator(".k-toast-detail");
    await expect(zhDetail).toHaveText(`big_stacks：${zhReason}`);
    await expectNoHorizontalOverflow(zhToast);
    const zhCollapsed = (await zhDetail.boundingBox())!.height;
    await zhToast.getByRole("button", { name: "显示全部" }).click();
    expect((await zhDetail.boundingBox())!.height).toBeGreaterThan(zhCollapsed);
    await zhToast.getByRole("button", { name: "收起" }).click();

    await zhToast.getByRole("button", { name: "详情" }).click();
    const zhDlg = page.getByRole("dialog", { name: "已添加" });
    await expect(zhDlg).toBeVisible();
    await expect(zhDlg).toContainText("已跳过");
    await expect(zhDlg).toContainText("big_stacks");
    await expect(zhDlg).toContainText(zhReason);
    await expectNoHorizontalOverflow(zhDlg.locator(".k-modal-body"));
    await zhDlg.getByRole("button", { name: "确定" }).click();
  } finally {
    await page.evaluate(async () => {
      const { setLanguage } = await import("/src/i18n/index.ts");
      setLanguage("en");
    });
  }
});

test("mixed results keep remedy inline beside Undo and Details, wrap in Details, and recover via Last adds", async ({ page }) => {
  await shell(page);
  const longModName =
    "Enshrouded_Super_Long_Unbroken_Imported_Mod_Identifier_Without_Any_Spaces_For_Wrapping_Check_v1_0_0";

  await page.evaluate(async ([modName, reason]) => {
    const { detailsAction, leftOutLine, staysIfDetails, summarize } = await import("/src/shell/importResult.tsx");
    const { toast } = await import("/src/ui/Toast.tsx");
    const sum = summarize({
      imported: [{ kind: "kiln", id: "long-mod", version: "1.0.0", hash: "abc" }],
      existing: [],
      skipped: [{ path: "EMF.zip/mods/big_stacks", reason }],
      notes: [{ path: "dinput8.dll", text: "dinput8.dll is EMF's loader: not needed" }],
      names: { "kiln/long-mod": modName },
    });
    const d = {
      heading: "Added and switched on",
      summary: sum,
      libraryOnly: "Mods stay in C:\\Users\\Player\\AppData\\Local\\Kiln\\library\\kiln\\Enshrouded_Super_Long_Unbroken_Path until switched on",
    };
    toast.ok("Added Long Mod", leftOutLine(sum), {
      actions: [{ label: "Undo", onClick: () => {} }, ...detailsAction(d)],
      ...staysIfDetails(d),
    });
  }, [longModName, BIG_STACKS_REASON] as const);

  const mixedToast = page.locator(".k-toast", { hasText: "Added Long Mod" });
  await expect(mixedToast).toBeVisible();
  await expectNoHorizontalOverflow(mixedToast);
  const detail = mixedToast.locator(".k-toast-detail");
  await expect(detail).toContainText("big_stacks: an EMF mod without its DLL (big_stacks.dll)");
  await expect(detail).toContainText("game\\emf\\mods\\big_stacks\\");
  const collapsed = (await detail.boundingBox())!.height;
  await mixedToast.getByRole("button", { name: "Show all" }).click();
  expect((await detail.boundingBox())!.height).toBeGreaterThan(collapsed);

  // Dismiss toast, then recover the mixed add from Last adds (including under verbose German locale).
  await mixedToast.getByRole("button", { name: "Dismiss" }).click();
  await expect(mixedToast).toHaveCount(0);

  try {
    await page.evaluate(async () => {
      const { setLanguage } = await import("/src/i18n/index.ts");
      setLanguage("de");
    });
    await page.getByRole("button", { name: "Zuletzt hinzugefügt" }).click();
    const recentDlg = page.getByRole("dialog", { name: "Zuletzt hinzugefügt" });
    await expect(recentDlg).toBeVisible();
    await expectNoHorizontalOverflow(recentDlg.locator(".k-modal-body"));
    const firstRow = recentDlg.locator(".k-list-item").first();
    await expect(firstRow).toContainText("1 ausgelassen, 1 nicht gebraucht");
    const headingSpan = firstRow.locator(".k-ellipsis");
    await expect(headingSpan).toHaveAttribute("title", `Added and switched on: ${longModName}`);
    const headingWidth = (await headingSpan.boundingBox())!.width;
    expect(headingWidth).toBeGreaterThan(140);

    await firstRow.getByRole("button", { name: "Details" }).click();
    const detailsDlg = page.getByRole("dialog", { name: "Was hinzugefügt wurde" });
    await expect(detailsDlg).toBeVisible();
    await expect(detailsDlg).toContainText(longModName);
    await expect(detailsDlg).toContainText("Ausgelassen");
    await expect(detailsDlg).toContainText("big_stacks");
    await expect(detailsDlg).toContainText("game\\emf\\mods\\big_stacks\\");
    await expect(detailsDlg).toContainText("Nicht gebraucht");
    await expect(detailsDlg).toContainText("dinput8.dll is EMF's loader: not needed.");
    await expectNoHorizontalOverflow(detailsDlg.locator(".k-modal-body"));
    await detailsDlg.getByRole("button", { name: "OK" }).click();
  } finally {
    await page.evaluate(async () => {
      const { setLanguage } = await import("/src/i18n/index.ts");
      setLanguage("en");
    });
  }
});

test("multiple skipped files show count in toast and wrap every long filename in Details; healthy import stays clean", async ({ page }) => {
  await shell(page);
  const healthy = await page.evaluate(async () => {
    const { detailsAction, leftOutLine, staysIfDetails, summarize } = await import("/src/shell/importResult.tsx");
    const { toast } = await import("/src/ui/Toast.tsx");
    const sum = summarize({
      imported: [{ kind: "emf", id: "big_stacks", version: "1.0.0", hash: "abc" }],
      existing: [],
      skipped: [],
      notes: [],
      names: { "emf/big_stacks": "Big Stacks" },
    });
    const d = { heading: "Added and switched on", summary: sum };
    const actions = detailsAction(d);
    const stays = staysIfDetails(d);
    toast.ok("Added Big Stacks", leftOutLine(sum) ?? "On when you next play.", { actions, ...stays });
    return { line: leftOutLine(sum) ?? null, actions: actions.length, stays };
  });
  expect(healthy).toEqual({ line: null, actions: 0, stays: {} });
  const healthyToast = page.locator(".k-toast", { hasText: "Added Big Stacks" });
  await expect(healthyToast).toBeVisible();
  await expect(healthyToast.getByRole("button", { name: "Details" })).toHaveCount(0);
  await expect(healthyToast.getByRole("button", { name: "Show all" })).toHaveCount(0);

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
  }, [BIG_STACKS_REASON, LONG_FILE] as const);

  const item = page.locator(".k-toast", { hasText: "Nothing to add" });
  await expect(item).toBeVisible();
  await expect(item.locator(".k-toast-detail")).toHaveText("2 files were left out.");
  await item.getByRole("button", { name: "Details" }).click();
  const dlg = page.getByRole("dialog", { name: "What was added" });
  await expect(dlg).toContainText("big_stacks");
  await expect(dlg).toContainText("game\\emf\\mods\\big_stacks\\");
  const longMono = dlg.locator(".k-mono", { hasText: LONG_FILE });
  await expect(longMono).toBeVisible();
  await expectNoHorizontalOverflow(longMono);
  expect((await longMono.boundingBox())!.height).toBeGreaterThan(28);
  await expect(dlg).toContainText("No kiln.mod.json.");
  await expectNoHorizontalOverflow(dlg.locator(".k-modal-body"));
  await dlg.getByRole("button", { name: "OK" }).click();

  await page.evaluate(async () => {
    const { showImportDetails } = await import("/src/shell/importResult.tsx");
    showImportDetails({
      heading: "Nothing was added",
      summary: {
        taken: [],
        left: [
          { file: "", why: "No kiln.mod.json." },
          { file: "   ", why: "   " },
        ],
        notes: ["   "],
      },
      libraryOnly: "   ",
    });
  });
  const edgeDlg = page.getByRole("dialog", { name: "What was added" });
  await expect(edgeDlg).toBeVisible();
  await expect(edgeDlg.locator(".k-mono")).toHaveCount(0);
  await expect(edgeDlg).toContainText("No kiln.mod.json.");
  await expect(edgeDlg).toContainText("1 left out");
  await expect(edgeDlg).not.toContainText("Not needed");
  await edgeDlg.getByRole("button", { name: "OK" }).click();
});
