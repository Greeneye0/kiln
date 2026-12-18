// (0.2.0-dev.33.17, MrIngramm) Kiln Doctor compatibility-layer cards in mock mode:
// - HKCU (per-user): lists exact HKCU AppCompatFlags\Layers changes in confirm, repairs on Yes (keeping display flags
//   like HIGHDPIAWARE), and Undo puts the original values back.
// - HKLM (all users): explains administrator rights are needed, shows manual steps, points to Windows settings without
//   running UAC silently, and the elevated Windows settings fix (with UAC decline + accept + Undo) clears both cards.
import { expect, test, type Page } from "@playwright/test";

type Mock = Record<string, (...x: unknown[]) => unknown>;
const mock = <T,>(page: Page, fn: string, ...args: unknown[]) =>
  page.evaluate(([f, a]) => (window as unknown as { __kilnMock: Mock }).__kilnMock[f as string](...(a as unknown[])), [fn, args] as const) as Promise<T>;

async function go(page: Page, url: string) {
  await page.goto(url);
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await expect(page.getByRole("heading", { name: "Doctor", exact: true })).toBeVisible();
}

test("HKCU compatibility layers: Cancel leaves them alone, Fix clears them, and Undo puts them back", async ({ page }) => {
  await go(page, "/?doctorCompat=1&doctorAdmin=1#/doctor");
  const list = page.getByTestId("doctor-findings");
  const card = list.locator('[data-finding="compat-layers"]');
  await expect(card).toContainText("Windows is set to run shroudforge.exe, kiln-launcher.exe as an administrator");
  await expect(card).toContainText("can't start a program set this way (Windows error 740)");

  // Cancel changes nothing
  await card.getByRole("button", { name: /^Fix: / }).click();
  const ask = page.getByRole("dialog");
  const changes = ask.getByRole("list", { name: "What changes" });
  await expect(changes).toContainText("Changes C:\\Games\\Enshrouded\\shroudforge\\shroudforge.exe in HKCU\\Software\\Microsoft\\Windows NT\\CurrentVersion\\AppCompatFlags\\Layers from ~ HIGHDPIAWARE RUNASADMIN to ~ HIGHDPIAWARE.");
  await expect(changes).toContainText("Removes C:\\Users\\player\\AppData\\Local\\Kiln Launcher\\kiln-launcher.exe (~ RUNASADMIN) from HKCU\\Software\\Microsoft\\Windows NT\\CurrentVersion\\AppCompatFlags\\Layers.");
  await expect(ask).toContainText("You can undo it");
  await expect(ask.getByRole("button", { name: "Cancel" })).toBeFocused();
  await ask.getByRole("button", { name: "Cancel" }).click();
  await expect(ask).toBeHidden();
  await expect(card).toBeVisible();
  await expect(page.locator("[data-record]")).toHaveCount(0);

  // Confirm runs the HKCU repair and logs an undoable record
  await card.getByRole("button", { name: /^Fix: / }).click();
  await page.getByRole("dialog").getByRole("button", { name: "Fix it" }).click();
  await expect(page.getByRole("dialog")).toHaveCount(0);
  await expect(card).toHaveCount(0);

  const rec = page.locator("[data-record]").first();
  await expect(rec).toContainText("Cleared Windows compatibility settings");
  await expect(rec).toContainText("Done");

  // Undo shows both HKCU values to put back and restores the finding
  await rec.getByRole("button", { name: /^Undo the repair from / }).click();
  const undo = page.getByRole("dialog", { name: "Undo this repair?" });
  await expect(undo).toContainText("Puts back C:\\Games\\Enshrouded\\shroudforge\\shroudforge.exe in HKCU\\Software\\Microsoft\\Windows NT\\CurrentVersion\\AppCompatFlags\\Layers: ~ HIGHDPIAWARE RUNASADMIN.");
  await expect(undo).toContainText("Puts back C:\\Users\\player\\AppData\\Local\\Kiln Launcher\\kiln-launcher.exe in HKCU\\Software\\Microsoft\\Windows NT\\CurrentVersion\\AppCompatFlags\\Layers: ~ RUNASADMIN.");
  await undo.getByRole("button", { name: "Undo", exact: true }).click();
  await expect(undo).toBeHidden();
  await expect(list.locator('[data-finding="compat-layers"]')).toBeVisible();
  await expect(page.locator("[data-record]").first()).toContainText("Undone");
  await expect(page.locator("[data-record]").first().getByRole("button")).toHaveCount(0);
});

