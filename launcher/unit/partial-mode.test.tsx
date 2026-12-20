import { expect, test } from "bun:test";
import { QueryClient, QueryObserver } from "@tanstack/react-query";
import Ajv2020 from "ajv/dist/2020";
import addFormats from "ajv-formats";
import common from "../../schema/common.schema.json";
import capabilitySchema from "../../schema/state-capabilities.schema.json";
import { renderToStaticMarkup } from "react-dom/server";
import verified from "./fixtures/partial-mode/verified.json";
import builds from "./fixtures/partial-mode/builds.json";
import unverified from "./fixtures/partial-mode/unverified.json";
import holds from "./fixtures/partial-mode/holds.json";
import missing from "./fixtures/partial-mode/missing.json";
import dedicated from "./fixtures/partial-mode/dedicated.json";
import reserved from "./fixtures/partial-mode/reserved.json";
import * as partialModes from "../src/shell/partialMode";
import { featureDisplayName, partialMode } from "../src/shell/partialMode";
import { BuildFeatures } from "../src/components/BuildFeatures";
import type { BootJson, CapabilitiesJson, ServerStatus } from "../src/api/commands";
import { acceptStatus } from "../src/api/hooks";
import { flatten, placeholders } from "../src/i18n/format";
import en from "../src/i18n/en.json";
import { readdirSync, readFileSync } from "node:fs";

const view = (f: typeof verified | typeof missing) => partialMode(f.boot as BootJson, f.capabilities as CapabilitiesJson | null);

test("verified, unverified, verified with holds, and missing snapshots", () => {
  expect(view(verified)).toMatchObject({ state: "verified", off: [], pending: 0 });
  expect(view(unverified)).toMatchObject({ state: "unverified", pending: 1 });
  expect(view(holds)).toMatchObject({ state: "holds", pending: 1 });
  expect(view(holds).off.map((r) => r.name)).toEqual(["terrain.carve"]);
  expect(view(missing)).toMatchObject({ state: "verified", off: null });
  expect(partialMode(null, null)).toMatchObject({ state: "unknown", off: null });
});

test("mismatched run, side, executable, or older capabilities never say zero off", () => {
  for (const change of [{ pid: 1 }, { side: "server" }, { exe: { sha256: "b".repeat(64), verified: true } },
    { written: "2026-12-03T15:00:00Z" }, { format: 2 }, { kiln: "old" }]) {
    expect(partialMode(verified.boot as BootJson, { ...verified.capabilities, ...change } as CapabilitiesJson).off).toBeNull();
  }
});

test("a future-format or unidentified boot cannot certify a build", () => {
  expect(partialMode({ ...verified.boot, format: 2 } as BootJson, null).state).toBe("unknown");
  expect(partialMode({ ...verified.boot, exe: { verified: true } } as BootJson, null).state).toBe("unknown");
});

test("safe idle and an empty runtime reason remain readable", () => {
  const boot = { ...holds.boot, hooks: false, safeIdle: "Unverified build policy" };
  const caps = { ...holds.capabilities, hooks: false, safeIdle: "Unverified build policy",
    capabilities: [{ name: "terrain.carve", state: "unavailable", reason: "policy", reasonText: "", source: "core" }] };
  const html = renderToStaticMarkup(<BuildFeatures view={partialMode(boot as BootJson, caps as CapabilitiesJson)} />);
  expect(html).toContain("Hooks are off: Unverified build policy");
  expect(html).toContain("Kiln gave no explanation (reason: policy).");
});

test("current install identity wins over a stale boot after an update", () => {
  expect(partialMode(verified.boot as BootJson, verified.capabilities as CapabilitiesJson,
    { sha256: "b".repeat(64), known: false })).toMatchObject({ state: "unverified", off: null });
  expect(partialMode(null, null, { sha256: "a".repeat(64), known: true })).toMatchObject({ state: "verified", off: null });
});

test("unknown row states fail closed; pending is not counted as off", () => {
  const caps = { ...holds.capabilities, capabilities: [...holds.capabilities.capabilities,
    { name: "future.row", state: "future", reason: "other-42", reasonText: "A future reason", source: "core" }] };
  expect(partialMode(holds.boot as BootJson, caps as CapabilitiesJson).off?.length).toBe(2);
});

test("compact accessible disclosure names features and preserves the runtime reason", () => {
  const html = renderToStaticMarkup(<BuildFeatures view={view(holds)} />);
  expect(html).toContain("Verified with holds");
  expect(html).toContain("1 feature off");
  expect(html).toContain("<details");
  expect(html).toContain("<summary");
  expect(html).toContain("Terrain / Carve");
  expect(html).toContain("This build has no terrain qualification.");
  expect(html).toContain("1 waiting for the session");
  // a running Kiln boot without its report is not told to "start with Kiln"; no current boot is
  const running = renderToStaticMarkup(<BuildFeatures view={view(missing)} />);
  expect(running).toContain("Kiln has not reported this run’s features.");
  expect(running).not.toContain("Start with Kiln");
  expect(renderToStaticMarkup(<BuildFeatures view={partialMode(null, null, { sha256: "a".repeat(64), known: true })} />))
    .toContain("Start with Kiln to see this run’s features.");
  expect(featureDisplayName("ui.entity_screens.chest")).toBe("Ui / Entity screens / Chest");
});

