// #317 field follow-up regressions:
//   (1) removing gameplay while a declared settings companion remains explains what stays before confirmation
//       (single, multi-select, already-installed pairs, removing both, opt-out, partial version, pinned version);
//   (2) switching gameplay off with its enabled settings left behind gives a visible actionable explanation
//       and lets the player restore it while preserving pinned versions and deliberate opt-outs;
//   (3) older packages without settingsFor sharing a display name across engines are clearly distinguishable
//       by real engine and id in display and removal paths, without ever inferring dependencies, grouping,
//       auto-switching, auto-removing, or labeling either package as settings/gameplay from a name.
import { afterEach, expect, spyOn, test } from "bun:test";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import * as dom from "react-dom";
import { renderToStaticMarkup } from "react-dom/server";
import * as routing from "react-router-dom";
import { MemoryRouter } from "react-router-dom";
import type { GameInstall, LibraryEntry, LibraryVersion, ModKind, Profile, ProfileMod, ResolvePreview } from "../src/api/commands";
import { qk } from "../src/api/hooks";
import { emptyMods } from "../src/api/kinds";
import DeckMods from "../src/deck/screens/Mods";
import { registerLocale, resetLocalesForTests, setLanguage } from "../src/i18n";
import de from "../src/i18n/de.json";
import LoadOrder, { formatModList } from "../src/pages/mods/LoadOrder";
import { MainList } from "../src/pages/mods/MainList";
import { ModDetails } from "../src/pages/mods/ModDetails";
import {
  applyBulk, buildRows, bulkPlan, countLine, crossEngineNames, displayRows, enabledSettingsLeftBehind,
  groupMods, revertBulk, rowLabel, sameNameCounterparts, switchOffCompanionMessage,
  type ModInputs, type ModRow,
} from "../src/shell/mods";
import {
  isUnusedVersionRemoval, leftBehindSettings, removalCompanionNotes,
  removalCompanionsForTarget, removalSameNameNote,
} from "../src/shell/removeMod";
import { companionOffStillApplies, setCompanionOff, type useMods } from "../src/shell/useMods";

const hash = (s: string) => `kdh1:${s.padEnd(64, "0").slice(0, 64)}`;
const ver = (id: string, version = "1.0.0", extra: Partial<LibraryVersion> = {}): LibraryVersion => ({
  version,
  hash: hash(`${id}@${version}`),
  folder: `library/${id}/${version}`,
  imported: "2026-12-15T00:00:00Z",
  side: "client",
  clients: "none",
  size: 100,
  source: null,
  manifestId: null,
  manifest: null,
  ...extra,
});
const lib = (kind: ModKind, id: string, name: string, versions: LibraryVersion[] = [ver(id)]): LibraryEntry => ({
  kind, id, name, versions,
});
const pm = (id: string, enabled = true, version = "1.0.0"): ProfileMod => ({
  id, version, hash: hash(`${id}@${version}`), enabled,
});
const makeProfile = (mods: Partial<Record<ModKind, ProfileMod[]>>): Profile => ({
  format: 1,
  id: "p1",
  name: "Main",
  created: "2026-12-15T00:00:00Z",
  updated: "2026-12-15T00:00:00Z",
  generation: 1,
  notes: "",
  mods: { ...emptyMods(), ...mods },
  dropins: [],
  dataDir: "shared",
  server: null,
});
const inputs = (x: Partial<ModInputs>): ModInputs => ({
  library: [], profile: null, preview: null, found: [], launch: null, retained: [], xhlHost: null, ...x,
});
const game: GameInstall = {
  id: "g1", kind: "client", path: "/games/Enshrouded", exe: "enshrouded.exe", appId: 1203620, library: null,
  platform: "windows", prefix: null, buildId: null, exeSha256: null, steamFlavor: null, pathMode: "copy", source: "steam",
};

const clients: QueryClient[] = [];
let portalSpy: ReturnType<typeof spyOn> | undefined;
let outletSpy: ReturnType<typeof spyOn> | undefined;
const origDoc = Object.getOwnPropertyDescriptor(globalThis, "document");

afterEach(() => {
  setCompanionOff(null);
  portalSpy?.mockRestore();
  portalSpy = undefined;
  outletSpy?.mockRestore();
  outletSpy = undefined;
  if (origDoc) Object.defineProperty(globalThis, "document", origDoc);
  else Reflect.deleteProperty(globalThis, "document");
  resetLocalesForTests();
  setLanguage("en");
  clients.splice(0).forEach((c) => c.clear());
});

