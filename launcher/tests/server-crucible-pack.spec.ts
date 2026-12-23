// (0.2.0-dev.32.37, Pawz) A server's pack code for its players on the Modpack page (its mods, client-only mods picked
// for players, their settings; docs/kiln/launcher/crucible.md "A server's pack for its players") and a Crucible code put
// on a server from its Mods page ("A Crucible code put on a server"). Browser mock (src/api/mockCrucible.ts
// server_players_pack, crucible_share_server, crucible_server_preview, crucible_server_put).
//   bun x playwright test tests/server-crucible-pack.spec.ts
import { expect, test, type Page } from "@playwright/test";

const LOAD = { timeout: 30_000 };

type Req = { cmd: string; args: Record<string, unknown> };
const requests = (page: Page) => page.evaluate(() => (window as unknown as { __kilnCrucibleMock?: { requests: () => unknown } }).__kilnCrucibleMock?.requests() ?? []) as Promise<Req[]>;

async function open(page: Page, route: string) {
  await page.goto(`/#${route}`);
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await page.waitForFunction(() => !!(window as unknown as { __kilnMock?: unknown }).__kilnMock);
}
const go = (page: Page, route: string) => page.evaluate((r) => { location.hash = r; }, route);
const setRunning = (page: Page, running: boolean) =>
  page.evaluate((r) => (window as unknown as { __kilnMock: { setServer: (o: { running: boolean }) => void } }).__kilnMock.setServer({ running: r }), running);

test("the Modpack page makes one code for players: the server's mods, client-only mods picked for them, their settings", async ({ page }) => {
  await open(page, "/servers/lab/overview");
  await go(page, "/servers/lab/modpack");
  const card = page.getByTestId("players-pack");
  await expect(card).toBeVisible(LOAD);
  // the server's mods from the Library as tiles; the summary counts mods and settings files
  await expect(page.getByTestId("players-pack-server").getByTestId("players-pack-mod-isle-icons")).toBeVisible();
  await expect(page.getByTestId("players-pack-summary")).toContainText("Mods: 1");
  await expect(page.getByTestId("players-pack-summary")).toContainText("game settings");
  // client-only mods for players come from a picker of the Library (ticked rows with icons, client-only first), no ids typed
  await page.getByTestId("players-pack-add").click();
  const pick = page.getByTestId("players-pack-pick");
  await expect(pick).toBeVisible();
  const hotbars = page.getByTestId("players-pack-pick-more-hotbars");
  await expect(hotbars).toContainText("Client only");
  await hotbars.locator("input[type=checkbox]").check();
  await page.getByTestId("players-pack-pick-save").click();
  const tile = page.getByTestId("players-pack-mod-more-hotbars");
  await expect(tile).toBeVisible();
  await expect(tile).toContainText("players only");
  await expect(page.getByTestId("players-pack-summary")).toContainText("Mods: 2");
  // the settings files that go with it, and the ones left out with the reason
  await page.getByTestId("players-pack-settings").locator("summary").click();
  await expect(page.getByTestId("players-pack-settings")).toContainText("more-hotbars-client.json");
  await expect(page.getByTestId("players-pack-settings")).toContainText("its mod is not in the pack");
  // Make a pack code: link-only on Crucible, the code and link shown with Copy
  await page.getByTestId("players-pack-share").click();
  await expect(page.getByTestId("players-pack-shared")).toBeVisible(LOAD);
  await expect(page.getByTestId("crucible-code")).toHaveText(/^S\d{3}V-RPCK$/);
  const shares = (await requests(page)).filter((r) => r.cmd === "crucible_share_server");
  expect(shares).toHaveLength(1);
  expect(shares[0].args.serverId).toBe("lab");
  // taking the client mod out again: the code's pack changed, Update shares its next version under the same code
  const code = await page.getByTestId("crucible-code").textContent();
  await tile.getByRole("button", { name: /Take More Hotbars out of the pack/ }).click();
  await expect(page.getByTestId("players-pack-mod-more-hotbars")).toHaveCount(0);
  await expect(page.getByText("The server changed since the code was made")).toBeVisible();
  await page.getByTestId("players-pack-update").click();
  await expect(page.getByText("The server changed since the code was made")).toHaveCount(0, LOAD);
  await expect(page.getByTestId("crucible-code")).toHaveText(code!);
});