// The shipped sigdb records, read the way kiln_manage::direct::known_in_game reads them: a supported build that lost its
// record (or its verified flag) would show "Unverified" to every player on it.
test.each(builds)("static identity replay: $side $build keeps its record verdict", (build) => {
  const rec = JSON.parse(readFileSync(new URL(`../../sigdb/builds/${build.side}/${build.sha256}.json`, import.meta.url), "utf8"));
  const known = rec.sha256 === build.sha256 && (rec.side === undefined || rec.side === build.side) && rec.verified === true;
  expect(known).toBe(build.verified);
  const boot = { ...verified.boot, side: build.side, exe: { sha256: build.sha256, verified: known } } as BootJson;
  const caps = { ...verified.capabilities, side: build.side, exe: boot.exe } as CapabilitiesJson;
  expect(partialMode(boot, caps, { sha256: build.sha256, known })).toMatchObject({ state: "verified", off: [] });
  expect(partialMode(boot, { ...caps, capabilities: holds.capabilities.capabilities })).toMatchObject({ state: "holds" });
});

test("all 11 languages have the status labels and matching placeholders", () => {
  const base = flatten(en);
  const keys = Object.keys(base).filter((k) => k.startsWith("buildFeatures."));
  expect(keys.length).toBeGreaterThanOrEqual(10);
  const files = readdirSync(new URL("../src/i18n/", import.meta.url)).filter((f) => f.endsWith(".json"));
  expect(files.length).toBe(11);
  for (const file of files) {
    const table = flatten(JSON.parse(readFileSync(new URL(`../src/i18n/${file}`, import.meta.url), "utf8")));
    for (const key of keys) {
      expect(table[key], `${file}: ${key}`).toBeTruthy();
      expect(placeholders(table[key]).sort()).toEqual(placeholders(base[key]).sort());
    }
  }
});

const serverBoot = dedicated.boot as BootJson;
const serverCaps = dedicated.capabilities as CapabilitiesJson;
const serverView = (rows: CapabilitiesJson["capabilities"]) => partialMode(serverBoot, { ...serverCaps, capabilities: rows });

test("a complete status event clears a final error and wins over a late poll", async () => {
  const qc = new QueryClient();
  const queryKey = ["server_status", "lab"] as const;
  const live: ServerStatus = { id: "lab", state: "running", pid: serverBoot.pid, uptimeS: 1, players: 0,
    kiln: serverBoot.kiln, boot: serverBoot, capabilities: serverCaps, endpoint: null };
  const stopped = { ...live, state: "stopped" as const, pid: null, boot: null, capabilities: null };
  qc.setQueryData(queryKey, stopped);
  await expect(qc.fetchQuery({ queryKey, retry: false, queryFn: async () => { throw new Error("offline"); } })).rejects.toThrow("offline");
  acceptStatus(qc, queryKey, live);
  expect(qc.getQueryState(queryKey)).toMatchObject({ data: live, error: null, fetchFailureReason: null, fetchFailureCount: 0 });

  let finish!: (value: ServerStatus) => void;
  const old = new Promise<ServerStatus>((resolve) => { finish = resolve; });
  const poll = qc.fetchQuery({ queryKey, queryFn: () => old });
  acceptStatus(qc, queryKey, stopped);
  finish(live);
  await poll;
  expect(qc.getQueryData(queryKey)).toEqual(stopped);
  qc.clear();
});

test("a status that arrives during a read has that read done again, so neither a newer status nor a newer failure is lost", async () => {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const reads: { id: string; resolve: (value: ServerStatus) => void; reject: (error: unknown) => void }[] = [];
  const key = (id: string) => ["server_status", id] as const;
  const watch = (id: string) => new QueryObserver<ServerStatus>(qc, { queryKey: key(id),
    queryFn: () => new Promise((resolve, reject) => { reads.push({ id, resolve, reject }); }) }).subscribe(() => {});
  const settled = () => new Promise((done) => setTimeout(done, 5));
  const status = (id: string, state: "running" | "stopped"): ServerStatus => ({ id, state, pid: state === "running" ? serverBoot.pid : null, uptimeS: null,
    players: 0, kiln: serverBoot.kiln, boot: state === "running" ? serverBoot : null, capabilities: state === "running" ? serverCaps : null, endpoint: null });
  const leave = [watch("lab"), watch("ember-isles")];
  // an event computed before the read but delivered during it: the read's answer is the newer one
  acceptStatus(qc, key("lab"), status("lab", "running"));
  expect(qc.getQueryData(key("lab"))).toEqual(status("lab", "running"));
  expect(reads.map((r) => r.id)).toEqual(["lab", "ember-isles", "lab"]);
  reads[0].reject(new Error("the read this event replaced"));
  reads[2].resolve(status("lab", "stopped"));
  reads[1].resolve(status("ember-isles", "running")); // the other server's read was left alone
  await settled();
  expect(qc.getQueryState(key("lab"))).toMatchObject({ data: status("lab", "stopped"), error: null, fetchFailureReason: null });
  expect(qc.getQueryData(key("ember-isles"))).toEqual(status("ember-isles", "running"));
  // with no read under way the event is the last word: nothing is read again
  acceptStatus(qc, key("lab"), status("lab", "running"));
  expect(reads).toHaveLength(3);
  // a failure that is still there after the event is shown again
  void qc.refetchQueries({ queryKey: key("lab") });
  acceptStatus(qc, key("lab"), status("lab", "running"));
  expect(reads).toHaveLength(5);
  reads[3].resolve(status("lab", "stopped"));
  reads[4].reject(new Error("offline"));
  await settled();
  expect(partialModes.featureRead(qc.getQueryState(key("lab")) as never)).toEqual({ error: "offline" } as never);
  // nobody looks any more: no read starts, and the next one to look reads first
  void qc.refetchQueries({ queryKey: key("lab") });
  leave.forEach((off) => off());
  acceptStatus(qc, key("lab"), status("lab", "running"));
  expect(reads).toHaveLength(6);
  expect(qc.getQueryState(key("lab"))).toMatchObject({ data: status("lab", "running"), isInvalidated: true, fetchStatus: "idle" });
  qc.clear();
});

