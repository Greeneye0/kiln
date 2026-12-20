// Browser-only fixtures. No game, server process, or save directories are opened.
import { expect, test, type Page } from "@playwright/test";
import verified from "../unit/fixtures/partial-mode/verified.json" with { type: "json" };
import unverified from "../unit/fixtures/partial-mode/unverified.json" with { type: "json" };
import holds from "../unit/fixtures/partial-mode/holds.json" with { type: "json" };
import missing from "../unit/fixtures/partial-mode/missing.json" with { type: "json" };
import dedicated from "../unit/fixtures/partial-mode/dedicated.json" with { type: "json" };
import reserved from "../unit/fixtures/partial-mode/reserved.json" with { type: "json" };

const reservedOnly = { ...reserved, capabilities: { ...reserved.capabilities,
  capabilities: reserved.capabilities.capabilities.filter((r) => r.state !== "pending") } };

async function open(page: Page, target: "client" | "server", fixture: unknown, look?: "new") {
  await page.goto(`/${look ? "?look=new" : ""}#${target === "client" ? "/" : "/servers/lab/overview"}`);
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await page.waitForFunction(() => !!(window as unknown as { __kilnMock?: unknown }).__kilnMock);
  await page.evaluate(({ fixture, target }) => {
    (window as unknown as { __kilnMock: { setBuildFeatures: (f: unknown, target: string) => void } }).__kilnMock.setBuildFeatures(fixture, target);
  }, { fixture, target });
  const panel = page.getByRole("region", { name: "Build & features", exact: true });
  await expect(panel).toHaveCount(1);
  await expect(panel).toBeVisible({ timeout: 30_000 });
  return panel;
}

for (const target of ["client", "server"] as const) {
  test(`${target}: verified build, zero off`, async ({ page }) => {
    const panel = await open(page, target, verified);
    await expect(panel).toContainText("Verified");
    await expect(panel).toContainText("0 features off");
    await expect(panel.locator("details")).toHaveCount(0);
    await expect(panel).not.toContainText("aaaaaaaaaaaa");
  });

  for (const [name, fixture, label] of [["unverified", unverified, "Unverified"], ["holds", holds, "Verified with holds"]] as const) {
    test(`${target}: ${name} shows a keyboard-expandable feature list`, async ({ page }) => {
      const panel = await open(page, target, fixture);
      await expect(panel).toContainText(label);
      await expect(panel).toContainText("1 waiting for the session");
      const summary = panel.locator("summary");
      await expect(summary).toContainText("1 feature off");
      await expect(panel.getByText("This build has no terrain qualification.")).not.toBeVisible();
      await summary.focus();
      await page.keyboard.press("Enter");
      await expect(panel.getByText("Terrain / Carve", { exact: true })).toBeVisible();
      await expect(panel.getByText("This build has no terrain qualification.")).toBeVisible();
      await expect(panel.getByRole("listitem")).toHaveCount(1);
      await page.keyboard.press("Enter");
      await expect(panel.getByRole("list")).not.toBeVisible();
    });
  }

  test(`${target}: missing capabilities means unknown count, never zero off`, async ({ page }) => {
    const panel = await open(page, target, missing);
    await expect(panel).toContainText("Verified");
    await expect(panel).toContainText("Feature status is not available. Kiln has not reported this run’s features.");
    await expect(panel).not.toContainText("Start with Kiln");
    await expect(panel).not.toContainText("0 features off");
  });

  test(`${target}: a stale boot after a game update cannot inherit verification or holds`, async ({ page }) => {
    const panel = await open(page, target, { ...holds, stale: true,
      build: { sha256: "b".repeat(64), short: "fixture", known: false, from: "game", policy: "ask" } });
    await expect(panel).toContainText("Unverified");
    await expect(panel).toContainText(target === "server" ? "Feature status is not available. Kiln has not reported this run’s features."
      : "Feature status is not available. Start with Kiln to see this run’s features.");
    await expect(panel.locator("summary")).toHaveCount(0);
  });

  test(`${target}: a report from another process cannot supply a count`, async ({ page }) => {
    const panel = await open(page, target, { ...holds, capabilities: { ...holds.capabilities, pid: 999 } });
    await expect(panel).toContainText("Kiln has not reported this run’s features.");
    await expect(panel.locator("summary")).toHaveCount(0);
  });

  test(`${target}: many holds stay bounded in a short window and reasons stay text`, async ({ page }) => {
    await page.setViewportSize({ width: 1024, height: 640 });
    const reason = '<img src=x onerror="window.badReason=true">';
    const fixture = { ...holds, capabilities: { ...holds.capabilities,
      capabilities: Array.from({ length: 100 }, (_, i) => ({ name: `test.feature_${i}`, state: "unavailable", reason: "other-42", reasonText: reason, source: "core" })) } };
    const panel = await open(page, target, fixture);
    await panel.locator("summary").click();
    const list = panel.getByRole("list");
    expect((await list.boundingBox())!.height).toBeLessThanOrEqual(241);
    await expect(list.getByRole("listitem")).toHaveCount(100);
    await expect(list.locator("img")).toHaveCount(0);
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
    if (target === "client") expect((await page.locator(".k-mods-list").boundingBox())!.height).toBeGreaterThanOrEqual(120);
    await test.info().attach(`${target}-feature-list`, { body: await page.screenshot(), contentType: "image/png" });
  });
}

