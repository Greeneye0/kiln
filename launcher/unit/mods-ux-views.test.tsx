import { afterEach, expect, spyOn, test } from "bun:test";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import * as dom from "react-dom";
import { renderToStaticMarkup } from "react-dom/server";
import * as routing from "react-router-dom";
import { MemoryRouter } from "react-router-dom";
import type { ForeignClashes, GameInstall, LibraryEntry, Profile, ResolvePreview } from "../src/api/commands";
import { qk } from "../src/api/hooks";
import { emptyMods } from "../src/api/kinds";
import { AcknowledgedClashesModal, ForeignClashNotice } from "../src/components/ForeignClashNotice";
import DeckMods from "../src/deck/screens/Mods";
import { setLanguage } from "../src/i18n";
import LoadOrder from "../src/pages/mods/LoadOrder";
import type { ModRow } from "../src/shell/mods";
import type { useMods } from "../src/shell/useMods";

const game: GameInstall = {
  id: "g1",
  kind: "client",
  path: "/games/Enshrouded",
  exe: "enshrouded.exe",
  appId: 1203620,
  library: null,
  platform: "proton",
  prefix: null,
  buildId: null,
  exeSha256: null,
  steamFlavor: null,
  pathMode: "copy",
  source: "manual",
};

const hashA = "kdh1:" + "a".repeat(64);
const hashB = "kdh1:" + "b".repeat(64);
const hashC = "kdh1:" + "c".repeat(64);

const profile: Profile = {
  format: 1,
  id: "p1",
  name: "Main",
  created: "2026-12-01T00:00:00Z",
  updated: "2026-12-01T00:00:00Z",
  generation: 1,
  notes: "",
  mods: {
    ...emptyMods(),
    shroudforge: [
      { id: "building-tools", version: "0.35.3", hash: hashA, enabled: true },
      { id: "transmog-station", version: "1.2.0", hash: hashB, enabled: true },
    ],
    greeneye: [{ id: "zoom-out", version: "1.0.0", hash: hashC, enabled: true }],
  },
  dropins: [],
  dataDir: "shared",
  server: null,
};

const library: LibraryEntry[] = [
  { kind: "shroudforge", id: "building-tools", name: "Building Tools", versions: [{ version: "0.35.3", hash: hashA, folder: "/lib/bt", imported: "", side: "client", clients: "mod", size: 1, source: null, manifestId: null, manifest: null }] },
  { kind: "shroudforge", id: "transmog-station", name: "Transmogrification Station", versions: [{ version: "1.2.0", hash: hashB, folder: "/lib/ts", imported: "", side: "client", clients: "mod", size: 1, source: null, manifestId: null, manifest: null }] },
  { kind: "greeneye", id: "zoom-out", name: "Zoom Out", versions: [{ version: "1.0.0", hash: hashC, folder: "/lib/zo", imported: "", side: "client", clients: "mod", size: 1, source: null, manifestId: null, manifest: null }] },
];

const clashesData = (acknowledged: ForeignClashes["acknowledged"] = []): ForeignClashes => ({
  session: "2026-12-07T00:00:00Z",
  clashes: [
    {
      key: "shroudforge:building-tools|shroudforge:transmog-station",
      a: { kind: "shroudforge", id: "transmog-station", name: "Transmogrification Station", modules: ["ts.dll"], on: true, version: "1.2.0" },
      b: { kind: "shroudforge", id: "building-tools", name: "Building Tools", modules: ["bt.dll"], on: true, version: "0.35.3" },
      how: "needs",
      places: [{ how: "needs", rva: "0x1000", symbol: "ui/NativeTextLine", feature: "its menu" }],
    },
    {
      key: "greeneye:zoom-out|shroudforge:building-tools",
      a: { kind: "greeneye", id: "zoom-out", name: "Zoom Out", modules: ["zo.dll"], on: true, version: "1.0.0" },
      b: { kind: "shroudforge", id: "building-tools", name: "Building Tools", modules: ["bt.dll"], on: true, version: "0.35.3" },
      how: "function",
      places: [{ how: "function", rva: "0x2000", symbol: null }],
    },
  ],
  curated: [],
  off: [],
  acknowledged,
});