function setupQc(library: LibraryEntry[], p: Profile, preview?: ResolvePreview): QueryClient {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity, gcTime: Infinity } } });
  clients.push(qc);
  qc.setQueryData(qk.games, [game]);
  qc.setQueryData(qk.settings, { defaultGameId: game.id });
  qc.setQueryData(qk.gameStatus(game.id), {
    running: false, steamUpdating: false,
    runtime: { installed: true, receipt: null, proxy: null, modified: [], missingFiles: [], upgradeAvailable: null },
  });
  qc.setQueryData(qk.active(game.id), { profileId: p.id, activated: "2026-12-15T00:00:00Z" });
  qc.setQueryData(qk.profiles, [{ id: p.id, name: p.name, counts: {} }]);
  qc.setQueryData(qk.profile(p.id), p);
  qc.setQueryData(qk.library(null), library);
  qc.setQueryData(qk.launchState(game.id), { boot: null, native: null, mods: null, stale: false });
  qc.setQueryData(["found_scan", game.id, p.id], { gameId: game.id, profileId: p.id, kilnInstalled: true, mods: [], unreadable: [], truncated: false, loaders: [] });
  qc.setQueryData(["mod_age", game.id], { game: null, mods: [] });
  if (preview) qc.setQueryData(qk.resolve(p.id, "client", game.id), preview);
  return qc;
}

function fakeMods(rows: ModRow[], p: Profile): ReturnType<typeof useMods> {
  return {
    rows,
    displayRows: displayRows(rows),
    count: countLine(rows),
    profile: p,
    profileId: p.id,
    summary: null,
    installed: true,
    loading: false,
    edit: {
      profile: p,
      query: { isLoading: false, error: null } as never,
      saving: false,
      update: () => {},
      toggle: () => {},
      add: () => {},
      remove: () => {},
      flush: async () => true,
    },
    toggle: () => {},
    toggleCompanion: () => {},
    setVersion: () => {},
    drop: () => {},
    dropMany: () => {},
    setAll: () => null,
    restoreSet: () => null,
    undoAll: async () => ({ ok: true, kept: 0 }),
    error: null,
    found: { data: undefined } as never,
    preview: { data: undefined } as never,
  } as ReturnType<typeof useMods>;
}

function stubDocAndPortals() {
  Object.defineProperty(globalThis, "document", { value: { querySelector: () => null, body: {}, documentElement: { lang: "en" } }, configurable: true });
  portalSpy = spyOn(dom, "createPortal").mockImplementation((node) => node as never);
}