for (const target of ["client", "server"] as const) {
  test(`${target}: a modern report without a boot id stays unknown`, async ({ page }) => {
    const bootStarted = "2026-12-03T15:59:55.250Z";
    const panel = await open(page, target, { ...holds,
      boot: { ...holds.boot, bootStarted }, capabilities: { ...holds.capabilities, bootStarted } });
    await expect(panel).toContainText("Kiln has not reported this run’s features.");
    await expect(panel.locator("summary")).toHaveCount(0);
    await expect(panel).not.toContainText("0 features off");
  });
}

test("a remote server has no local report: no always-unknown panel", async ({ page }) => {
  await page.goto("/#/servers/frostwood/overview");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await expect(page.locator(".k-sstats")).toBeVisible({ timeout: 30_000 });
  await expect(page.getByRole("region", { name: "Build & features", exact: true })).toHaveCount(0);
});

async function setFixture(page: Page, fixture: unknown) {
  await page.evaluate((fixture) => {
    (window as unknown as { __kilnMock: { setBuildFeatures: (f: unknown, target: string) => void } }).__kilnMock.setBuildFeatures(fixture, "server");
  }, fixture);
}

async function restartFlow(page: Page, startedAt: number, state: "running" | "done", kind: "restart" | "backup" = "restart") {
  await page.evaluate(async ({ startedAt, state, kind }) => {
    const path = "/src/pages/servers/serverActions.ts";
    const { useServerFlows } = await import(/* @vite-ignore */ path);
    useServerFlows.getState().put({ serverId: "lab", seq: 1, kind, title: "Restarting Lab server", state, startedAt,
      steps: [{ key: "restart", label: "Restart", phase: "stopping", state: state === "done" ? "done" : "running", progress: null, lines: [] }] });
  }, { startedAt, state, kind });
}

test("server: real gaps first, then waiting, then collapsed normal client features", async ({ page }) => {
  const panel = await open(page, "server", dedicated);
  await expect(panel).toContainText("3 features off");
  await expect(panel).toContainText("1 waiting for the session");
  const normal = panel.locator("details").filter({ has: page.locator("summary", { hasText: "Client features (normal on a dedicated server)" }) });
  await expect(normal.locator("summary")).toContainText("6 features");
  await expect(normal).not.toHaveAttribute("open", "");
  await expect(normal.getByRole("list")).not.toBeVisible();
  const off = panel.locator("details").filter({ has: page.locator("summary", { hasText: "3 features off" }) });
  await off.locator("summary").click();
  await expect(off.getByRole("listitem")).toHaveCount(3);
  await expect(off).toContainText("kiln.ui.entitycheck");
  await expect(off).toContainText("ui.real_gap");
  await expect(off).not.toContainText("client.crosshair");
  await normal.locator("summary").focus();
  await page.keyboard.press("Enter");
  await expect(normal.getByRole("listitem")).toHaveCount(6);
  await expect(normal).toContainText("kiln.assets overrides textures in the game client only");
});