test("a Crucible code goes onto a stopped server from its Mods page: preview, trust, put on", async ({ page }) => {
  await open(page, "/servers/lab/overview");
  await setRunning(page, false);
  await go(page, "/servers/lab/mods");
  await page.getByTestId("server-crucible-code").click();
  await page.getByTestId("server-crucible-code-input").fill("k4tw 9xrb");
  await page.getByTestId("server-crucible-open").click();
  const pv = page.getByTestId("server-crucible-pack");
  await expect(pv).toContainText("Cinder Trails", LOAD);
  await expect(pv).toContainText("by Cinderhawk");
  await expect(page.getByTestId("server-crucible-on")).toContainText("Lantern Glow");
  await expect(page.getByTestId("server-crucible-settings")).toContainText("kiln-auto-loot.json");
  // nothing goes on before "I trust"
  const put = page.getByTestId("server-crucible-put");
  await expect(put).toBeDisabled();
  await page.getByTestId("server-crucible-trust").check();
  await put.click();
  await expect(page.getByText("Cinder Trails is on Lab server")).toBeVisible(LOAD);
  const puts = (await requests(page)).filter((r) => r.cmd === "crucible_server_put");
  expect(puts).toHaveLength(1);
  expect(puts[0].args).toMatchObject({ serverId: "lab", versionId: "pv_cinder3", consent: true });
});

