import { afterEach, expect, spyOn, test } from "bun:test";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import * as queries from "@tanstack/react-query";
import * as routing from "react-router-dom";
import * as api from "../src/api/commands";
import { usePlayControl } from "../src/shell/play";
import * as virtual from "@tanstack/react-virtual";
import * as dom from "react-dom";
import { Children, isValidElement, type ReactNode } from "react";
import { DeckToaster } from "../src/deck/ui";
import DeckKiln from "../src/deck/screens/Kiln";
import { renderToStaticMarkup } from "react-dom/server";
import { MemoryRouter } from "react-router-dom";
import { readdirSync, readFileSync } from "node:fs";
import type { GameInstall, InstallReceipt, InstallState, RuntimeBundle } from "../src/api/commands";
import { qk, useGameSel, useRuntimeChanges } from "../src/api/hooks";
import RuntimePage from "../src/pages/RuntimePage";
import * as runtimeChange from "../src/shell/runtimeChange";
import { useToasts } from "../src/ui";
import { t } from "../src/i18n";

const game = { id: "repair-game", kind: "client", platform: "windows", path: "/fixture/game", exe: "enshrouded.exe" } as GameInstall;
const receipt: InstallReceipt = { format: 1, installId: game.id, installed: "2026-12-05T12:00:00Z", side: "client",
  runtime: { version: "0.2.0-dev+repair", components: ["core"] }, files: [], replaced: [] };
const bundle: RuntimeBundle = { version: receipt.runtime.version, kiln: "0.2.0-dev", file: "/fixture/bundle.zip", sha256: "test",
  created: null, sides: ["client"], components: ["core"], parts: [{ name: "core", sides: ["client"], default: true }] };
const clients: QueryClient[] = [];
let table: ReturnType<typeof spyOn> | undefined;

afterEach(() => {
  table?.mockRestore();
  clients.splice(0).forEach((c) => c.clear());
  useToasts.setState({ items: [] });
});

function render(over: Partial<InstallState> = {}, options: { running?: boolean; steamUpdating?: boolean; available?: boolean; repair?: boolean; path?: string; games?: GameInstall[]; unread?: boolean } = {}, content = <RuntimePage />) {
  // The table is virtualized against a browser viewport; expose its one bundle row during server rendering.
  table = spyOn(virtual, "useVirtualizer").mockReturnValue({ getTotalSize: () => 50, getVirtualItems: () => [{ index: 0, start: 0 }] } as never);
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity, gcTime: Infinity } } });
  clients.push(qc);
  const runtime: InstallState = { installed: true, receipt, proxy: null, modified: [], missingFiles: [], upgradeAvailable: null, ...over };
  qc.setQueryData(qk.games, options.games ?? [game]);
  qc.setQueryData(qk.settings, { defaultGameId: game.id });
  // `unread`: neither the game's status nor its Kiln has answered yet (a slow disk)
  if (!options.unread) for (const g of (options.games ?? [game])) qc.setQueryData(qk.gameStatus(g.id), { running: false, steamUpdating: false, ...options, runtime });
  qc.setQueryData(qk.launchState(game.id), { boot: null, stale: true });
  if (!options.unread) for (const g of (options.games ?? [game])) qc.setQueryData(qk.runtimeStatus(g.id), runtime);
  qc.setQueryData(qk.runtimeList, options.available === false ? [] : [bundle]);
  return renderToStaticMarkup(<QueryClientProvider client={qc}><MemoryRouter initialEntries={[options.path ?? (options.repair ? "/runtime?repair=1" : "/runtime")]}>{content}</MemoryRouter></QueryClientProvider>);
}

const repairButtons = (html: string) => [...html.matchAll(/<button\b([^>]*)>Repair<\/button>/g)].map((m) => m[1]);

for (const file of ["dinput8.dll", "kiln/kiln-core.dll"]) test(`changed ${file} offers Repair on both the banner and installed bundle row`, () => {
  const buttons = repairButtons(render({ modified: [file] }));
  expect(buttons).toHaveLength(2);
  expect(buttons.every((b) => !b.includes("disabled"))).toBe(true);
});