test("server: normal client features alone keep the verified headline", async ({ page }) => {
  const fixture = { ...dedicated, capabilities: { ...dedicated.capabilities,
    capabilities: dedicated.capabilities.capabilities.filter((r) => ["client.crosshair", "assets.textures", "kiln.ui"].includes(r.name)) } };
  const panel = await open(page, "server", fixture);
  await expect(panel).toContainText("0 features off");
  await expect(panel).not.toContainText("Verified with holds");
  await expect(panel.getByText("Verified", { exact: true })).toBeVisible();
  await expect(panel.locator("summary")).toContainText("Client features");
});

test("client: missing client services still count as gaps, not normal server features", async ({ page }) => {
  const panel = await open(page, "client", { ...dedicated, boot: { ...dedicated.boot, side: "client" },
    capabilities: { ...dedicated.capabilities, side: "client" } });
  await expect(panel).toContainText("6 features off");
  const off = panel.locator("summary").filter({ hasText: "6 features off" });
  await off.click();
  await expect(panel.locator("details[open]").getByRole("listitem")).toHaveCount(6);
  await expect(panel.locator("details[open]")).toContainText("kiln.ui.values");
});

test("client: a wrong-side server row is separate and does not hold a verified client", async ({ page }) => {
  const panel = await open(page, "client", { ...verified, capabilities: { ...verified.capabilities, capabilities: [
    { name: "replication.loopback", state: "unavailable", reason: "wrong-side", reasonText: "the loopback harness runs on lab servers", source: "host" },
  ] } });
  await expect(panel).toContainText("0 features off");
  await expect(panel).not.toContainText("Verified with holds");
  await expect(panel.locator("summary")).toContainText("Server features (normal on a game client)");
});

test("server: restart never shows the previous run, and starting/steady own one panel", async ({ page }) => {
  const panel = await open(page, "server", dedicated);
  await expect(panel).toContainText("3 features off");
  const startedAt = Date.now();
  await restartFlow(page, startedAt, "running");
  await expect(page.locator(".k-sov-start")).toBeVisible();
  await expect(panel).toHaveCount(1);
  await expect(panel).toContainText("Kiln has not reported this run’s features.");
  await expect(panel).not.toContainText("3 features off");
  // A backend event has not caught up when the flow completes: the previous report must still stay out.
  await restartFlow(page, startedAt, "done");
  await expect(page.locator(".k-sstats")).toBeVisible();
  await expect(panel).toHaveCount(1);
  await expect(panel).toContainText("Kiln has not reported this run’s features.");
  // Replacing the completed flow with an unrelated action must not resurrect the cached old report.
  await restartFlow(page, startedAt, "done", "backup");
  await expect(panel).toContainText("Kiln has not reported this run’s features.");
  // Wine can reuse a PID. The new boot/start and snapshot times, not a changed PID, identify the new report.
  const boot = { ...dedicated.boot, started: new Date(startedAt + 1000).toISOString(), written: new Date(startedAt + 2000).toISOString() };
  const current = { ...dedicated, boot, capabilities: { ...dedicated.capabilities, written: new Date(startedAt + 3000).toISOString() } };
  await setFixture(page, { ...current, serverState: "starting", capabilities: dedicated.capabilities });
  await expect(panel).toHaveCount(1);
  await expect(panel).toContainText("Kiln has not reported this run’s features.");
  await setFixture(page, { ...current, serverState: "starting" });
  await expect(panel).toContainText("3 features off");
  await setFixture(page, current);
  await expect(page.locator(".k-sstats")).toBeVisible();
  await expect(panel).toHaveCount(1);
  await expect(panel).toContainText("3 features off");
});

// Kiln 0.2.0-dev.32.17: boot.json's bootStarted is the boot's start to the millisecond and both files carry the boot's id,
// so a start in the same second as the restart click is shown, and the previous run's report of that second is not.
test("server: a start in the same second as the restart resolves by its millisecond boot start", async ({ page }) => {
  const panel = await open(page, "server", dedicated);
  await expect(panel).toContainText("3 features off");
  const startedAt = Date.now();
  await restartFlow(page, startedAt, "done");
  await expect(panel).toContainText("Kiln has not reported this run’s features.");
  const second = new Date(Math.floor(startedAt / 1000) * 1000).toISOString();
  const bootId = "5f0c2e9a41b7d3e86a1f4c0b9d2e7a35";
  const boot = { ...dedicated.boot, started: second, written: second, bootId };
  const capabilities = { ...dedicated.capabilities, written: second, bootId };
  await setFixture(page, { ...dedicated, boot: { ...boot, bootStarted: new Date(startedAt - 1).toISOString() }, capabilities });
  await expect(panel).toContainText("Kiln has not reported this run’s features.");
  await setFixture(page, { ...dedicated, boot: { ...boot, bootStarted: new Date(startedAt + 1).toISOString() }, capabilities });
  // a report with the boot id has the side data: its service-missing client services are gaps, wrong-side rows are not
  await expect(panel).toContainText("6 features off");
  await expect(panel).toHaveCount(1);
});

