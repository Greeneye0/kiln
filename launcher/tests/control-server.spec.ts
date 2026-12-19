// Control-port servers (0.2.0-dev.33.2): "Link a remote Kiln server" on the Servers page connects first and shows the
// server's key as its pin (nothing signed in yet), then signs in to that key and links. The server's page goes through
// the port: its state, Stop with a picked countdown (it stays held), Start; mods with their origin (the host's own are
// not changeable, and say why), switched off, removed and put back; settings with the host's locks; logins and tokens
// for the owner, a role picked; a viewer only looks. A password that is not kept is asked for; a changed key is shown
// with the kept one, and nothing is signed in to it before the player trusts it; with no kept password, the one typed
// for the prompt signs in to the trusted key. Failures are said in plain words. Browser mock (src/api/mock.ts control_*).
//   bun x playwright test tests/control-server.spec.ts
import { expect, test, type Page } from "@playwright/test";

async function open(page: Page, route: string) {
  await page.goto(`/#${route}`);
  await page.locator(".k-splash").waitFor({ state: "detached" });
  if (await page.evaluate((r) => location.hash !== `#${r}`, route)) await page.evaluate((r) => { location.hash = `#${r}`; }, route);
}

const mock = <T,>(page: Page, f: string, ...args: unknown[]) =>
  page.evaluate(([f, args]) => { const m = (window as unknown as { __kilnMock: { control: Record<string, (...a: unknown[]) => unknown> } }).__kilnMock.control; return m[f as string](...(args as unknown[])) as T; }, [f, args] as const);

type Call = { id: string; op: string; args: Record<string, unknown> };

/** Connects (the pin shows), signs in as `user` and links; ends on the server's page with its state read. */
async function link(page: Page, user = "owner", password = "s3cret-pass-word") {
  await open(page, "/servers");
  await page.getByTestId("control-open").click();
  const d = page.getByRole("dialog", { name: "Link a remote Kiln server" });
  // a pasted host:port splits itself
  await d.getByTestId("control-host").fill("srv1.example.com:15637");
  await expect(d.getByTestId("control-host")).toHaveValue("srv1.example.com");
  await expect(d.getByTestId("control-port")).toHaveValue("15637");
  await d.getByTestId("control-user").fill(user);
  await d.getByTestId("control-password").fill(password);
  // no sign-in before the key was shown
  await expect(d.getByTestId("control-link")).toHaveCount(0);
  await d.getByTestId("control-connect").click();
  await expect(d.getByTestId("control-pin")).toContainText("sha256//");
  await expect(d.getByTestId("control-probe-state")).toContainText("srv1.example.com:15637 answered: Running.");
  await d.getByTestId("control-link").click();
  await expect(page.getByTestId("control-server")).toBeVisible();
  // its first state read has answered: a knob a test sets next (forgetSecret, changeKey) must not reach that read
  await expect(page.getByTestId("control-status")).toBeVisible();
  return d;
}

