// 0.2.0-dev.33.10 Saves UX regressions (HTR):
// 1. Action column fits content cleanly with zero overlap into Size across narrow (1024px) & 1333x989 viewports
//    and the longest translations (fr for "Archive & free slot", de for "Restore"), with aligned headers.
// 2. Top-of-page "Back up now" and "Backups (N)" jump action in Saves header wired to SaveBackups.
// 3. Profile saves button explicitly names the active profile in both shared and isolated modes.
import { expect, test, type Locator, type Page } from "@playwright/test";

async function openSaves(page: Page, viewport = { width: 1333, height: 989 }) {
  await page.setViewportSize(viewport);
  await page.goto("/#/saves");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await expect(page.getByTestId("saves-header-backup-btn")).toBeVisible();
}

/** Seeds one archive copy and one manual backup so all three action-bearing Saves tables have rows. */
async function seedAllTables(page: Page) {
  await page.evaluate(async () => {
    const api = (await import("/src/api/commands.ts")) as unknown as {
      savesSlots: (g: string) => Promise<{ primaryPath: string }[]>;
      savesArchive: (g: string, p: string, n: string, note: string | null, free: boolean) => Promise<unknown>;
      savesBackup: (g: string, note: string | null) => Promise<unknown>;
    };
    const slots = await api.savesSlots("client-steam");
    if (slots.length > 0) {
      await api.savesArchive("client-steam", slots[0].primaryPath, "Long Citadel Snapshot For Layout Check", "note", false);
    }
    await api.savesBackup("client-steam", "layout check");
  });
}

async function reopenSaves(page: Page) {
  await page.evaluate(() => { window.location.hash = "#/logs"; });
  await expect(page.getByTestId("support-report")).toBeVisible();
  await page.evaluate(() => { window.location.hash = "#/saves"; });
  await expect(page.getByTestId("saves-header-backup-btn")).toBeVisible();
}