test("missing files still offer Repair, while missing parts alone offer Reinstall", () => {
  expect(repairButtons(render({ modified: ["dinput8.dll"], missingFiles: ["dinput8.dll"] }))).toHaveLength(2);
  table?.mockRestore();
  const html = render({ missingParts: ["emf"] });
  expect(html.match(/>Reinstall<\/button>/g)).toHaveLength(2);
});

test("an intact installed bundle stays disabled and does not offer Repair", () => {
  const html = render();
  expect(repairButtons(html)).toHaveLength(0);
  expect(html).toMatch(/<button[^>]*disabled=""[^>]*>Installed<\/button>/);
});

for (const hold of [{ running: true }, { steamUpdating: true }]) test(`Repair waits while ${Object.keys(hold)[0]}`, () => {
  const buttons = repairButtons(render({ modified: ["dinput8.dll"] }, hold));
  expect(buttons).toHaveLength(2);
  expect(buttons.every((b) => b.includes("disabled"))).toBe(true);
});

test("Repair waits for an existing runtime change", () => {
  // Zustand's server snapshot reads the store's initial state, not its current state.
  const initial = useRuntimeChanges.getInitialState(), last = initial.last;
  initial.last = { [game.id]: { what: "Repair", version: bundle.version, taskId: null, state: "running", error: null, at: 0 } };
  try {
    const buttons = repairButtons(render({ modified: ["dinput8.dll"] }));
    expect(buttons).toHaveLength(2);
    expect(buttons.every((b) => b.includes("disabled"))).toBe(true);
  } finally { initial.last = last; }
});

// (33.17, HTR: Play's card said Install Kiln while the game was read) the page says it is reading, and offers no
// Install, on its header or on a bundle, until the game's Kiln is known; once it is, Install shows when Kiln is not in it
test("while the game's Kiln is read nothing offers Install; once it is known not to be there, Install shows", () => {
  const reading = render({}, { unread: true });
  expect(reading).toContain(t("runtime.reading"));
  expect(reading).not.toMatch(/>(Install|Installed|Update|Roll back|Repair|Reinstall)<\/button>/);
  table?.mockRestore();
  const none = render({ installed: false, receipt: null });
  expect(none).toContain(t("runtime.notInstalled"));
  expect(none.match(/>Install<\/button>/g)).toHaveLength(2);
  table?.mockRestore();
  expect(render()).toMatch(/<button[^>]*disabled=""[^>]*>Installed<\/button>/);
});

test("without the installed bundle the Changed banner does not offer an unusable Repair", () => {
  expect(repairButtons(render({ modified: ["dinput8.dll"] }, { available: false }))).toHaveLength(0);
});

test("a blocked repair shows the reason without any reinstall shortcut, even with missing files or parts", () => {
  const reason = "Another file already occupies xinput9_1_0.dll";
  const html = render({ modified: ["dinput8.dll", "kiln/test.dll"], missingFiles: ["kiln/test.dll"], missingParts: ["emf"], repairBlocked: reason });
  expect(html).toContain(reason);
  expect(repairButtons(html)).toHaveLength(0);
  expect(html).not.toContain(">Reinstall</button>");
});

test("the refusal's Runtime link focuses Repair on the Changed banner", () => {
  const buttons = repairButtons(render({ modified: ["dinput8.dll"] }, { repair: true }));
  expect(buttons.filter((b) => b.includes("autofocus"))).toHaveLength(1);
});

test("a mixed missing/changed report focuses only one Repair action", () => {
  const buttons = repairButtons(render({ modified: ["dinput8.dll", "kiln/kiln-core.dll"], missingFiles: ["kiln/kiln-core.dll"] }, { repair: true }));
  expect(buttons).toHaveLength(3);
  expect(buttons.filter((b) => b.includes("autofocus"))).toHaveLength(1);
});