test("a dedicated server leads with real gaps, not client-only rows", () => {
  const v = partialMode(serverBoot, serverCaps);
  expect(v.off?.map((r) => r.name)).toEqual(["terrain.carve", "kiln.ui.entitycheck", "ui.real_gap"]);
  expect(v.pending).toBe(1);
  expect(v.otherSide.map((r) => r.name)).toEqual(["client.crosshair", "assets.textures", "kiln.ui", "kiln.ui.values", "ui.values.detail", "ui.confirm"]);
  const html = renderToStaticMarkup(<BuildFeatures view={v} />);
  expect(html).toContain("3 features off");
  expect(html).toContain("Client features (normal on a dedicated server)");
  expect(html.indexOf("3 features off")).toBeLessThan(html.indexOf("1 waiting for the session"));
  expect(html.indexOf("1 waiting for the session")).toBeLessThan(html.indexOf("Client features"));
});

test("normal other-side rows do not change a verified headline to holds", () => {
  const rows = serverCaps.capabilities.filter((r) => ["client.crosshair", "kiln.ui", "ui.confirm"].includes(r.name));
  expect(serverView(rows)).toMatchObject({ state: "verified", off: [], pending: 0, otherSide: rows });
});

test("the client's missing UI services and symbols remain real gaps; wrong-side reverses", () => {
  const caps = { ...serverCaps, side: "client" as const };
  const boot = { ...serverBoot, side: "client" as const };
  expect(partialMode(boot, caps).off?.map((r) => r.name)).toEqual([
    "terrain.carve", "kiln.ui", "kiln.ui.values", "ui.values.detail", "kiln.ui.entitycheck", "ui.real_gap",
  ]);
  const row = { name: "replication.loopback", state: "unavailable", reason: "wrong-side", reasonText: "the loopback harness runs on lab servers", source: "host" };
  const v = partialMode(boot, { ...caps, capabilities: [row] });
  expect(v).toMatchObject({ state: "verified", off: [], otherSide: [row] });
  expect(renderToStaticMarkup(<BuildFeatures view={v} />)).toContain("Server features (normal on a game client)");
});

test("no prefix or English substring guessing, and unknown states/reasons remain off", () => {
  for (const change of [
    { name: "kiln.ui.future" }, { name: "kiln.ui.entitycheck" }, { name: "kiln.ui.ammo" },
    { reason: "faulted" }, { reason: "policy" }, { reason: "other-42" }, { state: "future" },
  ]) {
    const row = { name: "kiln.ui", state: "unavailable", reason: "service-missing", reasonText: "client only", source: "core", ...change };
    expect(serverView([row]).off).toEqual([row]);
  }
  for (const reasonText of ["client only", "client-only", "needs kiln.ui.future", "needs kiln.ui: failed (client only?)", "a client only feature failed"]) {
    const row = { name: "ui.real_gap", state: "unavailable", reason: "symbol-missing", reasonText, source: "sigdb" };
    expect(serverView([row]).off).toEqual([row]);
  }
});

test("format-1 service-missing dependency text uses the exact ServiceCaps grammar", () => {
  for (const reasonText of ["needs kiln.ui", "needs kiln.ui: kiln-ui.dll skipped: kiln_plugin_main returned 3 (unavailable); kiln.log says why",
    "needs kiln.ui.values: service kiln.ui.values v1 did not start (its init said no); kiln.log says why"]) {
    const row = { name: "ui.values.detail", state: "unavailable", reason: "service-missing", reasonText, source: "host" };
    expect(serverView([row]).otherSide).toEqual([row]);
  }
  for (const reasonText of ["needs kiln.ui.future", "needs kiln.ui.entitycheck", "maybe needs kiln.ui", "needs kiln.ui.widgetsBroken"]) {
    const row = { name: "ui.real_gap", state: "unavailable", reason: "service-missing", reasonText, source: "host" };
    expect(serverView([row]).off).toEqual([row]);
  }
});

test("pending and available rows never enter the other-side bucket", () => {
  const rows = ["available", "pending"].map((state) => ({ name: `test.${state}`, state, reason: "wrong-side", reasonText: "", source: "host" }));
  expect(serverView(rows)).toMatchObject({ state: "holds", off: [rows[0]], pending: 1, otherSide: [] });
});