const clients: QueryClient[] = [];
let portalSpy: ReturnType<typeof spyOn> | undefined;
let outletSpy: ReturnType<typeof spyOn> | undefined;
const origDoc = Object.getOwnPropertyDescriptor(globalThis, "document");

afterEach(() => {
  setLanguage("en");
  portalSpy?.mockRestore();
  portalSpy = undefined;
  outletSpy?.mockRestore();
  outletSpy = undefined;
  if (origDoc) Object.defineProperty(globalThis, "document", origDoc);
  else Reflect.deleteProperty(globalThis, "document");
  clients.splice(0).forEach((c) => c.clear());
});

function setupQc(clashes?: ForeignClashes): QueryClient {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity, gcTime: Infinity } } });
  clients.push(qc);
  qc.setQueryData(qk.games, [game]);
  qc.setQueryData(qk.settings, { defaultGameId: game.id });
  qc.setQueryData(qk.gameStatus(game.id), { running: false, steamUpdating: false, runtime: { installed: true, receipt: null, proxy: null, modified: [], missingFiles: [], upgradeAvailable: null } });
  qc.setQueryData(qk.active(game.id), { profileId: profile.id, activated: "2026-12-01T00:00:00Z" });
  qc.setQueryData(qk.profiles, [{ id: profile.id, name: profile.name, counts: {} }]);
  qc.setQueryData(qk.profile(profile.id), profile);
  qc.setQueryData(qk.library(null), library);
  qc.setQueryData(qk.launchState(game.id), { boot: null, native: null, mods: null, stale: false });
  qc.setQueryData(["found_scan", game.id, profile.id], { gameId: game.id, profileId: profile.id, kilnInstalled: true, mods: [], unreadable: [], truncated: false, loaders: [] });
  qc.setQueryData(["mod_age", game.id], { game: null, mods: [] });
  if (clashes) qc.setQueryData(["foreign_clashes", game.id, profile.id, profile.generation], clashes);
  return qc;
}

function fakeMods(rows: ModRow[]): ReturnType<typeof useMods> {
  return {
    rows,
    count: { on: rows.filter((r) => r.on).length, off: rows.filter((r) => !r.on).length, text: "" },
    profile,
    profileId: profile.id,
    summary: null,
    installed: true,
    loading: false,
    edit: { profile, query: { isLoading: false, error: null } as never, saving: false, update: () => {}, toggle: () => {}, add: () => {}, remove: () => {}, flush: async () => true },
    toggle: () => {},
    setVersion: () => {},
    drop: () => {},
    setAll: () => null,
    restoreSet: () => null,
    undoAll: async () => ({ ok: true, kept: 0 }),
    error: null,
    found: { data: undefined } as never,
    preview: { data: undefined } as never,
  };
}

function stubDocAndPortals() {
  Object.defineProperty(globalThis, "document", { value: { querySelector: () => null, body: {} }, configurable: true });
  portalSpy = spyOn(dom, "createPortal").mockImplementation((node) => node as never);
}

