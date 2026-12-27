// Drag and drop onto a server's Mods page (Genshi, 0.2.0-dev.31.31). Files dropped on the page are the server's (the
// window's own drop, which adds to the game's profile, leaves the page alone): the veil names the server, the Add mods
// dialog shows each mod with where it goes in the server folder or why it can't go there, what the running server does
// with them, and offers the player's profile the mods players need (and a client-only mod instead of the server);
// Install puts them in. A Kiln modpack dropped there (0.2.0-dev.32.3) brings its server-side mods and lists what stays
// off the server, and why. A remote server's page says it has no folder here. Browser mock (src/api/mock.ts
// server_mods_plan / server_mods_add; the lab server runs).
//   bun x playwright test tests/server-dragdrop.spec.ts
import { expect, test, type Page } from "@playwright/test";
import { mkdirSync } from "node:fs";

const SHOTS = process.env.SHOTS_DIR;

async function open(page: Page, route: string, query = "") {
  await page.goto(`/${query}#${route}`);
  await page.locator(".k-splash").waitFor({ state: "detached" });
  if (await page.evaluate((r) => location.hash !== `#${r}`, route)) await page.evaluate((r) => { location.hash = `#${r}`; }, route);
}

/** Drags files (by name: mock mode) over the server's mods table and drops them there, as the browser does. */
async function drop(page: Page, files: string[], opts: { hold?: boolean } = {}) {
  const dt = await page.evaluateHandle((names) => { const d = new DataTransfer(); for (const n of names) d.items.add(new File(["x"], n)); return d; }, files);
  const target = page.getByRole("table", { name: "Server mods" });
  await target.dispatchEvent("dragover", { dataTransfer: dt });
  if (opts.hold) return;
  await target.dispatchEvent("drop", { dataTransfer: dt });
}

const toastWith = (page: Page, text: string) => page.locator(".k-toast").filter({ has: page.locator(".k-toast-title", { hasText: text }) });