test("server run selection rejects cached boots during a restart, including a reused Wine PID", () => {
  const status = { state: "running" as const, pid: serverBoot.pid, boot: serverBoot, capabilities: serverCaps,
    build: { sha256: serverBoot.exe!.sha256!, known: true } };
  const restart = Date.parse("2026-12-03T17:00:00Z");
  expect(partialModes.serverPartialMode(status, { startedAfter: restart })).toMatchObject({ off: null, live: true, state: "verified" });
  // The old process can rewrite boot.json while shutting down; its start is still the previous run.
  expect(partialModes.serverPartialMode({ ...status, boot: { ...serverBoot, written: "2026-12-03T17:00:03Z" } },
    { startedAfter: restart }).off).toBeNull();
  const boot = { ...serverBoot, started: "2026-12-03T17:00:02Z", written: "2026-12-03T17:00:04Z" };
  const caps = { ...serverCaps, written: "2026-12-03T17:00:05Z" };
  expect(partialModes.serverPartialMode({ ...status, boot, capabilities: caps }, { startedAfter: restart }).off?.length).toBe(3);
  expect(partialModes.serverPartialMode({ ...status, boot, capabilities: serverCaps }, { startedAfter: restart }).off).toBeNull();
});

test("one server panel selection for missing, stopped, wrong-side and platform PID cases", () => {
  const status = { state: "running" as const, pid: 7000, boot: serverBoot, capabilities: serverCaps };
  expect(partialModes.serverPartialMode(status).off?.length).toBe(3); // Linux PID differs from Wine PID
  expect(partialModes.serverPartialMode(status, { onWindows: true }).off).toBeNull();
  expect(partialModes.serverPartialMode({ ...status, pid: serverBoot.pid }, { onWindows: true }).off?.length).toBe(3);
  expect(partialModes.serverPartialMode({ ...status, boot: null })).toMatchObject({ off: null, live: true });
  expect(partialModes.serverPartialMode({ ...status, state: "starting", boot: null })).toMatchObject({ off: null, live: true });
  expect(partialModes.serverPartialMode({ ...status, state: "stopped" })).toMatchObject({ off: null, live: false });
  expect(partialModes.serverPartialMode({ ...status, boot: verified.boot as BootJson })).toMatchObject({ off: null, state: "unknown" });
});

test("Overview owns one panel render site shared by starting and steady states", () => {
  const page = readFileSync(new URL("../src/pages/servers/ServerOverviewPage.tsx", import.meta.url), "utf8");
  expect(page.match(/<BuildFeatures\b/g)?.length).toBe(1);
});

test("second-resolution boot times are conservative at a subsecond restart boundary", () => {
  const startedAfter = Date.parse("2026-12-03T16:00:00.250Z");
  const status = { state: "running" as const, pid: serverBoot.pid, capabilities: { ...serverCaps, written: "2026-12-03T16:00:03Z" },
    boot: { ...serverBoot, started: "2026-12-03T16:00:00Z", written: "2026-12-03T16:00:02Z", bootMs: 1000 } };
  expect(partialModes.serverPartialMode(status, { startedAfter }).off?.length).toBe(3);
  expect(partialModes.serverPartialMode({ ...status, boot: { ...status.boot, bootMs: undefined } }, { startedAfter }).off).toBeNull();
  expect(partialModes.serverPartialMode({ ...status, boot: { ...status.boot, started: "invalid" } }, { startedAfter }).off).toBeNull();
  expect(partialModes.serverPartialMode({ ...status, state: "stopped", boot: null }, { startedAfter, awaitingRun: true }))
    .toMatchObject({ off: null, live: true });
});

// The managed wrappers' service-older texts only lower a sigdb row a dedicated server does not have, so no server report
// ever carried them (none in 238 server reports, 0.2.0-dev.31.15 to 32.13): on a server they are gaps like any other.
test("service-older rows are gaps on a server, whatever their text", () => {
  for (const reasonText of ["kiln.ui.confirm is not here: a dedicated server, or a kiln-core older than 0.2.0-dev.32.2",
    "kiln.ui.chest is not available"]) {
    const row = { name: "ui.test", state: "unavailable", reason: "service-older", reasonText, source: "host" };
    expect(serverView([row])).toMatchObject({ off: [row], otherSide: [] });
  }
});

// Kiln 0.2.0-dev.32.17 writes one random id per boot into boot.json and capabilities.json, and bootStarted to the ms.
const id = "5f0c2e9a41b7d3e86a1f4c0b9d2e7a35";
const newBoot = { ...serverBoot, kiln: "0.2.0-dev.32.17", bootId: id, bootStarted: "2026-12-03T15:59:55.906Z" } as BootJson;
const newCaps = { ...serverCaps, kiln: "0.2.0-dev.32.17", bootId: id, bootStarted: "2026-12-03T15:59:55.906Z" } as CapabilitiesJson;