test("gap 3 (undeclared same-name across engines): Desktop MainList, ModDetails, LoadOrder, countLine and Deck distinguish by real engine and id without inferring roles", () => {
  stubDocAndPortals();
  outletSpy = spyOn(routing, "useOutletContext").mockReturnValue({ aside: {} });

  // Older packages with identical display names and NO settingsFor declaration.
  const ge = lib("greeneye", "unlock-map-markers", "Worst Map Mod");
  const kiln = lib("kiln", "worst-map-controls", "Worst Map Mod");
  const unique = lib("kiln", "big-stacks", "Big Stacks");
  const p = makeProfile({ greeneye: [pm("unlock-map-markers")], kiln: [pm("worst-map-controls"), pm("big-stacks")] });
  const rows = buildRows(inputs({ library: [ge, kiln, unique], profile: p, greeneye: "off" }));

  // Must never infer grouping, dependency, or "Settings" / "Gameplay" labels from a name.
  expect(groupMods(rows).map((g) => g.map((r) => r.key))).toEqual([
    ["kiln/big-stacks"],
    ["greeneye/unlock-map-markers"],
    ["kiln/worst-map-controls"],
  ]);
  expect(rows.every((r) => !r.settingsFor && !r.firstAdd && !r.restoreTarget)).toBe(true);

  const shared = crossEngineNames(rows);
  const geRow = rows.find((r) => r.key === "greeneye/unlock-map-markers")!;
  const kilnRow = rows.find((r) => r.key === "kiln/worst-map-controls")!;
  const uniqueRow = rows.find((r) => r.key === "kiln/big-stacks")!;

  expect(rowLabel(geRow, shared)).toBe("Worst Map Mod (Greeneye · unlock-map-markers)");
  expect(rowLabel(kilnRow, shared)).toBe("Worst Map Mod (Kiln · worst-map-controls)");
  expect(rowLabel(uniqueRow, shared)).toBe("Big Stacks");

  // Switching one on/off never brings in or warns about the other undeclared package.
  expect(bulkPlan([geRow], false).change.map((c) => `${c.kind}/${c.after.id}`)).toEqual(["greeneye/unlock-map-markers"]);
  expect(enabledSettingsLeftBehind([geRow], rows)).toEqual([]);
  expect(leftBehindSettings([geRow], rows)).toEqual([]);
  expect(removalCompanionsForTarget({ row: geRow, version: null }, rows)).toEqual([]);

  // Removal states only what is known: another entry with the same name uses a different engine.
  const note = removalSameNameNote([geRow], rows, [], shared);
  expect(note).toContain("Worst Map Mod (Kiln · worst-map-controls)");
  expect(note).toContain("Worst Map Mod (Greeneye · unlock-map-markers)");
  expect(note?.toLowerCase()).not.toContain("settings");
  expect(note?.toLowerCase()).not.toContain("gameplay");
  // Removing both leaves no same-name counterpart behind.
  expect(removalSameNameNote([geRow, kilnRow], rows, [], shared)).toBeNull();

  // countLine distinguishes the failing same-name entry by real engine and id.
  expect(countLine(rows).text).toContain("Worst Map Mod (Greeneye · unlock-map-markers)");

  const qc = setupQc([ge, kiln, unique], p, { side: "client", kiln: { order: ["big-stacks", "worst-map-controls"], rejected: [] }, withWorld: [], warnings: [], native: [] });
  const mods = fakeMods(rows, p);

  // Desktop MainList distinguishes both rows visually and accessibly by real engine and id, never labeling Settings/Gameplay.
  const mainHtml = renderToStaticMarkup(
    <QueryClientProvider client={qc}>
      <MemoryRouter initialEntries={["/"]}>
        <MainList game={game} mods={mods} running={false} />
      </MemoryRouter>
    </QueryClientProvider>,
  );
  expect(mainHtml).toContain("Greeneye · unlock-map-markers");
  expect(mainHtml).toContain("Kiln · worst-map-controls");
  expect(mainHtml).toContain('aria-label="Select Worst Map Mod (Greeneye · unlock-map-markers)"');
  expect(mainHtml).toContain('aria-label="Select Worst Map Mod (Kiln · worst-map-controls)"');
  expect(mainHtml).toContain('aria-label="Select Big Stacks"');
  expect(mainHtml).toContain('aria-label="More for Worst Map Mod (Greeneye · unlock-map-markers)"');
  expect(mainHtml).toContain('aria-label="More for Worst Map Mod (Kiln · worst-map-controls)"');
  expect(mainHtml).not.toContain("Settings · Worst Map Mod");

  // Desktop ModDetails distinguishes same-name entries by real engine and id.
  const detailsGe = renderToStaticMarkup(
    <QueryClientProvider client={qc}>
      <ModDetails row={geRow} rows={rows} updateStatus={undefined} nexusEnabled={false} onClose={() => {}} />
    </QueryClientProvider>,
  );
  const detailsKiln = renderToStaticMarkup(
    <QueryClientProvider client={qc}>
      <ModDetails row={kilnRow} rows={rows} updateStatus={undefined} nexusEnabled={false} onClose={() => {}} />
    </QueryClientProvider>,
  );
  expect(detailsGe).toContain("Worst Map Mod (Greeneye · unlock-map-markers)");
  expect(detailsKiln).toContain("Worst Map Mod (Kiln · worst-map-controls)");

  // Desktop LoadOrder and plain-text export distinguish by engine and id.
  const orderHtml = renderToStaticMarkup(
    <QueryClientProvider client={qc}>
      <MemoryRouter initialEntries={["/mods/order"]}>
        <LoadOrder />
      </MemoryRouter>
    </QueryClientProvider>,
  );
  expect(orderHtml).toContain("Worst Map Mod (Greeneye · unlock-map-markers)");
  expect(orderHtml).toContain("Worst Map Mod (Kiln · worst-map-controls)");
  const copied = formatModList({ profileName: "Main", side: "client", rows, preview: { side: "client", kiln: { order: ["big-stacks", "worst-map-controls"], rejected: [] }, withWorld: [], warnings: [], native: [] } });
  expect(copied).toContain("Worst Map Mod (unlock-map-markers)");
  expect(copied).toContain("Worst Map Mod (worst-map-controls)");

  // Deck Mods list distinguishes by real engine and id, never labeling Settings/Gameplay.
  const deckHtml = renderToStaticMarkup(
    <QueryClientProvider client={qc}>
      <MemoryRouter initialEntries={["/deck/mods"]}>
        <DeckMods />
      </MemoryRouter>
    </QueryClientProvider>,
  );
  expect(deckHtml).toContain("Worst Map Mod (Greeneye · unlock-map-markers)");
  expect(deckHtml).toContain("Worst Map Mod (Kiln · worst-map-controls)");
  expect(deckHtml).not.toContain("Settings · Worst Map Mod");
});