test("ForeignClashNotice hides acknowledged pair while keeping unacknowledged pair visible in both Desktop and Deck", () => {
  const acked = [{ key: "shroudforge:building-tools|shroudforge:transmog-station", aId: "shroudforge:building-tools", aVersion: "0.35.3", bId: "shroudforge:transmog-station", bVersion: "1.2.0" }];
  const qc = setupQc(clashesData(acked));
  const rows: ModRow[] = [
    { key: "shroudforge/building-tools", kind: "shroudforge", id: "building-tools", name: "Building Tools", version: "0.35.3", on: true, entry: profile.mods.shroudforge[0], lib: library[0], found: null, note: null, wontRun: null, changed: null, withWorld: false, staysOff: false },
    { key: "shroudforge/transmog-station", kind: "shroudforge", id: "transmog-station", name: "Transmogrification Station", version: "1.2.0", on: true, entry: profile.mods.shroudforge[1], lib: library[1], found: null, note: null, wontRun: null, changed: null, withWorld: false, staysOff: false },
    { key: "greeneye/zoom-out", kind: "greeneye", id: "zoom-out", name: "Zoom Out", version: "1.0.0", on: true, entry: profile.mods.greeneye[0], lib: library[2], found: null, note: null, wontRun: null, changed: null, withWorld: false, staysOff: false },
  ];
  const mods = fakeMods(rows);
  for (const deck of [false, true]) {
    const html = renderToStaticMarkup(<QueryClientProvider client={qc}><ForeignClashNotice game={game} mods={mods} deck={deck} /></QueryClientProvider>);
    expect(html).toContain("Zoom Out");
    expect(html).not.toContain("Transmogrification Station");
    expect(html).toContain("1 pair marked OK.");
    expect(html).toContain("Show again");
  }

  // When both pairs are acknowledged, banner disappears
  const qcAll = setupQc(clashesData([
    ...acked,
    { key: "greeneye:zoom-out|shroudforge:building-tools", aId: "greeneye:zoom-out", aVersion: "1.0.0", bId: "shroudforge:building-tools", bVersion: "0.35.3" },
  ]));
  expect(renderToStaticMarkup(<QueryClientProvider client={qcAll}><ForeignClashNotice game={game} mods={mods} /></QueryClientProvider>)).toBe("");
});

test("AcknowledgedClashesModal renders Desktop modal and Steam Deck Dialog cleanly", () => {
  stubDocAndPortals();
  const acked = [{ key: "greeneye:zoom-out|shroudforge:building-tools", aId: "greeneye:zoom-out", aVersion: "1.0.0", bId: "shroudforge:building-tools", bVersion: "0.35.3" }];
  const qc = setupQc(clashesData(acked));
  const mods = fakeMods([
    { key: "shroudforge/building-tools", kind: "shroudforge", id: "building-tools", name: "Building Tools", version: "0.35.3", on: true, entry: profile.mods.shroudforge[0], lib: library[0], found: null, note: null, wontRun: null, changed: null, withWorld: false, staysOff: false },
    { key: "greeneye/zoom-out", kind: "greeneye", id: "zoom-out", name: "Zoom Out", version: "1.0.0", on: true, entry: profile.mods.greeneye[0], lib: library[2], found: null, note: null, wontRun: null, changed: null, withWorld: false, staysOff: false },
  ]);

  const desktopHtml = renderToStaticMarkup(
    <QueryClientProvider client={qc}>
      <AcknowledgedClashesModal open onClose={() => {}} game={game} mods={mods} />
    </QueryClientProvider>,
  );
  expect(desktopHtml).toContain("Hidden clash warnings");
  expect(desktopHtml).toContain("Zoom Out 1.0.0 + Building Tools 0.35.3");
  expect(desktopHtml).toContain('data-testid="foreign-clash-clear-all"');

  const deckHtml = renderToStaticMarkup(
    <QueryClientProvider client={qc}>
      <AcknowledgedClashesModal open onClose={() => {}} game={game} mods={mods} deck />
    </QueryClientProvider>,
  );
  expect(deckHtml).toContain('data-deck-dialog="acknowledged-clashes"');
  expect(deckHtml).toContain("Zoom Out 1.0.0 + Building Tools 0.35.3");
  expect(deckHtml).toContain('data-deck-id="foreign-clash-unack-greeneye:zoom-out|shroudforge:building-tools"');
  expect(deckHtml).toContain('data-deck-id="foreign-clash-clear-all"');
});

