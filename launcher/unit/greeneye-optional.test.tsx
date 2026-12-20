// GreenEye support as an optional runtime part (kiln_manage::install::GREENEYE_PART): "Install without GreenEye support"
// when an antivirus blocks or removes kiln-greeneye.dll, and Greeneye mods while the part is off (a note, never a block).
import { expect, spyOn, test } from "bun:test";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import type { ReactNode } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { MemoryRouter } from "react-router-dom";
import type { EngineStatus, GameInstall, InstallReceipt, LibraryEntry, ModKind, Profile, ProfileMod, RuntimeBundle } from "../src/api/commands";
import { acceptStatus, qk } from "../src/api/hooks";
import { emptyMods } from "../src/api/kinds";
import { EngineRow } from "../src/components/EngineStatus";
import { buildRows, countLine, type ModInputs } from "../src/shell/mods";
import { GREENEYE_DLL, GREENEYE_PART, partsWithout, resolveParts } from "../src/shell/parts";
import { RuntimeFailure, WithoutPart, withoutAction, withoutText } from "../src/shell/RuntimeFailure";
import { withoutPart } from "../src/shell/runtimeFiles";

const BOTH = ["server", "client"] as RuntimeBundle["sides"];
const bundle: RuntimeBundle = {
  version: "0.2.0-dev+20261210.abcdef1", kiln: "0.2.0-dev", file: "/fixture/b.zip", sha256: "x", created: null, sides: BOTH,
  components: ["core", "emf", "eml", "greeneye", "sfi", "sigdb-client"],
  parts: [
    { name: "core", sides: BOTH, default: true },
    { name: "sigdb-client", sides: ["client"], default: true, requires: ["core"] },
    { name: "emf", sides: BOTH, default: true, requires: ["core"] },
    { name: "eml", sides: BOTH, default: true, requires: ["core"] },
    { name: "sfi", sides: BOTH, default: true, requires: ["core", "eml"] },
    { name: "greeneye", sides: BOTH, default: true, requires: ["core"] },
    { name: "samples", sides: ["server"], default: false, requires: ["core"] },
  ],
};
const receipt = (components: string[], deselected: string[] = []): InstallReceipt => ({
  format: 1, installId: "g", installed: "2026-12-10T00:00:00Z", side: "client", files: [], replaced: [],
  runtime: { version: bundle.version, components, deselected },
});

test("Install without GreenEye support: the update's parts less greeneye, the player's other opt-outs kept", () => {
  expect(partsWithout(bundle, "client", null, GREENEYE_PART)).toEqual(["core", "emf", "eml", "sfi", "sigdb-client"]);
  // an install from before the split (the DLL came with core): what the update adds, less greeneye
  const old = receipt(["core", "emf", "eml", "sfi", "sigdb-client"]);
  expect(resolveParts(bundle, "client", old)).toContain(GREENEYE_PART);
  expect(partsWithout(bundle, "client", old, GREENEYE_PART)).toEqual(["core", "emf", "eml", "sfi", "sigdb-client"]);
  // emf turned off earlier stays off
  expect(partsWithout(bundle, "client", receipt(["core", "eml", "sfi", "sigdb-client"], ["emf"]), GREENEYE_PART)).toEqual(["core", "eml", "sfi", "sigdb-client"]);
  // a part that needs the one left out goes with it
  expect(partsWithout(bundle, "client", null, "eml")).toEqual(["core", "emf", "greeneye", "sigdb-client"]);
});

test("the backend's offer is read from detail.withoutPart; anything else is none", () => {
  expect(withoutPart({ detail: { blocked: { path: GREENEYE_DLL, osError: 5 }, withoutPart: "greeneye" } })).toBe("greeneye");
  expect(withoutPart({ detail: { files: [GREENEYE_DLL], withoutPart: "greeneye" } })).toBe("greeneye");
  for (const detail of [undefined, null, "greeneye", ["greeneye"], { blocked: { path: GREENEYE_DLL, osError: 5 } }, { withoutPart: "" }, { withoutPart: 1 }])
    expect(withoutPart({ detail })).toBeNull();
  expect(withoutPart(null)).toBeNull();
});