test("a report pairs with its boot by the boot id, whatever the seconds say", () => {
  // the report written in an earlier second than the boot record (the core writes it during boot): same id, same run
  expect(partialMode(newBoot, { ...newCaps, written: "2026-12-03T15:59:58Z" }).off?.length).toBe(6);
  // another run's report of the same pid and second: another id, never paired
  expect(partialMode(newBoot, { ...newCaps, bootId: "0".repeat(32) }).off).toBeNull();
  // one file with an id and one without are not proven to be one run, either way round
  expect(partialMode(newBoot, { ...newCaps, bootId: undefined }).off).toBeNull();
  expect(partialMode({ ...newBoot, bootId: undefined }, newCaps).off).toBeNull();
  expect(partialMode({ ...newBoot, bootId: "" }, { ...newCaps, bootId: "" }).off).toBeNull();  // malformed, not legacy
  // without ids (older Kiln) the second rule stays: a report older than the boot record is not this run's
  expect(partialMode(serverBoot, { ...serverCaps, written: "2026-12-03T15:59:59Z" }).off).toBeNull();
  expect(partialMode(serverBoot, serverCaps).off?.length).toBe(3);
});

test("modern reports without a usable id cannot fall back to ambiguous same-second timestamps", () => {
  const boot = { ...newBoot, bootId: undefined };
  const caps = { ...newCaps, bootId: undefined };
  expect(partialMode(boot, caps).off).toBeNull();
  expect(partialMode(boot, serverCaps).off).toBeNull();  // old report, new boot whose entropy failed
  expect(partialMode(serverBoot, caps).off).toBeNull();  // new report, previous run's boot record
  for (const bootId of ["short", "G".repeat(32), "A".repeat(32)]) {
    expect(partialMode({ ...newBoot, bootId }, { ...newCaps, bootId }).off).toBeNull();
  }
  expect(partialMode(serverBoot, serverCaps).off?.length).toBe(3);  // genuine legacy pair still works
});

test("a report with a boot id counts only wrong-side rows as the other side", () => {
  const v = partialMode(newBoot, newCaps);
  // service-missing client services are gaps in a report that has the side data (the core says wrong-side for them)
  expect(v.off?.map((r) => r.name)).toEqual(["terrain.carve", "kiln.ui", "kiln.ui.values", "ui.values.detail", "kiln.ui.entitycheck", "ui.real_gap"]);
  expect(v.otherSide.map((r) => r.name)).toEqual(["client.crosshair", "assets.textures", "ui.confirm"]);
  const rows = [
    { name: "kiln.ui", state: "unavailable", reason: "wrong-side", reasonText: "kiln-ui.dll serves the game client only (its manifest): not started on a dedicated server", source: "core" },
    { name: "camera.local", state: "unavailable", reason: "wrong-side", reasonText: "no camera.local_* row is on: the local camera of a game client", source: "kiln" },
    { name: "ui.text_styles", state: "unavailable", reason: "wrong-side", reasonText: "needs kiln.render: kiln.render comes from kiln-ui.dll, which serves the game client only: not here on a dedicated server", source: "kiln" },
  ];
  expect(partialMode(newBoot, { ...newCaps, capabilities: rows })).toMatchObject({ state: "verified", off: [], otherSide: rows });
});

test("older Kiln's client-only services: exactly the ones it reports on a dedicated server", () => {
  for (const name of ["kiln.ui", "kiln.ui.theme", "kiln.ui.screenrows", "kiln.map", "kiln.render", "kiln.preview", "kiln.vfx",
    "kiln.audio", "kiln.screen", "kiln.npcspeech", "kiln.steamguard"]) {
    const row = { name, state: "unavailable", reason: "service-missing", reasonText: `${name} is not here (Kiln.Api needs v1)`, source: "kiln" };
    expect(serverView([row]).otherSide, name).toEqual([row]);
    expect(partialMode(newBoot, { ...newCaps, capabilities: [row] }).off, name).toEqual([row]);  // not for a new report
  }
  for (const name of ["kiln.ui.tick", "kiln.ui.input", "kiln.ui.widgets", "kiln.ui.chrome", "kiln.ui.blocks", "kiln.labbot", "kiln.camera"]) {
    const row = { name, state: "unavailable", reason: "service-missing", reasonText: `${name} is not here (Kiln.Api needs v1)`, source: "kiln" };
    expect(serverView([row]).off, name).toEqual([row]);
  }
  const needs = { name: "vfx.budget", state: "unavailable", reason: "service-missing",
    reasonText: "needs kiln.vfx: kiln-vfx.dll skipped: kiln_plugin_main returned 3 (unavailable); kiln.log says why", source: "kiln" };
  expect(serverView([needs]).otherSide).toEqual([needs]);
  expect(partialMode(newBoot, { ...newCaps, capabilities: [needs] }).off).toEqual([needs]);
});

test("a millisecond boot start resolves a start in the same second as the restart", () => {
  const startedAfter = Date.parse("2026-12-03T16:00:00.250Z");
  const boot = { ...newBoot, started: "2026-12-03T16:00:00Z", written: "2026-12-03T16:00:02Z", bootStarted: "2026-12-03T16:00:00.400Z" };
  const status = { state: "running" as const, pid: serverBoot.pid, boot, capabilities: { ...newCaps, written: "2026-12-03T16:00:03Z" } };
  // no bootMs: the second rule alone could not tell this start from one before the click
  expect(partialModes.serverPartialMode({ ...status, boot: { ...boot, bootStarted: undefined, bootId: undefined },
    capabilities: { ...status.capabilities, bootId: undefined } }, { startedAfter }).off).toBeNull();
  expect(partialModes.serverPartialMode(status, { startedAfter }).off?.length).toBe(6);
  // the previous run started in the same second, before the click: never shown
  expect(partialModes.serverPartialMode({ ...status, boot: { ...boot, bootStarted: "2026-12-03T16:00:00.100Z" } }, { startedAfter }).off).toBeNull();
  expect(partialModes.serverPartialMode({ ...status, boot: { ...boot, bootStarted: "2026-12-03T16:00:00.250Z" } }, { startedAfter }).off?.length).toBe(6);
});