// The owner's two blocks (2026-12-03, Kiln 32.15): with Kilnwarden on the server, "Open web panel" and the panel were
// siblings with the same React key (the server id). Every later render of the running Overview left the old panel in the
// page, frozen at its old counts, and added a new one under it. Status updates are what re-render the page.
test("server with the web panel mod: one panel, with the latest report, as the page updates", async ({ page }) => {
  await page.goto("/#/");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await page.waitForFunction(() => !!(window as unknown as { __kilnMock?: unknown }).__kilnMock);
  await page.evaluate(() => (window as unknown as { __kilnMock: { webPanelMods: { set: (l: unknown[]) => void } } })
    .__kilnMock.webPanelMods.set([{ id: "kilnwarden", enabled: true }]));
  await page.evaluate(() => { location.hash = "#/servers/lab/overview"; });
  await expect(page.getByRole("button", { name: "Open web panel" })).toBeVisible({ timeout: 30_000 });
  const panel = page.getByRole("region", { name: "Build & features", exact: true });
  for (const n of [1, 2, 3, 4]) {
    const rows = Array.from({ length: n }, (_, i) => ({ name: `test.gap_${i}`, state: "unavailable", reason: "symbol-missing", reasonText: "gap", source: "sigdb" }));
    await setFixture(page, { ...holds, capabilities: { ...holds.capabilities, capabilities: rows } });
    await expect(panel.locator("summary")).toContainText(`${n} feature${n === 1 ? "" : "s"} off`);
    await expect(panel).toHaveCount(1);
  }
});

// 0.2.0-dev.33.22 (owner: "Show unimplemented features separately"): rows Kiln reports `reserved` are listed under "Not in this
// version", collapsed, never counted as off and never turning a verified build into "Verified with holds".
for (const target of ["client", "server"] as const) {
  test(`${target}: features not in this version stay apart from holds`, async ({ page }) => {
    const panel = await open(page, target, reserved);
    await expect(panel).toContainText("Verified");
    await expect(panel).not.toContainText("Verified with holds");
    await expect(panel).toContainText("0 features off");
    const group = panel.locator("details").filter({ has: page.locator("summary", { hasText: "Not in this version" }) });
    await expect(group).toHaveCount(1);
    await expect(group.locator("summary")).toContainText("2 features");
    await expect(panel.getByText("Managed terraform cancel is not built in this version.")).not.toBeVisible();
    await group.locator("summary").focus();
    await page.keyboard.press("Enter");
    await expect(group.getByRole("listitem")).toHaveCount(2);
    await expect(group.getByText("Events / Build / Terraform", { exact: true })).toBeVisible();
    await expect(group.getByText("Managed terraform cancel is not built in this version.")).toBeVisible();
  });

  test(`${target}: a real hold beside them keeps its headline and count`, async ({ page }) => {
    const rows = [...reserved.capabilities.capabilities, ...holds.capabilities.capabilities.filter((r) => r.name === "terrain.carve")];
    const panel = await open(page, target, { ...reserved, capabilities: { ...reserved.capabilities, capabilities: rows } });
    await expect(panel).toContainText("Verified with holds");
    await expect(panel.locator("summary").filter({ hasText: "1 feature off" })).toHaveCount(1);
    await expect(panel.locator("summary").filter({ hasText: "Not in this version" })).toHaveCount(1);
  });
}

test("Hearth Dusk keeps the version group reachable with no holds or pending features", async ({ page }) => {
  const panel = await open(page, "client", reservedOnly, "new");
  const button = panel.getByRole("button");
  await expect(button).toContainText("0 features off");
  await expect(button.getByText("Verified", { exact: true })).toBeVisible();
  await button.click();
  const summary = panel.locator("summary").filter({ hasText: "Not in this version" });
  await expect(summary).toContainText("2 features");
  await summary.click();
  await expect(panel.getByText("terrain.baked", { exact: true })).toBeVisible();
  await page.keyboard.press("Escape");
  await expect(button).toHaveAttribute("aria-expanded", "false");
});