test("mods dropped on a server's Mods page go into that server after a plan of what goes where", async ({ page }, info) => {
  await open(page, "/servers/lab/mods");
  await expect(page.getByText("Drop mod archives, folders, DLLs or a Kiln modpack anywhere on this page to add them to Lab server.", { exact: false })).toBeVisible();

  // while files are over the page, the veil says where they go (it goes 400 ms after the last dragover)
  const veil = page.locator(".k-dropveil");
  await expect(async () => {
    await drop(page, ["big-stacks-0.3.1.zip"], { hold: true });
    await expect(veil.getByText("into Lab server's folder")).toBeVisible({ timeout: 300 });
    await expect(veil, "the window's own veil (add to the game's profile) stays away").toHaveCount(1, { timeout: 300 });
  }).toPass({ timeout: 8000 });

  await drop(page, ["big-stacks-0.3.1.zip", "isle-icons-1.2.0.zip", "native-lamp-1.0.0.zip", "more-hotbars-2.1.0.zip", "server-modpack"]);
  const dialog = page.getByRole("dialog", { name: "Add mods to Lab server" });
  await expect(dialog).toBeVisible();
  const plan = dialog.getByRole("list", { name: "What goes where" });
  await expect(plan.locator("li")).toHaveCount(3, { timeout: 8000 });
  const row = (name: string) => plan.locator("li").filter({ hasText: name });
  // a server mod, new; Isle Icons replaces the launcher's 1.1.0; a new native mod; More Hotbars is the game's only
  await expect(row("Big Stacks")).toContainText("New");
  await expect(row("Big Stacks")).toContainText("→ kiln/mods/big-stacks");
  await expect(row("Big Stacks")).toContainText("Loads into the running server at once.");
  await expect(row("Isle Icons")).toContainText("Update");
  await expect(row("Isle Icons")).toContainText("Replaces 1.1.0.");
  await expect(row("Native Lamp")).toContainText("→ kiln/native/native-lamp");
  await expect(row("Native Lamp")).toContainText("Loads at the next start.");
  await expect(row("More Hotbars")).toHaveCount(0);
  await expect(dialog.getByText(/Made for the game client only/)).toHaveCount(1);
  // the server runs: the new native mod waits for a restart
  await expect(dialog.getByText("The server is running")).toBeVisible();
  await expect(dialog.getByText("New native mods load at its next start", { exact: false })).toBeVisible();
  // the player's profile: the mods players need start ticked, the client-only one waits for a yes
  await expect(dialog.getByRole("switch", { name: /Also add Isle Icons to Ember run/ })).toBeChecked();
  await expect(dialog.getByRole("switch", { name: /Add More Hotbars to Ember run instead/ })).not.toBeChecked();
  // left-out parts (client-only mod + unpacked modpack folder) are shown directly in the dialog with reasons
  const leftOut = dialog.getByTestId("add-left-out");
  await expect(leftOut).toBeVisible();
  await expect(leftOut).toContainText("More Hotbars");
  await expect(leftOut).toContainText("Made for the game client only");
  await expect(leftOut).toContainText("server-modpack");
  await expect(leftOut).toContainText("An unpacked modpack folder: drop the modpack's file itself");

  const shot = info.outputPath("server-dragdrop.png");
  await dialog.screenshot({ path: shot });
  if (SHOTS) { mkdirSync(SHOTS, { recursive: true }); await dialog.screenshot({ path: `${SHOTS}/server-dragdrop.png` }); }

  await dialog.getByRole("button", { name: "Install (3)" }).click();
  const added = toastWith(page, "Added to Lab server: Big Stacks, Isle Icons, Native Lamp");
  await expect(added).toBeVisible({ timeout: 8000 });
  await expect(added).toContainText("restart the server to load them now");
  await expect(added.getByRole("button", { name: "Restart" })).toBeVisible();
  await expect(toastWith(page, "Added to Ember run:")).toContainText("Isle Icons");
  await expect(dialog).toBeHidden();
  // the server page also keeps the left-out list visible until dismissed
  const pageLeftOut = page.getByTestId("server-left-out");
  await expect(pageLeftOut).toBeVisible();
  await expect(pageLeftOut).toContainText("More Hotbars");
  await expect(pageLeftOut).toContainText("server-modpack");
  await pageLeftOut.getByRole("button", { name: "Dismiss" }).click();
  await expect(pageLeftOut).toBeHidden();
  const table = page.getByRole("table", { name: "Server mods" });
  await expect(table.getByText("big-stacks", { exact: true }).first()).toBeVisible();
  await expect(table.getByText("native-lamp", { exact: true }).first()).toBeVisible();

  // dropping an EMF mod targets emf/mods/<id> and asks to stop the running server
  await drop(page, ["tamer-emf-1.0.0.zip"]);
  await expect(dialog.getByRole("list", { name: "What goes where" }).locator("li").filter({ hasText: "tamer-emf" })).toContainText("→ emf/mods/tamer-emf", { timeout: 8000 });
  await expect(dialog.getByRole("list", { name: "What goes where" }).locator("li").filter({ hasText: "tamer-emf" })).toContainText("Needs the server stopped.");
  await dialog.getByRole("button", { name: "Cancel" }).click();
  await expect(dialog).toBeHidden();

  // the same drop again: every mod is there already
  await drop(page, ["big-stacks-0.3.1.zip"]);
  await expect(dialog.getByRole("list", { name: "What goes where" }).locator("li").filter({ hasText: "Big Stacks" })).toContainText("There already", { timeout: 8000 });
  await expect(dialog.getByText("Nothing to install on the server", { exact: false })).toBeVisible();
  await dialog.getByRole("button", { name: "Cancel" }).click();
  await expect(dialog).toBeHidden();
});