test("the words: plain and friendly for GreenEye support, the part's name for any other", () => {
  expect(withoutText(GREENEYE_PART)).toBe("Your antivirus blocked GreenEye support (kiln-greeneye.dll). Kiln works without it; you only need it for Greeneye mods.");
  expect(withoutText(GREENEYE_PART, true)).toContain("may have removed GreenEye support (kiln-greeneye.dll)");
  expect(withoutAction(GREENEYE_PART)).toBe("Install without GreenEye support");
  expect(withoutAction("emf")).toBe("Install without emf");
});

const game = { id: "ge-game", kind: "client", platform: "windows", path: "/fixture/game", exe: "enshrouded.exe" } as GameInstall;

function html(node: ReactNode, bundles: RuntimeBundle[] = [bundle]) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity, gcTime: Infinity } } });
  qc.setQueryData(qk.runtimeList, bundles);
  qc.setQueryData(qk.gameStatus(game.id), { running: false, steamUpdating: false, runtime: { installed: true, receipt: receipt(["core", "emf", "eml", "greeneye", "sfi", "sigdb-client"]), proxy: null, modified: [] } });
  try { return renderToStaticMarkup(<QueryClientProvider client={qc}>{node}</QueryClientProvider>); } finally { qc.clear(); }
}

test("a blocked kiln-greeneye.dll: the failure says so first and offers the install without it", () => {
  const error = { code: "permission", message: `installing D:\\G\\${GREENEYE_DLL}: Access is denied. (os error 5)`, detail: { blocked: { path: GREENEYE_DLL, osError: 5 }, withoutPart: "greeneye" } };
  const out = html(<RuntimeFailure error={error as never} platform="windows" fallback="?" game={game} version={bundle.version} />);
  expect(out).toContain("Your antivirus blocked GreenEye support (kiln-greeneye.dll).");
  expect(out).toMatch(/data-testid="runtime-without"[^>]*>Install without GreenEye support<\/button>/);
  expect(out.indexOf("runtime-without-part")).toBeLessThan(out.indexOf("runtime-blocked\""));
  expect(out).toContain("kiln\\plugins\\kiln-greeneye.dll"); // the usual blocked-file lines stay
  // a file gone right after the write (no blocked detail): the same offer above the message
  const gone = html(<RuntimeFailure error={{ code: "hash_mismatch", message: "undone", detail: { files: [GREENEYE_DLL], withoutPart: "greeneye" } } as never} platform="windows" fallback="?" game={game} version={bundle.version} />);
  expect(gone).toContain(">Install without GreenEye support</button>");
  // another blocked file: no offer
  const other = html(<RuntimeFailure error={{ code: "permission", message: "x", detail: { blocked: { path: "kiln/plugins/kiln-flame.dll", osError: 5 } } } as never} platform="windows" fallback="?" game={game} version={bundle.version} />);
  expect(other).not.toContain("runtime-without");
});

test("the offer needs the game and a bundle with the part: else only the sentence", () => {
  expect(html(<WithoutPart part={GREENEYE_PART} version={bundle.version} />)).not.toContain("<button");
  const noPart = { ...bundle, parts: bundle.parts.filter((p) => p.name !== GREENEYE_PART) };
  const out = html(<WithoutPart part={GREENEYE_PART} game={game} version={bundle.version} missing />, [noPart]);
  expect(out).toContain("may have removed GreenEye support");
  expect(out).not.toContain("<button");
  expect(html(<WithoutPart part={GREENEYE_PART} game={game} version={null} />)).toContain(">Install without GreenEye support</button>");
});

const hash = (s: string) => `kdh1:${s.padEnd(64, "0").slice(0, 64)}`;
const lib = (kind: ModKind, id: string, name = id): LibraryEntry => ({
  kind, id, name, versions: [{ version: "1.0.0", hash: hash(id), folder: `library/${kind}/${id}/1.0.0`, imported: "2026-11-01T00:00:00Z", side: "client", clients: "none",
    size: 1, source: null, manifestId: null, manifest: null }],
});
const pm = (id: string, enabled = true): ProfileMod => ({ id, version: "1.0.0", hash: hash(id), enabled });
const profile = (mods: Partial<Record<ModKind, ProfileMod[]>>): Profile => ({
  format: 1, id: "p", name: "P", created: "", updated: "", generation: 1, notes: "", mods: { ...emptyMods(), ...mods }, dropins: [], dataDir: "shared", server: null,
});
const inputs = (x: Partial<ModInputs>): ModInputs => ({ library: [], profile: null, preview: null, found: [], launch: null, retained: [], xhlHost: null, ...x });