test("Hearth Dusk keeps a trailing count inside the narrow card for a reserved-only report", async ({ page }) => {
  await page.setViewportSize({ width: 1024, height: 640 });
  await open(page, "client", reservedOnly, "new");
  await page.evaluate(async () => {
    const i18n = await import("/src/i18n/index.ts");
    await i18n.ensureLanguage("ru");
    i18n.setLanguage("ru");
  });
  const value = page.getByTestId("play-build-features").locator(".k-d6-build-val");
  await expect(value).toHaveText(/0$/);
  await page.evaluate(() => document.fonts.ready);
  await expect(value).toBeInViewport({ ratio: 1 });
});

test("Hearth Dusk reports an unknown count when the live boot has no matching report", async ({ page }) => {
  const panel = await open(page, "client", { ...reserved, capabilities: { ...reserved.capabilities,
    exe: { ...reserved.capabilities.exe, verified: false } } }, "new");
  const button = panel.getByRole("button");
  await expect(button).toContainText("Not reported yet");
  await button.focus();
  await page.keyboard.press("Enter");
  await expect(panel).toContainText("Kiln has not reported this run’s features.");
  await expect(panel).not.toContainText("0 features off");
  await expect(panel.locator("summary")).toHaveCount(0);
  await page.keyboard.press("Escape");
  await expect(button).toBeFocused();
});

for (const where of ["Classic", "Hearth Dusk", "server"] as const) {
  test(`${where}: a failed status refresh cannot keep the previous run's feature counts`, async ({ page }) => {
    const server = where === "server", compact = where === "Hearth Dusk";
    const panel = await open(page, server ? "server" : "client", reservedOnly, compact ? "new" : undefined);
    await expect(panel).toContainText("0 features off");
    // React Query keeps the last successful data during retries. As on Conflicts, hold the retry open.
    await page.evaluate(({ server, fixture }) => {
      const mock = (window as unknown as { __kilnMock: {
        planCommand: (cmd: string, plan: unknown) => void;
        setBuildFeatures: (f: unknown) => void;
      } }).__kilnMock;
      const cmd = server ? "server_status" : "launch_state";
      mock.planCommand(cmd, { error: { code: "io", message: "Cannot read this run" } });
      mock.planCommand(cmd, { gate: "status-readable" });
      if (!server) mock.setBuildFeatures(fixture); // client boot event, server refreshes on its own timer
    }, { server, fixture: reservedOnly });
    await expect(panel).not.toContainText("0 features off");
    if (compact) {
      await expect(panel.getByRole("button")).toContainText("Not reported yet");
      await panel.getByRole("button").click();
    }
    await expect(panel).toContainText("Cannot read this run");
    await expect(panel).toContainText(server ? "Build status unknown" : "Verified");
    await expect(panel.locator("summary")).toHaveCount(0);
    await page.evaluate(() => (window as unknown as { __kilnMock: { openGate: (name: string) => void } }).__kilnMock.openGate("status-readable"));
    await expect(panel).toContainText("0 features off");
    await expect(panel).toContainText("Not in this version");
    await expect(panel).not.toContainText("Cannot read this run");
  });
}

for (const wasVerified of [true, false]) {
  const before = wasVerified ? reservedOnly : unverified;
  const after = wasVerified ? unverified : reservedOnly;
  test(`a failed executable check drops the previous ${wasVerified ? "verified" : "unverified"} label and keeps the new run`, async ({ page }) => {
    const panel = await open(page, "client", before);
    const header = page.getByTestId("game-build");
    await expect(header).toContainText(wasVerified ? ", verified" : ", not verified yet");
    await expect(header).toHaveAttribute("title", /aaaaaaaa/);
    await expect(page.getByTestId("unknown-build")).toHaveCount(wasVerified ? 0 : 1);
    // The watcher can send a boot without a status when game_status fails. The two reads then refresh independently.
    const exe = { ...after.boot.exe, sha256: "b".repeat(64) };
    await page.evaluate((result) => {
      const mock = (window as unknown as { __kilnMock: {
        planCommand: (cmd: string, plan: unknown) => void;
        emit: (name: string, event: unknown) => void;
      } }).__kilnMock;
      mock.planCommand("game_status", { error: { code: "io", message: "Cannot check this install" } });
      mock.planCommand("game_status", { gate: "install-readable" });
      mock.planCommand("launch_state", { result });
      mock.planCommand("launch_state", { gate: "next-boot" });
      mock.emit("kiln://game", { gameId: "client-steam", kind: "boot" });
    }, { stale: false, mods: null, native: null, boot: { ...after.boot, exe }, capabilities: { ...after.capabilities, exe } });
    await expect(panel).toContainText("Cannot check this install");
    await expect(panel).toContainText(wasVerified ? "Unverified" : "Verified");
    await expect(panel).toContainText(wasVerified ? "1 feature off" : "0 features off");
    await expect(panel.getByText("Not in this version", { exact: false })).toHaveCount(wasVerified ? 0 : 1);
    await expect(header).not.toContainText("verified");
    await expect(header).not.toHaveAttribute("title", /aaaaaaaa/);
    await expect(page.getByTestId("unknown-build")).toHaveCount(0);
  });
}