test("gap 3 (same-name and same-id across engines, plus mixed declared and independent packages): never mislabels independent entries", () => {
  const geRad = lib("greeneye", "radiance", "Radiance");
  const kilnRad = lib("kiln", "radiance", "Radiance");
  const rowsSameId = buildRows(inputs({ library: [geRad, kilnRad], profile: makeProfile({}) }));
  const sharedSameId = crossEngineNames(rowsSameId);
  expect(rowsSameId.map((r) => rowLabel(r, sharedSameId))).toEqual([
    "Radiance (Greeneye · radiance)",
    "Radiance (Kiln · radiance)",
  ]);

  // Three entries all named "Map": one Greeneye gameplay, one declared Kiln settings, one independent Kiln HD.
  const geMap = lib("greeneye", "unlock-map-markers", "Map");
  const controls = lib("kiln", "worst-map-controls", "Map", [
    ver("worst-map-controls", "1.0.0", { settingsFor: { engine: "greeneye", id: "unlock-map-markers" } }),
  ]);
  const hd = lib("kiln", "worst-map-hd", "Map");
  const p = makeProfile({
    greeneye: [pm("unlock-map-markers")],
    kiln: [pm("worst-map-controls"), pm("worst-map-hd")],
  });
  const rows = buildRows(inputs({ library: [geMap, controls, hd], profile: p }));
  const shared = crossEngineNames(rows);
  const geRow = rows.find((r) => r.key === "greeneye/unlock-map-markers")!;
  const ctrlRow = rows.find((r) => r.key === "kiln/worst-map-controls")!;
  const hdRow = rows.find((r) => r.key === "kiln/worst-map-hd")!;

  expect(rowLabel(geRow, shared)).toBe("Map (Greeneye · unlock-map-markers)");
  expect(rowLabel(ctrlRow, shared)).toBe("Settings · Map (Kiln · worst-map-controls)");
  expect(rowLabel(hdRow, shared)).toBe("Map (Kiln · worst-map-hd)");

  // Removing gameplay warns about declared settings companion AND factually notes the independent same-name Kiln mod without calling HD settings.
  const companions = removalCompanionsForTarget({ row: geRow, version: null }, rows);
  expect(companions.map((c) => c.settings.map((s) => s.key))).toEqual([["kiln/worst-map-controls"]]);
  const sameNote = removalSameNameNote([geRow], rows, companions, shared);
  expect(sameNote).toContain("Map (Kiln · worst-map-hd)");
  expect(sameNote).not.toContain("worst-map-controls");
  expect(sameNote?.toLowerCase()).not.toContain("settings");
  expect(sameNameCounterparts([geRow, ctrlRow, hdRow], rows)).toEqual([]);
});