test("Greeneye mods while GreenEye support is off: a quiet note on the row and in the count, nothing else changes", () => {
  const library = [lib("greeneye", "zoom", "Zoom Out"), lib("flame", "fly", "Fly")];
  const p = profile({ greeneye: [pm("zoom")], flame: [pm("fly")] });
  const off = buildRows(inputs({ library, profile: p, greeneyeOff: true }));
  const zoom = off.find((r) => r.id === "zoom")!;
  expect(zoom.note).toMatchObject({ text: "GreenEye support is turned off in Runtime", tone: "idle" });
  // Runtime's tab is hidden by default: the note has a link there (shown beside it on Play's list)
  expect(zoom.note?.link).toEqual({ label: "Open Runtime", to: "/runtime" });
  expect(zoom.on).toBe(true);
  expect(off.find((r) => r.id === "fly")!.note).toBeNull();
  expect(countLine(off).text).toBe("2 mods on. Zoom Out will not run: GreenEye support is turned off in Runtime.");
  // on (or not known): no note
  for (const greeneyeOff of [false, undefined]) {
    const rows = buildRows(inputs({ library, profile: p, greeneyeOff }));
    expect(rows.find((r) => r.id === "zoom")!.note).toBeNull();
    expect(countLine(rows).text).toBe("2 mods on.");
  }
  // switched off in the profile: nothing to say
  expect(buildRows(inputs({ library, profile: profile({ greeneye: [pm("zoom", false)] }), greeneyeOff: true }))[0].note).toBeNull();
});

test("Logs > Engines: the Greeneye row's \"Turned off in Runtime\" has a link to Runtime, whose tab may be hidden", () => {
  const row: EngineStatus = { kind: "greeneye", plugin: "kiln-greeneye", file: "kiln/state/greeneye.json", state: null,
    prerequisite: { available: false, text: "GreenEye support is turned off in Runtime: Kiln does not run Greeneye mods without it" } };
  const html = renderToStaticMarkup(<MemoryRouter><EngineRow s={row} /></MemoryRouter>);
  expect(html).toContain("Turned off in Runtime");
  expect(html).toMatch(/<a [^>]*href="\/runtime"[^>]*>Open Runtime<\/a>/);
  // XHL-Core's missing host is not Runtime's to fix: no link
  const xhl = renderToStaticMarkup(<MemoryRouter><EngineRow s={{ kind: "xhl", plugin: "", file: "", state: null, prerequisite: { available: false, text: "Requires XHL-Core" } }} /></MemoryRouter>);
  expect(xhl).toContain("Requires XHL-Core");
  expect(xhl).not.toContain("href=");
});

import type { GameStatus, GreeneyeIssue } from "../src/api/commands";
import * as api from "../src/api/commands";
import * as runtimeChange from "../src/shell/runtimeChange";
import { useToasts } from "../src/ui/Toast";
import { greeneyeBatch, greeneyeOffer, offerGreeneye } from "../src/shell/greeneye";
import { applyBulk, bulkPlan, groupMods, revertBulk } from "../src/shell/mods";
import { registerLocale, resetLocalesForTests, setLanguage, t } from "../src/i18n";
import { doctorWords } from "../src/pages/doctor/words";
import de from "../src/i18n/de.json";

const status = (greeneye?: GreeneyeIssue, running = false, greeneyeCanApply = !!greeneye && greeneye !== "unverified") => ({
  running, runtime: { greeneye, greeneyeCanApply, receipt: receipt(["core", "sigdb-client"]) },
}) as GameStatus;