for (const where of ["Runtime", "Settings"] as const) {
  test(`${where} drops the previous build check while the game's state cannot be read`, async ({ page }) => {
    await open(page, "client", unverified);
    await page.evaluate((hash) => { location.hash = hash; }, where === "Runtime" ? "#/runtime" : "#/settings/game");
    const row = page.getByTestId("game-row-client-steam");
    const verdict = where === "Runtime" ? page.locator(".k-chain").getByText("not verified yet") : row.getByTestId("unknown-build");
    await expect(verdict).toBeVisible();
    await page.evaluate(() => {
      const mock = (window as unknown as { __kilnMock: { planCommand: (cmd: string, plan: unknown) => void; emit: (name: string, event: unknown) => void } }).__kilnMock;
      mock.planCommand("game_status", { error: { code: "io", message: "Cannot check this install" } });
      mock.planCommand("game_status", { gate: "state-readable" });
      mock.emit("kiln://game", { gameId: "client-steam", kind: "stopped" }); // a change without a status: the launcher reads again
    });
    await expect(verdict).toHaveCount(0);
    if (where === "Settings") await expect(row).toContainText("Cannot check this install");
    await page.evaluate(() => (window as unknown as { __kilnMock: { openGate: (name: string) => void } }).__kilnMock.openGate("state-readable"));
    await expect(verdict).toBeVisible();
    await expect(row.getByText("Cannot check this install")).toHaveCount(0);
  });
}

test("a failed boot refresh retires the previous safe idle warning until a current read succeeds", async ({ page }) => {
  const safeIdle = "Previous boot definitions missing";
  const panel = await open(page, "client", { boot: { ...holds.boot, safeIdle, hooks: false },
    capabilities: { ...holds.capabilities, safeIdle, hooks: false } });
  await expect(panel).toContainText(safeIdle);
  await expect(page.locator(".k-head-state")).toContainText("Safe idle");
  await page.evaluate((fixture) => {
    const mock = (window as unknown as { __kilnMock: {
      planCommand: (cmd: string, plan: unknown) => void;
      setBuildFeatures: (f: unknown) => void;
    } }).__kilnMock;
    mock.planCommand("launch_state", { error: { code: "io", message: "Cannot read this boot" } });
    mock.planCommand("launch_state", { gate: "boot-readable" });
    mock.setBuildFeatures(fixture);
  }, reservedOnly);
  await expect(panel).toContainText("Cannot read this boot");
  await expect(page.getByText(safeIdle, { exact: false })).toHaveCount(0);
  await expect(page.locator(".k-head-state")).not.toContainText("Safe idle");
  await page.evaluate(() => (window as unknown as { __kilnMock: { openGate: (name: string) => void } }).__kilnMock.openGate("boot-readable"));
  await expect(panel).toContainText("Not in this version");
  await expect(panel).not.toContainText("Cannot read this boot");
});

