// Kiln Doctor 0.2.0-dev.33 in mock mode: the quick check before Play (Fix, Play anyway, Cancel; never in the way when
// slow), "Restore the game's data" on the Doctor page (moved from Logs > Engines), the servers on this PC (Stop first,
// SteamCMD's check with progress, checked again) and the Windows settings behind the administrator prompt (a No changes
// nothing; protection-lowering fixes need the player's tick and can be kept; Undo).
import { expect, test, type Page } from "@playwright/test";

type Mock = Record<string, (...x: unknown[]) => unknown>;
const mock = <T,>(page: Page, fn: string, ...args: unknown[]) =>
  page.evaluate(([f, a]) => (window as unknown as { __kilnMock: Mock }).__kilnMock[f as string](...(a as unknown[])), [fn, args] as const) as Promise<T>;
const checks = (page: Page) => mock<string[]>(page, "startChecks");
const running = (page: Page) => mock<boolean>(page, "gameRunning");

async function go(page: Page, url: string) {
  await page.goto(url);
  await page.locator(".k-splash").waitFor({ state: "detached" });
}
const quickDialog = (page: Page) => page.getByRole("dialog", { name: "Kiln Doctor found something before this start" });

test.describe("quick check before Play", () => {
  test("what it finds shows before anything starts; Play anyway starts the game", async ({ page }) => {
    await go(page, "/?doctorQuick=1#/");
    await expect(page.locator(".k-door")).toBeEnabled({ timeout: 10_000 });
    await page.locator(".k-door").click();
    const d = quickDialog(page);
    await expect(d).toBeVisible();
    await expect(d.getByTestId("doctor-quick-game")).toContainText("Game folder —");
    await expect(d.getByTestId("doctor-quick-item")).toHaveCount(3);
    await expect(d).toContainText("Kiln's chain-load list names a file that's gone");
    await expect(d.getByTestId("doctor-quick-fix")).toBeFocused();
    // nothing prepared or started while it waits
    expect(await checks(page)).toEqual([]);
    expect(await running(page)).toBe(false);
    await d.getByTestId("doctor-quick-play").click();
    await expect(d).toHaveCount(0);
    await expect.poll(() => running(page), { timeout: 10_000 }).toBe(true);
  });

  test("Fix drops the start and opens that finding's own confirm in Kiln Doctor; Cancel starts nothing", async ({ page }) => {
    await go(page, "/?doctorQuick=1#/");
    await expect(page.locator(".k-door")).toBeEnabled({ timeout: 10_000 });
    await page.locator(".k-door").click();
    await quickDialog(page).getByTestId("doctor-quick-cancel").click();
    await expect(quickDialog(page)).toHaveCount(0);
    await expect(page.locator(".k-door")).toBeEnabled({ timeout: 10_000 });
    expect(await checks(page)).toEqual([]);

    await page.locator(".k-door").click();
    await quickDialog(page).getByTestId("doctor-quick-fix").click();
    await expect(page).toHaveURL(/#\/doctor/);
    const ask = page.getByRole("dialog", { name: "The game may need a clean copy of its data" });
    await expect(ask).toBeVisible();
    await expect(ask).toContainText("Steam checks the game's files and downloads the ones that differ.");
    await ask.getByRole("button", { name: "Cancel" }).click();
    await expect(ask).toHaveCount(0);
    expect(await checks(page)).toEqual([]);
    expect(await running(page)).toBe(false);
    // the page's address no longer asks for the fix
    await expect(page).not.toHaveURL(/fix=/);
  });

  test("Fix on an already open Doctor page cannot confirm a cached scan after a failed recheck", async ({ page }) => {
    await go(page, "/?doctorQuick=1#/doctor");
    await expect(page.getByTestId("doctor-findings")).toBeVisible();
    await page.locator(".k-door").click();
    await expect(quickDialog(page)).toBeVisible();
    await mock(page, "planCommand", "doctor_scan", { error: { code: "io", message: "Recheck unavailable" } });
    await quickDialog(page).getByTestId("doctor-quick-fix").click();
    await expect(page.getByText("Recheck unavailable", { exact: false })).toBeVisible();
    await expect(page.getByRole("dialog")).toHaveCount(0);
    expect(await checks(page)).toEqual([]);
  });

  test("Deck Fix opens the desktop Doctor confirmation without preparing a start", async ({ page }) => {
    await go(page, "/?deck=steamdeck&doctorQuick=1#/");
    await page.locator('[data-deck-id="mouth"]').click();
    const d = page.locator('[data-deck-dialog="doctor-quick"]');
    await expect(d.getByRole("button", { name: "Play anyway" })).toBeVisible();
    await d.getByRole("button", { name: "Fix", exact: true }).click();
    await expect(page.getByRole("dialog", { name: "The game may need a clean copy of its data" })).toBeVisible();
    expect(await checks(page)).toEqual([]);
    expect(await running(page)).toBe(false);
  });

  test("a slow or failing quick check never stops the start", async ({ page }) => {
    await go(page, "/?doctorQuick=1#/");
    await expect(page.locator(".k-door")).toBeEnabled({ timeout: 10_000 });
    await mock(page, "planCommand", "doctor_quick", { delay: 6000 });
    await page.locator(".k-door").click();
    await expect.poll(() => running(page), { timeout: 10_000 }).toBe(true);
    await expect(quickDialog(page)).toHaveCount(0);
  });

  test("(33.13) Play anyway is remembered while the findings stay; a change asks again at once; the Doctor page still lists all", async ({ page }) => {
    await go(page, "/?doctorQuick=1#/");
    const door = page.locator(".k-door");
    await expect(door).toBeEnabled({ timeout: 10_000 });
    await door.click();
    const d = quickDialog(page);
    await expect(d.getByTestId("doctor-quick-item")).toHaveCount(3);
    await expect(d.getByTestId("doctor-quick-remember")).toContainText("Kiln doesn't ask about this again until it changes");
    await d.getByTestId("doctor-quick-play").click();
    await expect(d).toHaveCount(0);
    await expect.poll(() => running(page), { timeout: 10_000 }).toBe(true);
    // the launcher saw the run before it ends (else its start waits up to 2 minutes for a game that never came)
    await expect(door).toHaveAccessibleName(/Running/, { timeout: 15_000 });
    await mock(page, "stopGame");
    await expect.poll(() => running(page)).toBe(false);
    // Play again: the same findings do not ask, the game starts at once
    await expect(door).toBeEnabled({ timeout: 10_000 });
    await door.click();
    await expect.poll(() => running(page), { timeout: 10_000 }).toBe(true);
    await expect(quickDialog(page)).toHaveCount(0);
    await expect(door).toHaveAccessibleName(/Running/, { timeout: 15_000 });
    await mock(page, "stopGame");
    await expect.poll(() => running(page)).toBe(false);
    // the data files were written again (another size): that finding asks again, the other two stay answered
    await mock(page, "doctorDataChanged");
    await expect(door).toBeEnabled({ timeout: 10_000 });
    await door.click();
    await expect(d).toBeVisible();
    await expect(d.getByTestId("doctor-quick-item")).toHaveCount(1);
    await expect(d.locator('[data-quick-finding="game-data-not-steam"]')).toContainText("9437217 bytes");
    expect(await running(page)).toBe(false);
    await d.getByTestId("doctor-quick-cancel").click();
    await expect(d).toHaveCount(0);
    expect(await running(page)).toBe(false);
    // the Doctor page shows every finding, answered or not
    await go(page, "/?doctorQuick=1#/doctor");
    await expect(page.getByTestId("doctor-findings").locator("[data-finding]")).toHaveCount(3);
  });

  test("(33.13) after Steam's check ran, the mismatch coming back shows the loop's steps and Open Kiln Doctor, never another Verify", async ({ page }) => {
    await go(page, "/?doctorQuick=1#/doctor");
    const list = page.getByTestId("doctor-findings");
    // the loader and the chain line are fixed, then Steam's check runs for the data files
    for (const id of ["outside-loader-eml", "chain-missing", "game-data-not-steam"]) {
      await list.locator(`[data-finding="${id}"]`).getByRole("button", { name: /^Fix: / }).click();
      const ask = page.getByRole("dialog");
      await ask.getByRole("button", { name: "Fix it" }).click();
      await expect(ask).toBeHidden();
      await expect(list.locator(`[data-finding="${id}"]`)).toHaveCount(0);
    }
    expect(await mock<string[]>(page, "opened")).toEqual(["steam://validate/1203620"]);
    await mock(page, "finishDoctorSteam");
    // another loader patches the data files again at the next start
    await mock(page, "repatchDoctorData");
    await page.locator(".k-door").click();
    const d = quickDialog(page);
    await expect(d).toBeVisible();
    await expect(d.getByTestId("doctor-quick-item")).toHaveCount(1);
    const item = d.locator('[data-quick-finding="game-data-not-steam"]');
    await expect(item).toContainText("Steam already checked the game's files, but something changes them again at every start");
    await expect(item).toContainText("Another mod loader or tool rewrites them each time the game starts");
    await expect(d.getByTestId("doctor-quick-note")).toContainText("Open Kiln Doctor shows what to do.");
    const open = d.getByTestId("doctor-quick-fix");
    await expect(open).toHaveText("Open Kiln Doctor");
    await expect(open).toBeFocused();
    await open.click();
    await expect(d).toHaveCount(0);
    await expect(page).toHaveURL(/#\/doctor/);
    await expect(page).not.toHaveURL(/fix=/);
    // the page shows the same warning with its steps; there is no Fix, no Verify confirm, Steam is not asked again
    const card = list.locator('[data-finding="game-data-not-steam"]');
    await expect(card).toContainText("Steam already checked the game's files");
    await expect(card.locator(".k-doctor-steps li")).toHaveCount(3);
    await expect(card.getByRole("button")).toHaveCount(0);
    await expect(page.getByRole("dialog")).toHaveCount(0);
    expect(await mock<string[]>(page, "opened")).toEqual(["steam://validate/1203620"]);
    expect(await checks(page)).toEqual([]);
    expect(await running(page)).toBe(false);
  });

  test("(33.13) Deck: Play anyway is remembered too, and the loop offers Open Kiln Doctor", async ({ page }) => {
    await go(page, "/?deck=steamdeck&doctorQuick=1#/");
    const mouth = page.locator('[data-deck-id="mouth"]');
    const d = page.locator('[data-deck-dialog="doctor-quick"]');
    await mouth.click();
    await expect(d.getByTestId("doctor-quick-remember")).toBeVisible();
    await d.getByRole("button", { name: "Play anyway" }).click();
    await expect(d).toHaveCount(0);
    await expect.poll(() => running(page), { timeout: 10_000 }).toBe(true);
    // the launcher saw the run before it ends (else its start waits up to 2 minutes for a game that never came)
    await expect(mouth).toHaveAccessibleName(/Running/, { timeout: 15_000 });
    await mock(page, "stopGame");
    await expect.poll(() => running(page)).toBe(false);
    await expect(mouth).not.toHaveAttribute("aria-disabled", "true", { timeout: 10_000 });
    await mouth.click();
    await expect.poll(() => running(page), { timeout: 10_000 }).toBe(true);
    await expect(d).toHaveCount(0);
    await expect(mouth).toHaveAccessibleName(/Running/, { timeout: 15_000 });
    await mock(page, "stopGame");
    await expect.poll(() => running(page)).toBe(false);
    // the data files are written again: the Deck asks again, and its Fix runs Steam's check in the desktop Doctor
    await mock(page, "doctorDataChanged");
    await expect(mouth).not.toHaveAttribute("aria-disabled", "true", { timeout: 10_000 });
    await mouth.click();
    await expect(d.getByTestId("doctor-quick-item")).toHaveCount(1);
    await d.getByRole("button", { name: "Fix", exact: true }).click();
    const ask = page.getByRole("dialog", { name: "The game may need a clean copy of its data" });
    await ask.getByRole("button", { name: "Fix it" }).click();
    await expect(ask).toBeHidden();
    expect(await mock<string[]>(page, "opened")).toEqual(["steam://validate/1203620"]);
    await mock(page, "finishDoctorSteam");
    // another loader patches the files again: back on the Deck's Home, the loop offers Open Kiln Doctor, never Fix
    await mock(page, "repatchDoctorData");
    await page.evaluate(() => { location.hash = "#/deck"; });
    await expect(mouth).not.toHaveAttribute("aria-disabled", "true", { timeout: 10_000 });
    await mouth.click();
    await expect(d.getByTestId("doctor-quick-item")).toHaveCount(1);
    await expect(d).toContainText("Steam already checked the game's files");
    await expect(d.getByRole("button", { name: "Open Kiln Doctor", exact: true })).toBeVisible();
    await expect(d.getByRole("button", { name: "Fix", exact: true })).toHaveCount(0);
    await expect(d.getByTestId("doctor-quick-note")).toContainText("Open Kiln Doctor shows what to do in the desktop view.");
    expect(await running(page)).toBe(false);
    expect(await mock<string[]>(page, "opened")).toEqual(["steam://validate/1203620"]);
  });

  test("no findings: Play starts at once", async ({ page }) => {
    await go(page, "/#/");
    await expect(page.locator(".k-door")).toBeEnabled({ timeout: 10_000 });
    await page.locator(".k-door").click();
    await expect.poll(() => running(page), { timeout: 10_000 }).toBe(true);
    await expect(quickDialog(page)).toHaveCount(0);
  });
});

test("Restore the game's data: only on the player's check, not on Logs > Engines any more", async ({ page }) => {
  await go(page, "/#/logs");
  await page.getByRole("tab", { name: "Engines" }).click();
  await expect(page.getByRole("button", { name: "Restore the game's data", exact: true })).toHaveCount(0);
  await go(page, "/#/doctor");
  const card = page.locator('[data-doctor-section="restore-data"]');
  await expect(card).toContainText("Kiln looks at this only when you ask.");
  await card.getByRole("button", { name: "Check the game's data" }).click();
  await expect(card.locator("[data-restore-nothing]")).toBeVisible();
  await mock(page, "planCommand", "eml_data_latest", { error: { code: "io", message: "Recovery history unavailable" } });
  await card.getByRole("button", { name: "Check the game's data again" }).click();
  await expect(card).toContainText("Recovery history unavailable");
  await expect(card.locator("[data-restore-nothing]")).toHaveCount(0);
});

test.describe("servers on this PC", () => {
  test("a running server is stopped first with its own confirm; SteamCMD's check runs with progress and checks again", async ({ page }) => {
    await go(page, "/?doctorServers=1#/doctor");
    const row = page.locator('[data-server="lab"]');
    await expect(row).toHaveAttribute("data-server-state", "differs");
    await expect(row).toContainText("2 files of this server aren't the ones Steam ships.");
    await expect(row).toContainText("steam_api64.dll is missing");
    await expect(row.getByRole("button", { name: "Fix the files of Lab server" })).toHaveCount(0);
    await row.getByRole("button", { name: "Stop Lab server first" }).click();
    const stop = page.getByRole("dialog", { name: "Stop Lab server?" });
    await expect(stop).toContainText("saves the world and stops");
    await stop.getByRole("button", { name: "Stop the server" }).click();
    await expect(row).not.toHaveAttribute("data-running", "", { timeout: 10_000 });
    await row.getByRole("button", { name: "Fix the files of Lab server" }).click();
    const ask = page.getByRole("dialog", { name: "Check the files of Lab server?" });
    await expect(ask).toContainText("It's the same check the server's Update runs.");
    await expect(ask).toContainText("Kiln isn't installed again here.");
    // the confirm names the server's folder and what Kiln copies first
    await expect(ask.locator("[data-server-dir]")).toHaveText("Folder: /home/player/srv/enshrouded/lab");
    await expect(ask.locator("[data-server-backup]")).toContainText("Kiln copies its own files next to the server program");
    await expect(ask.getByRole("list", { name: "Kiln's files copied first" })).toHaveText("dinput8.dll");
    await ask.getByRole("button", { name: "Fix it" }).click();
    await expect(row.locator("[data-server-progress]")).toBeVisible();
    await expect(row.locator('[data-server-result="done"]')).toContainText("SteamCMD checked the files of Lab server. They match Steam's now.", { timeout: 10_000 });
    await expect(row).toHaveAttribute("data-server-state", "ok");
  });

  test("servers whose files are as Steam lists them show quietly", async ({ page }) => {
    await go(page, "/#/doctor");
    const row = page.locator('[data-server="lab"]');
    await expect(row).toHaveAttribute("data-server-state", "ok");
    await expect(row.getByRole("button")).toHaveCount(0);
  });
});

test.describe("Windows settings", () => {
  test("a fix asks Windows' administrator prompt, records what it changed, and Undo puts it back", async ({ page }) => {
    await go(page, "/?doctorAdmin=1#/doctor");
    const card = page.locator('[data-doctor-section="windows"]');
    const dbg = card.locator('[data-admin-finding="ifeo-debugger"]');
    await expect(dbg).toContainText("C:\\Tools\\trainer.exe");
    await dbg.getByRole("button", { name: /^Fix: / }).click();
    const ask = page.getByRole("dialog", { name: "Windows starts another program instead of the game" });
    await expect(ask).toContainText("Removes Debugger (C:\\Tools\\trainer.exe) from HKLM\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\Image File Execution Options\\enshrouded.exe.");
    await expect(ask).toContainText("Windows asks for an administrator's yes.");
    await ask.getByRole("button", { name: "Fix it" }).click();
    await expect(page.locator(".k-toast", { hasText: "Fixed. Undo puts it back." })).toBeVisible();
    await expect(dbg).toHaveCount(0);
    const rec = card.locator("[data-admin-undo]").first();
    await expect(rec).toContainText("Removed a debugger setting for the game");
    await rec.getByRole("button", { name: /^Undo the Windows change from / }).click();
    const undo = page.getByRole("dialog", { name: "Undo this repair?" });
    await expect(undo).toContainText("Puts back Debugger in HKLM\\SOFTWARE");
    await undo.getByRole("button", { name: "Undo", exact: true }).click();
    await expect(page.locator(".k-toast", { hasText: "Put back as it was." })).toBeVisible();
    await expect(card.locator('[data-admin-finding="ifeo-debugger"]')).toBeVisible();
    await expect(card.locator("[data-admin-undo]")).toHaveCount(0);
  });

  test("No at Windows' prompt changes nothing and says so", async ({ page }) => {
    await go(page, "/?doctorAdmin=1#/doctor");
    await mock(page, "doctorUac", "decline");
    const card = page.locator('[data-doctor-section="windows"]');
    const layer = card.locator('[data-admin-finding="appcompat-layer"]');
    await expect(layer).toContainText("RUNASADMIN, WIN8RTM");
    await layer.getByRole("button", { name: /^Fix: / }).click();
    const ask = page.getByRole("dialog", { name: "The game runs in a compatibility mode for all users" });
    await expect(ask).toContainText("to ~ HIGHDPIAWARE");
    await ask.getByRole("button", { name: "Fix it" }).click();
    await expect(page.locator(".k-toast", { hasText: "Nothing was changed: Windows' administrator prompt was answered No." })).toBeVisible();
    await expect(page.locator(".k-toast.k-toast-err")).toHaveCount(0);
    await expect(layer).toBeVisible();
    await expect(card.locator("[data-admin-undo]")).toHaveCount(0);
  });

  test("a fix that lowers a protection says what is lowered, needs the tick, and Keep is remembered", async ({ page }) => {
    await go(page, "/?doctorAdmin=1#/doctor");
    const card = page.locator('[data-doctor-section="windows"]');
    const kd = card.locator('[data-admin-finding="knowndlls-dinput8"]');
    await expect(kd).toContainText("Lowers a protection");
    await kd.getByRole("button", { name: /^Fix: / }).click();
    const ask = page.getByRole("dialog", { name: "Lower a Windows protection?" });
    await expect(ask).toContainText("KnownDLLs is a Windows protection");
    await expect(ask).toContainText("for every program on this PC");
    const lower = ask.getByRole("button", { name: "Lower it and fix" });
    await expect(lower).toBeDisabled();
    await ask.getByRole("checkbox").check();
    await expect(lower).toBeEnabled();
    await ask.getByRole("button", { name: "Keep the protection" }).click();
    await expect(ask).toHaveCount(0);
    await expect(kd).toHaveAttribute("data-kept", "");
    await expect(kd).toContainText("You chose to keep this Windows protection");
    await kd.getByRole("button", { name: "Show the fix again" }).click();
    await expect(kd).not.toHaveAttribute("data-kept", "");

    // the exploit protection one, lowered with the tick
    const ps = card.locator('[data-admin-finding="mitigation-prefer-system32"]');
    await ps.getByRole("button", { name: /^Fix: / }).click();
    const ask2 = page.getByRole("dialog", { name: "Lower a Windows protection?" });
    await expect(ask2).toContainText("for enshrouded.exe only");
    await ask2.getByRole("checkbox").check();
    await ask2.getByRole("button", { name: "Lower it and fix" }).click();
    await expect(page.locator(".k-toast", { hasText: "Fixed. Undo puts it back." })).toBeVisible();
    await expect(ps).toHaveCount(0);
    await expect(card.locator("[data-admin-undo]").first()).toContainText("Switched off \"Prefer System32 images\" for the game");
  });

  test("not Windows: the section is not shown", async ({ page }) => {
    await go(page, "/#/doctor");
    await expect(page.getByTestId("doctor-findings")).toBeVisible();
    await expect(page.locator('[data-doctor-section="windows"]')).toHaveCount(0);
  });
});