test("Deck Mods screen exposes Hidden clash warnings even when all clashes are acknowledged", () => {
  const acked = [
    { key: "shroudforge:building-tools|shroudforge:transmog-station", aId: "shroudforge:building-tools", aVersion: "0.35.3", bId: "shroudforge:transmog-station", bVersion: "1.2.0" },
    { key: "greeneye:zoom-out|shroudforge:building-tools", aId: "greeneye:zoom-out", aVersion: "1.0.0", bId: "shroudforge:building-tools", bVersion: "0.35.3" },
  ];
  const qc = setupQc(clashesData(acked));
  const html = renderToStaticMarkup(
    <QueryClientProvider client={qc}>
      <MemoryRouter initialEntries={["/deck/mods"]}>
        <DeckMods />
      </MemoryRouter>
    </QueryClientProvider>,
  );
  expect(html).not.toContain("data-foreign-clash");
  expect(html).toContain('data-deck-id="foreign-clash-manage"');
  expect(html).toContain("Hidden clash warnings (2)");
});

// kiln#343: Air Time and Town Portals (Greeneye, the player's own folders) share one game function and both opted in
const engineData = (acknowledged: ForeignClashes["acknowledged"] = [], withClashes = false): ForeignClashes => {
  const ge = (id: string, name: string) => ({ kind: "greeneye" as const, id, name, modules: [`${id}.dll`], on: null, version: "1.4.0", engineManaged: true });
  return {
    ...clashesData(acknowledged),
    clashes: withClashes ? clashesData().clashes : [],
    engineManaged: [{ key: "greeneye:air-time|greeneye:town-portals", a: ge("air-time", "Air Time"), b: ge("town-portals", "Town Portals"), how: "function",
      places: [{ how: "function", rva: "0x2dbe24", symbol: "ui/PortalList" }] }],
  };
};
const engineSentence = "Air Time and Town Portals both change the game&#x27;s menu and on-screen text code (ui/PortalList).";

test("pairs left to their engine never show the Play warning, on Desktop and Deck", () => {
  const mods = fakeMods([]);
  const qc = setupQc(engineData());
  for (const deck of [false, true]) {
    expect(renderToStaticMarkup(<QueryClientProvider client={qc}><ForeignClashNotice game={game} mods={mods} deck={deck} /></QueryClientProvider>)).toBe("");
  }
  // beside a real warning: only the warning
  const html = renderToStaticMarkup(<QueryClientProvider client={setupQc(engineData([], true))}><ForeignClashNotice game={game} mods={mods} /></QueryClientProvider>);
  expect(html).toContain("data-foreign-clash");
  expect(html).toContain("2 pairs of mods change the same game code");
  expect(html).not.toContain("Air Time");
});

test("the hidden-warnings dialog lists pairs left to their engine read only, with or without pairs marked OK", () => {
  stubDocAndPortals();
  const mods = fakeMods([]);
  const render = (data: ForeignClashes, deck: boolean) => renderToStaticMarkup(
    <QueryClientProvider client={setupQc(data)}>
      <AcknowledgedClashesModal open onClose={() => {}} game={game} mods={mods} deck={deck} />
    </QueryClientProvider>,
  );
  for (const deck of [false, true]) {
    // only pairs left to their engine: their section alone, nothing to show again or clear
    const html = render(engineData(), deck);
    expect(html).toContain("Left to their engine");
    expect(html).toContain(engineSentence);
    expect(html).not.toContain("No pairs are currently marked OK.");
    expect(html).not.toContain("foreign-clash-clear-all");
    expect(html).not.toContain("Show again");
    expect(html).toContain(deck ? 'data-foreign-clash-engine-pair="greeneye:air-time|greeneye:town-portals"' : 'data-testid="foreign-clash-engine-greeneye:air-time|greeneye:town-portals"');
    // Deck: the read-only pairs have no D-pad stops, so they sit in the dialog's one scroll area (the right stick's)
    if (deck) {
      const scroll = html.indexOf('class="deck-list deck-scroll"');
      expect(scroll).toBeGreaterThanOrEqual(0);
      expect(scroll).toBeLessThan(html.indexOf("data-foreign-clash-engine"));
    }
    // with a pair marked OK: both sections, the marked pair can be shown again
    const acked = [{ key: "greeneye:zoom-out|shroudforge:building-tools", aId: "greeneye:zoom-out", aVersion: "1.0.0", bId: "shroudforge:building-tools", bVersion: "0.35.3" }];
    const both = render(engineData(acked, true), deck);
    expect(both).toContain("Warnings for these pairs stay hidden until either mod&#x27;s version changes.");
    expect(both).toContain("Show again");
    expect(both).toContain("Left to their engine");
    expect(both).toContain(engineSentence);
    expect(both.indexOf("Show again")).toBeLessThan(both.indexOf("Left to their engine"));
  }
  // nothing hidden at all: as before
  const none = render({ ...clashesData(), engineManaged: [] }, false);
  expect(none).toContain("No pairs are currently marked OK.");
  expect(none).not.toContain("Left to their engine");
});