test("gap 1 (removing gameplay while declared settings companion remains): single, multi-select, already-installed off pair, removing both, opt-out, partial version, pinned version", () => {
  const ge = lib("greeneye", "unlock-map-markers", "Map", [ver("unlock-map-markers", "2.0.0"), ver("unlock-map-markers", "1.0.0")]);
  const controls = lib("kiln", "worst-map-controls", "Map", [
    ver("worst-map-controls", "2.0.0", { settingsFor: { engine: "greeneye", id: "unlock-map-markers" } }),
    ver("worst-map-controls", "1.0.0"), // older pinned version without settingsFor
  ]);
  const other = lib("kiln", "big-stacks", "Big Stacks");

  // 1a. Enabled pair: single removal of gameplay explains enabled settings remains.
  const pOn = makeProfile({
    greeneye: [pm("unlock-map-markers", true, "1.0.0")],
    kiln: [pm("worst-map-controls", true, "2.0.0"), pm("big-stacks", true)],
  });
  const rowsOn = buildRows(inputs({ library: [ge, controls, other], profile: pOn }));
  const sharedOn = crossEngineNames(rowsOn);
  const geOn = rowsOn.find((r) => r.key === "greeneye/unlock-map-markers")!;
  const ctrlOn = rowsOn.find((r) => r.key === "kiln/worst-map-controls")!;
  const otherOn = rowsOn.find((r) => r.key === "kiln/big-stacks")!;

  const singlePairs = removalCompanionsForTarget({ row: geOn, version: null }, rowsOn);
  expect(singlePairs).toHaveLength(1);
  const singleNotes = removalCompanionNotes(singlePairs, sharedOn);
  expect(singleNotes).toEqual([
    "Settings · Map (Kiln · worst-map-controls) stays switched on as settings only and will not provide gameplay after Map (Greeneye · unlock-map-markers) is removed.",
  ]);

  // 1b. Removing only an unused Library version (2.0.0 while 1.0.0 is pinned): no companion warning.
  expect(isUnusedVersionRemoval({ row: geOn, version: "2.0.0" })).toBe(true);
  expect(removalCompanionsForTarget({ row: geOn, version: "2.0.0" }, rowsOn)).toEqual([]);
  expect(removalSameNameNote([geOn], rowsOn, [], sharedOn, true)).toBeNull();

  // 1c. Multi-select removing gameplay + unrelated mod (leaving settings behind): warns.
  const multiLeft = leftBehindSettings([geOn, otherOn], rowsOn);
  expect(multiLeft).toHaveLength(1);
  expect(removalCompanionNotes(multiLeft, sharedOn)).toEqual(singleNotes);

  // 1d. Multi-select removing BOTH gameplay and declared settings: no left-behind warning.
  expect(leftBehindSettings([geOn, ctrlOn], rowsOn)).toEqual([]);

  // 1e. Removing ONLY the declared settings companion (deliberate opt-out): no warning.
  expect(removalCompanionsForTarget({ row: ctrlOn, version: null }, rowsOn)).toEqual([]);

  // 1f. Already-installed pair (both in Library, neither enabled in profile): removing gameplay still explains settings stays in list.
  const rowsInstalledOff = buildRows(inputs({ library: [ge, controls], profile: makeProfile({}) }));
  const geOff = rowsInstalledOff.find((r) => r.key === "greeneye/unlock-map-markers")!;
  const offNotes = removalCompanionNotes(removalCompanionsForTarget({ row: geOff, version: null }, rowsInstalledOff), crossEngineNames(rowsInstalledOff));
  expect(offNotes).toEqual([
    "Settings · Map (Kiln · worst-map-controls) stays in your list as settings only and will have no gameplay mod after Map (Greeneye · unlock-map-markers) is removed.",
  ]);

  // 1g. Settings pinned to older v1.0.0 (no settingsFor): never warns from unpinned v2.0.0.
  const pPinnedOld = makeProfile({
    greeneye: [pm("unlock-map-markers", true, "1.0.0")],
    kiln: [pm("worst-map-controls", true, "1.0.0")],
  });
  const rowsPinnedOld = buildRows(inputs({ library: [ge, controls], profile: pPinnedOld }));
  const gePinnedOld = rowsPinnedOld.find((r) => r.key === "greeneye/unlock-map-markers")!;
  expect(removalCompanionsForTarget({ row: gePinnedOld, version: null }, rowsPinnedOld)).toEqual([]);

  // 1h. Invalid chain (a -> b -> c): removing b does not treat b as gameplay target.
  const a = lib("kiln", "chain-a", "A", [ver("chain-a", "1.0.0", { settingsFor: { engine: "kiln", id: "chain-b" } })]);
  const b = lib("kiln", "chain-b", "B", [ver("chain-b", "1.0.0", { settingsFor: { engine: "greeneye", id: "gameplay-c" } })]);
  const c = lib("greeneye", "gameplay-c", "C");
  const chainRows = buildRows(inputs({ library: [a, b, c], profile: makeProfile({ kiln: [pm("chain-a"), pm("chain-b")], greeneye: [pm("gameplay-c")] }) }));
  expect(leftBehindSettings([chainRows.find((r) => r.id === "chain-b")!], chainRows)).toEqual([]);
});

