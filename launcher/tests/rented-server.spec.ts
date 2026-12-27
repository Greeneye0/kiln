// Rented servers (AlphaNovaLight, 0.2.0-dev.31.33): "Link a rented server" on the Servers page tries the connection
// first, shows a certificate nobody vouches for with its fingerprint and links only after the player trusts it; plain
// FTP needs the player's yes. The server's page then reads its Kiln and mods, and every change is a plan the player
// reads before anything is written: add a dropped mod, switch one off, remove one (a backup puts it back), install Kiln
// with the "stopped in the host's panel" yes. A password that is not kept is asked for; a changed key is shown with the
// one trusted before. Browser mock (src/api/mock.ts rented_*).
//   bun x playwright test tests/rented-server.spec.ts
import { expect, test, type Page } from "@playwright/test";

async function open(page: Page, route: string) {
  await page.goto(`/#${route}`);
  await page.locator(".k-splash").waitFor({ state: "detached" });
  if (await page.evaluate((r) => location.hash !== `#${r}`, route)) await page.evaluate((r) => { location.hash = `#${r}`; }, route);
}

const mock = <T,>(page: Page, f: string, ...args: unknown[]) =>
  page.evaluate(([f, args]) => { const m = (window as unknown as { __kilnMock: { rented: Record<string, (...a: unknown[]) => unknown> } }).__kilnMock.rented; return m[f as string](...(args as unknown[])) as T; }, [f, args] as const);

async function link(page: Page, protocol = "ftps-explicit") {
  await open(page, "/servers");
  await page.getByTestId("rented-open").click();
  const d = page.getByRole("dialog", { name: "Link a rented server" });
  await d.getByTestId("rented-name").fill("GTX Ember");
  await d.getByTestId("rented-protocol").selectOption(protocol);
  await d.getByTestId("rented-host").fill("203.0.113.7");
  await d.getByTestId("rented-user").fill("u123");
  await d.getByTestId("rented-password").fill("hunter2");
  return d;
}

test("a rented server is linked after its certificate is trusted, and its page shows Kiln, the mods and the host's panel", async ({ page }) => {
  const d = await link(page);
  // the port followed the protocol
  await expect(d.getByTestId("rented-port")).toHaveValue("21");
  await d.getByTestId("rented-link").click();
  // a self-signed certificate: its fingerprint and why, before anything is linked
  await expect(d.getByTestId("rented-fingerprint")).toHaveText(/^SHA256:/);
  await expect(d.getByText("no certificate authority vouches for it", { exact: false })).toBeVisible();
  await d.getByTestId("rented-trust").click();
  await expect(d.getByTestId("rented-pinned")).toContainText("SHA256:");
  await d.getByTestId("rented-link").click();
  await expect(page.getByTestId("rented-server")).toBeVisible();
  await expect(page.getByTestId("rented-connection")).toContainText("ftps://u123@203.0.113.7:21/");
  // no secret in what the launcher keeps for it
  const spec = await mock<Record<string, unknown>>(page, "spec", "gtx-ember");
  expect(JSON.stringify(spec)).not.toContain("hunter2");
  expect((spec.pin as { fingerprint: string }).fingerprint).toMatch(/^SHA256:/);
  await expect(page.getByText("Your host runs this server")).toBeVisible();
  await expect(page.getByText("Not installed")).toBeVisible();
  await expect(page.locator("li[data-folder=by-hand]")).toContainText("put there by hand");
  // the list says how it runs, and offers no start or stop
  await page.getByText("‹ All servers").click();
  const row = page.getByRole("row").filter({ hasText: "GTX Ember" });
  await expect(row).toContainText("Rented: host's panel");
  await expect(row.getByRole("button", { name: /^Start/ })).toHaveCount(0);
});

test("an http host panel link opens from the server's button (many LAN panels are http)", async ({ page }) => {
  const d = await link(page, "sftp");
  await d.getByTestId("rented-panel-url").fill("http://192.168.1.20:8080/");
  await d.getByTestId("rented-link").click();
  await d.getByTestId("rented-trust").click();
  await d.getByTestId("rented-link").click();
  await expect(page.getByTestId("rented-server")).toBeVisible();
  await page.getByTestId("rented-panel").click();
  const opened = () => page.evaluate(() => (window as unknown as { __kilnMock: { opened: () => string[] } }).__kilnMock.opened());
  await expect.poll(opened).toContain("http://192.168.1.20:8080/");
});

test("plain FTP needs the player's yes", async ({ page }) => {
  const d = await link(page, "ftp");
  await expect(d.getByText("Plain FTP is not encrypted")).toBeVisible();
  await d.getByTestId("rented-link").click();
  await expect(page.getByTestId("rented-server")).toHaveCount(0);
  await d.getByRole("switch", { name: "I understand: use plain FTP for this server" }).click({ force: true });
  await d.getByTestId("rented-link").click();
  await expect(page.getByTestId("rented-server")).toBeVisible();
});

