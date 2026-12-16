// #317 single player-facing mod entry for `settingsFor` companions:
//   1. Paired gameplay + Kiln settings companion renders as ONE entry in Desktop MainList, ModDetails & Deck Mods
//      with a compact "+ Kiln settings" badge and full companion details/actions (version, toggle opt-out, remove only).
//   2. Toggling the paired entry ON/OFF toggles both together, respects explicit companion opt-outs across toggles,
//      and never leaves the companion looking active when gameplay is off.
//   3. Removing a paired entry targets both cleanly by default (and warns if keeping companion behind).
//   4. Standalone/orphan settings companions stay visible as their own row with a warning and quick action when target is in Library.
//   5. Independent non-`settingsFor` mods (e.g. kiln:worst-map-hd) stay completely separate (never guessed by name).
//   6. Companion errors/failures stay visible on the paired entry and in countLine; search matches companion id/name.
import { afterEach, expect, test } from "bun:test";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { renderToStaticMarkup } from "react-dom/server";
import { MemoryRouter } from "react-router-dom";
import type { GameInstall, LibraryEntry, LibraryVersion, ModKind, Profile, ProfileMod, ResolvePreview } from "../src/api/commands";
import { qk } from "../src/api/hooks";
import { emptyMods } from "../src/api/kinds";
import DeckMods from "../src/deck/screens/Mods";
import { registerLocale, resetLocalesForTests, setLanguage, t } from "../src/i18n";
import de from "../src/i18n/de.json";
import zhCN from "../src/i18n/zh-CN.json";
import { MainList } from "../src/pages/mods/MainList";
import { ModDetails } from "../src/pages/mods/ModDetails";
import { resolveDetailRow } from "../src/pages/mods/details";
import {
  applyBulk, buildRows, bulkPlan, companionIssueNote, countLine, displayRows, filterRows, groupMods,
  hasCompanionOptOut, isCompanionOptedOut, revertBulk, setCompanionOptOut, type ModInputs, type ModRow,
} from "../src/shell/mods";
import {
  effectiveRemoveRows, expandPairedRemovals, hasPairedRemoval, refsOfTarget,
  removalCompanionsForTarget, withoutRows,
} from "../src/shell/removeMod";
import type { useMods } from "../src/shell/useMods";

