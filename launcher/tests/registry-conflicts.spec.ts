import { expect, test, type Page } from "@playwright/test";
import { emptyRegistryFixture, gateRegistryFixture, registryFixture } from "./fixtures/registryReport";
import verified from "../unit/fixtures/partial-mode/verified.json" with { type: "json" };

async function report(page: Page, value: unknown, error = false, heading = "Registry conflicts") {
  await page.route("**/src/registry/mock.ts*", route => route.fulfill({
    contentType: "application/javascript",
    body: `export async function readMockRegistryReport() { ${error ? 'throw new Error("fixture: report unreadable")' : `return ${JSON.stringify(value === null ? null : typeof value === "string" ? value : JSON.stringify(value))}`}; }
export async function mockRegistryRollback(o) { return { plan: null, previous: null, rollback: null, pending: null, target: null, changes: [], changesUnknown: null, blocked: "fixture: no plans", dryRun: o.dryRun, wrote: false, cleared: o.clear ? false : null }; }
const optIns = {};
export async function mockRegistryReplayOptIns() { return { ...optIns }; }
export async function mockRegistryReplayOpt(who, on) { optIns[who] = on; return { ...optIns }; }`,
  }));
  await page.goto("/#/conflicts");
  await expect(page.getByRole("heading", { name: heading, exact: true })).toBeVisible();
}