test("connect shows the key first, sign in links it, and the page shows the server through the port", async ({ page }) => {
  await link(page);
  await expect(page.getByRole("heading", { name: /Island B/ })).toBeVisible();
  await expect(page.getByTestId("control-address")).toHaveText("owner@srv1.example.com:15637");
  const status = page.getByTestId("control-status");
  await expect(status).toContainText("Running");
  await expect(status).toContainText("Kiln's Docker image");
  await expect(status).toContainText("owner (Owner)");
  // what the launcher keeps: the pin, salt and KDF, never the password
  const spec = await mock<Record<string, unknown>>(page, "spec", "island-b");
  expect(JSON.stringify(spec)).not.toContain("s3cret");
  expect(spec.pin).toMatch(/^sha256\/\//);
  expect(spec.kdf).toEqual({ alg: "argon2id", m: 65536, t: 3, p: 1 });
  await expect(page.getByTestId("control-kept-pin")).toHaveText(String(spec.pin));
  // the list says how it runs and offers no start or stop
  await page.getByText("‹ All servers").click();
  const row = page.getByRole("row").filter({ hasText: "Island B" });
  await expect(row).toContainText("Control port");
  await expect(row.getByRole("button", { name: /^Start/ })).toHaveCount(0);
});

test("a wrong password is said in the dialog and links nothing; an unreachable address says why", async ({ page }) => {
  await open(page, "/servers");
  await page.getByTestId("control-open").click();
  const d = page.getByRole("dialog", { name: "Link a remote Kiln server" });
  await d.getByTestId("control-host").fill("unreachable.example");
  await d.getByTestId("control-password").fill("x");
  await d.getByTestId("control-connect").click();
  await expect(d.getByTestId("control-problem-words")).toContainText("The server does not answer");
  await expect(d.getByTestId("control-problem")).toContainText("timed out");
  await expect(d.getByTestId("control-pin-card")).toHaveCount(0);
  await d.getByTestId("control-host").fill("srv1.example.com");
  await d.getByTestId("control-password").fill("wrong");
  await d.getByTestId("control-connect").click();
  await d.getByTestId("control-link").click();
  await expect(d.getByTestId("control-problem")).toContainText("wrong user or password");
  await expect(page.getByTestId("control-server")).toHaveCount(0);
});

test("Stop takes a picked countdown and holds the server; Start clears the hold", async ({ page }) => {
  await link(page);
  await page.getByTestId("control-stop").click();
  const c = page.getByTestId("control-countdown");
  // players are online: a minute by default, picked, not typed
  await expect(c.getByRole("radio", { name: "1 min" })).toHaveAttribute("aria-checked", "true");
  await c.getByRole("radio", { name: "30 s" }).click();
  await c.getByTestId("control-countdown-message").fill("Back soon");
  await page.getByTestId("control-countdown-go").click();
  await expect(page.getByTestId("control-status")).toContainText("Stopped and held");
  await expect(page.getByTestId("control-held")).toContainText("Stopped by owner (control port)");
  const calls = await mock<Call[]>(page, "calls");
  expect(calls.find((x) => x.op === "host.stop")?.args).toEqual({ seconds: 30, message: "Back soon" });
  // the admin pages wait for the game
  await expect(page.getByTestId("control-admin")).toHaveCount(0);
  await page.getByTestId("control-start").click();
  await expect(page.getByTestId("control-status")).toContainText("Running");
  expect((await mock<{ held: boolean }>(page, "host", "island-b")).held).toBe(false);
  await expect(page.getByTestId("control-admin")).toBeVisible();
});

test("backups: the port's {backups} answer lists, newest first", async ({ page }) => {
  await link(page);
  const card = page.getByTestId("control-backups");
  await expect(card.getByTestId("control-backup-enshrouded-kiln-20261213T093000Z-update.tar.zst")).toBeVisible();
  await expect(card.getByTestId("control-backup-enshrouded-kiln-20261212T030000Z-auto.tar.zst")).toBeVisible();
  await expect(card.locator("[data-testid^='control-backup-enshrouded-kiln-']").first()).toHaveAttribute("data-testid", "control-backup-enshrouded-kiln-20261213T093000Z-update.tar.zst");
});

test("mods: the host's own are locked and say why; one switched off, removed and put back", async ({ page }) => {
  await link(page);
  const mods = page.getByTestId("control-mods");
  await expect(mods.getByTestId("control-mod-pack-lights")).toContainText("Modpack");
  await expect(mods.getByTestId("control-mod-pack-lights").getByTestId("control-mod-why")).toContainText("Part of the host's modpack");
  await expect(mods.getByTestId("control-mod-pack-lights").getByRole("switch")).toHaveCount(0);
  await expect(mods.getByTestId("control-mod-better-chests")).toContainText("Host's mods folder");
  // the switch follows the server: it turns off once the port said so
  await mods.getByTestId("control-mod-better-chests").getByRole("switch").click({ force: true });
  await expect(page.getByText("Switched Better Chests off")).toBeVisible();
  await expect(mods.getByTestId("control-mod-better-chests")).toContainText("Off");
  await mods.getByTestId("control-mod-remove-better-chests").click();
  await page.getByRole("dialog", { name: /Remove Better Chests/ }).getByRole("button", { name: "Remove" }).click();
  await expect(mods.getByTestId("control-mod-better-chests")).toHaveCount(0);
  // the port's {removed} answer: the server's own mod backups by their mods, the host folder's by its source, with the
  // folder's compact stamp read as a time
  await mods.getByTestId("control-mods-putback").click();
  const removed = page.getByTestId("control-removed");
  await expect(removed.getByRole("listitem").filter({ hasText: "Night Owl" })).toContainText("removed");
  await expect(removed.getByRole("listitem").filter({ hasText: "kiln/old-maps" })).toBeVisible();
  await expect(removed).not.toContainText("20261210T190200Z");
  await removed.getByRole("listitem").filter({ hasText: "kiln/better-chests" }).getByRole("button").click();
  await expect(mods.getByTestId("control-mod-better-chests")).toBeVisible();
  const ops = (await mock<Call[]>(page, "calls")).map((x) => x.op);
  expect(ops).toEqual(expect.arrayContaining(["host.mods_set_enabled", "host.mods_remove", "host.mods_put_back"]));
  // refresh reads the list again (a Docker image syncs what the host changed in its mods folder by hand first)
  const reads = async () => (await mock<Call[]>(page, "calls")).filter((x) => x.op === "host.mods").length;
  const before = await reads();
  await mods.getByTestId("control-mods-refresh").click();
  await expect.poll(reads).toBeGreaterThan(before);
});

test("settings: the host's locked keys cannot be changed; a change is one path each", async ({ page }) => {
  await link(page);
  const s = page.getByTestId("control-settings");
  await expect(s.getByTestId("control-locked-name")).toContainText("Set by the host");
  await expect(s.getByTestId("control-setting-name")).toBeDisabled();
  await expect(s.getByTestId("control-settings-save")).toBeDisabled();
  await s.getByRole("radio", { name: "Hard" }).click();
  await s.getByRole("switch", { name: "Text chat" }).uncheck({ force: true });
  await s.getByTestId("control-settings-save").click();
  await expect(page.getByText("Saved the settings")).toBeVisible();
  const sets = (await mock<Call[]>(page, "calls")).filter((x) => x.op === "host.settings_set").map((x) => x.args);
  expect(sets).toEqual([{ path: "gameSettingsPreset", value: "Hard" }, { path: "enableTextChat", value: false }]);
});

test("a keyring that refuses: trusting a changed key with a typed password and one's own new password say it is kept in memory", async ({ page }) => {
  await link(page);
  await mock(page, "forgetSecret", "island-b");
  await mock(page, "changeKey", true);
  await mock(page, "keyringRefuses", true);
  await page.getByTestId("control-refresh").click();
  await page.getByTestId("control-secret-ask").click();
  await page.getByTestId("control-secret").fill("s3cret-pass-word");
  await page.getByTestId("control-secret-save").click();
  await page.getByTestId("control-trust").click();
  await expect(page.getByTestId("control-status")).toContainText("Running");
  // a notice goes after 2.6 s: each one shows, then goes
  const note = page.getByText("The password is kept until the launcher closes");
  await expect(note).toBeVisible();
  await expect(note).toHaveCount(0);
  await page.getByTestId("control-my-password").click();
  const d = page.getByRole("dialog", { name: "Change my password" });
  await d.getByTestId("control-generate").click();
  await d.getByTestId("control-password-save").click();
  await expect(d).toHaveCount(0);
  await expect(note).toBeVisible();
  // another login's password says nothing about the keyring
  await expect(note).toHaveCount(0);
  await page.getByTestId("control-access").getByTestId("control-user-add").click();
  const a = page.getByRole("dialog", { name: "Add a login" });
  await a.getByTestId("control-add-name").fill("helper");
  await a.getByTestId("control-generate").click();
  await a.getByTestId("control-add-save").click();
  await expect(a).toHaveCount(0);
  await page.getByTestId("control-user-helper").getByRole("button", { name: "New password" }).click();
  const h = page.getByRole("dialog", { name: "New password for helper" });
  await h.getByTestId("control-generate").click();
  await h.getByTestId("control-password-save").click();
  await expect(h).toHaveCount(0);
  await expect(page.getByText("Set a new password for helper")).toBeVisible();
  await expect(note).toHaveCount(0);
});

test("the owner adds a login with a picked role and a made password, and a token shown once", async ({ page }) => {
  await link(page);
  const a = page.getByTestId("control-access");
  await expect(a.getByTestId("control-user-owner")).toContainText("(you)");
  await a.getByTestId("control-user-add").click();
  const d = page.getByRole("dialog", { name: "Add a login" });
  await d.getByTestId("control-add-name").fill("helper");
  // an operator can add mods, and mods run as code: the role's words say so (owner 12-14)
  await d.getByRole("radio", { name: "Operator" }).click();
  await expect(d.getByTestId("control-role-what")).toContainText("Mods run as code on the server");
  await d.getByRole("radio", { name: "Viewer" }).click();
  await expect(d.getByTestId("control-role-what")).toContainText("Changes nothing");
  await d.getByTestId("control-generate").click();
  await expect(d.getByTestId("control-new-password")).toHaveValue(/^[2-9a-z]{4}(-[2-9a-z]{4}){5}$/);
  await d.getByTestId("control-add-save").click();
  await expect(a.getByTestId("control-user-helper")).toContainText("Viewer");
  const add = (await mock<Call[]>(page, "calls")).find((x) => x.op === "host.user_add");
  // the password never goes to the server
  expect(add?.args).toEqual({ name: "helper", role: "viewer" });
  await a.getByTestId("control-token-add").click();
  const t = page.getByRole("dialog", { name: "Add a token" });
  await t.getByTestId("control-add-name").fill("grafana");
  await t.getByTestId("control-add-save").click();
  await expect(t.getByTestId("control-token-value")).toHaveText(/^kct_[0-9a-f]+_[0-9a-f]+$/);
  await expect(t.getByText("The server shows it only once")).toBeVisible();
  await t.getByRole("button", { name: "Close", exact: true }).click();
  // a token's name is its own: the port answers 409 for one in use, said as such
  await a.getByTestId("control-token-add").click();
  const again = page.getByRole("dialog", { name: "Add a token" });
  await again.getByTestId("control-add-name").fill("uptime-check");
  await again.getByTestId("control-add-save").click();
  await expect(page.getByText("A token with this name exists already")).toBeVisible();
  await expect(again.getByTestId("control-token-value")).toHaveCount(0);
  await again.getByRole("button", { name: "Cancel", exact: true }).click();
  // the audit: a login line counts the failed sign-ins the port left out before it
  await a.getByTestId("control-audit-toggle").click();
  await expect(a.getByTestId("control-audit")).toContainText("and 12 failed sign-ins before it, not listed");
});

test("a viewer sees the state and logs, and nothing to change", async ({ page }) => {
  await link(page, "viewer1");
  await expect(page.getByTestId("control-status")).toContainText("viewer1 (Viewer)");
  await expect(page.getByTestId("control-viewer-note")).toBeVisible();
  for (const id of ["control-stop", "control-restart", "control-start", "control-update", "control-access", "control-mods-library", "control-backup-create"]) await expect(page.getByTestId(id)).toHaveCount(0);
  await expect(page.getByTestId("control-mod-better-chests").getByRole("switch")).toHaveCount(0);
  await expect(page.getByTestId("control-mods-refresh")).toBeVisible();
  const logs = page.getByTestId("control-logs");
  await expect(logs.getByRole("radio", { name: "Manager" })).toHaveCount(0);
  await logs.getByRole("radio", { name: "Kiln" }).click();
  await expect(logs.getByTestId("control-log-text")).toContainText("boot complete");
  // the port needs the log's name: the page always sends it (Read too, with the game's log picked first)
  await logs.getByRole("radio", { name: "Game" }).click();
  await expect(logs.getByTestId("control-log-text")).toContainText("world 'Island B' loaded");
  const reads = (await mock<Call[]>(page, "calls")).filter((x) => x.op === "host.logs");
  expect(reads.map((x) => x.args.file)).toEqual(["kiln", "game"]);
});

test("a password that is not kept is asked; a changed key is shown with the kept one before anything signs in to it", async ({ page }) => {
  await link(page);
  await mock(page, "forgetSecret", "island-b");
  await page.getByTestId("control-refresh").click();
  await expect(page.getByTestId("control-status")).toHaveCount(0);
  await page.getByTestId("control-secret-ask").click();
  await page.getByTestId("control-secret").fill("s3cret-pass-word");
  await page.getByTestId("control-secret-save").click();
  await expect(page.getByTestId("control-status")).toContainText("Running");
  const kept = String((await mock<Record<string, unknown>>(page, "spec", "island-b")).pin);
  await mock(page, "changeKey", true);
  await page.getByTestId("control-refresh").click();
  const card = page.getByTestId("control-pin-card");
  await expect(card).toContainText("This is not the key the launcher signed in to before");
  await expect(card.getByTestId("control-pin-was")).toHaveText(kept);
  await expect(page.getByTestId("control-status")).toHaveCount(0);
  await page.getByTestId("control-trust").click();
  await expect(page.getByTestId("control-status")).toContainText("Running");
  expect((await mock<Record<string, unknown>>(page, "spec", "island-b")).pin).not.toBe(kept);
});

test("a changed key with no kept password: the typed one signs in to the trusted key, and is kept only then", async ({ page }) => {
  await link(page);
  const kept = String((await mock<Record<string, unknown>>(page, "spec", "island-b")).pin);
  await mock(page, "forgetSecret", "island-b");
  await mock(page, "changeKey", true);
  await page.getByTestId("control-refresh").click();
  await page.getByTestId("control-secret-ask").click();
  await page.getByTestId("control-secret").fill("s3cret-pass-word");
  await page.getByTestId("control-secret-save").click();
  // the password did not sign in to the new key: the key is shown first, with the kept one
  const card = page.getByTestId("control-pin-card");
  await expect(card.getByTestId("control-pin-was")).toHaveText(kept);
  await expect(page.getByTestId("control-status")).toHaveCount(0);
  expect((await mock<Record<string, unknown>>(page, "spec", "island-b")).pin).toBe(kept);
  await page.getByTestId("control-trust").click();
  await expect(page.getByTestId("control-status")).toContainText("Running");
  expect((await mock<Record<string, unknown>>(page, "spec", "island-b")).pin).not.toBe(kept);
  // kept now: a refresh signs in without asking again
  await page.getByTestId("control-refresh").click();
  await expect(page.getByTestId("control-status")).toContainText("Running");
  await expect(page.getByTestId("control-secret-ask")).toHaveCount(0);
});

test("the audit goes by time, counts a caller's refusals left out, and shows cut args on one line", async ({ page }) => {
  await link(page);
  const a = page.getByTestId("control-access");
  await a.getByTestId("control-audit-toggle").click();
  const list = a.getByTestId("control-audit");
  const lines = list.locator("li");
  await expect(lines).toHaveCount(4);
  // the port writes a held-back line later, with its own older time: the list is newest first by time
  await expect(lines.nth(0)).toContainText("login");
  await expect(lines.nth(0)).toContainText("and 12 failed sign-ins before it, not listed");
  await expect(lines.nth(0).getByTestId("control-audit-args")).toHaveCount(0);
  await expect(lines.nth(1)).toContainText("host.backup_delete");
  await expect(lines.nth(1)).toContainText("and 7 more refused calls or sign-ins by them, not listed");
  await expect(lines.nth(2)).toContainText("host.config_put");
  await expect(lines.nth(2).getByTestId("control-audit-args")).toHaveText('{"bytes":912345}');
  await expect(lines.nth(3)).toContainText("host.update");
  await expect(lines.nth(3).getByTestId("control-audit-args")).toHaveText('{"dryRun":false}');
  // args the port cut come as they are: one line in the card, the whole of them on hover
  const cut = lines.nth(1).getByTestId("control-audit-args");
  await expect(cut).toContainText('{"name":"xxxx');
  const title = (await cut.getAttribute("title")) ?? "";
  expect(title).toContain('"… 8 more"');
  expect(title).toContain('"…":3');
  const [box, card] = [await cut.boundingBox(), await list.boundingBox()];
  expect(box!.x + box!.width).toBeLessThanOrEqual(card!.x + card!.width + 1);
  expect(box!.height).toBeLessThan(24);
});

test("a full server: the page says it is trying again (no error) and reads it once there is room; an action says it in plain words", async ({ page }) => {
  await link(page);
  // the status read asks again by itself (2 s, 5 s, ...): plain words, the last status stays, no error banner
  await mock(page, "full", true);
  await page.getByTestId("control-refresh").click();
  await expect(page.getByTestId("control-full-retrying")).toContainText("The server is full right now");
  await expect(page.getByTestId("control-full-retrying")).toContainText("Trying again");
  await expect(page.getByTestId("control-status")).toContainText("Running");
  await expect(page.getByTestId("control-failed")).toHaveCount(0);
  const asked = (await mock<Call[]>(page, "calls")).length;
  await mock(page, "full", false);
  await expect(page.getByTestId("control-full-retrying")).toHaveCount(0, { timeout: 15_000 });
  // the read that went through (a refused one is not counted by the mock)
  expect((await mock<Call[]>(page, "calls")).slice(asked).map((x) => x.op)).toContain("host.status");
  await expect(page.getByTestId("control-failed")).toHaveCount(0);
  // a click the backend already tried again (1 s, 3 s) for: its toast says it in plain words
  await mock(page, "full", true);
  await page.getByTestId("control-logs-read").click();
  await expect(page.locator(".k-toasts").getByText("The server is full right now").first()).toBeVisible();
  await expect(page.getByTestId("control-failed")).toHaveCount(0);
  await mock(page, "full", false);
});

test("an upload stopped because its login was signed out on the way is said in plain words", async ({ page }) => {
  await link(page);
  await mock(page, "cut", true);
  await page.getByTestId("control-mods-library").click();
  await page.getByTestId("control-library").getByRole("checkbox").first().click();
  await page.getByTestId("control-library-add").click();
  await expect(page.getByText("The server signed this login out while the file was going up")).toBeVisible();
});