test("a Kiln modpack dropped on a server puts its server-side mods there and lists what stays off, and why", async ({ page }, info) => {
  await open(page, "/servers/lab/mods");
  const dialog = page.getByRole("dialog", { name: "Add mods to Lab server" });
  // a drop in the page's very first moments can be lost on a busy PC: dropped again until the dialog is there (an open
  // dialog takes no further drop)
  await expect(async () => {
    if (!(await dialog.isVisible())) await drop(page, ["ember-isle-1.2.0.kilnpack"]);
    await expect(dialog).toBeVisible({ timeout: 1000 });
  }).toPass({ timeout: 10_000 });
  const plan = dialog.getByRole("list", { name: "What goes where" });
  await expect(plan.locator("li")).toHaveCount(2, { timeout: 8000 });
  await expect(plan.locator("li").filter({ hasText: "Ember Keeper" })).toContainText("→ kiln/mods/ember-keeper");
  await expect(plan.locator("li").filter({ hasText: "Ember Warden" })).toContainText("New");
  // the pack's own section: what is not applied, and what stays off the server, client-side mods first
  const pack = dialog.getByRole("region", { name: "Modpack Ember Isle 1.2.0" });
  await expect(pack).toContainText("Only the pack's mods go on the server. Not applied: its game settings, its own data changes (pack layer).");
  await expect(pack).toContainText("Skipped from Ember Isle (3)");
  const client = pack.getByRole("list", { name: "Client-side mods: players install these with the pack" });
  await expect(client.locator("li")).toHaveText(["Isle HUD"]);
  await expect(client.locator("li").first()).toHaveAttribute("title", "isle-hud");
  await expect(client.locator("img.k-mod-icon")).toHaveCount(1);
  await expect(pack.getByRole("list", { name: "Can't go on a server" })).toContainText("XHL companions require original-folder receipt placement.");
  await expect(pack.getByRole("list", { name: "Optional, off in the pack" })).toContainText("Night Sky");
  await expect(pack).not.toContainText("made for players");
  // the dialog's left-out banner names every part that stays off the server, and why
  await expect(dialog.getByTestId("add-left-out")).toContainText("XHL Lantern");
  await expect(dialog.getByText("XHL Lantern", { exact: true })).toHaveCount(1);
  await expect(dialog.getByTestId("add-left-out")).toContainText("XHL companions require original-folder receipt placement.");
  // players get the pack's mods with the pack: no offer for the player's own profile
  await expect(dialog.getByRole("switch")).toHaveCount(0);
  if (SHOTS) { mkdirSync(SHOTS, { recursive: true }); await dialog.screenshot({ path: `${SHOTS}/server-pack-drop.png` }); }
  await dialog.screenshot({ path: info.outputPath("server-pack-drop.png") });

  await dialog.getByRole("button", { name: "Install (2)" }).click();
  await expect(toastWith(page, "Added to Lab server: Ember Keeper, Ember Warden")).toBeVisible({ timeout: 8000 });
  await expect(dialog).toBeHidden();
  // after install, the server page still shows what of the modpack was left out
  await expect(page.getByTestId("server-left-out")).toContainText("XHL Lantern");
  await expect(page.getByTestId("server-left-out")).toContainText("Isle HUD");

  // the pack file a player downloaded from Crucible: made for players, the server-only mod is not in it
  await drop(page, ["ember-isle-1.2.0.client.kilnpack"]);
  const again = dialog.getByRole("region", { name: "Modpack Ember Isle 1.2.0" });
  await expect(again).toContainText("This pack file was made for players", { timeout: 8000 });
  await expect(again).toContainText("Get the server pack from its author");
  await expect(again.getByRole("list", { name: "Not in this pack file" })).toContainText("Ember Warden");
  await dialog.getByRole("button", { name: "Cancel" }).click();
});

test("a remote server's Mods page says it has no folder here, and a drop there changes nothing", async ({ page }) => {
  await open(page, "/servers/frostwood/mods", "?servers=3");
  const note = page.locator(".k-banner").filter({ hasText: "This server is on another computer" });
  await expect(note).toBeVisible();
  await expect(note).toContainText("this one is on vps-01, reached over SSH");
  await expect(note).toContainText("Kilnwarden 0.1.5 or newer on that server takes mods dropped on its web panel");
  await expect(page.getByRole("button", { name: "Add mods" })).toBeDisabled();
  await drop(page, ["big-stacks-0.3.1.zip"]);
  await expect(toastWith(page, "This server is on another computer")).toBeVisible();
  await expect(page.getByRole("dialog", { name: /Add mods to/ })).toHaveCount(0);
});