for (const path of ["/", "/deck"]) test(`Play at ${path} opens Repair for the refused game without retrying`, () => {
  let fail!: (e: unknown, vars: { gameId: string; req: { mode: "profile" } }) => void;
  const mutation = spyOn(queries, "useMutation").mockImplementation((options) => {
    fail = (options as unknown as { onError: typeof fail }).onError;
    return { mutate: () => { throw new Error("Repair must not start the game"); } } as never;
  });
  const visits: string[] = [];
  const nav = spyOn(routing, "useNavigate").mockReturnValue(((to: string) => { visits.push(to); }) as never);
  const select = spyOn(useGameSel.getState(), "setGameId").mockImplementation(() => {});
  const end = spyOn(api, "launchEnd").mockResolvedValue(null);
  function Control() { usePlayControl(); return null; }
  try {
    render({}, { path }, <Control />);
    fail({ code: "refused", message: "UAL replaced Kiln", detail: { ualOverProxy: true } }, { gameId: "original-game", req: { mode: "profile" } });
    expect(end).toHaveBeenCalledWith("original-game");
    const notices = useToasts.getState().items;
    expect(notices).toHaveLength(1);
    expect(notices[0].actions?.[0].label).toBe(t("runtime.repair"));
    notices[0].actions![0].onClick();
    expect(select).toHaveBeenCalledWith("original-game");
    expect(visits).toEqual([`${path === "/deck" ? "/deck/kiln" : "/runtime"}?repair=1&game=original-game`]);
  } finally { mutation.mockRestore(); nav.mockRestore(); select.mockRestore(); end.mockRestore(); }
});

test("UAL-over-proxy refusal keeps its explanation and offers a direct Repair action", () => {
  let opened = 0;
  const e = { code: "refused", message: "Repair Kiln on the Runtime page; Ultimate ASI Loader is kept.", detail: { ualOverProxy: true } };
  expect(runtimeChange.notifyRuntimeRepair(e, () => { opened++; })).toBe(true);
  const notice = useToasts.getState().items.at(-1)!;
  expect(notice.kind).toBe("err");
  expect(notice.title).toBe(e.message);
  expect(notice.persistent).toBe(true);
  expect(notice.actions?.map((a) => a.label)).toEqual([t("runtime.repair")]);
  expect(opened).toBe(0);
  notice.actions![0].onClick();
  expect(opened).toBe(1);
});

test("other errors do not get a Repair shortcut based on their text or a malformed detail", () => {
  for (const e of [null, "Repair Kiln", { code: "refused", message: "Repair Kiln" },
    { code: "internal", message: "failure", detail: { ualOverProxy: true } },
    { code: "refused", message: "slot occupied", detail: { ualOverProxy: true, repairBlocked: true } },
    { code: "refused", message: "failure", detail: { ualOverProxy: "true" } }])
    expect(runtimeChange.notifyRuntimeRepair(e, () => { throw new Error("not a repair refusal"); })).toBe(false);
  expect(useToasts.getState().items).toHaveLength(0);
});

test("the reused Repair and Reinstall labels exist in every locale", () => {
  const dir = new URL("../src/i18n/", import.meta.url);
  const locales = readdirSync(dir).filter((f) => f.endsWith(".json"));
  expect(locales).toHaveLength(11);
  for (const f of locales) {
    const words = JSON.parse(readFileSync(new URL(f, dir), "utf8"));
    expect(words.runtime.repair, f).toBeString();
    expect(words.runtime.repair.length, f).toBeGreaterThan(0);
    expect(words.runtime.reinstall, f).toBeString();
  }
});

test("every shipped language explains EMF repairs and limited mod features", () => {
  const dir = new URL("../src/i18n/", import.meta.url);
  for (const f of readdirSync(dir).filter((f) => f.endsWith(".json"))) {
    const { notices, mods } = JSON.parse(readFileSync(new URL(f, dir), "utf8")).shell;
    for (const k of ["emfLoaderReplacedKiln", "emfLoaderNotNeeded", "emfBackedUp", "emfListDisabled", "emfListFull"]) expect(notices[k], `${f}:${k}`).toBeString();
    for (const k of ["emfLimitedLast", "emfLimitedReason"]) expect(mods[k], `${f}:${k}`).toBeString();
  }
});