// kiln#346: a launcher before 0.2.0-dev.33.15 marked the same Greeneye pair OK by its shadow copies' paths
test("the hidden-warnings dialog offers the optional old .hot cleanup only for pairs left to their engine, on Desktop and Deck", () => {
  stubDocAndPortals();
  const mods = fakeMods([]);
  const hot = (id: string) => `dll:greeneye/${id}/.hot/${id}.46808.1.dll`;
  const old = { key: `${hot("air-time")}|${hot("town-portals")}`, aId: hot("air-time"), aVersion: "", bId: hot("town-portals"), bVersion: "" };
  const pinned = { key: "greeneye:zoom-out|shroudforge:building-tools", aId: "greeneye:zoom-out", aVersion: "1.0.0", bId: "shroudforge:building-tools", bVersion: "0.35.3" };
  const render = (data: ForeignClashes, deck: boolean) => renderToStaticMarkup(
    <QueryClientProvider client={setupQc(data)}>
      <AcknowledgedClashesModal open onClose={() => {}} game={game} mods={mods} deck={deck} />
    </QueryClientProvider>,
  );
  for (const deck of [false, true]) {
    const id = deck ? 'data-deck-id="foreign-clash-clean-hot"' : 'data-testid="foreign-clash-clean-hot"';
    const html = render(engineData([old, pinned]), deck);
    expect(html).toContain(id);
    expect(html).toContain("Remove old .hot pairs (1)");
    // beside it, as before: each pair's Show again, Show all again, and the pair left to Greeneye
    expect(html).toContain(deck ? 'data-deck-id="foreign-clash-clear-all"' : 'data-testid="foreign-clash-clear-all"');
    expect(html).toContain(engineSentence);
    // nothing to clean: no button
    expect(render(engineData([pinned]), deck)).not.toContain("foreign-clash-clean-hot");
    // the old pair without the pair left to its engine: nothing proves it redundant, no button
    expect(render({ ...engineData([old]), engineManaged: [] }, deck)).not.toContain("foreign-clash-clean-hot");
  }
});

test("Deck Mods screen counts pairs left to their engine in Hidden clash warnings", () => {
  const html = (data: ForeignClashes) => renderToStaticMarkup(
    <QueryClientProvider client={setupQc(data)}>
      <MemoryRouter initialEntries={["/deck/mods"]}>
        <DeckMods />
      </MemoryRouter>
    </QueryClientProvider>,
  );
  const only = html(engineData());
  expect(only).not.toContain("data-foreign-clash=");
  expect(only).toContain('data-deck-id="foreign-clash-manage"');
  expect(only).toContain("Hidden clash warnings (1)");
  const acked = [
    { key: "shroudforge:building-tools|shroudforge:transmog-station", aId: "shroudforge:building-tools", aVersion: "0.35.3", bId: "shroudforge:transmog-station", bVersion: "1.2.0" },
    { key: "greeneye:zoom-out|shroudforge:building-tools", aId: "greeneye:zoom-out", aVersion: "1.0.0", bId: "shroudforge:building-tools", bVersion: "0.35.3" },
  ];
  expect(html(engineData(acked, true))).toContain("Hidden clash warnings (3)");
  expect(html({ ...clashesData(), engineManaged: [] })).not.toContain('data-deck-id="foreign-clash-manage"');
});