test("every change is a plan first: add a drop, switch off, remove and put back, Kiln with the stopped yes", async ({ page }) => {
  const d = await link(page, "sftp");
  await expect(d.getByTestId("rented-port")).toHaveValue("22");
  await d.getByTestId("rented-link").click();
  await expect(d.getByTestId("rented-fingerprint")).toBeVisible();
  await d.getByTestId("rented-trust").click();
  await d.getByTestId("rented-link").click();
  await expect(page.getByTestId("rented-server")).toBeVisible();

  // a drop: where each goes (including EMF in emf/mods/), a refused kind with the reason, then the plan, then the write
  await expect(page.locator("li[data-folder=by-hand]")).toBeVisible();
  const dt = await page.evaluateHandle((names) => { const x = new DataTransfer(); for (const n of names) x.items.add(new File(["x"], n)); return x; }, ["night-owl.zip", "emf-thing.zip", "set-thing.zip"]);
  await page.getByTestId("rented-dropzone").dispatchEvent("dragover", { dataTransfer: dt });
  await page.getByTestId("rented-dropzone").dispatchEvent("drop", { dataTransfer: dt });
  const drop = page.getByTestId("rented-drop");
  await expect(drop.locator("li").filter({ hasText: "night-owl" })).toContainText("kiln/mods/night-owl");
  await expect(drop.locator("li").filter({ hasText: "emf-thing" })).toContainText("emf/mods/emf-thing");
  await expect(drop.locator("li").filter({ hasText: "set-thing" })).toHaveCount(0);
  await expect(page.getByTestId("rented-drop-left-out")).toContainText("set-thing");
  await expect(page.getByTestId("rented-drop-left-out")).toContainText("outside kiln/, mods/ and emf/mods/");
  // the plan warns when a mod runs at start and the server's Kiln is too old to give it game data then
  await mock(page, "bootOld", { mods: ["Night Owl"], kiln: "0.2.0-dev.33.33", needs: "0.2.0-dev.33.34" });
  await page.getByTestId("rented-drop-next").click();
  // the server page keeps what was left out visible
  await expect(page.getByTestId("rented-left-out")).toContainText("set-thing");
  const plan = page.getByTestId("rented-plan");
  await expect(plan.getByRole("status")).toContainText("start together with the server: Night Owl. If they read the game's data then, this server's Kiln (0.2.0-dev.33.33)");
  await expect(plan.getByRole("status")).toContainText("0.2.0-dev.33.34");
  await mock(page, "bootOld", null);
  await expect(plan.locator("li[data-op=add]").filter({ hasText: "night-owl" })).toContainText("kiln/mods/night-owl");
  await expect(plan.locator("li[data-op=add]").filter({ hasText: "emf-thing" })).toContainText("emf/mods/emf-thing");
  await expect(plan.getByText("A backup of everything this replaces or removes", { exact: false })).toBeVisible();
  expect(await mock<unknown[]>(page, "written")).toHaveLength(0);
  // emf/mods/ requires confirming the server is stopped in the host's panel
  await expect(page.getByTestId("rented-write")).toBeDisabled();
  await plan.getByText("The server is stopped in my host's panel", { exact: true }).click();
  await page.getByTestId("rented-write").click();
  await expect(page.locator("li[data-folder=night-owl]")).toContainText("from the launcher");
  await expect(page.locator("li[data-folder=emf-thing]")).toContainText("from the launcher");
  expect(await mock<unknown[]>(page, "written")).toHaveLength(1);

  // switch off: one file
  await page.getByRole("switch", { name: "by-hand on or off" }).click({ force: true });
  await expect(plan.locator("li[data-op=switchOff]")).toContainText("kiln/mods/by-hand");
  await page.getByTestId("rented-write").click();
  await expect(page.getByRole("switch", { name: "by-hand on or off" })).not.toBeChecked();

  // remove, then put back from its backup
  await page.getByTestId("rented-remove-by-hand").click();
  await page.getByRole("button", { name: "Plan the removal" }).click();
  await expect(plan.locator("li[data-op=remove]")).toContainText("kiln/mods/by-hand");
  await page.getByTestId("rented-write").click();
  await expect(page.locator("li[data-folder=by-hand]")).toHaveCount(0);
  await page.getByRole("listitem").filter({ hasText: "Remove by-hand" }).getByRole("button", { name: "Put back" }).click();
  await page.getByTestId("rented-write").click();
  await expect(page.locator("li[data-folder=by-hand]")).toHaveCount(1);

  // Kiln: the write waits for "the server is stopped in my host's panel"
  await page.getByTestId("rented-kiln").click();
  await expect(plan.getByText(".exe file(s) of the runtime are left out", { exact: false })).toBeVisible();
  await expect(page.getByTestId("rented-write")).toBeDisabled();
  // the yes is the switch's label, as a player clicks it (the hidden input itself can sit outside the view)
  await plan.getByText("The server is stopped in my host's panel", { exact: true }).click();
  await expect(plan.getByRole("switch", { name: "The server is stopped in my host's panel" })).toBeChecked();
  await page.getByTestId("rented-write").click();
  await expect(page.getByText(/^Kiln 0\.2\.0/)).toBeVisible();
});