// Render Deck portals inline; no browser, controller or launcher process is needed.
function withDeckPortal(fn: (clickRepair: () => void) => void) {
  const before = Object.getOwnPropertyDescriptor(globalThis, "document");
  let press: (() => void) | undefined;
  const controls = (node: ReactNode) => Children.forEach(node, (child) => {
    if (!isValidElement<{ children?: ReactNode; onClick?: () => void }>(child)) return;
    if (child.props.children === t("runtime.repair") && child.props.onClick) press = child.props.onClick;
    controls(child.props.children);
  });
  const portal = spyOn(dom, "createPortal").mockImplementation((node) => { controls(node); return node as never; });
  Object.defineProperty(globalThis, "document", { value: { querySelector: () => null }, configurable: true });
  try { fn(() => { if (!press) throw new Error("No Repair control"); press(); }); } finally {
    portal.mockRestore();
    if (before) Object.defineProperty(globalThis, "document", before); else Reflect.deleteProperty(globalThis, "document");
  }
}

test("Deck's refusal dialog renders the actionable error as a controller button", () => withDeckPortal((clickRepair) => {
  let opened = 0;
  runtimeChange.notifyRuntimeRepair({ code: "refused", message: "UAL", detail: { ualOverProxy: true } }, () => { opened++; });
  const initial = useToasts.getInitialState(), old = initial.items;
  initial.items = useToasts.getState().items;
  try {
    const html = renderToStaticMarkup(<DeckToaster />);
    expect(html).toContain('role="dialog"');
    expect(html).toMatch(/<button[^>]*class="deck-btn primary"[^>]*>Repair<\/button>/);
    clickRepair();
    expect(opened).toBe(1);
    expect(useToasts.getState().items).toHaveLength(0);
  } finally { initial.items = old; }
}));

for (const deck of [false, true]) test(`${deck ? "Deck" : "desktop"} repair waits for the refused game rather than using a fallback client`, () => withDeckPortal((clickRepair) => {
  const page = deck ? <DeckKiln /> : <RuntimePage />;
  const path = `${deck ? "/deck/kiln" : "/runtime"}?repair=1&game=${game.id}`;
  for (const games of [[], [{ ...game, id: "other" }]]) {
    const html = render({ modified: ["dinput8.dll"] }, { path, games }, page);
    expect(html).not.toContain(">Repair</button>");
    expect(html).not.toContain(">Uninstall</button>");
    table?.mockRestore();
  }
  const html = render({ modified: ["dinput8.dll"] }, { path }, page);
  expect(html).toMatch(deck ? /<button[^>]*class="deck-btn primary"[^>]*>Repair<\/button>/ : /<button[^>]*autofocus[^>]*>Repair<\/button>/);
  if (deck) {
    const install = spyOn(runtimeChange, "installBundle").mockResolvedValue(true);
    try { clickRepair(); expect(install).toHaveBeenCalledWith(clients.at(-1)!, game, bundle, [bundle], bundle.version); }
    finally { install.mockRestore(); }
  }
}));

test("Deck sends a missing repair bundle to the desktop Runtime importer, not another install", () => withDeckPortal(() => {
  const path = `/deck/kiln?repair=1&game=${game.id}`;
  const html = render({ modified: ["dinput8.dll"] }, { path, available: false }, <DeckKiln />);
  expect(html).not.toContain(">Repair</button>");
  expect(html).toContain(t("deck.shared.desktopUi"));
}));

test("EMF-over-proxy refusal offers Repair with translated Kiln-host guidance", () => {
  expect(runtimeChange.notifyRuntimeRepair({ code: "refused", message: "backend fallback", detail: { emfOverProxy: true } }, () => {})).toBe(true);
  const notice = useToasts.getState().items.at(-1)!;
  expect(notice.title).toContain("Kiln runs EMF mods itself");
  expect(notice.actions?.map((a) => a.label)).toEqual([t("runtime.repair")]);
});