async function assertTableActionLayoutClean(table: Locator, label: string) {
  await expect(table.locator('.k-table-row').first()).toBeVisible();
  const m = await table.evaluate((el) => {
    const heads = [...el.querySelectorAll('.k-table-head [role="columnheader"]')].map((h) => {
      const r = h.getBoundingClientRect();
      return { left: r.left, right: r.right, rightAligned: h.classList.contains("right") };
    });
    const row = el.querySelector('.k-table-row')!;
    const cells = [...row.querySelectorAll('[role="cell"]')].map((c) => {
      const r = c.getBoundingClientRect();
      return { left: r.left, right: r.right, width: r.width };
    });
    const sizeCell = row.querySelectorAll('[role="cell"]')[cells.length - 2];
    const sizeNum = sizeCell?.querySelector(".k-num")?.getBoundingClientRect() ?? sizeCell.getBoundingClientRect();
    const actCell = row.querySelectorAll('[role="cell"]')[cells.length - 1];
    const actCellRect = actCell.getBoundingClientRect();
    const actButtons = [...actCell.querySelectorAll("button")].map((b) => {
      const r = b.getBoundingClientRect();
      return { left: r.left, right: r.right, clientWidth: b.clientWidth, scrollWidth: b.scrollWidth, text: b.textContent?.trim() ?? "" };
    });
    const scroll = el.querySelector(".k-table-scroll") as HTMLElement;
    const headEl = el.querySelector(".k-table-head") as HTMLElement;
    const actHead = el.querySelectorAll('.k-table-head [role="columnheader"]')[heads.length - 1];
    const spacer = actHead?.firstElementChild as HTMLElement | null;
    const actHeadSpacerHidden = spacer?.getAttribute("aria-hidden") === "true" && spacer.childElementCount === 2 && actHead.childNodes.length === 1;
    const scrollbarW = headEl.clientWidth - scroll.clientWidth;
    return {
      heads,
      cells,
      sizeNumRight: sizeNum.right,
      actCellRect: { left: actCellRect.left, right: actCellRect.right },
      actButtons,
      actHeadSpacerHidden,
      actHeadWidth: actHead.getBoundingClientRect().width,
      scrollbarW,
      tableClient: el.clientWidth,
      tableScroll: el.scrollWidth,
    };
  });

  expect(m.actHeadSpacerHidden, `${label}: action columnheader spacer is aria-hidden`).toBe(true);
  expect(Math.abs(m.actHeadWidth - (m.actCellRect.right - m.actCellRect.left)), `${label}: the action column is as wide in the head as in the rows`).toBeLessThanOrEqual(1);
  expect(m.tableScroll, `${label}: table has no horizontal overflow`).toBeLessThanOrEqual(m.tableClient + 1);
  expect(m.actButtons.length, `${label}: action cell has button + menu`).toBe(2);

  // Every adjacent pair of cells in the row has zero overlap.
  for (let i = 0; i < m.cells.length - 1; i++) {
    expect(m.cells[i].right, `${label}: cell ${i} does not overlap cell ${i + 1}`).toBeLessThanOrEqual(m.cells[i + 1].left + 0.5);
  }

  // Size text is cleanly separated from the action button (no cutting_in overlap).
  const primaryActBtn = m.actButtons[0];
  const menuBtn = m.actButtons[1];
  expect(m.sizeNumRight, `${label}: size text does not touch action button (${primaryActBtn.text})`).toBeLessThan(primaryActBtn.left - 4);
  expect(primaryActBtn.right, `${label}: action button does not overlap menu button`).toBeLessThanOrEqual(menuBtn.left + 0.5);

  // Both action controls fit completely inside the action cell and neither button clips its text.
  expect(primaryActBtn.left, `${label}: action button stays inside action cell left`).toBeGreaterThanOrEqual(m.actCellRect.left - 1);
  expect(menuBtn.right, `${label}: menu button stays inside action cell right`).toBeLessThanOrEqual(m.actCellRect.right + 1);
  expect(primaryActBtn.scrollWidth, `${label}: action button text is not clipped`).toBeLessThanOrEqual(primaryActBtn.clientWidth + 1);

  // Header columns align with body cells: left edges for left-aligned columns, right edges for right-aligned (justify-self: end) columns.
  expect(m.heads.length).toBe(m.cells.length);
  const tol = Math.abs(m.scrollbarW) + 2;
  for (let i = 0; i < m.heads.length; i++) {
    if (m.heads[i].rightAligned) {
      expect(Math.abs(m.heads[i].right - m.cells[i].right), `${label}: col ${i} header right aligns`).toBeLessThanOrEqual(tol);
    } else {
      expect(Math.abs(m.heads[i].left - m.cells[i].left), `${label}: col ${i} header left aligns`).toBeLessThanOrEqual(tol);
    }
  }
}

test("Saves tables have zero Size/Action overlap at 1024px and 1333x989 in English, French (longest freeSlot), and German (longest Restore)", async ({ browser }) => {
  const cases = [
    { locale: "en", languages: ["en"], slotsTable: "Worlds & characters", archivesTable: "Save archives", backupsTable: "Save backups", freeSlot: "Archive & free slot" },
    { locale: "fr", languages: ["fr"], slotsTable: "Mondes et personnages", archivesTable: "Archives de sauvegardes", backupsTable: "Copies de secours des sauvegardes", freeSlot: "Archiver et libérer l'emplacement" },
    { locale: "de", languages: ["de"], slotsTable: "Welten & Charaktere", archivesTable: "Spielstand-Archive", backupsTable: "Spielstandsicherungen", freeSlot: "Archivieren & Platz freigeben" },
  ] as const;

  for (const c of cases) {
    const context = await browser.newContext({ locale: c.locale });
    const page = await context.newPage();
    await page.addInitScript((langs) => {
      Object.defineProperty(navigator, "languages", { get: () => langs });
    }, c.languages);

    await openSaves(page, { width: 1333, height: 989 });
    await seedAllTables(page);
    await reopenSaves(page);

    // Verify longest localized freeSlot label is actually rendered.
    const slotsTbl = page.getByRole("table", { name: c.slotsTable });
    await expect(slotsTbl).toContainText(c.freeSlot);

    for (const vp of [{ width: 1333, height: 989 }, { width: 1024, height: 768 }]) {
      await page.setViewportSize(vp);
      const tag = `${c.locale}@${vp.width}x${vp.height}`;
      expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth + 1), `${tag}: no page x-overflow`).toBe(true);
      await assertTableActionLayoutClean(slotsTbl, `${tag} slots`);
      await assertTableActionLayoutClean(page.getByRole("table", { name: c.archivesTable }), `${tag} archives`);
      await assertTableActionLayoutClean(page.getByRole("table", { name: c.backupsTable }), `${tag} backups`);
    }
    await context.close();
  }
});