test("LoadOrder Copy mod list button is disabled while empty or while resolve preview is loading", () => {
  stubDocAndPortals();
  outletSpy = spyOn(routing, "useOutletContext").mockReturnValue({ aside: {} });

  // 1. Empty profile: disabled
  const qcEmpty = setupQc();
  qcEmpty.setQueryData(qk.profile(profile.id), { ...profile, mods: emptyMods() });
  qcEmpty.setQueryData(qk.library(null), []);
  qcEmpty.setQueryData(qk.resolve(profile.id, "client", game.id), { side: "client", kiln: { order: [], rejected: [] }, withWorld: [], warnings: [], native: [] } as ResolvePreview);
  const emptyHtml = renderToStaticMarkup(
    <QueryClientProvider client={qcEmpty}>
      <MemoryRouter initialEntries={["/mods/order"]}>
        <LoadOrder />
      </MemoryRouter>
    </QueryClientProvider>,
  );
  const emptyBtn = /<button[^>]*data-testid="copy-mod-list"[^>]*>/.exec(emptyHtml)?.[0] ?? "";
  expect(emptyBtn).toContain("disabled");

  // 2. Disabled mod exists alongside an enabled Kiln mod, while preview is still loading: disabled so incomplete list isn't copied
  const qcLoading = setupQc();
  qcLoading.setQueryData(qk.profile(profile.id), {
    ...profile,
    mods: {
      ...emptyMods(),
      kiln: [
        { id: "enabled-kiln", version: "1.0.0", hash: hashA, enabled: true },
        { id: "off-kiln", version: "1.0.0", hash: hashB, enabled: false },
      ],
    },
  });
  qcLoading.setQueryData(qk.library(null), [
    { kind: "kiln", id: "enabled-kiln", name: "Enabled Kiln", versions: [{ version: "1.0.0", hash: hashA, folder: "/lib/ek", imported: "", side: "both", clients: "kiln", size: 1, source: null, manifestId: null, manifest: null }] },
    { kind: "kiln", id: "off-kiln", name: "Off Kiln", versions: [{ version: "1.0.0", hash: hashB, folder: "/lib/ok", imported: "", side: "both", clients: "kiln", size: 1, source: null, manifestId: null, manifest: null }] },
  ]);
  const loadingHtml = renderToStaticMarkup(
    <QueryClientProvider client={qcLoading}>
      <MemoryRouter initialEntries={["/mods/order"]}>
        <LoadOrder />
      </MemoryRouter>
    </QueryClientProvider>,
  );
  const loadingBtn = /<button[^>]*data-testid="copy-mod-list"[^>]*>/.exec(loadingHtml)?.[0] ?? "";
  expect(loadingBtn).toContain("disabled");

  // 3. Once preview resolves, button is enabled
  qcLoading.setQueryData(qk.resolve(profile.id, "client", game.id), { side: "client", kiln: { order: ["enabled-kiln"], rejected: [] }, withWorld: [], warnings: [], native: [] } as ResolvePreview);
  const readyHtml = renderToStaticMarkup(
    <QueryClientProvider client={qcLoading}>
      <MemoryRouter initialEntries={["/mods/order"]}>
        <LoadOrder />
      </MemoryRouter>
    </QueryClientProvider>,
  );
  const readyBtn = /<button[^>]*data-testid="copy-mod-list"[^>]*>/.exec(readyHtml)?.[0] ?? "";
  expect(readyBtn).not.toContain("disabled");
});