const hash = (s: string) => `kdh1:${s.padEnd(64, "0").slice(0, 64)}`;
const ver = (id: string, version = "1.0.0", extra: Partial<LibraryVersion> = {}): LibraryVersion => ({
  version,
  hash: hash(`${id}@${version}`),
  folder: `library/${id}/${version}`,
  imported: "2026-12-16T00:00:00Z",
  side: "client",
  clients: "none",
  size: 256,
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
const makeProfile = (mods: Partial<Record<ModKind, ProfileMod[]>>, companionOptOuts?: string[]): Profile => ({
  format: 1,
  id: "p1",
  name: "Main",
  created: "2026-12-16T00:00:00Z",
  updated: "2026-12-16T00:00:00Z",
  generation: 1,
  notes: "",
  mods: { ...emptyMods(), ...mods },
  dropins: [],
  dataDir: "shared",
  server: null,
  ...(companionOptOuts?.length ? { companionOptOuts } : {}),
});
const inputs = (x: Partial<ModInputs>): ModInputs => ({
  library: [], profile: null, preview: null, found: [], launch: null, retained: [], xhlHost: null, ...x,
});
const game: GameInstall = {
  id: "g1", kind: "client", path: "/games/Enshrouded", exe: "enshrouded.exe", appId: 1203620, library: null,
  platform: "windows", prefix: null, buildId: null, exeSha256: null, steamFlavor: null, pathMode: "copy", source: "steam",
};

const clients: QueryClient[] = [];
afterEach(() => {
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
  qc.setQueryData(qk.active(game.id), { profileId: p.id, activated: "2026-12-16T00:00:00Z" });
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

test("paired gameplay + settingsFor companion collapses into one player-facing entry while independent mods stay separate", () => {
  const geMap = lib("greeneye", "unlock-map-markers", "Map", [ver("unlock-map-markers", "2.0.0"), ver("unlock-map-markers", "1.0.0")]);
  const mapCtrl = lib("kiln", "worst-map-controls", "Map", [
    ver("worst-map-controls", "1.0.0", { settingsFor: { engine: "greeneye", id: "unlock-map-markers" } }),
  ]);
  const mapHd = lib("kiln", "worst-map-hd", "Worst Map HD");
  const geRad = lib("greeneye", "radiance", "Radiance");
  const radCtrl = lib("kiln", "radiance-controls", "Radiance", [
    ver("radiance-controls", "1.0.0", { settingsFor: { engine: "greeneye", id: "radiance" } }),
  ]);

  const p = makeProfile({
    greeneye: [pm("unlock-map-markers", true, "1.0.0")],
    kiln: [pm("worst-map-controls", true, "1.0.0"), pm("worst-map-hd", true, "1.0.0")],
  });
  const rows = buildRows(inputs({ library: [geMap, mapCtrl, mapHd, geRad, radCtrl], profile: p }));
  const visible = displayRows(rows);

  // 5 underlying packages -> 3 player-facing entries (Map paired, Radiance paired off, Worst Map HD independent).
  expect(rows).toHaveLength(5);
  expect(visible.map((r) => r.key)).toEqual([
    "greeneye/unlock-map-markers",
    "greeneye/radiance",
    "kiln/worst-map-hd",
  ]);
  expect(visible[0].pairedCompanion?.key).toBe("kiln/worst-map-controls");
  expect(visible[0].companionOptedOut).toBe(false);
  expect(visible[1].pairedCompanion?.key).toBe("kiln/radiance-controls");
  expect(visible[1].companionOptedOut).toBe(false);
  expect(visible[2].pairedCompanion).toBeUndefined();

  // Count line counts player-facing entries: 2 mods on (Map + Worst Map HD), 1 off (Radiance).
  expect(countLine(rows)).toMatchObject({ on: 2, off: 1, text: "2 mods on, 1 off." });

  // Search filter matches paired entry by companion id too.
  expect(filterRows(visible, "worst-map-controls", "").map((r) => r.key)).toEqual(["greeneye/unlock-map-markers"]);
  expect(filterRows(visible, "radiance-controls", "").map((r) => r.key)).toEqual(["greeneye/radiance"]);

  // resolveDetailRow follows an orphan companion key into its paired gameplay row seamlessly.
  expect(resolveDetailRow(visible, "kiln/worst-map-controls")?.key).toBe("greeneye/unlock-map-markers");

  // Desktop MainList renders ONE <li class="k-mod"> per paired entry with compact "+ Kiln settings" pill, never .k-mod-pair.
  const qc = setupQc([geMap, mapCtrl, mapHd, geRad, radCtrl], p);
  const mainHtml = renderToStaticMarkup(
    <QueryClientProvider client={qc}>
      <MemoryRouter initialEntries={["/"]}>
        <MainList game={game} mods={fakeMods(rows, p)} running={false} />
      </MemoryRouter>
    </QueryClientProvider>,
  );
  expect(mainHtml).not.toContain("k-mod-pair");
  expect(mainHtml).toContain('data-mod-key="greeneye/unlock-map-markers"');
  expect(mainHtml).not.toContain('data-mod-key="kiln/worst-map-controls"');
  expect(mainHtml).toContain('data-mod-key="kiln/worst-map-hd"');
  expect(mainHtml).toContain('data-testid="paired-companion-badge"');
  expect(mainHtml).toContain("+ Kiln settings");

  // ModDetails renders companion version, id, status, and power-user actions.
  const detailsHtml = renderToStaticMarkup(
    <QueryClientProvider client={qc}>
      <ModDetails
        row={visible[0]}
        rows={visible}
        updateStatus={undefined}
        nexusEnabled={false}
        companion={{
          toggle: { label: "Turn off", onClick: () => {} },
          removeOnly: { onClick: () => {} },
        }}
        onClose={() => {}}
      />
    </QueryClientProvider>,
  );
  expect(detailsHtml).toContain('data-testid="mod-details-companion"');
  expect(detailsHtml).toContain("worst-map-controls");
  expect(detailsHtml).toContain("Active with this mod");
  expect(detailsHtml).toContain('data-testid="companion-detail-toggle"');
  expect(detailsHtml).toContain('data-testid="companion-detail-remove"');

  // Deck Mods renders ONE Row per paired entry with "+ Kiln settings" in subline.
  const deckHtml = renderToStaticMarkup(
    <QueryClientProvider client={qc}>
      <MemoryRouter initialEntries={["/deck/mods"]}>
        <DeckMods />
      </MemoryRouter>
    </QueryClientProvider>,
  );
  expect(deckHtml).toContain('data-deck-id="mod-greeneye-unlock-map-markers"');
  expect(deckHtml).not.toContain('data-deck-id="mod-kiln-worst-map-controls"');
  expect(deckHtml).toContain('data-deck-id="mod-kiln-worst-map-hd"');
  expect(deckHtml).toContain("+ Kiln settings");
});

test("toggling a paired entry toggles both together while respecting explicit companion opt-outs and Undo", () => {
  const geMap = lib("greeneye", "unlock-map-markers", "Map", [ver("unlock-map-markers", "2.0.0"), ver("unlock-map-markers", "1.0.0")]);
  const mapCtrl = lib("kiln", "worst-map-controls", "Map", [
    ver("worst-map-controls", "1.0.0", { settingsFor: { engine: "greeneye", id: "unlock-map-markers" } }),
  ]);

  // 1. Both ON -> bulkPlan OFF switches both off together, preserving pinned v1.0.0.
  const p = makeProfile({
    greeneye: [pm("unlock-map-markers", true, "1.0.0")],
    kiln: [pm("worst-map-controls", true, "1.0.0")],
  });
  let rows = buildRows(inputs({ library: [geMap, mapCtrl], profile: p }));
  let mapRow = displayRows(rows)[0];
  const offPlan = bulkPlan([mapRow], false, p);
  expect(offPlan.change.map((c) => `${c.kind}/${c.after.id}=${c.after.enabled}`)).toEqual([
    "greeneye/unlock-map-markers=false",
    "kiln/worst-map-controls=false",
  ]);
  applyBulk(p, offPlan.change, offPlan.optOuts);
  expect(p.mods.greeneye[0]).toMatchObject({ version: "1.0.0", enabled: false });
  expect(p.mods.kiln[0]).toMatchObject({ version: "1.0.0", enabled: false });
  expect(p.companionOptOuts).toBeUndefined();

  // 2. Both OFF (not opted out) -> bulkPlan ON switches both back on together (still pinned 1.0.0).
  rows = buildRows(inputs({ library: [geMap, mapCtrl], profile: p }));
  mapRow = displayRows(rows)[0];
  expect(mapRow.companionOptedOut).toBe(false);
  const onPlan = bulkPlan([mapRow], true, p);
  expect(onPlan.change.map((c) => `${c.kind}/${c.after.id}=${c.after.enabled}`)).toEqual([
    "greeneye/unlock-map-markers=true",
    "kiln/worst-map-controls=true",
  ]);
  applyBulk(p, onPlan.change, onPlan.optOuts);
  expect(p.mods.greeneye[0]).toMatchObject({ version: "1.0.0", enabled: true });
  expect(p.mods.kiln[0]).toMatchObject({ version: "1.0.0", enabled: true });

  // 3. Explicit opt-out: companion switched off while gameplay stays on.
  p.mods.kiln[0].enabled = false;
  // Even before companionOptOuts is written (e.g. via kilnctl), toggling pair OFF records opt-out!
  rows = buildRows(inputs({ library: [geMap, mapCtrl], profile: p }));
  mapRow = displayRows(rows)[0];
  expect(mapRow.companionOptedOut).toBe(true);
  expect(isCompanionOptedOut(p, mapRow, mapRow.pairedCompanion!)).toBe(true);

  const offOptPlan = bulkPlan([mapRow], false, p);
  expect(offOptPlan.change.map((c) => `${c.kind}/${c.after.id}=${c.after.enabled}`)).toEqual(["greeneye/unlock-map-markers=false"]);
  expect(offOptPlan.optOuts).toEqual([{ key: "kiln/worst-map-controls", before: false, after: true }]);
  applyBulk(p, offOptPlan.change, offOptPlan.optOuts);
  expect(p.companionOptOuts).toEqual(["kiln/worst-map-controls"]);

  // Turning pair back ON respects the persisted opt-out: ONLY gameplay turns on!
  rows = buildRows(inputs({ library: [geMap, mapCtrl], profile: p }));
  mapRow = displayRows(rows)[0];
  expect(mapRow.companionOptedOut).toBe(true);
  const onOptPlan = bulkPlan([mapRow], true, p);
  expect(onOptPlan.change.map((c) => `${c.kind}/${c.after.id}=${c.after.enabled}`)).toEqual(["greeneye/unlock-map-markers=true"]);
  applyBulk(p, onOptPlan.change, onOptPlan.optOuts);
  expect(p.mods.greeneye[0].enabled).toBe(true);
  expect(p.mods.kiln[0].enabled).toBe(false);

  // Undo reverts both mod states and companionOptOuts cleanly.
  const snap: Profile = JSON.parse(JSON.stringify(p));
  setCompanionOptOut(snap, "kiln/worst-map-controls", false);
  const p2 = makeProfile({ greeneye: [pm("unlock-map-markers", true, "1.0.0")], kiln: [pm("worst-map-controls", false, "1.0.0")] });
  const r2 = displayRows(buildRows(inputs({ library: [geMap, mapCtrl], profile: p2 })))[0];
  const off2 = bulkPlan([r2], false, p2);
  applyBulk(p2, off2.change, off2.optOuts);
  expect(p2.companionOptOuts).toEqual(["kiln/worst-map-controls"]);
  expect(revertBulk(p2, off2.change, new Set(), off2.optOuts)).toBe(0);
  expect(p2.mods.greeneye[0].enabled).toBe(true);
  expect(p2.companionOptOuts).toBeUndefined();
});

test("paired removal targets both by default, warns when keeping companion, and cleans up opt-outs", () => {
  const geMap = lib("greeneye", "unlock-map-markers", "Map", [ver("unlock-map-markers", "2.0.0"), ver("unlock-map-markers", "1.0.0")]);
  const mapCtrl = lib("kiln", "worst-map-controls", "Map", [
    ver("worst-map-controls", "1.0.0", { settingsFor: { engine: "greeneye", id: "unlock-map-markers" } }),
  ]);
  const p = makeProfile({
    greeneye: [pm("unlock-map-markers", true, "1.0.0")],
    kiln: [pm("worst-map-controls", false, "1.0.0")],
  }, ["kiln/worst-map-controls"]);
  const rows = buildRows(inputs({ library: [geMap, mapCtrl], profile: p }));
  const mapRow = displayRows(rows)[0];
  const compRow = mapRow.pairedCompanion!;

  const wholeTarget = { row: mapRow, version: null, companion: compRow };
  expect(hasPairedRemoval(wholeTarget)).toBe(true);
  expect(effectiveRemoveRows(wholeTarget, true).map((r) => r.key)).toEqual(["greeneye/unlock-map-markers", "kiln/worst-map-controls"]);
  expect(refsOfTarget(wholeTarget, true).map((r) => `${r.kind}/${r.id}@${r.version}`)).toEqual([
    "greeneye/unlock-map-markers@2.0.0",
    "greeneye/unlock-map-markers@1.0.0",
    "kiln/worst-map-controls@1.0.0",
  ]);
  // Removing both -> zero left-behind companion warning.
  expect(removalCompanionsForTarget(wholeTarget, rows, true)).toEqual([]);
  // Unchecking "Also remove paired Kiln settings" -> warns about left-behind companion!
  expect(removalCompanionsForTarget(wholeTarget, rows, false).map((c) => c.settings.map((s) => s.key))).toEqual([["kiln/worst-map-controls"]]);

  // Removing unused version 2.0.0 while 1.0.0 is pinned -> NOT a paired removal and no warning.
  const unusedTarget = { row: mapRow, version: "2.0.0", companion: compRow };
  expect(hasPairedRemoval(unusedTarget)).toBe(false);
  expect(effectiveRemoveRows(unusedTarget, true).map((r) => r.key)).toEqual(["greeneye/unlock-map-markers"]);
  expect(refsOfTarget(unusedTarget, true).map((r) => `${r.kind}/${r.id}@${r.version}`)).toEqual(["greeneye/unlock-map-markers@2.0.0"]);

  // Multi-select expands paired rows and withoutRows cleans up companionOptOuts.
  const expanded = expandPairedRemovals([mapRow]);
  expect(expanded.map((r) => r.key)).toEqual(["greeneye/unlock-map-markers", "kiln/worst-map-controls"]);
  withoutRows(p, expanded);
  expect(p.mods.greeneye).toEqual([]);
  expect(p.mods.kiln).toEqual([]);
  expect(p.companionOptOuts).toBeUndefined();
});

test("orphan companion stays visible with warning + quick action if target is in Library; companion errors stay visible while paired", () => {
  const geTeleport = lib("greeneye", "embervale-teleport", "Embervale Teleport");
  const teleportCtrl = lib("kiln", "teleport-controls", "Embervale Teleport", [
    ver("teleport-controls", "1.0.0", { settingsFor: { engine: "greeneye", id: "embervale-teleport" } }),
  ]);
  const deshroudedCtrl = lib("kiln", "deshrouded-controls", "Deshrouded", [
    ver("deshrouded-controls", "1.0.0", { settingsFor: { engine: "greeneye", id: "deshrouded" } }),
  ]);

  // Both orphans are in profile WITHOUT their target gameplay mod in profile.
  const pOrphan = makeProfile({
    kiln: [pm("teleport-controls", true), pm("deshrouded-controls", true)],
  });
  const orphanRows = buildRows(inputs({ library: [geTeleport, teleportCtrl, deshroudedCtrl], profile: pOrphan }));
  const visibleOrphans = displayRows(orphanRows);
  expect(visibleOrphans.map((r) => r.key)).toEqual([
    "kiln/deshrouded-controls",
    "greeneye/embervale-teleport",
    "kiln/teleport-controls",
  ]);
  const tpCtrlRow = visibleOrphans.find((r) => r.key === "kiln/teleport-controls")!;
  const dsCtrlRow = visibleOrphans.find((r) => r.key === "kiln/deshrouded-controls")!;
  expect(tpCtrlRow.pairedInto).toBeUndefined();
  expect(tpCtrlRow.note?.tone).toBe("warn");
  expect(tpCtrlRow.restoreTarget?.key).toBe("greeneye/embervale-teleport");
  expect(dsCtrlRow.pairedInto).toBeUndefined();
  expect(dsCtrlRow.note?.tone).toBe("warn");
  expect(dsCtrlRow.note?.text).toContain("greeneye:deshrouded");
  expect(dsCtrlRow.restoreTarget).toBeUndefined();

  // Also when orphan companion is disabled in profile while target is absent from profile: still stays separate & warns.
  const pOrphanOff = makeProfile({ kiln: [pm("teleport-controls", false)] });
  const orphanOffRows = displayRows(buildRows(inputs({ library: [geTeleport, teleportCtrl], profile: pOrphanOff })));
  const tpOff = orphanOffRows.find((r) => r.key === "kiln/teleport-controls")!;
  expect(tpOff.pairedInto).toBeUndefined();
  expect(tpOff.note?.tone).toBe("warn");
  expect(tpOff.restoreTarget?.key).toBe("greeneye/embervale-teleport");

  // Companion failure while paired stays surfaced on the paired row and in countLine.
  const pFail = makeProfile({
    greeneye: [pm("embervale-teleport", true)],
    kiln: [pm("teleport-controls", true)],
  });
  const previewFail: ResolvePreview = {
    side: "client",
    native: [],
    warnings: [],
    withWorld: [],
    kiln: {
      order: [],
      rejected: [{ id: "teleport-controls", dir: "teleport-controls", state: "failed", reason: "missing dependency ui-lib ^1.0" }],
    },
  };
  const pairedFailRows = buildRows(inputs({ library: [geTeleport, teleportCtrl], profile: pFail, preview: previewFail }));
  const visibleFail = displayRows(pairedFailRows);
  expect(visibleFail).toHaveLength(1);
  const issue = companionIssueNote(visibleFail[0], visibleFail[0].pairedCompanion!);
  expect(issue).toMatchObject({ tone: "warn", text: "Kiln settings: Needs ui-lib ^1.0" });
  expect(countLine(pairedFailRows).text).toContain("will not run: it needs ui-lib ^1.0");

  // Localized paired strings render cleanly across German and Simplified Chinese.
  registerLocale("de", de);
  setLanguage("de");
  expect(t("companions.pairedBadge")).toBe("+ Kiln-Einstellungen");
  expect(t("companions.removeInclude", { name: "Map" })).toContain("Map");
  registerLocale("zh-CN", zhCN);
  setLanguage("zh-CN");
  expect(t("companions.pairedBadge")).toBe("+ Kiln 设置");
  expect(t("companions.removedWithCompanion", { name: "Map" })).toContain("Map");
});

test("review regressions: off-row pill dimming, orphan opt-out clearing, revertBulk guard, and ModDetails full-row title", () => {
  const geMap = lib("greeneye", "unlock-map-markers", "Map");
  const mapCtrl = lib("kiln", "worst-map-controls", "Map", [
    ver("worst-map-controls", "1.0.0", { settingsFor: { engine: "greeneye", id: "unlock-map-markers" } }),
  ]);

  // 1. Gameplay OFF (not opted out): pill is rendered muted (.off), never glowing active gold.
  const pOff = makeProfile({
    greeneye: [pm("unlock-map-markers", false)],
    kiln: [pm("worst-map-controls", false)],
  });
  const rowsOff = buildRows(inputs({ library: [geMap, mapCtrl], profile: pOff }));
  const qcOff = setupQc([geMap, mapCtrl], pOff);
  const htmlOff = renderToStaticMarkup(
    <QueryClientProvider client={qcOff}>
      <MemoryRouter initialEntries={["/"]}>
        <MainList game={game} mods={fakeMods(rowsOff, pOff)} running={false} />
      </MemoryRouter>
    </QueryClientProvider>,
  );
  expect(htmlOff).toContain('class="k-mod-companion-pill off"');

  // 2. ModDetails receiving full `rows` (including folded companion) still displays clean title "Map" without false disambiguation.
  const detailsFull = renderToStaticMarkup(
    <QueryClientProvider client={qcOff}>
      <ModDetails row={displayRows(rowsOff)[0]} rows={rowsOff} updateStatus={undefined} nexusEnabled={false} onClose={() => {}} />
    </QueryClientProvider>,
  );
  expect(detailsFull).toContain(">Map</h3>");
  expect(detailsFull).not.toContain("Map (Greeneye · unlock-map-markers)");

  // 3. Enabling an orphan companion directly clears any stale companionOptOuts (and Undo restores it unless modified since).
  const pOrphan = makeProfile({ kiln: [pm("worst-map-controls", false)] }, ["kiln/worst-map-controls"]);
  const orphanRow = displayRows(buildRows(inputs({ library: [mapCtrl], profile: pOrphan })))[0];
  const onOrphan = bulkPlan([orphanRow], true, pOrphan);
  expect(onOrphan.optOuts).toEqual([{ key: "kiln/worst-map-controls", before: true, after: false }]);
  applyBulk(pOrphan, onOrphan.change, onOrphan.optOuts);
  expect(pOrphan.companionOptOuts).toBeUndefined();
  // If opt-out was explicitly set again since, revertBulk does not clobber it; otherwise Undo restores it.
  const modifiedSince: Profile = JSON.parse(JSON.stringify(pOrphan));
  modifiedSince.companionOptOuts = ["kiln/worst-map-controls"];
  revertBulk(modifiedSince, onOrphan.change, new Set(), onOrphan.optOuts);
  expect(modifiedSince.companionOptOuts).toEqual(["kiln/worst-map-controls"]);
  revertBulk(pOrphan, onOrphan.change, new Set(), onOrphan.optOuts);
  expect(pOrphan.companionOptOuts).toEqual(["kiln/worst-map-controls"]);

  // 4. Malformed raw settingsFor Kiln mod cannot be targeted as a gameplay mod by attachPairs, groupMods, or restoreTarget.
  const malformed = lib("kiln", "bad-settings", "Bad", [ver("bad-settings", "1.0.0", { manifest: { settingsFor: { engine: "invalid", id: "x" } } })]);
  const targetingBad = lib("kiln", "sub-settings", "Bad", [ver("sub-settings", "1.0.0", { settingsFor: { engine: "kiln", id: "bad-settings" } })]);
  const rawBadRows = buildRows(inputs({ library: [malformed, targetingBad], profile: makeProfile({ kiln: [pm("sub-settings", true)] }) }));
  const badRows = displayRows(rawBadRows);
  expect(badRows.map((r) => r.key).sort()).toEqual(["kiln/bad-settings", "kiln/sub-settings"]);
  expect(rawBadRows.find((r) => r.key === "kiln/sub-settings")?.restoreTarget).toBeUndefined();
  expect(groupMods(rawBadRows).map((g) => g.map((r) => r.key))).toEqual([["kiln/bad-settings"], ["kiln/sub-settings"]]);
});

test("round 2 regressions: unadded-companion opt-out persistence, usable auto-add, case-insensitive opt-outs, and live withoutRows", () => {
  const geMap = lib("greeneye", "unlock-map-markers", "Map");
  const mapCtrl = lib("kiln", "worst-map-controls", "Map", [
    ver("worst-map-controls", "1.0.0", { settingsFor: { engine: "greeneye", id: "unlock-map-markers" } }),
  ]);

  // 1. Gameplay ON while paired companion is only in Library (not in profile.mods): switching gameplay OFF persists opt-out!
  const pNoComp = makeProfile({ greeneye: [pm("unlock-map-markers", true)] });
  const rowNoComp = displayRows(buildRows(inputs({ library: [geMap, mapCtrl], profile: pNoComp })))[0];
  expect(rowNoComp.companionOptedOut).toBe(true);
  const offNoComp = bulkPlan([rowNoComp], false, pNoComp);
  expect(offNoComp.optOuts).toEqual([{ key: "kiln/worst-map-controls", before: false, after: true }]);
  applyBulk(pNoComp, offNoComp.change, offNoComp.optOuts);
  expect(pNoComp.companionOptOuts).toEqual(["kiln/worst-map-controls"]);
  expect(revertBulk(pNoComp, offNoComp.change, new Set(), offNoComp.optOuts)).toBe(0);
  expect(pNoComp.companionOptOuts).toBeUndefined();

  // 2. Changed-on-disk or server-only companion is NOT auto-added on first add (matches Rust companions::usable).
  const changedCtrl = lib("kiln", "worst-map-controls", "Map", [
    ver("worst-map-controls", "1.0.0", { changed: true, settingsFor: { engine: "greeneye", id: "unlock-map-markers" } }),
  ]);
  const pFresh = makeProfile({});
  const freshRow = displayRows(buildRows(inputs({ library: [geMap, changedCtrl], profile: pFresh })))[0];
  const onChanged = bulkPlan([freshRow], true, pFresh);
  expect(onChanged.change.map((c) => `${c.kind}/${c.after.id}`)).toEqual(["greeneye/unlock-map-markers"]);

  const serverCtrl = lib("kiln", "worst-map-controls", "Map", [
    ver("worst-map-controls", "1.0.0", { side: "server", settingsFor: { engine: "greeneye", id: "unlock-map-markers" } }),
  ]);
  const freshServerRow = displayRows(buildRows(inputs({ library: [geMap, serverCtrl], profile: pFresh })))[0];
  const onServer = bulkPlan([freshServerRow], true, pFresh);
  expect(onServer.change.map((c) => `${c.kind}/${c.after.id}`)).toEqual(["greeneye/unlock-map-markers"]);

  // 3. Case-insensitive / trimmed companionOptOuts parity with Rust.
  const pCased = makeProfile({}, [" Kiln/Worst-Map-Controls "]);
  expect(hasCompanionOptOut(pCased.companionOptOuts, "kiln/worst-map-controls")).toBe(true);
  const casedRow = displayRows(buildRows(inputs({ library: [geMap, mapCtrl], profile: pCased })))[0];
  expect(casedRow.companionOptedOut).toBe(true);
  expect(bulkPlan([casedRow], true, pCased).change.map((c) => `${c.kind}/${c.after.id}`)).toEqual(["greeneye/unlock-map-markers"]);
  setCompanionOptOut(pCased, "kiln/worst-map-controls", false);
  expect(pCased.companionOptOuts).toBeUndefined();

  // 4. withoutRows checks live profile entries instead of stale row.entry snapshot.
  const staleRows = buildRows(inputs({ library: [geMap, mapCtrl], profile: makeProfile({}) }));
  const liveProfile = makeProfile({
    greeneye: [pm("unlock-map-markers", true)],
    kiln: [pm("worst-map-controls", true)],
  }, [" Kiln/Worst-Map-Controls "]);
  withoutRows(liveProfile, staleRows);
  expect(liveProfile.mods.greeneye).toEqual([]);
  expect(liveProfile.mods.kiln).toEqual([]);
  expect(liveProfile.companionOptOuts).toBeUndefined();
});

test("round 3 regressions: identical age warning dedup, ambiguous companion tie refusal, and normalized revertBulk touched check", () => {
  const geMap = lib("greeneye", "unlock-map-markers", "Map");
  const mapCtrl = lib("kiln", "worst-map-controls", "Map", [
    ver("worst-map-controls", "1.0.0", { settingsFor: { engine: "greeneye", id: "unlock-map-markers" } }),
  ]);

  // 1. Identical mod_age warning on both gameplay and paired companion is not duplicated; companion-only age warning still surfaces.
  const pBothOn = makeProfile({
    greeneye: [pm("unlock-map-markers", true)],
    kiln: [pm("worst-map-controls", true)],
  });
  const ageBoth = {
    game: { linked: "2026-12-10T00:00:00Z", build: "9001" },
    mods: [
      { kind: "greeneye" as const, id: "unlock-map-markers", hash: geMap.versions[0].hash, made: "2026-12-01T00:00:00Z", signal: "builds" as const, soft: false },
      { kind: "kiln" as const, id: "worst-map-controls", hash: mapCtrl.versions[0].hash, made: "2026-12-01T00:00:00Z", signal: "builds" as const, soft: false },
    ],
  };
  const bothOldRow = displayRows(buildRows(inputs({ library: [geMap, mapCtrl], profile: pBothOn, age: ageBoth })))[0];
  expect(bothOldRow.age?.text).toBeTruthy();
  expect(companionIssueNote(bothOldRow, bothOldRow.pairedCompanion!)).toBeNull();

  const ageCompOnly = {
    game: ageBoth.game,
    mods: [ageBoth.mods[1]],
  };
  const compOldRow = displayRows(buildRows(inputs({ library: [geMap, mapCtrl], profile: pBothOn, age: ageCompOnly })))[0];
  expect(companionIssueNote(compOldRow, compOldRow.pairedCompanion!)?.text).toContain(compOldRow.pairedCompanion!.age!.text);

  // 2. Ambiguous companion copies (same version, same suitability, different hashes) are NOT auto-picked on first add.
  const tiedCtrl = lib("kiln", "worst-map-controls", "Map", [
    ver("worst-map-controls", "1.0.0", { hash: hash("ctrl-copy-a"), settingsFor: { engine: "greeneye", id: "unlock-map-markers" } }),
    ver("worst-map-controls", "1.0.0", { hash: hash("ctrl-copy-b"), settingsFor: { engine: "greeneye", id: "unlock-map-markers" } }),
  ]);
  const pFresh = makeProfile({});
  const tiedRow = displayRows(buildRows(inputs({ library: [geMap, tiedCtrl], profile: pFresh })))[0];
  expect(bulkPlan([tiedRow], true, pFresh).change.map((c) => `${c.kind}/${c.after.id}`)).toEqual(["greeneye/unlock-map-markers"]);

  // Newest changed + older clean companion declaring settingsFor -> picks older clean companion (matches Rust companions::pick).
  const fallbackCtrl = lib("kiln", "worst-map-controls", "Map", [
    ver("worst-map-controls", "2.0.0", { changed: true, settingsFor: { engine: "greeneye", id: "unlock-map-markers" } }),
    ver("worst-map-controls", "1.0.0", { settingsFor: { engine: "greeneye", id: "unlock-map-markers" } }),
  ]);
  const fbRow = displayRows(buildRows(inputs({ library: [geMap, fallbackCtrl], profile: pFresh })))[0];
  expect(bulkPlan([fbRow], true, pFresh).change.map((c) => `${c.kind}/${c.after.id}@${c.after.version}`)).toEqual([
    "greeneye/unlock-map-markers@1.0.0",
    "kiln/worst-map-controls@1.0.0",
  ]);

  // 3. revertBulk honors normalized lowercase keys in `touched` even if an opt-out record carries mixed case.
  const pRev = makeProfile({}, ["kiln/worst-map-controls"]);
  revertBulk(pRev, [], new Set(["kiln/worst-map-controls"]), [{ key: " Kiln/Worst-Map-Controls ", before: false, after: true }]);
  expect(pRev.companionOptOuts).toEqual(["kiln/worst-map-controls"]);
});