test("unavailable session rows and missing reports are not silently treated as normal", () => {
  const row = { name: "session.test", state: "unavailable", reason: "session", reasonText: "no world is loaded yet", source: "host", session: true };
  expect(serverView([row])).toMatchObject({ off: [row], pending: 0, otherSide: [] });
  expect(partialMode(serverBoot, { ...serverCaps, format: 2 })).toMatchObject({ off: null, otherSide: [] });
});

test("Play keeps its existing pending headline and off list when no row is wrong-side", () => {
  const html = renderToStaticMarkup(<BuildFeatures view={view(holds)} />);
  expect(html).toContain('<small>1 waiting for the session</small>');
  expect(html).not.toContain("normal on a game client");
  expect(html.match(/<details/g)).toHaveLength(1);
});

// 0.2.0-dev.33.22 (owner: "Show unimplemented features separately"): Kiln reports a feature this version does not build as
// unavailable with reason `reserved` (code 13). It is listed under "Not in this version", never counted as off or as a
// hold, and never certifies anything: only an exact `unavailable` + `reserved` row of a paired report goes there.
const reservedBoot = reserved.boot as BootJson;
const reservedCaps = reserved.capabilities as CapabilitiesJson;
const reservedRow = (name: string, side?: string) => ({ name, state: "unavailable", reason: "reserved",
  reasonText: `${name} is not built in this version`, source: side ?? "kiln" });

test("a verified report whose only gaps are reserved stays verified and lists them separately", () => {
  const v = partialMode(reservedBoot, reservedCaps);
  expect(v).toMatchObject({ state: "verified", off: [], pending: 1, otherSide: [] });
  expect(v.notInVersion.map((r) => r.name)).toEqual(["events.build.terraform", "terrain.baked"]);
  const html = renderToStaticMarkup(<BuildFeatures view={v} />);
  expect(html).toContain("Verified");
  expect(html).not.toContain("Verified with holds");
  expect(html).toContain("0 features off");
  expect(html).toContain("Not in this version");
  expect(html).toContain("2 features");
  expect(html).toContain("Managed terraform cancel is not built in this version.");
  expect(html).toContain("Events / Build / Terraform");
  expect(html.match(/<details/g)).toHaveLength(1);
  expect(html).not.toContain("<details open");
  // Play's compact row: no warning tone, the count stays the real gaps
  const compact = renderToStaticMarkup(<BuildFeatures view={v} compact />);
  expect(compact).toContain("k-d6-dot ok");
  expect(compact).toContain("1 waiting for the session");
});

test("mixed: real holds keep their count and headline beside the reserved rows", () => {
  const rows = [...reservedCaps.capabilities, ...holds.capabilities.capabilities.filter((r) => r.name === "terrain.carve")];
  const v = partialMode(reservedBoot, { ...reservedCaps, capabilities: rows });
  expect(v).toMatchObject({ state: "holds", pending: 1 });
  expect(v.off?.map((r) => r.name)).toEqual(["terrain.carve"]);
  expect(v.notInVersion.map((r) => r.name)).toEqual(["events.build.terraform", "terrain.baked"]);
  const html = renderToStaticMarkup(<BuildFeatures view={v} />);
  expect(html).toContain("Verified with holds");
  expect(html).toContain("1 feature off");
  expect(html).toContain("This build has no terrain qualification.");
  expect(html.match(/<details/g)).toHaveLength(2);
  expect(html.indexOf("1 feature off")).toBeLessThan(html.indexOf("Not in this version"));
  const compact = renderToStaticMarkup(<BuildFeatures view={v} compact />);
  expect(compact).toContain("k-d6-dot warn");
  expect(compact).toContain("1 feature off");
  // the same rows from an unverified build: still unverified, the reserved rows still apart from the real gap
  const exe = { ...reservedBoot.exe!, verified: false };
  const u = partialMode({ ...reservedBoot, exe }, { ...reservedCaps, exe, capabilities: rows });
  expect(u).toMatchObject({ state: "unverified" });
  expect(u.off?.map((r) => r.name)).toEqual(["terrain.carve"]);
  expect(u.notInVersion).toHaveLength(2);
  expect(renderToStaticMarkup(<BuildFeatures view={u} />)).toContain("Unverified");
});