test("one offer per batch, only with matching runtime evidence, and no scheduled repair", () => {
  const names = greeneyeBatch([{ kind: "greeneye", id: "radiance" }, { kind: "kiln", id: "radiance" },
    { kind: "greeneye", id: "radiance" }, { kind: "greeneye", id: "zoom" }]);
  expect(names).toEqual(["radiance", "zoom"]);
  expect(greeneyeOffer(status(), names)).toBeNull();
  expect(greeneyeOffer(status("off"), [])).toBeNull();
  expect(greeneyeOffer(status("off"), names)).toMatchObject({ action: "Install GreenEye support", canApply: true, version: bundle.version });
  expect(greeneyeOffer(status("modified"), names)).toMatchObject({ action: "Repair GreenEye support", canApply: true });
  expect(greeneyeOffer(status("unverified"), names)?.canApply).toBe(false);
  expect(greeneyeOffer(status("missing", false, false), names)).toMatchObject({ canApply: false });
  expect(greeneyeOffer(status("missing", false, false), names)?.detail).toContain("kiln-greeneye.dll is missing");
  expect(greeneyeOffer(status("missing", false, false), names)?.detail).toContain("quarantined");
  expect(greeneyeOffer(status("missing", false, false), names)?.detail).toContain("Runtime");
  expect(greeneyeOffer(status("missing", true), names)?.canApply).toBe(false);
  expect(greeneyeOffer(status("missing", true), names)?.detail).toContain("next start");
  const retry = greeneyeOffer(status("missing"), names)!;
  expect(retry.detail).toContain("radiance, zoom");
  expect(retry.detail).toContain("quarantined");
  expect(retry.canApply).toBe(true);
  try {
    registerLocale("de", de);
    setLanguage("de");
    expect(greeneyeOffer(status("missing"), names)?.action).toBe("GreenEye-Unterstützung reparieren");
  } finally { resetLocalesForTests(); }
});

test("two Map packages form one group, one save and one runtime offer while HD stays independent", () => {
  const game = lib("greeneye", "unlock-map-markers", "Map");
  const controls = lib("kiln", "worst-map-controls", "Map");
  const hd = lib("kiln", "worst-map-hd", "Map");
  controls.versions[0].settingsFor = { engine: game.kind, id: game.id };
  const ref = (e: LibraryEntry) => ({ kind: e.kind, id: e.id, version: e.versions[0].version, hash: e.versions[0].hash });
  controls.versions[0].companion = ref(game);
  game.versions[0].companion = ref(controls);
  const p = profile({});
  const library = [controls, game, hd];
  const rows = (greeneye?: GreeneyeIssue) => buildRows(inputs({ library, profile: p, greeneye }));
  const groups = groupMods(rows());
  expect(groups.map((g) => g.map((r) => r.id))).toEqual([[game.id, controls.id], [hd.id]]);
  for (const selection of [[groups[0][0]], [groups[0][1]], groups[0]]) {
    const changes = bulkPlan(selection, true).change;
    expect(changes.length).toBe(2);
    expect(greeneyeBatch(changes.map((c) => ({ kind: c.kind, id: c.after.id })))).toEqual([game.id]);
    applyBulk(p, changes);
    expect(p.mods.kiln.map((m) => m.id)).toEqual([controls.id]);
    for (const issue of ["off", "missing", "modified", "unverified"] as const) {
      expect(rows(issue)[0].greeneye).toBe(issue);
      expect(rows(issue)[1].wontRun).toContain("greeneye:unlock-map-markers");
    }
    expect(rows()[1].wontRun).toBeNull();
    revertBulk(p, changes);
    expect(p.mods.greeneye).toEqual([]);
    expect(p.mods.kiln).toEqual([]);
  }
  p.mods.greeneye = [{ ...pm(game.id), enabled: false }];
  const plan = bulkPlan([rows().find((r) => r.id === controls.id)!], true);
  expect(plan.change).toHaveLength(1);
  applyBulk(p, plan.change);
  expect(rows()[1].wontRun).toContain("Settings only");
  expect(p.mods.greeneye[0].enabled).toBe(false);
  const missing = buildRows(inputs({ library: [controls, hd], profile: p }));
  expect(missing.find((r) => r.id === controls.id)!.note?.text).toContain("greeneye:unlock-map-markers");
});