test("gap 2 (gameplay switched off with enabled declared settings): explanation, inline restore on Desktop & Deck, pin/undo preservation, opt-outs, and German localization", () => {
  const ge = lib("greeneye", "unlock-map-markers", "Map", [ver("unlock-map-markers", "2.0.0"), ver("unlock-map-markers", "1.0.0")]);
  const controls = lib("kiln", "worst-map-controls", "Map", [
    ver("worst-map-controls", "1.0.0", { settingsFor: { engine: "greeneye", id: "unlock-map-markers" } }),
  ]);

  // Both ON initially, gameplay pinned to 1.0.0.
  const pHealthy = makeProfile({
    greeneye: [pm("unlock-map-markers", true, "1.0.0")],
    kiln: [pm("worst-map-controls", true, "1.0.0")],
  });
  const rowsHealthy = buildRows(inputs({ library: [ge, controls], profile: pHealthy }));
  const shared = crossEngineNames(rowsHealthy);
  const geHealthy = rowsHealthy.find((r) => r.key === "greeneye/unlock-map-markers")!;
  const ctrlHealthy = rowsHealthy.find((r) => r.key === "kiln/worst-map-controls")!;

  // Switching gameplay off alone leaves enabled settings behind.
  const pairs = enabledSettingsLeftBehind([geHealthy], rowsHealthy);
  expect(pairs).toHaveLength(1);
  const msg = switchOffCompanionMessage(pairs, shared);
  expect(msg.title).toBe("Map (Greeneye · unlock-map-markers) is off");
  expect(msg.detail).toBe("Settings · Map (Kiln · worst-map-controls) is still on as settings only and will not provide gameplay without Map (Greeneye · unlock-map-markers).");

  // Switching BOTH off together (All off or both selected): no warning.
  expect(enabledSettingsLeftBehind([geHealthy, ctrlHealthy], rowsHealthy)).toEqual([]);
  // Deliberate opt-out: switching settings off alone: no warning.
  expect(enabledSettingsLeftBehind([ctrlHealthy], rowsHealthy)).toEqual([]);

  // Switching gameplay off when settings is ALREADY off: no warning.
  const pSettingsOff = makeProfile({
    greeneye: [pm("unlock-map-markers", true, "1.0.0")],
    kiln: [pm("worst-map-controls", false, "1.0.0")],
  });
  const rowsSettingsOff = buildRows(inputs({ library: [ge, controls], profile: pSettingsOff }));
  expect(enabledSettingsLeftBehind([rowsSettingsOff.find((r) => r.key === "greeneye/unlock-map-markers")!], rowsSettingsOff)).toEqual([]);

  // Gameplay pinned to 1.0.0 and switched OFF while declared settings is ON.
  const pOff = makeProfile({
    greeneye: [pm("unlock-map-markers", false, "1.0.0")],
    kiln: [pm("worst-map-controls", true, "1.0.0")],
  });
  const rowsOff = buildRows(inputs({ library: [ge, controls], profile: pOff }));
  const qcOff = setupQc([ge, controls], pOff);

  // companionOffStillApplies tracks resolution cleanly.
  const watch = { pairs: [{ gameplayKey: "greeneye/unlock-map-markers", settingsKeys: ["kiln/worst-map-controls"] }] };
  expect(companionOffStillApplies(watch, rowsOff)).toBe(true);
  expect(companionOffStillApplies(watch, rowsHealthy)).toBe(false);
  expect(companionOffStillApplies(watch, rowsSettingsOff)).toBe(false);

  // Desktop MainList renders both the inline settings-row restore button AND an active companion-off strip.
  setCompanionOff({
    rec: { gameId: game.id, profileId: pOff.id, profileName: pOff.name, created: pOff.created, changes: [], edit: () => {}, touched: new Set(), over: null },
    title: msg.title,
    detail: msg.detail,
    ...watch,
  });
  const mainOff = renderToStaticMarkup(
    <QueryClientProvider client={qcOff}>
      <MemoryRouter initialEntries={["/"]}>
        <MainList game={game} mods={fakeMods(rowsOff, pOff)} running={false} />
      </MemoryRouter>
    </QueryClientProvider>,
  );
  expect(mainOff).toContain('data-testid="companion-off-notice"');
  expect(mainOff).toContain('data-testid="companion-off-restore"');
  expect(mainOff).toContain("Turn back on");
  expect(mainOff).toContain('data-testid="companion-restore"');
  expect(mainOff).toContain("Turn on Map (Greeneye · unlock-map-markers)");
  setCompanionOff(null);

  // Deck Mods renders controller-focusable restore button for installed off gameplay.
  const deckOff = renderToStaticMarkup(
    <QueryClientProvider client={qcOff}>
      <MemoryRouter initialEntries={["/deck/mods"]}>
        <DeckMods />
      </MemoryRouter>
    </QueryClientProvider>,
  );
  expect(deckOff).toContain('data-deck-id="restore-greeneye-unlock-map-markers"');
  expect(deckOff).toContain("Turn on Map (Greeneye · unlock-map-markers)");

  // Healthy pair (both on): no restore button.
  const qcHealthy = setupQc([ge, controls], pHealthy);
  const mainHealthy = renderToStaticMarkup(
    <QueryClientProvider client={qcHealthy}>
      <MemoryRouter initialEntries={["/"]}>
        <MainList game={game} mods={fakeMods(rowsHealthy, pHealthy)} running={false} />
      </MemoryRouter>
    </QueryClientProvider>,
  );
  expect(mainHealthy).not.toContain('data-testid="companion-restore"');

  // Missing gameplay (not in Library): warning stays, no fake restore button.
  const pMissing = makeProfile({ kiln: [pm("worst-map-controls", true, "1.0.0")] });
  const rowsMissing = buildRows(inputs({ library: [controls], profile: pMissing }));
  const qcMissing = setupQc([controls], pMissing);
  const mainMissing = renderToStaticMarkup(
    <QueryClientProvider client={qcMissing}>
      <MemoryRouter initialEntries={["/"]}>
        <MainList game={game} mods={fakeMods(rowsMissing, pMissing)} running={false} />
      </MemoryRouter>
    </QueryClientProvider>,
  );
  expect(mainMissing).not.toContain('data-testid="companion-restore"');

  // Pin & Undo preservation: switch off pinned 1.0.0 (even with 2.0.0 in Library), revert restores exact 1.0.0 hash; touched entry stays untouched.
  const plan = bulkPlan([geHealthy], false);
  const next: Profile = JSON.parse(JSON.stringify(pHealthy));
  applyBulk(next, plan.change);
  expect(next.mods.greeneye[0]).toMatchObject({ id: "unlock-map-markers", version: "1.0.0", enabled: false });
  const touchedBack: Profile = JSON.parse(JSON.stringify(next));
  expect(revertBulk(touchedBack, plan.change, new Set(["greeneye/unlock-map-markers"]))).toBe(1);
  expect(touchedBack.mods.greeneye[0].enabled).toBe(false);
  expect(revertBulk(next, plan.change)).toBe(0);
  expect(next.mods.greeneye[0]).toMatchObject({ id: "unlock-map-markers", version: "1.0.0", hash: hash("unlock-map-markers@1.0.0"), enabled: true });

  // Localized German strings render with placeholders intact.
  registerLocale("de", de);
  setLanguage("de");
  expect(switchOffCompanionMessage(pairs, shared).detail).toContain("Einstellungen");
  expect(removalCompanionNotes(pairs, shared)[0]).toContain("entfernt wurde");
});