test("stale, cross-run, other-build and bad reports list nothing as not in this version", () => {
  const stale = partialMode(reservedBoot, reservedCaps, { sha256: "b".repeat(64), known: true });
  expect(stale).toMatchObject({ off: null, notInVersion: [] });
  for (const change of [{ bootId: "0".repeat(32) }, { bootId: undefined }, { pid: 9 }, { side: "server" }, { kiln: "0.2.0-dev.33.20" },
    { exe: { sha256: "b".repeat(64), verified: true } }, { exe: { sha256: reservedCaps.exe.sha256, verified: false } },
    { format: 2 }, { generation: 0 }]) {
    const v = partialMode(reservedBoot, { ...reservedCaps, ...change } as CapabilitiesJson);
    expect(v.off, JSON.stringify(change)).toBeNull();
    expect(v.notInVersion, JSON.stringify(change)).toEqual([]);
    expect(renderToStaticMarkup(<BuildFeatures view={v} />)).not.toContain("Not in this version");
  }
  expect(partialMode({ ...reservedBoot, format: 2 } as BootJson, reservedCaps)).toMatchObject({ state: "unknown", off: null, notInVersion: [] });
  expect(partialMode(null, null)).toMatchObject({ off: null, notInVersion: [] });
  expect(partialMode(reservedBoot, null)).toMatchObject({ state: "verified", off: null, notInVersion: [] });
  // A matching SHA and boot id cannot supply the verification flag missing from both files.
  const exe = { sha256: reservedBoot.exe!.sha256! };
  expect(partialMode({ ...reservedBoot, exe }, { ...reservedCaps, exe }, { ...exe, known: true }))
    .toMatchObject({ state: "verified", off: null, notInVersion: [] });
  const unverifiedExe = { ...exe, verified: false };
  const unverifiedBoot = { ...reservedBoot, exe: unverifiedExe };
  expect(partialMode(unverifiedBoot, { ...reservedCaps, exe }, { ...exe, known: true }))
    .toMatchObject({ state: "unverified", off: null, notInVersion: [] });
  expect(partialMode(unverifiedBoot, { ...reservedCaps, exe: unverifiedExe }, { ...exe, known: true }))
    .toMatchObject({ state: "unverified", off: [], pending: 1 });
  expect(partialMode(reservedBoot, reservedCaps, { ...exe, known: false })).toMatchObject({ state: "unverified", off: [] });
  expect(partialMode(unverifiedBoot, reservedCaps, { sha256: "b".repeat(64), known: true }))
    .toMatchObject({ state: "verified", off: null, notInVersion: [] });
});

test("format 1 requires none exactly for success and allows reserved only with unavailable", () => {
  const ajv = new Ajv2020({ strict: false });
  addFormats(ajv);
  ajv.addSchema(common);
  const validate = ajv.compile(capabilitySchema);
  expect(validate(reservedCaps)).toBe(true);
  const row = reservedRow("a.feature");
  for (const state of ["available", "pending"])
    expect(validate({ ...reservedCaps, capabilities: [{ ...row, state }] })).toBe(false);
  for (const reason of ["other-13", "other-14", "future"])
    expect(validate({ ...reservedCaps, capabilities: [{ ...row, reason }] })).toBe(true);
  for (const reason of ["faulted", "policy", "service-missing", "other-14"])
    expect(validate({ ...reservedCaps, capabilities: [{ ...row, state: "available", reason }] })).toBe(false);
  for (const state of ["pending", "unavailable"])
    expect(validate({ ...reservedCaps, capabilities: [{ ...row, state, reason: "none" }] })).toBe(false);
});

test("claims of availability with a failure or unknown reason stay visible alongside reserved rows", () => {
  const bad = ["policy", "faulted", "service-missing", "service-older", "conflict", "symbol-missing", "other-14", ""]
    .map((reason, i) => ({ name: `test.bad${i}`, state: "available", reason, reasonText: "check this row", source: "core" }));
  const v = partialMode(reservedBoot, { ...reservedCaps, capabilities: [...reservedCaps.capabilities, ...bad] });
  expect(v).toMatchObject({ state: "holds", off: bad, pending: 1, otherSide: [] });
  expect(v.notInVersion).toHaveLength(2);
});

test("a blank capability message cannot hide the boot's safe idle reason", () => {
  const boot = { ...reservedBoot, hooks: false, safeIdle: "No verified definitions" };
  for (const safeIdle of ["", "  ", null]) {
    const v = partialMode(boot, { ...reservedCaps, hooks: false, safeIdle });
    expect(renderToStaticMarkup(<BuildFeatures view={v} />)).toContain("Hooks are off: No verified definitions");
  }
});

test("a live server that could not read its image still explains safe idle without pairing any rows", () => {
  const boot = { ...serverBoot, exe: { sha256: "", verified: false }, hooks: false, safeIdle: "the game image cannot be parsed" };
  const status = { state: "running" as const, pid: boot.pid, boot, capabilities: null,
    build: { sha256: serverBoot.exe!.sha256!, known: true } };
  const v = partialModes.serverPartialMode(status);
  expect(v).toMatchObject({ live: true, off: null, notInVersion: [] });
  expect(renderToStaticMarkup(<BuildFeatures view={v} />)).toContain("Hooks are off: the game image cannot be parsed");
  const caps = { ...serverCaps, exe: boot.exe, hooks: false, capabilities: [reservedRow("terrain.baked")] };
  expect(partialModes.serverPartialMode({ ...status, capabilities: caps }))
    .toMatchObject({ safeIdle: boot.safeIdle, off: null, notInVersion: [] });
  expect(partialModes.serverPartialMode({ ...status, state: "stopped" }).safeIdle).toBeNull();
  expect(partialModes.serverPartialMode(status, { startedAfter: Date.parse(boot.written) + 1000 }).safeIdle).toBeNull();
  const other = { ...boot, exe: { sha256: "b".repeat(64), verified: false } };
  expect(partialModes.serverPartialMode({ ...status, boot: other }).safeIdle).toBeNull();
});