test("Back up now and Backups jump sit at the top of Saves and wire to the same backup flow", async ({ page }) => {
  await openSaves(page, { width: 1280, height: 800 });

  const headerBackupBtn = page.getByTestId("saves-header-backup-btn");
  const headerJumpBtn = page.getByTestId("saves-header-backups-jump");
  await expect(headerBackupBtn).toBeVisible();
  await expect(headerJumpBtn).toBeVisible();

  // Prominent right in the top page header (above the fold, no scrolling needed).
  const btnBox = await headerBackupBtn.boundingBox();
  expect(btnBox).not.toBeNull();
  expect(btnBox!.y).toBeLessThan(220);

  const initialCountMatch = (await headerJumpBtn.innerText()).match(/\((\d+)\)/);
  const initialCount = initialCountMatch ? Number(initialCountMatch[1]) : 0;

  // Clicking header Back up now opens the exact SaveBackups modal and creates a manual backup.
  await headerBackupBtn.click();
  const dlg = page.getByRole("dialog", { name: "Back up saves" });
  await expect(dlg).toBeVisible();
  await dlg.locator("#bk-note").fill("top-bar safety backup");
  await dlg.getByRole("button", { name: "Back up", exact: true }).click();
  await expect(dlg).toHaveCount(0);
  await expect(page.locator(".k-toasts")).toContainText("Backed up");

  // Both the header Backups counter and the Backups table reflect the new backup.
  await expect(headerJumpBtn).toContainText(`Backups (${initialCount + 1})`);
  const backupsSection = page.getByTestId("saves-backups-section");
  await expect(backupsSection).toContainText("top-bar safety backup");

  // Opening and cancelling Backup now from the header restores focus to the trigger button.
  await headerBackupBtn.focus();
  await page.keyboard.press("Enter");
  await expect(dlg).toBeVisible();
  await page.keyboard.press("Escape");
  await expect(dlg).toHaveCount(0);
  await expect(headerBackupBtn).toBeFocused();

  // Jump button scrolls the Backups section into view and moves keyboard focus to it.
  await headerJumpBtn.click();
  await expect(backupsSection).toBeInViewport();
  await expect(backupsSection).toBeFocused();

  // While the game is running, mutating slot/restore/isolation buttons disable while manual snapshot Back up now stays enabled.
  await page.evaluate(() => (window as unknown as { __kilnMock: { startOutside: (s: number) => void } }).__kilnMock.startOutside(0));
  await expect(page.getByTestId("profile-saves-action")).toBeDisabled();
  await expect(page.getByRole("table", { name: "Worlds & characters" }).getByRole("button", { name: "Archive & free slot" }).first()).toBeDisabled();
  await expect(backupsSection.getByRole("button", { name: "Restore" }).first()).toBeDisabled();
  await expect(headerBackupBtn).toBeEnabled();
  await expect(headerJumpBtn).toBeEnabled();
});