test("missing report is explicit and reachable from launcher navigation", async ({ page }) => {
  await report(page, null);
  await expect(page.getByText("No registry report yet", { exact: true })).toBeVisible();
  await page.getByRole("link", { name: "Conflicts", exact: true }).click();
  await expect(page).toHaveURL(/#\/conflicts$/);
});

test("a live capability conflict names the module even without a registry report", async ({ page }) => {
  await report(page, null);
  const card = page.getByTestId("capability-conflicts");
  await expect(page.getByText("No registry report yet", { exact: true })).toBeVisible();
  await expect(card).toHaveCount(0);
  const conflict = { name: "tools.preview", state: "unavailable", reason: "conflict", source: "service:kiln-tools.dll",
    reasonText: "symbol tools/MaterialPreview: changed by find.dll [greeneye/find/find.dll] (hooked or patched by someone else); Kiln does not put its own hook over it" };
  const setBoot = (stale: boolean) => page.evaluate((fixture) => {
    (window as unknown as { __kilnMock: { setBuildFeatures: (f: unknown) => void } }).__kilnMock.setBuildFeatures(fixture);
  }, { ...verified, stale, capabilities: { ...verified.capabilities, capabilities: [...verified.capabilities.capabilities, conflict] } });
  await setBoot(false);
  await expect(card.getByTestId("capability-conflict")).toHaveCount(1);
  await expect(card.getByText("Changed by find.dll", { exact: true })).toBeVisible();
  await expect(card).toContainText("tools.preview");
  await expect(card).toContainText("tools/MaterialPreview");
  await expect(card).toContainText("greeneye/find/find.dll");
  await setBoot(true);
  await page.getByRole("button", { name: "Refresh report" }).click();
  await expect(card).toHaveCount(0);

  // A failed refetch retains the previous successful result in the query cache.
  await setBoot(false);
  await expect(card).toHaveCount(1);
  await page.evaluate(() => {
    const mock = (window as unknown as { __kilnMock: { planCommand: (cmd: string, plan: unknown) => void } }).__kilnMock;
    mock.planCommand("launch_state", { error: { code: "io", message: "Cannot read this launch" } });
    mock.planCommand("launch_state", { gate: "launch-readable" });
  });
  await page.getByRole("button", { name: "Refresh report" }).click();
  await expect(card).toHaveCount(0);
  await page.evaluate(() => (window as unknown as { __kilnMock: { openGate: (name: string) => void } }).__kilnMock.openGate("launch-readable"));
  await expect(card).toHaveCount(1); // the next successful read restores the current conflict
});

test("shows base, ordered owners and operations, winner, certainty and refusal reasons", async ({ page }) => {
  await report(page, registryFixture());
  await expect(page.getByRole("heading", { name: "Refused edits" })).toBeVisible();
  // the RestartRequired row is in the refused list, and in the restart card above it too
  await expect(page.locator(".registry-line").filter({ hasText: /RestartRequired: balance.levelCap/ })).toHaveCount(2);
  await expect(page.getByText("Unproven: items.maxStack (no verified mapping for this build)", { exact: true })).toBeVisible();
  await expect(page.getByText("Best-effort drift", { exact: true }).first()).toBeVisible();
  await expect(page.getByText("Certain", { exact: true }).first()).toBeVisible();
  const field = page.locator(".registry-field").first();
  await field.locator("summary").click();
  await expect(field).toContainText("Base origin: archive");
  await expect(field).toContainText('"mul":2');
  await expect(field).toContainText("Winner: stacker");
  const owners = field.locator("ol li");
  await expect(owners.nth(0)).toContainText("earlier");
  await expect(owners.nth(1)).toContainText("stacker");
  await page.getByRole("button", { name: "Refresh report" }).click();
  await expect(page.getByRole("heading", { name: "Refused edits" })).toBeVisible();
});

test("edits that wait for a restart come first, with their count, mod and field", async ({ page }) => {
  await report(page, { ...registryFixture(), counts: { ...registryFixture().counts, restartRequired: 3 } });
  await expect(page.getByRole("heading", { name: "Waits for a restart" })).toBeVisible();
  await expect(page.getByText("3 registry edits wait for a restart", { exact: true })).toBeVisible();
  await expect(page.getByText("2 more are not shown here: state/registry.json lists every one.", { exact: true })).toBeVisible();
  const row = page.getByTestId("registry-restart-row");
  await expect(row).toHaveCount(1);
  await expect(row).toContainText("late");
  await expect(row).toContainText("balance · levelCap");
  await expect(row).toContainText("RestartRequired: balance.levelCap is read at game start");
});

test("without edits that wait for a restart there is no restart card", async ({ page }) => {
  await report(page, { ...registryFixture(), refused: [registryFixture().refused[1]], counts: { ...registryFixture().counts, refused: 1, restartRequired: 0 } });
  await expect(page.getByRole("heading", { name: "Refused edits" })).toBeVisible();
  await expect(page.getByRole("heading", { name: "Waits for a restart" })).toHaveCount(0);
});

test("empty snapshot is different from a missing report", async ({ page }) => {
  await report(page, emptyRegistryFixture());
  await expect(page.getByText("No registry edits in this snapshot", { exact: true })).toBeVisible();
  await expect(page.getByText("Base origin: live", { exact: true })).toBeVisible();
});

test("previous snapshot remains readable but is clearly stale", async ({ page }) => {
  await report(page, { ...registryFixture(), written: "2020-01-01T00:00:00Z" });
  await expect(page.getByText("Stale snapshot", { exact: true })).toBeVisible();
  await expect(page.locator(".registry-field")).toHaveCount(1);
});

test("read errors have an explicit retryable state", async ({ page }) => {
  await report(page, null, true);
  await expect(page.getByText("Registry report unavailable", { exact: true })).toBeVisible();
  await expect(page.getByRole("button", { name: "Refresh report" })).toBeEnabled();
});

test("malformed reports cannot crash the page", async ({ page }) => {
  await report(page, '{"format":1,"fields":[null]}');
  await expect(page.getByText("Registry report unavailable", { exact: true })).toBeVisible();
  await expect(page.getByRole("link", { name: "Play", exact: true })).toBeVisible();
});

test("hostile text is escaped and raw paths and addresses stay hidden", async ({ page }) => {
  const r = registryFixture();
  r.refused[0].reason = '<img src=x onerror="window.registryInjected=true">';
  await report(page, { ...r, fields: [{ ...r.fields[0], raw: true, field: "SecretSetup.Offset" }], regmap: { ...r.regmap, record: "0xDEADBEEF" } });
  await expect(page.getByText(r.refused[0].reason, { exact: true })).toBeVisible();
  expect(await page.evaluate(() => (window as Window & { registryInjected?: boolean }).registryInjected)).toBeUndefined();
  await expect(page.locator(".registry-conflicts img")).toHaveCount(0);
  await expect(page.locator(".registry-conflicts")).not.toContainText("SecretSetup");
  await expect(page.locator(".registry-conflicts")).not.toContainText("DEADBEEF");
});

test("huge report is rejected without hanging navigation", async ({ page }) => {
  await report(page, " ".repeat(8 * 1024 * 1024 + 1));
  await expect(page.getByText("Registry report unavailable", { exact: true })).toBeVisible();
  await expect(page.getByText(/8 MiB/)).toBeVisible();
  await page.getByRole("link", { name: "Play", exact: true }).click();
  await expect(page).toHaveURL(/#\/$/);
});

test("a list-element writer shows the element it changed", async ({ page }) => {
  const r = registryFixture();
  const row = { ...r.fields[0], registry: "drops", id: "game:fixture_drops", field: "entries",
    writers: [{ kind: "registry", mod: "loot", stage: "alter", n: 0, element: "entries[3].chance", op: { set: 0.5 }, value: 0.5, certainty: "certain" }] };
  await report(page, { ...r, fields: [row] });
  const field = page.locator(".registry-field").first();
  await field.locator("summary").click();
  await expect(field).toContainText("Element: entries[3].chance");
});

test("writer-only truncation still marks the report partial", async ({ page }) => {
  const r = registryFixture();
  await report(page, { ...r, fields: [{ ...r.fields[0], writersLeftOut: 3 }], truncated: { ...r.truncated, writers: 3 } });
  await expect(page.getByText("Partial report", { exact: true })).toBeVisible();
  await expect(page.getByText(/3 earlier writers were left out of the writer chains/)).toBeVisible();
  await expect(page.locator(".registry-field summary")).toContainText("3 earlier writers omitted");
});

test("long field lists paginate, filter and disclose native omissions", async ({ page }) => {
  const r = registryFixture();
  await report(page, { ...r, fields: Array.from({ length: 30 }, (_, i) => ({ ...r.fields[0], id: `game:fixture_${i}` })), truncated: { ...r.truncated, fields: 20 } });
  await expect(page.getByText("Partial report", { exact: true })).toBeVisible();
  await expect(page.locator(".registry-field")).toHaveCount(25);
  await page.getByRole("button", { name: "Next", exact: true }).click();
  await expect(page.locator(".registry-field")).toHaveCount(5);
  await page.getByRole("textbox", { name: "Filter fields or owners" }).fill("fixture_29");
  await expect(page.locator(".registry-field")).toHaveCount(1);
  await expect(page.locator(".registry-field")).toContainText("game:fixture_29");
  await page.getByRole("textbox", { name: "Filter fields or owners" }).fill("not-present");
  await expect(page.getByText("No displayed fields match this filter.", { exact: true })).toBeVisible();
});

test("names archive-writer packages from kiln-eml's journal and labels drift best effort", async ({ page }) => {
  const r = registryFixture();
  const row = { ...r.fields[0], writers: [
    { kind: "archiveWriter", who: "shroudforge:betterstacks", value: 10, certainty: "named" },
    { kind: "drift", who: "outside Kiln (best effort; suspects: xhl-core.dll)", op: 12, value: 12, certainty: "bestEffort" },
    { kind: "registry", mod: "stacker", stage: "alter", n: 0, op: { mul: 2 }, value: 24, certainty: "certain" },
  ], result: 24 };
  const conflicts = [{ registry: "items", id: "game:fixture_stack", field: "items[game:fixture_stack].maxStack", kind: "composedOn", winner: "stacker",
    loser: "shroudforge:betterstacks", certainty: "named",
    text: "items[game:fixture_stack].maxStack: betterstacks (ShroudForge package) wrote this entry in the game's archive before Kiln; stacker's edit wins (D1): 10 -> 20" }];
  await report(page, { ...r, base: { origin: "live", writer: "kiln-eml", journal: { state: "read", packages: 1, entries: 1, truncated: false } },
    fields: [row], conflicts, counts: { ...r.counts, conflicts: 1 } });
  await expect(page.getByText("Archive-writer packages named from kiln-eml's change journal: 1 packages, 1 entries (named on the fields they changed, on recipes and loot by their element; an older journal names ShroudForge packages per entry, on items, drops and balance only).", { exact: true })).toBeVisible();
  await expect(page.getByText(/betterstacks \(ShroudForge package\) wrote this entry in the game's archive before Kiln; stacker's edit wins \(D1\)/)).toBeVisible();
  await expect(page.getByText("Named from journal", { exact: true }).first()).toBeVisible();
  const field = page.locator(".registry-field").first();
  await field.locator("summary").click();
  const owners = field.locator("ol li");
  await expect(owners.nth(0)).toContainText("betterstacks (ShroudForge package)");
  await expect(owners.nth(0)).toContainText("Wrote this entry before Kiln (archive)");
  await expect(owners.nth(0)).toContainText("Named from journal");
  await expect(owners.nth(0)).toContainText("Operation: Not known (kiln-eml's journal names the entry this package wrote, not this field)");
  await expect(owners.nth(1)).toContainText("outside Kiln (best effort; suspects: xhl-core.dll)");
  await expect(owners.nth(1)).toContainText("Changed outside Kiln");
  await expect(owners.nth(1)).toContainText("Best-effort drift");
  await expect(owners.nth(2)).toContainText("stacker");
});

test("an EML mod named from its pass's journal on the field it wrote (0.2.0-dev.31.18)", async ({ page }) => {
  const r = registryFixture();
  const row = { ...r.fields[0], writers: [
    { kind: "archiveWriter", who: "eml:betterstacks", value: 10, certainty: "named", named: "field" },
    { kind: "registry", mod: "stacker", stage: "alter", n: 0, op: { mul: 2 }, value: 20, certainty: "certain" },
  ], result: 20 };
  const conflicts = [{ registry: "items", id: "game:fixture_stack", field: "items[game:fixture_stack].maxStack", kind: "composedOn", winner: "stacker",
    loser: "eml:betterstacks", certainty: "named",
    text: "items[game:fixture_stack].maxStack: betterstacks (EML package) wrote this field in the game's archive before Kiln; stacker's edit wins (D1): 10 -> 20" }];
  await report(page, { ...r, base: { origin: "live", writer: "none", journal: { state: "read", packages: 1, entries: 1, truncated: false } },
    fields: [row], conflicts, counts: { ...r.counts, conflicts: 1 } });
  await expect(page.getByText(/betterstacks \(EML package\) wrote this field in the game's archive before Kiln; stacker's edit wins \(D1\)/)).toBeVisible();
  const field = page.locator(".registry-field").first();
  await field.locator("summary").click();
  const owners = field.locator("ol li");
  await expect(owners.nth(0)).toContainText("betterstacks (EML package)");
  await expect(owners.nth(0)).toContainText("Wrote this field before Kiln (archive)");
  await expect(owners.nth(0)).toContainText("Operation: Not known (kiln-eml's journal names this field as written by this package, not the value)");
});

test("a start whose archive writer keeps no journal says its packages are not named", async ({ page }) => {
  await report(page, { ...registryFixture(), base: { origin: "live", writer: "shroudforge-hosted",
    journal: { state: "none", packages: 0, entries: 0, truncated: false, text: "hosted ShroudForge keeps no change journal" } } });
  await expect(page.getByText("Archive-writer packages are not named in this start: hosted ShroudForge keeps no change journal", { exact: true })).toBeVisible();
});

test("hosted ShroudForge's journal, a replayed package's stand-in writer and the effect replay lines", async ({ page }) => {
  const r = registryFixture();
  const row = { ...r.fields[0], writers: [
    { kind: "archiveWriter", who: "shroudforge:betterstacks", value: 10, certainty: "named", named: "field" },
    { kind: "registry", mod: "replay.sf.betterstacks", stage: "alter", n: 0, standIn: true, op: 33, value: 33, certainty: "certain" },
    { kind: "registry", mod: "stacker", stage: "alter", n: 0, op: { mul: 2 }, value: 66, certainty: "certain" },
  ], result: 66, winner: "stacker" };
  await report(page, { ...r, base: { origin: "live", writer: "shroudforge-hosted", journal: { state: "read", packages: 1, entries: 1, truncated: false, writer: "shroudforge" } },
    fields: [row], replay: [
      { who: "shroudforge:betterstacks", state: "replayed", text: "its Lua was not applied on this game build (boom); its effect recorded on build 0123abcd is replayed through the registry: 1 field(s)", fields: 1, recordedOn: "0123abcd" },
    ] });
  await expect(page.getByText("Archive-writer packages named from hosted ShroudForge's change journal: 1 packages, 1 entries (named on the fields they changed, on recipes and loot by their element).", { exact: true })).toBeVisible();
  await expect(page.getByTestId("registry-replay")).toHaveText("Effect replay, betterstacks (ShroudForge package): replayed. its Lua was not applied on this game build (boom); its effect recorded on build 0123abcd is replayed through the registry: 1 field(s)");
  const field = page.locator(".registry-field").first();
  await field.locator("summary").click();
  await expect(field.getByText("betterstacks (ShroudForge package, replayed from its recorded effect)", { exact: true })).toBeVisible();
});

// review-j3: the effect replay card's toggle per package writes the opt-in file (the browser mock here; the Tauri command
// is kiln_manage::registry_plan::set_replay_opt_in, the one kilnctl registry replay --opt-in|--opt-out calls)
test("the effect replay card opts a package in and out", async ({ page }) => {
  const r = registryFixture();
  await report(page, { ...r, replay: [
    { who: "shroudforge:betterstacks", state: "recorded", text: "its Lua ran this start: its effect is recorded (1 field(s)), replayable after a game update", fields: 1, optIn: false, mod: "replay.sf.betterstacks" },
  ] });
  const card = page.getByTestId("registry-replay-card");
  await expect(card.getByText("Effect replay", { exact: true })).toBeVisible();
  const toggle = card.getByRole("switch", { name: "Replay shroudforge:betterstacks after a game update" });
  await expect(toggle).not.toBeChecked();
  // the splash gone and the file's opt-ins read (the switch is enabled then), as chain-order.spec.ts waits; the switch's track
  // lies over its input, so it is clicked as community-posts.spec.ts clicks one
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await expect(toggle).toBeEnabled();
  await toggle.click({ force: true });
  await expect(toggle).toBeChecked();
  await expect(card.getByTestId("registry-replay-saved")).toHaveText("Saved. The next start reads it.");
  await expect(toggle).toBeEnabled();
  await toggle.click({ force: true });
  await expect(toggle).not.toBeChecked();
});

test("the Gate's sections: live values and removed mods, events and actions, raw memory without its place, loaders, assets, declared registries", async ({ page }) => {
  await report(page, gateRegistryFixture());
  const live = page.getByTestId("registry-live");
  await expect(live.getByRole("heading", { name: "Live values" })).toBeVisible();
  await expect(live).toContainText("Holds: 2 (mods: 1)");
  await expect(page.getByTestId("registry-live-row").first()).toContainText("staminapin · hold: at least, every step · new SDK · keys: 2 · when removed: kept");
  await expect(page.getByTestId("registry-removal").nth(1)).toContainText("left as it is: the game or another writer changed it");
  await expect(page.getByTestId("registry-events")).toContainText("e1: writes 2 · overridden 1 times by e2");
  await expect(page.getByTestId("registry-events")).toContainText("oldcombat: calls 5 · by an older API, at once: 5");
  const raw = page.getByTestId("registry-raw");
  await expect(raw).toContainText("nativetick: memory write · old SDK · data");
  await expect(raw).not.toContainText("secretTickRate");
  await expect(raw).not.toContainText("DEADBEEF");
  await expect(page.getByTestId("registry-loaders")).toContainText("shroudlink: installed beside Kiln · best effort");
  await expect(page.getByTestId("registry-assets")).toContainText("retexture · new SDK · served");
  await expect(page.getByTestId("registry-declared")).toContainText("mymod:quests 1.0.0 · declared by mymod");
  // a definitions field with old-SDK layers below a new-SDK one shows both values of the game-based op
  const field = page.locator(".registry-field").filter({ hasText: "game:fixture_logs" });
  await field.locator("summary").click();
  await expect(field.getByTestId("registry-mixed")).toBeVisible();
  await expect(field.getByTestId("registry-stacked")).toContainText("Computed on the game's 250; 2000 had it stacked on the value beneath");
});

// the gameFunctions registry's card (kiln.gate.functions): its counts and override conflicts by the function's name, never a
// symbol or an address; the conflict's kind is a translated word, not the report's token
function gameFunctionsFixture() {
  return { ...gateRegistryFixture(), gameFunctions: { format: 1,
    counts: { registered: 564, resolved: 500, hooked: 40, subscribers: 61, overrides: 2, conflicts: 1, calls: 3, faults: 0 },
    functions: [{ id: "items.getItemVolume", stableId: 3539501, displayName: "Get Item Volume", symbol: "items/GetItemVolume", rva: "0x1234abcd",
      capability: "items.volume", side: "both", stability: "advanced", state: "hooked", hooked: true, calls: 3, faults: 0,
      subscribers: [{ owner: "bigcan", phase: "override", priority: 0, label: "items.getItemVolume" },
        { owner: "smallcan", phase: "override", priority: 0, label: "items.getItemVolume" }] }],
    conflicts: [{ function: "items.getItemVolume", displayName: "Get Item Volume", symbol: "items/GetItemVolume", kind: "override",
      winner: "smallcan", winnerLabel: "items.getItemVolume", losers: [{ owner: "bigcan", label: "items.getItemVolume" }] }] } };
}

test("the game functions card: counts, an override conflict by the function's name, no symbol or address", async ({ page }) => {
  await report(page, gameFunctionsFixture());
  const card = page.getByTestId("registry-game-functions");
  await expect(card.getByRole("heading", { name: "Game functions" })).toBeVisible();
  await expect(card).toContainText("Registered: 564 · hooked: 40 · subscribers: 61 · conflicts: 1");
  const row = page.getByTestId("registry-game-function-conflict");
  await expect(row).toHaveCount(1);
  await expect(row.getByTestId("registry-name")).toHaveText("Get Item Volume");
  await expect(row).toContainText("smallcan overrides bigcan");
  await expect(row).toContainText("override");
  await expect(card).not.toContainText("items/GetItemVolume");
  await expect(card).not.toContainText("0x1234abcd");
});

test("the game functions card in German says the conflict's kind in German", async ({ page }) => {
  await page.addInitScript(() => Object.defineProperty(navigator, "languages", { get: () => ["de"] }));
  await report(page, gameFunctionsFixture(), false, "Registerkonflikte");
  const row = page.getByTestId("registry-game-function-conflict");
  await expect(row).toContainText("Überschreibung");
  await expect(row).toContainText("smallcan überschreibt bigcan");
  await expect(row).not.toContainText(/\boverride\b/);
});

test("a report without the Gate shows no Gate sections", async ({ page }) => {
  await report(page, registryFixture());
  await expect(page.getByRole("heading", { name: "Refused edits" })).toBeVisible();
  await expect(page.getByTestId("registry-live")).toHaveCount(0);
  await expect(page.getByTestId("registry-raw")).toHaveCount(0);
});

// dev.32 (owner 11-29, option A, and the 10:20 pm rule): a row shows its entry's name (registry.json "displayName") and the facts,
// never an id line under the name; the id is on a hover (title) and in the raw-id view (Show Kiln ids); the search finds a row by
// its name or its id. A report without names shows the ids as before.
test("rows show their entries' names, the id on a hover or with Show Kiln ids, and the search finds either", async ({ page }) => {
  const r = registryFixture();
  await report(page, {
    ...r,
    fields: r.fields.map(f => ({ ...f, displayName: "Fixture Stack", displayNameSource: "game" })),
    conflicts: r.conflicts.map(c => ({ ...c, displayName: "Fixture Stack", displayNameSource: "game" })),
    refused: [{ ...r.refused[0], id: "game:balance", displayName: "Balance", displayNameSource: "derived" }, r.refused[1]],
    added: [{ registry: "items", id: "blades:edge", state: "registered", mod: "blades", displayName: "Keen Edge", displayNameSource: "mod" }],
    counts: { ...r.counts, added: 1 },
  });
  const summary = page.locator(".registry-field summary").first();
  await expect(summary).toContainText("items · Fixture Stack · maxStack");
  await expect(summary).not.toContainText("game:fixture_stack");
  await expect(summary.getByTestId("registry-name")).toHaveAttribute("title", "game:fixture_stack");
  const conflict = page.locator(".registry-line").filter({ hasText: "stacker composes on earlier" });
  await expect(conflict.locator("strong").first()).toHaveText("items · Fixture Stack · maxStack");
  await expect(conflict).not.toContainText("game:fixture_stack");
  const restart = page.getByTestId("registry-restart-row");
  await expect(restart).toContainText("balance · Balance · levelCap");
  await expect(restart.getByTestId("registry-name")).toHaveAttribute("title", "game:balance");
  const entries = page.locator(".registry-line").filter({ hasText: "Keen Edge" });
  await expect(entries).toHaveCount(1);
  await expect(entries).not.toContainText("blades:edge");
  // the search: by the id (on a hover only) and by the name
  const filter = page.getByRole("textbox", { name: "Filter fields or owners" });
  await filter.fill("fixture_stack");
  await expect(page.locator(".registry-field")).toHaveCount(1);
  await filter.fill("fixture stack");
  await expect(page.locator(".registry-field")).toHaveCount(1);
  await filter.fill("not-present");
  await expect(page.locator(".registry-field")).toHaveCount(0);
  await filter.fill("");
  // the raw-id view
  await page.locator("label.k-toggle").filter({ hasText: "Show Kiln ids" }).click();
  await expect(page.getByRole("switch", { name: "Show Kiln ids" })).toBeChecked();
  await expect(summary).toContainText("items · game:fixture_stack · maxStack");
  await expect(summary).not.toContainText("Fixture Stack");
  await expect(conflict.locator("strong").first()).toHaveText("items[game:fixture_stack].maxStack");
  await expect(restart).toContainText("balance · game:balance · levelCap");
  await expect(page.locator(".registry-line").filter({ hasText: "blades:edge" })).toHaveCount(1);
});

test("a report without names shows the ids as before", async ({ page }) => {
  await report(page, registryFixture());
  const summary = page.locator(".registry-field summary").first();
  await expect(summary).toContainText("items · game:fixture_stack · maxStack");
  await expect(page.getByTestId("registry-name")).toHaveCount(0);
  await expect(page.locator(".registry-line").filter({ hasText: "stacker composes on earlier" }).locator("strong").first())
    .toHaveText("items[game:fixture_stack].maxStack");
});