test("whitespace-only explanations use the translated fallback with the reason code in both lists", () => {
  const rows = ["policy", "other-14", "reserved"].map((reason, i) =>
    ({ ...reservedRow(`test.${i}`), reason, reasonText: " \t\n" }));
  const v = partialMode(reservedBoot, { ...reservedCaps, capabilities: rows });
  expect(v.off).toHaveLength(2);
  expect(v.notInVersion).toHaveLength(1);
  const html = renderToStaticMarkup(<BuildFeatures view={v} />);
  for (const row of rows) expect(html).toContain(`Kiln gave no explanation (reason: ${row.reason}).`);
});

test("only an exact unavailable + reserved row is set apart; future reasons and unknown values stay off", () => {
  const off = [
    { name: "x.other13", state: "unavailable", reason: "other-13", reasonText: "what an older core writes for code 13", source: "core" },
    { name: "x.other14", state: "unavailable", reason: "other-14", reasonText: "a newer core's reason", source: "core" },
    { name: "x.future", state: "future", reason: "reserved", reasonText: "an unknown state", source: "core" },
    { name: "x.available", state: "available", reason: "reserved", reasonText: "", source: "core" },
    { name: "x.case", state: "unavailable", reason: "Reserved", reasonText: "", source: "core" },
    { name: "x.space", state: "unavailable", reason: "reserved ", reasonText: "", source: "core" },
    { name: "x.empty", state: "unavailable", reason: "", reasonText: "", source: "core" },
    { name: "x.policy", state: "unavailable", reason: "policy", reasonText: "game test pending: 03-c11", source: "core" },
    { name: "x.missing", state: "unavailable", reason: "service-missing", reasonText: "kiln-decisions.dll skipped", source: "core" },
    { name: "x.faulted", state: "unavailable", reason: "faulted", reasonText: "its hook could not be installed", source: "core" },
  ];
  const rows = [...off, reservedRow("x.reserved"),
    { name: "x.pending", state: "pending", reason: "reserved", reasonText: "", source: "core" }];
  const v = partialMode(reservedBoot, { ...reservedCaps, capabilities: rows } as CapabilitiesJson);
  expect(v.off).toEqual(off);
  expect(v.notInVersion.map((r) => r.name)).toEqual(["x.reserved"]);
  expect(v).toMatchObject({ state: "holds", pending: 1, otherSide: [] });
  const html = renderToStaticMarkup(<BuildFeatures view={v} />);
  expect(html).toContain("10 features off");
  expect(html).toContain("Kiln gave no explanation (reason: Reserved).");
});

test("a dedicated server keeps wrong-side, legacy and reserved rows in their own groups", () => {
  const rows = [...serverCaps.capabilities, reservedRow("events.component_writes.exact", "service:kiln-decisions.dll")];
  const v = partialMode(serverBoot, { ...serverCaps, capabilities: rows });
  expect(v.off?.map((r) => r.name)).toEqual(["terrain.carve", "kiln.ui.entitycheck", "ui.real_gap"]);
  expect(v.otherSide.map((r) => r.name)).toEqual(["client.crosshair", "assets.textures", "kiln.ui", "kiln.ui.values", "ui.values.detail", "ui.confirm"]);
  expect(v.notInVersion.map((r) => r.name)).toEqual(["events.component_writes.exact"]);
  const html = renderToStaticMarkup(<BuildFeatures view={v} />);
  expect(html.indexOf("3 features off")).toBeLessThan(html.indexOf("1 waiting for the session"));
  expect(html.indexOf("1 waiting for the session")).toBeLessThan(html.indexOf("Not in this version"));
  expect(html.indexOf("Not in this version")).toBeLessThan(html.indexOf("Client features"));
  // reserved alone beside the normal client rows keeps a verified server verified
  const quiet = partialMode(serverBoot, { ...serverCaps, capabilities: [rows[rows.length - 1],
    ...serverCaps.capabilities.filter((r) => r.reason === "wrong-side")] });
  expect(quiet).toMatchObject({ state: "verified", off: [] });
  expect(quiet.notInVersion).toHaveLength(1);
});

test("all languages name the not-in-this-version group with matching placeholders", () => {
  for (const file of readdirSync(new URL("../src/i18n/", import.meta.url)).filter((f) => f.endsWith(".json"))) {
    const table = flatten(JSON.parse(readFileSync(new URL(`../src/i18n/${file}`, import.meta.url), "utf8")));
    for (const key of ["buildFeatures.notInVersion", "buildFeatures.notInVersionScope", "buildFeatures.notInVersionCount.one",
      "buildFeatures.notInVersionCount.other"]) {
      expect(table[key], `${file}: ${key}`).toBeTruthy();
      expect(placeholders(table[key]).sort(), `${file}: ${key}`).toEqual(placeholders((flatten(en) as Record<string, string>)[key]).sort());
    }
  }
});