test("Profile saves button explicitly names the active profile across shared, isolated, and switched profiles", async ({ page }) => {
  await openSaves(page, { width: 1280, height: 800 });

  const actionBtn = page.getByTestId("profile-saves-action");
  await expect(actionBtn).toBeVisible();
  await expect(actionBtn).toHaveText("Use own saves for Ember run…");

  // Enable own saves via the modal -> button keeps naming the active profile.
  await actionBtn.click();
  const modal = page.getByRole("dialog", { name: "Worlds & characters for Ember run" });
  await expect(modal).toBeVisible();
  await modal.getByRole("button", { name: "Apply save setting" }).click();
  await expect(modal).toHaveCount(0);
  await expect(actionBtn).toHaveText("Manage own saves for Ember run…");

  // Create and activate a different profile -> button updates to name that profile.
  await page.evaluate(async () => {
    const api = (await import("/src/api/commands.ts")) as unknown as {
      profileCreate: (name: string, copyFrom: string | null) => Promise<{ id: string }>;
      profileActivate: (profileId: string, gameId: string) => Promise<unknown>;
    };
    const p = await api.profileCreate("Main Survival", null);
    await api.profileActivate(p.id, "client-steam");
  });
  await reopenSaves(page);
  await expect(page.getByTestId("profile-saves-action")).toHaveText("Use own saves for Main Survival…");
});

test("Very long profile names truncate cleanly without horizontal overflow at 1024x768 in shared and isolated modes", async ({ page }) => {
  await openSaves(page, { width: 1024, height: 768 });
  const longName = "WorldCampaign" + "W".repeat(115);

  await page.evaluate(async (name) => {
    const api = (await import("/src/api/commands.ts")) as unknown as {
      profileCreate: (n: string, copyFrom: string | null) => Promise<{ id: string }>;
      profileActivate: (profileId: string, gameId: string) => Promise<unknown>;
    };
    const p = await api.profileCreate(name, null);
    await api.profileActivate(p.id, "client-steam");
  }, longName);
  await reopenSaves(page);

  const checkNoOverflow = async (phase: string) => {
    const m = await page.evaluate(() => {
      const pageEl = document.querySelector(".k-page") as HTMLElement | null;
      const btn = document.querySelector('[data-testid="profile-saves-action"]') as HTMLElement | null;
      const pill = document.querySelector('[data-testid="saves-profile-mode-pill"]') as HTMLElement | null;
      const headerBackup = document.querySelector('[data-testid="saves-header-backup-btn"]') as HTMLElement | null;
      const card = btn?.closest(".k-card") as HTMLElement | null;
      return {
        docOverflow: document.documentElement.scrollWidth > window.innerWidth + 1,
        pageOverflow: pageEl ? pageEl.scrollWidth > pageEl.clientWidth + 1 : false,
        btnRight: btn?.getBoundingClientRect().right ?? 0,
        cardRight: card?.getBoundingClientRect().right ?? 0,
        pillRight: pill?.getBoundingClientRect().right ?? 0,
        headerBackupRight: headerBackup?.getBoundingClientRect().right ?? 0,
        innerWidth: window.innerWidth,
      };
    });
    expect(m.docOverflow, `${phase}: no document x-overflow`).toBe(false);
    expect(m.pageOverflow, `${phase}: no .k-page x-overflow`).toBe(false);
    expect(m.btnRight, `${phase}: profile-saves-action stays inside card`).toBeLessThanOrEqual(m.cardRight + 1);
    expect(m.pillRight, `${phase}: mode pill stays inside viewport`).toBeLessThanOrEqual(m.innerWidth + 1);
    expect(m.headerBackupRight, `${phase}: header Back up now stays inside viewport`).toBeLessThanOrEqual(m.innerWidth + 1);
  };

  await expect(page.getByTestId("profile-saves-action")).toContainText(longName);
  await checkNoOverflow("shared@1024x768");

  // Switch the long-named profile to isolated saves and re-verify header pill, status badge, and action button.
  await page.getByTestId("profile-saves-action").click();
  const modal = page.getByRole("dialog");
  await expect(modal).toBeVisible();
  await modal.getByRole("button", { name: "Apply save setting" }).click();
  await expect(modal).toHaveCount(0);
  await expect(page.getByTestId("profile-saves-action")).toContainText("Manage own saves for");
  await checkNoOverflow("isolated@1024x768");
});