test("one confirmed action per batch, cancel writes nothing and retry rechecks the current receipt", async () => {
  const qc = new QueryClient();
  const read = spyOn(api, "gameStatus").mockResolvedValue(status("off"));
  const install = spyOn(api, "runtimeInstall").mockResolvedValue("test-task");
  const change = spyOn(runtimeChange, "runRuntimeChange").mockImplementation(async (_qc, _game, _action, _v, _done, start) => {
    await start();
    return false; // a failed repair cannot clear the warning
  });
  useToasts.setState({ items: [] });
  try {
    const batch = () => offerGreeneye(qc, game, [{ kind: "kiln", id: "radiance-controls" }, { kind: "greeneye", id: "radiance" },
      { kind: "greeneye", id: "more" }]);
    await batch();
    expect(read).toHaveBeenCalledTimes(1);
    expect(useToasts.getState().items).toHaveLength(1);
    const offer = useToasts.getState().items[0];
    expect(offer.actions?.map((a) => a.label)).toEqual(["Install GreenEye support", "Cancel"]);
    offer.actions![1].onClick();
    useToasts.getState().close(offer.id);
    expect(change).not.toHaveBeenCalled();
    expect(install).not.toHaveBeenCalled();
    read.mockResolvedValue(status("missing"));
    await batch();
    const retry = useToasts.getState().items[0];
    expect(retry.actions?.[0].label).toBe("Repair GreenEye support");
    retry.actions![0].onClick();
    expect(install).toHaveBeenCalledWith(game.id, bundle.version, { greeneye: "missing" });
    expect(qc.getQueryData<GameStatus>(qk.gameStatus(game.id))?.runtime.greeneye).toBe("missing");
    useToasts.getState().close(retry.id);
    read.mockResolvedValue(status("missing", true));
    await batch();
    expect(useToasts.getState().items[0].actions).toHaveLength(0);
    expect(install).toHaveBeenCalledTimes(1);
    read.mockResolvedValue(status());
    useToasts.setState({ items: [] });
    await batch();
    expect(useToasts.getState().items).toHaveLength(0);
  } finally {
    read.mockRestore();
    install.mockRestore();
    change.mockRestore();
    useToasts.setState({ items: [] });
    qc.clear();
  }
});

test("a game status that arrives during the offer's own read stays", async () => {
  const qc = new QueryClient();
  const key = qk.gameStatus(game.id);
  let answer!: (s: GameStatus) => void;
  const read = spyOn(api, "gameStatus").mockImplementation(() => new Promise((resolve) => { answer = resolve; }));
  useToasts.setState({ items: [] });
  try {
    qc.setQueryData(key, status("off"));
    const offer = offerGreeneye(qc, game, [{ kind: "greeneye", id: "radiance" }]);
    acceptStatus(qc, key, status("off", true)); // the game started meanwhile
    answer(status("off"));
    await offer;
    expect(qc.getQueryData<GameStatus>(key)?.running).toBe(true);
    const next = offerGreeneye(qc, game, [{ kind: "greeneye", id: "radiance" }]);
    answer(status("missing"));
    await next;
    expect(qc.getQueryData<GameStatus>(key)?.runtime.greeneye).toBe("missing");
  } finally {
    read.mockRestore();
    useToasts.setState({ items: [] });
    qc.clear();
  }
});

test("chains stay ungrouped, companion errors stay visible and Doctor words separate mod names cleanly", () => {
  const a = lib("kiln", "chain-a", "A");
  const b = lib("kiln", "chain-b", "B");
  const c = lib("greeneye", "gameplay-c", "C");
  a.versions[0].settingsFor = { engine: "kiln", id: "chain-b" };
  b.versions[0].settingsFor = { engine: "greeneye", id: "gameplay-c" };
  const chainRows = buildRows(inputs({ library: [a, b, c], profile: profile({}) }));
  expect(groupMods(chainRows).map((g) => g.map((r) => r.id))).toEqual([["chain-a"], ["chain-b"], ["gameplay-c"]]);

  const controls = lib("kiln", "radiance-controls", "Radiance");
  controls.versions[0].settingsFor = { engine: "greeneye", id: "radiance" };
  const failed = buildRows(inputs({
    library: [controls],
    profile: profile({ kiln: [pm("radiance-controls")] }),
    launch: {
      boot: { pid: 1, written: "2026-12-15T12:00:00Z", side: "client", bootId: "b1" } as never,
      mods: { pid: 1, written: "2026-12-15T12:00:01Z", side: "client", bootId: "b1", mods: [{ id: "radiance-controls", state: "failed", reason: "boom" }] } as never,
    } as never,
  }));
  expect(failed[0].note?.tone).toBe("err");
  expect(failed[0].note?.title).toBe("boom");

  const offWords = doctorWords(t, { id: "greeneye-support", check: "kiln-files", level: "warning", title: "", text: "", args: { mods: "radiance", support: "off" }, fix: null });
  expect(offWords.text).toContain("radiance · ");
  const missingWords = doctorWords(t, { id: "kiln-files", check: "kiln-files", level: "problem", title: "", text: "", args: { version: "0.2.0", missing: "1", changed: "0", files: GREENEYE_DLL, greeneye: "radiance", greeneyeMissing: "true" }, fix: null });
  expect(missingWords.text).toContain("radiance · ");
  expect(missingWords.text).toContain("quarantined");
});