test("a pushed server status replaces a failed poll and its old build pack", async ({ page }) => {
  const panel = await open(page, "server", reservedOnly);
  await expect(panel).toContainText("0 features off");
  const pack = page.getByTestId("build-pack-used");
  await page.evaluate(async () => {
    const mock = (window as unknown as { __kilnMock: {
      planCommand: (cmd: string, plan: unknown) => void;
      emit: (name: string, event: unknown) => void;
    } }).__kilnMock;
    const api = await import("/src/api/commands.ts");
    const status = await api.serverStatus("lab");
    mock.planCommand("server_status", { error: { code: "io", message: "Cannot refresh this server" } });
    mock.planCommand("server_status", { gate: "old-poll", result: status });
    mock.emit("kiln://server", { serverId: "lab", status: { ...status,
      pack: { used: "old-pack", created: "2026-11-01T00:00:00Z", verified: true, removed: [] } } });
  });
  await expect(pack).toBeVisible();
  await expect(panel).toContainText("Cannot refresh this server");
  await expect(pack).toHaveCount(0);
  // The status event carries a complete new result even while the old poll is retrying.
  await setFixture(page, holds);
  await expect(panel).toContainText("1 feature off");
  await expect(panel).not.toContainText("Cannot refresh this server");
  await expect(panel).not.toContainText("Not in this version");
});

test("Keep running replaces a failed poll, and the poll under way does not bring its notice back", async ({ page }) => {
  const panel = await open(page, "server", reservedOnly);
  await expect(panel).toContainText("0 features off");
  const polls = () => page.evaluate(() => (window as unknown as { __kilnMock: { calls: () => string[] } }).__kilnMock.calls().filter((c) => c === "server_status").length);
  const before = await page.evaluate(async () => {
    const mock = (window as unknown as { __kilnMock: {
      planCommand: (cmd: string, plan: unknown) => void;
      emit: (name: string, event: unknown) => void;
      calls: () => string[];
    } }).__kilnMock;
    const api = await import("/src/api/commands.ts");
    const status = await api.serverStatus("lab");
    const still = { ...status, stillRunning: { pid: status.pid, started: null, why: "noRecord" } };
    mock.planCommand("server_status", { error: { code: "io", message: "Cannot refresh this server" } });
    mock.planCommand("server_status", { gate: "old-poll", result: still });
    mock.planCommand("server_keep_running", { result: status });
    mock.emit("kiln://server", { serverId: "lab", status: still });
    return mock.calls().filter((c) => c === "server_status").length;
  });
  const keep = page.getByRole("button", { name: "Keep running", exact: true });
  await expect(keep).toBeVisible();
  await expect(panel).toContainText("Cannot refresh this server");
  // Keep running reads again after its own answer, so the retry held at "old-poll" must be under way before the click
  await expect.poll(polls).toBeGreaterThanOrEqual(before + 2);
  await keep.click();
  await expect(panel).toContainText("0 features off");
  await expect(panel).not.toContainText("Cannot refresh this server");
  await expect(keep).toHaveCount(0);
  await page.evaluate(async () => {
    (window as unknown as { __kilnMock: { openGate: (name: string) => void } }).__kilnMock.openGate("old-poll");
    await new Promise((done) => setTimeout(done, 250));
  });
  await expect(keep).toHaveCount(0);
});

test("a first server status read that fails says why, and a pushed status replaces it", async ({ page }) => {
  await page.goto("/#/");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await page.waitForFunction(() => !!(window as unknown as { __kilnMock?: unknown }).__kilnMock);
  await page.evaluate(() => {
    const mock = (window as unknown as { __kilnMock: { planCommand: (cmd: string, plan: unknown) => void } }).__kilnMock;
    mock.planCommand("server_status", { error: { code: "io", message: "Cannot read the local server" } });
    // the page reads this server first; the switcher's other servers take some of the waiting answers
    for (let i = 0; i < 8; i++) mock.planCommand("server_status", { gate: "first-status" });
    location.hash = "#/servers/lab/overview";
  });
  const panel = page.getByRole("region", { name: "Build & features", exact: true });
  await expect(panel).toContainText("Cannot read the local server");
  await expect(panel).toContainText("Build status unknown");
  await expect(panel).not.toContainText("features off");
  await expect(panel.locator("summary")).toHaveCount(0);
  await setFixture(page, reservedOnly);
  await expect(panel).toContainText("0 features off");
  await expect(panel).toContainText("Not in this version");
  await expect(panel).not.toContainText("Cannot read the local server");
});