test("a pack that needs a newer Kiln than the server has stays off it; a server whose Kiln is not known says so", async ({ page }) => {
  const serverKiln = (needs: string, has: string | null, ok: boolean | null) => page.evaluate((fit) =>
    (window as unknown as { __kilnCrucibleMock: { setServerKiln: (slug: string, fit: unknown) => void } }).__kilnCrucibleMock.setServerKiln("cinder-trails", fit), { needs, has, ok });
  const show = async () => {
    await page.getByTestId("server-crucible-code").click();
    await page.getByTestId("server-crucible-code-input").fill("K4TW-9XRB");
    await page.getByTestId("server-crucible-open").click();
    await expect(page.getByTestId("server-crucible-pack")).toContainText("Cinder Trails", LOAD);
    await page.getByTestId("server-crucible-trust").check();
  };
  await open(page, "/servers/lab/overview");
  await setRunning(page, false);
  await go(page, "/servers/lab/mods");
  await serverKiln(">=0.2.0-dev.42", "0.2.0-dev.33.20+20261210.1a2b3c4", false);
  await show();
  const old = page.getByTestId("server-crucible-kiln-old");
  await expect(old).toContainText("Needs Kiln 0.2.0-dev.42 or newer. This server has Kiln 0.2.0-dev.33.20.");
  await expect(page.getByTestId("server-crucible-put")).toBeDisabled();
  await old.getByRole("button", { name: "Update Kiln" }).click();
  await expect(page).toHaveURL(/#\/servers\/lab\/overview$/);
  await expect(page.getByTestId("server-crucible-pack")).toHaveCount(0);
  // not known: said, and the pack may go on
  await go(page, "/servers/lab/mods");
  await serverKiln(">=0.2.0-dev.42", "unknown", null);
  await show();
  await expect(page.getByTestId("server-crucible-kiln-unknown")).toHaveText("Needs Kiln 0.2.0-dev.42 or newer. Which Kiln this server has is not known.");
  await page.getByTestId("server-crucible-other").click();
  await serverKiln(">=0.2.0-dev.42", null, null);
  await page.getByTestId("server-crucible-code-input").fill("K4TW-9XRB");
  await page.getByTestId("server-crucible-open").click();
  await expect(page.getByTestId("server-crucible-kiln-unknown")).toHaveText("Needs Kiln 0.2.0-dev.42 or newer. This server has no Kiln yet.", LOAD);
  await page.getByTestId("server-crucible-trust").check();
  await page.getByTestId("server-crucible-put").click();
  await expect(page.getByText("Cinder Trails is on Lab server")).toBeVisible(LOAD);
});

test("a running server asks before it stops for a Crucible code, and a wrong code says so", async ({ page }) => {
  await open(page, "/servers/lab/overview");
  await setRunning(page, true);
  await go(page, "/servers/lab/mods");
  await page.getByTestId("server-crucible-code").click();
  await page.getByTestId("server-crucible-code-input").fill("ZZZZ-ZZZZ");
  await page.getByTestId("server-crucible-open").click();
  await expect(page.getByTestId("server-crucible-error")).toContainText(/couldn't find/i, LOAD);
  await page.getByTestId("server-crucible-code-input").fill("K4TW-9XRB");
  await page.getByTestId("server-crucible-open").click();
  await expect(page.getByTestId("server-crucible-pack")).toContainText("Cinder Trails", LOAD);
  await page.getByTestId("server-crucible-trust").check();
  await page.getByTestId("server-crucible-put").click();
  // a stop disconnects the players: asked first; No changes nothing
  await expect(page.getByText("Stop Lab server to put the pack on?")).toBeVisible();
  await page.getByRole("button", { name: "Cancel" }).last().click();
  expect((await requests(page)).some((r) => r.cmd === "crucible_server_put")).toBe(false);
});

test("the pack code leaves what looks private on the server and is named by its owner, never after the server", async ({ page }) => {
  await open(page, "/servers/lab/overview");
  await go(page, "/servers/lab/modpack");
  await expect(page.getByTestId("players-pack")).toBeVisible(LOAD);
  await page.getByTestId("players-pack-settings").locator("summary").click();
  await expect(page.getByTestId("players-pack-privacy")).toContainText("Nothing private goes with it");
  // keys that look private are listed, each in its file, as staying on the server
  const out = page.getByTestId("players-pack-settings-left-out");
  await expect(out.locator("li[data-why=private]")).toHaveCount(2);
  await expect(out).toContainText("enshrouded_server.json › gameSettings.serverIp");
  await expect(out.locator("li[data-why=private]").first()).toContainText("looks private");
  // the pack's name: "Server pack" unless the owner names it
  const name = page.getByTestId("players-pack-name");
  await expect(name).toHaveAttribute("placeholder", "Server pack");
  await name.fill("Friday night");
  await name.press("Enter");
  await expect.poll(async () => (await requests(page)).filter((r) => r.cmd === "server_players_pack_set").at(-1)?.args.title).toBe("Friday night");
  await page.getByTestId("players-pack-share").click();
  await expect(page.getByTestId("players-pack-shared")).toBeVisible(LOAD);
  expect((await requests(page)).filter((r) => r.cmd === "crucible_share_server").at(-1)?.args.title).toBe("Friday night");
});

test("a Crucible code whose pack needs a newer Kiln waits on a server too", async ({ page }) => {
  await open(page, "/servers/lab/overview");
  await setRunning(page, false);
  await go(page, "/servers/lab/mods");
  await page.getByTestId("server-crucible-code").click();
  await page.getByTestId("server-crucible-code-input").fill("Q8NV-4KMA");
  await page.getByTestId("server-crucible-open").click();
  await expect(page.getByTestId("server-crucible-pack")).toContainText("Deep Shroud", LOAD);
  await expect(page.getByTestId("server-crucible-kiln-old")).toContainText("0.2.0-dev.31");
  await page.getByTestId("server-crucible-trust").check();
  await expect(page.getByTestId("server-crucible-put")).toBeDisabled();
});