test("a Kiln modpack dropped on a rented server shows its server mods and lists what stays off, and why", async ({ page }) => {
  const d = await link(page, "sftp");
  await d.getByTestId("rented-link").click();
  await d.getByTestId("rented-trust").click();
  await d.getByTestId("rented-link").click();
  await expect(page.getByTestId("rented-server")).toBeVisible();

  const dt = await page.evaluateHandle(() => { const x = new DataTransfer(); x.items.add(new File(["x"], "ember-isle-1.2.0.kilnpack")); return x; });
  await page.getByTestId("rented-dropzone").dispatchEvent("dragover", { dataTransfer: dt });
  await page.getByTestId("rented-dropzone").dispatchEvent("drop", { dataTransfer: dt });
  const drop = page.getByTestId("rented-drop");
  await expect(drop.locator("li").filter({ hasText: "Ember Keeper" })).toContainText("kiln/mods/ember-keeper");
  await expect(drop.locator("li").filter({ hasText: "Tamer" })).toContainText("emf/mods/tamer");
  // the pack's section (0.2.0-dev.32.3): names, never ids (the id on hover), with the reason a mod can't go there
  const pack = page.getByRole("region", { name: "Modpack Ember Isle 1.2.0" });
  await expect(pack).toContainText("Skipped from Ember Isle (2)");
  const client = pack.getByRole("list", { name: "Client-side mods: players install these with the pack" });
  await expect(client.locator("li")).toHaveText(["Isle HUD"]);
  await expect(client.locator("li").first()).toHaveAttribute("title", "isle-hud");
  await expect(pack.getByRole("list", { name: "Can't go on a server" })).toContainText("outside kiln/, mods/ and emf/mods/");
  await expect(page.getByTestId("rented-drop-left-out")).toContainText("Tweaks");
  await expect(page.getByRole("dialog").getByText("Tweaks", { exact: true })).toHaveCount(1);
  await expect(page.getByTestId("rented-drop-next")).toBeEnabled();
  await page.getByRole("button", { name: "Cancel" }).click();
  await expect(drop).toBeHidden();
});

test("a password that is not kept is asked for, and a changed key shows the one trusted before", async ({ page }) => {
  const d = await link(page, "sftp");
  await d.getByTestId("rented-link").click();
  await d.getByTestId("rented-trust").click();
  await d.getByTestId("rented-link").click();
  await expect(page.getByTestId("rented-server")).toBeVisible();
  // the page's first read has ended (else it may meet the forgotten password itself)
  await expect(page.locator("li[data-folder=by-hand]")).toBeVisible();
  await expect(page.getByTestId("rented-refresh")).toBeEnabled();
  await mock(page, "forgetSecret", "gtx-ember");
  await page.getByTestId("rented-refresh").click();
  const ask = page.getByRole("dialog", { name: "The server's password" });
  await ask.getByTestId("rented-secret").fill("hunter2");
  await ask.getByTestId("rented-secret-save").click();
  await expect(page.locator("li[data-folder=by-hand]")).toBeVisible();
  await expect(page.getByTestId("rented-refresh")).toBeEnabled();
  // the host's key changes: refused, both fingerprints shown, trusted only on the player's yes
  await mock(page, "changeKey", true);
  await page.getByTestId("rented-refresh").click();
  await expect(page.getByText("The server's SSH host key changed")).toBeVisible();
  await expect(page.getByText("Trusted before: SHA256:", { exact: false })).toBeVisible();
  await page.getByTestId("rented-trust").click();
  await expect(page.locator("li[data-folder=by-hand]")).toBeVisible();
});

// (0.2.0-dev.32.37 review) The pack code for players on a rented server: its settings are read (never written) over its
// connection, then the card works as for a server on this PC (tests/server-crucible-pack.spec.ts).
test("a rented server's page offers the pack code for players, its settings read over the connection", async ({ page }) => {
  const d = await link(page);
  await d.getByTestId("rented-link").click();
  await d.getByTestId("rented-trust").click();
  await d.getByTestId("rented-link").click();
  await expect(page.getByTestId("rented-server")).toBeVisible();
  const card = page.getByTestId("players-pack");
  await expect(card).toBeVisible({ timeout: 30_000 });
  await expect(page.getByTestId("players-pack-rented")).toContainText("not read yet");
  await page.getByTestId("players-pack-read").click();
  await expect(page.getByTestId("players-pack-rented")).toContainText("Settings read from the server", { timeout: 30_000 });
  const calls = await page.evaluate(() => (window as unknown as { __kilnCrucibleMock: { requests: () => { cmd: string }[] } }).__kilnCrucibleMock.requests().map((r) => r.cmd));
  expect(calls).toContain("rented_players_settings");
});