test("a server whose first reads keep failing keeps its panel while it is read again", async ({ page }) => {
  await page.clock.install();
  await page.goto("/#/");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await page.waitForFunction(() => !!(window as unknown as { __kilnMock?: unknown }).__kilnMock);
  await page.evaluate(() => {
    const mock = (window as unknown as { __kilnMock: { planCommand: (cmd: string, plan: unknown) => void } }).__kilnMock;
    for (let i = 0; i < 80; i++) mock.planCommand("server_status", { delay: 200, error: { code: "io", message: "Cannot read the local server" } });
    location.hash = "#/servers/lab/overview";
  });
  const panel = page.getByRole("region", { name: "Build & features", exact: true });
  await expect(panel).toContainText("Cannot read the local server");
  await page.evaluate(() => {
    const w = window as unknown as { __panelGone: number };
    w.__panelGone = 0;
    new MutationObserver(() => { if (!document.querySelector('[aria-label="Build & features"]')) w.__panelGone++; }).observe(document.body, { childList: true, subtree: true });
  });
  await page.clock.runFor(16_000); // the last retry gives up after about 8 s, and the next poll begins 5 s later
  expect(await page.evaluate(() => (window as unknown as { __panelGone: number }).__panelGone)).toBe(0);
  await expect(panel).toContainText("Build status unknown");
  await expect(panel).not.toContainText("features off");
});

test("Play shows both read failures and accepts a new executable check during retries", async ({ page }) => {
  const panel = await open(page, "client", reservedOnly, "new");
  await expect(panel).toContainText("0 features off");
  await page.evaluate(() => {
    const mock = (window as unknown as { __kilnMock: {
      planCommand: (cmd: string, plan: unknown) => void;
      emit: (name: string, event: unknown) => void;
    } }).__kilnMock;
    for (const [cmd, message] of [["launch_state", "Cannot read this boot"], ["game_status", "Cannot check this install"]]) {
      mock.planCommand(cmd, { error: { code: "io", message } });
      mock.planCommand(cmd, { gate: cmd });
    }
    mock.emit("kiln://game", { gameId: "client-steam", kind: "boot" });
  });
  await panel.getByRole("button").click();
  await expect(panel).toContainText("Build status unknown");
  await expect(panel).toContainText("Cannot read this boot");
  await expect(panel).toContainText("Cannot check this install");
  await expect(panel.locator("summary")).toHaveCount(0);
  await page.evaluate((fixture) => {
    const mock = (window as unknown as { __kilnMock: {
      setBuildFeatures: (f: unknown) => void;
      openGate: (name: string) => void;
    } }).__kilnMock;
    mock.setBuildFeatures(fixture);
    mock.openGate("launch_state");
  }, unverified);
  await expect(panel).toContainText("1 feature off");
  await expect(panel).toContainText("Unverified");
  await expect(panel).not.toContainText("Cannot");
  await expect(page.getByTestId("unknown-build")).toBeVisible();
});

test.describe("Windows panel goldens (new baselines only)", () => {
  test.skip(process.platform !== "win32", "captured by the Windows runner");
  test("server grouped, collapsed and expanded", async ({ page }) => {
    const panel = await open(page, "server", dedicated);
    await expect(panel).toContainText("3 features off");
    await page.evaluate(() => document.fonts.ready);
    await expect(panel).toHaveScreenshot("server-grouped-collapsed.png", { animations: "disabled" });
    for (const summary of await panel.locator("summary").all()) await summary.click();
    await expect(panel).toHaveScreenshot("server-grouped-expanded.png", { animations: "disabled" });
  });
  test("server starting without a current report", async ({ page }) => {
    const panel = await open(page, "server", { ...dedicated, stale: true, serverState: "starting" });
    await expect(panel).toContainText("Kiln has not reported this run’s features.");
    await page.evaluate(() => document.fonts.ready);
    await expect(panel).toHaveScreenshot("server-waiting.png", { animations: "disabled" });
  });
  test("Play without wrong-side rows", async ({ page }) => {
    const panel = await open(page, "client", holds);
    await panel.locator("summary").click();
    await page.evaluate(() => document.fonts.ready);
    // the panel has no background of its own, and on Play the fire (Stage.tsx's WebGL canvas) moves behind it: 3-7
    // pixels differed in 2 of 8 runs on win1. Hidden here only, so the golden compares the panel.
    await page.addStyleTag({ content: ".k-stage-gl { visibility: hidden !important; }" });
    await expect(panel).toHaveScreenshot("play-holds.png", { animations: "disabled" });
  });
});