test("review regressions: kept-only remaining version, multi-copy same version, pair-accurate companionOffStillApplies, and kept-version LibraryCard labels", async () => {
  const { wholeMod } = await import("../src/shell/removeMod");
  const { LibraryCard } = await import("../src/components/LibrarySettings");
  const keptInfo = { kept: "2026-12-14T00:00:00Z", replacedBy: "2.0.0", settings: [], settingsSize: 0 };

  // Removing the only live version of an unpinned gameplay mod when only a kept version remains must warn (not unused).
  const geLiveAndKept = lib("greeneye", "unlock-map-markers", "Map", [
    ver("unlock-map-markers", "2.0.0"),
    ver("unlock-map-markers", "1.0.0", { kept: keptInfo }),
  ]);
  const ctrl = lib("kiln", "worst-map-controls", "Map", [
    ver("worst-map-controls", "1.0.0", { settingsFor: { engine: "greeneye", id: "unlock-map-markers" } }),
  ]);
  const rowsUnpinned = buildRows(inputs({ library: [geLiveAndKept, ctrl], profile: makeProfile({}) }));
  const geUnpinned = rowsUnpinned.find((r) => r.key === "greeneye/unlock-map-markers")!;
  expect(isUnusedVersionRemoval({ row: geUnpinned, version: "2.0.0" })).toBe(false);
  expect(removalCompanionsForTarget({ row: geUnpinned, version: "2.0.0" }, rowsUnpinned)).toHaveLength(1);
  // Removing the kept version while a live version stays IS an unused version removal.
  expect(isUnusedVersionRemoval({ row: geUnpinned, version: "1.0.0" })).toBe(true);
  expect(removalCompanionsForTarget({ row: geUnpinned, version: "1.0.0" }, rowsUnpinned)).toEqual([]);

  // Two copies sharing the same version string: removing that version removes every copy -> wholeMod and warns.
  const geTwoCopiesSameVer = lib("greeneye", "unlock-map-markers", "Map", [
    ver("unlock-map-markers", "1.0.0", { hash: hash("copy-a") }),
    ver("unlock-map-markers", "1.0.0", { hash: hash("copy-b") }),
  ]);
  const rowsTwoCopies = buildRows(inputs({ library: [geTwoCopiesSameVer, ctrl], profile: makeProfile({}) }));
  const geTwoCopies = rowsTwoCopies.find((r) => r.key === "greeneye/unlock-map-markers")!;
  expect(wholeMod({ row: geTwoCopies, version: "1.0.0" })).toBe(true);
  expect(isUnusedVersionRemoval({ row: geTwoCopies, version: "1.0.0" })).toBe(false);
  expect(removalCompanionsForTarget({ row: geTwoCopies, version: "1.0.0" }, rowsTwoCopies)).toHaveLength(1);

  // Kept-only gameplay: pinned kept version CAN restore; unpinned kept-only gameplay must NOT emit dead restoreTarget.
  const geKeptOnly = lib("greeneye", "unlock-map-markers", "Map", [
    ver("unlock-map-markers", "1.0.0", { kept: keptInfo }),
  ]);
  const rowsKeptPinned = buildRows(inputs({
    library: [geKeptOnly, ctrl],
    profile: makeProfile({ greeneye: [pm("unlock-map-markers", false, "1.0.0")], kiln: [pm("worst-map-controls", true, "1.0.0")] }),
  }));
  expect(rowsKeptPinned.find((r) => r.key === "kiln/worst-map-controls")?.restoreTarget?.key).toBe("greeneye/unlock-map-markers");
  const rowsKeptUnpinned = buildRows(inputs({
    library: [geKeptOnly, ctrl],
    profile: makeProfile({ kiln: [pm("worst-map-controls", true, "1.0.0")] }),
  }));
  expect(rowsKeptUnpinned.find((r) => r.key === "kiln/worst-map-controls")?.restoreTarget).toBeUndefined();

  // companionOffStillApplies must evaluate per pair, never cross-matching unrelated pairs.
  const ge2 = lib("greeneye", "radiance", "Radiance");
  const ctrl2 = lib("kiln", "radiance-controls", "Radiance", [
    ver("radiance-controls", "1.0.0", { settingsFor: { engine: "greeneye", id: "radiance" } }),
  ]);
  // Pair 1 (Map): gameplay ON + settings ON; Pair 2 (Radiance): gameplay OFF + settings OFF -> ZERO orphaned pairs!
  const rowsResolved = buildRows(inputs({
    library: [geLiveAndKept, ctrl, ge2, ctrl2],
    profile: makeProfile({
      greeneye: [pm("unlock-map-markers", true, "2.0.0"), pm("radiance", false, "1.0.0")],
      kiln: [pm("worst-map-controls", true, "1.0.0"), pm("radiance-controls", false, "1.0.0")],
    }),
  }));
  expect(companionOffStillApplies({
    pairs: [
      { gameplayKey: "greeneye/unlock-map-markers", settingsKeys: ["kiln/worst-map-controls"] },
      { gameplayKey: "greeneye/radiance", settingsKeys: ["kiln/radiance-controls"] },
    ],
  }, rowsResolved)).toBe(false);

  // Switching off a broken profile entry whose files are missing from Library does not fire a bogus companion-off notice.
  const rowsMissingLib = buildRows(inputs({
    library: [ctrl],
    profile: makeProfile({ greeneye: [pm("unlock-map-markers", true, "1.0.0")], kiln: [pm("worst-map-controls", true, "1.0.0")] }),
  }));
  expect(enabledSettingsLeftBehind([rowsMissingLib.find((r) => r.key === "greeneye/unlock-map-markers")!], rowsMissingLib)).toEqual([]);

  // Game-folder (found) mod sharing a display name with a Library mod of another engine disambiguates both without inferring roles.
  const rowsWithFound = buildRows(inputs({
    library: [lib("kiln", "legacy-map-ui", "Legacy Map")],
    profile: makeProfile({}),
    found: [{ kind: "greeneye", id: "legacy-map-core", name: "Legacy Map", version: null, path: "greeneye/legacy-map-core", state: "loads", reason: "" }],
  }));
  const sharedFound = crossEngineNames(rowsWithFound);
  expect(rowsWithFound.map((r) => rowLabel(r, sharedFound))).toEqual([
    "Legacy Map (Kiln · legacy-map-ui)",
    "Legacy Map (Greeneye · legacy-map-core)",
  ]);

  // LibraryCard kept-version labels distinguish same-name cross-engine packages without calling undeclared entries Settings,
  // while prefixing declared settingsFor kept versions truthfully.
  const { keptModLabel } = await import("../src/components/LibrarySettings");
  const { keptVersions } = await import("../src/shell/rollback");
  const geLegacyKept = lib("greeneye", "legacy-map-core", "Legacy Map", [ver("legacy-map-core", "1.0.0", { kept: keptInfo })]);
  const kilnLegacyKept = lib("kiln", "legacy-map-ui", "Legacy Map", [ver("legacy-map-ui", "1.0.0", { kept: keptInfo })]);
  const geDeclKept = lib("greeneye", "unlock-map-markers", "Map", [ver("unlock-map-markers", "1.0.0", { kept: keptInfo })]);
  const kilnDeclKept = lib("kiln", "worst-map-controls", "Map", [
    ver("worst-map-controls", "1.0.0", { kept: keptInfo, settingsFor: { engine: "greeneye", id: "unlock-map-markers" } }),
  ]);
  const allKeptLibs = [geLegacyKept, kilnLegacyKept, geDeclKept, kilnDeclKept];
  const keptShared = crossEngineNames(allKeptLibs.map((e) => ({ name: e.name, kind: e.kind, found: null })));
  const keptLabels = keptVersions(allKeptLibs).map((k) => [k.id, keptModLabel(k, keptShared)]);
  expect(keptLabels).toEqual([
    ["legacy-map-core", "Legacy Map (Greeneye · legacy-map-core)"],
    ["legacy-map-ui", "Legacy Map (Kiln · legacy-map-ui)"],
    ["unlock-map-markers", "Map (Greeneye · unlock-map-markers)"],
    ["worst-map-controls", "Settings · Map (Kiln · worst-map-controls)"],
  ]);
  const qc = setupQc(allKeptLibs, makeProfile({}));
  const cardHtml = renderToStaticMarkup(<QueryClientProvider client={qc}><LibraryCard /></QueryClientProvider>);
  expect(cardHtml).toContain("4 earlier versions, 400 B");
});