test("HKLM all-users compatibility layers: explains admin needed, shows manual steps, and elevated fix clears both cards with Undo", async ({ page }) => {
  await go(page, "/?doctorCompat=1&doctorAdmin=1#/doctor");
  const list = page.getByTestId("doctor-findings");
  const allUsers = list.locator('[data-finding="compat-layers-all-users"]');
  await expect(allUsers).toContainText("Windows compatibility settings are on for enshrouded.exe, shroudforge.exe (all users)");
  await expect(allUsers).toContainText("only an administrator can change them");
  await expect(allUsers).toContainText("All users have RUNASADMIN, WIN8RTM set for enshrouded.exe, shroudforge.exe.");
  await expect(allUsers.locator(".k-doctor-steps li")).toHaveCount(2);
  await expect(allUsers.locator(".k-doctor-steps li").first()).toHaveText("Click Fix under Windows settings below. Windows asks for an administrator's yes once, and Undo puts it back.");
  await expect(allUsers.locator(".k-doctor-steps li").nth(1)).toContainText("Or change it by hand (enshrouded.exe, shroudforge.exe): right-click the program");
  await expect(allUsers).toContainText("Change settings for all users");

  // Review in Windows settings focuses the elevated Fix button without running UAC silently
  await allUsers.getByRole("button", { name: "Review in Windows settings" }).click();
  await expect(page.getByRole("dialog")).toHaveCount(0);

  const winCard = page.locator('[data-doctor-section="windows"]');
  const layer = winCard.locator('[data-admin-finding="appcompat-layer"]');
  await expect(layer).toContainText("Windows compatibility settings for enshrouded.exe, shroudforge.exe (all users)");
  await expect(layer.getByRole("button", { name: /^Fix: / })).toBeFocused();

  // Declining UAC changes nothing and keeps both cards
  await mock(page, "doctorUac", "decline");
  await layer.getByRole("button", { name: /^Fix: / }).click();
  const ask = page.getByRole("dialog", { name: "Windows compatibility settings for enshrouded.exe, shroudforge.exe (all users)" });
  await expect(ask).toContainText("Changes C:\\Games\\Enshrouded\\enshrouded.exe in HKLM\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\AppCompatFlags\\Layers from ~ RUNASADMIN WIN8RTM HIGHDPIAWARE to ~ HIGHDPIAWARE.");
  await expect(ask).toContainText("Removes C:\\Games\\Enshrouded\\shroudforge\\shroudforge.exe (~ RUNASADMIN) from HKLM\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\AppCompatFlags\\Layers.");
  await expect(ask).toContainText("Windows asks for an administrator's yes.");
  await ask.getByRole("button", { name: "Fix it" }).click();
  await expect(page.locator(".k-toast", { hasText: "Nothing was changed: Windows' administrator prompt was answered No." })).toBeVisible();
  await expect(allUsers).toBeVisible();
  await expect(layer).toBeVisible();

  // Accepting UAC clears both Windows settings and the top all-users card, and Undo restores both
  await mock(page, "doctorUac", "accept");
  await layer.getByRole("button", { name: /^Fix: / }).click();
  await page.getByRole("dialog").getByRole("button", { name: "Fix it" }).click();
  await expect(page.locator(".k-toast", { hasText: "Fixed. Undo puts it back." })).toBeVisible();
  await expect(layer).toHaveCount(0);
  await expect(allUsers).toHaveCount(0);

  const undoRow = winCard.locator("[data-admin-undo]").first();
  await undoRow.getByRole("button", { name: /^Undo the Windows change from / }).click();
  await page.getByRole("dialog", { name: "Undo this repair?" }).getByRole("button", { name: "Undo", exact: true }).click();
  await expect(page.locator(".k-toast", { hasText: "Put back as it was." })).toBeVisible();
  await expect(winCard.locator('[data-admin-finding="appcompat-layer"]')).toBeVisible();
  await expect(list.locator('[data-finding="compat-layers-all-users"]')).toBeVisible();
});
