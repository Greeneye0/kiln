// Drag and drop onto a server's Mods page (Genshi, 0.2.0-dev.31.31): the page's drop zone (useServerDrop: file
// drags only, the dropped names, nothing while a drop is held back), where a desktop drop lands (dropInside), the veil
// with the server's name, each plan row's words, and the dialog's choices from the backend's plan (what goes in, what a
// running server needs, what the player's profile is offered), and a dropped modpack's section (0.2.0-dev.32.3: what
// stays off the server and why, made for players, what a drop does not apply). The page itself:
// tests/server-dragdrop.spec.ts.
//   bun test unit/server-dragdrop.test.tsx
import { afterEach, expect, test } from "bun:test";
import { renderToStaticMarkup } from "react-dom/server";
import { MemoryRouter } from "react-router-dom";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import type { DroppedPack, LibraryRef, PackSkipped, ServerAddItem, ServerAddPlan } from "../src/api/commands";
import { LeftOutBanner, PICK, PackSection, PlanRow, ServerDropVeil, useServerDrop } from "../src/pages/servers/ServerModsDrop";
import { PackPlanPreview } from "../src/pages/servers/serverPackPut";
import { dropInside, entryKey, installEntries, isRemote, leftOutOf, liveNeed, needStop, offerDefault, packSections, planGroups, profileOffers } from "../src/pages/servers/serverAddMods";

const ref = (id: string, kind: LibraryRef["kind"] = "kiln", version = "1.0.0"): LibraryRef => ({ kind, id, version, hash: `kdh1:${id.padEnd(64, "0")}` });
const item = (id: string, o: Partial<ServerAddItem> = {}): ServerAddItem => ({
  entry: ref(id, o.entry?.kind), name: id, action: "new", to: `kiln/mods/${id}`, side: "both", clients: "none", ...o,
});

// ---------------------------------------------------------------- the drop zone

type Drop = ReturnType<typeof useServerDrop>;
function probe(onPaths: (p: string[]) => void, enabled = true): Drop {
  let got: Drop | null = null;
  function Probe() { got = useServerDrop(onPaths, enabled); return <div ref={got.ref} data-drop {...got.props} />; }
  const html = renderToStaticMarkup(<Probe />);
  expect(html).toContain("data-drop"); // the window's drop (shell/drop.tsx) leaves areas marked data-drop alone
  return got!;
}
const timers: ReturnType<typeof setTimeout>[] = [];
const realSet = globalThis.setTimeout;
afterEach(() => { for (const t of timers.splice(0)) clearTimeout(t); });
function dragEvent(names: string[], types = ["Files"]) {
  const ev = { prevented: false, stopped: false, dataTransfer: { types, files: names.map((name) => ({ name })) },
    preventDefault() { ev.prevented = true; }, stopPropagation() { ev.stopped = true; } };
  return ev;
}
type Handler = (e: unknown) => void;

test("a drop on the page gives its file names (mock mode) and is the page's, not the window's", () => {
  const got: string[][] = [];
  const d = probe((p) => got.push(p));
  const onDrop = d.props.onDrop as Handler, onDragOver = d.props.onDragOver as Handler;
  expect(typeof onDrop).toBe("function");
  (globalThis as { setTimeout: unknown }).setTimeout = ((f: () => void, ms: number) => { const t = realSet(f, ms); timers.push(t); return t; }) as typeof setTimeout;
  try {
    const over = dragEvent(["night-owl-1.0.0.zip"]);
    onDragOver(over);
    expect(over.prevented).toBe(true); // the browser lets it drop here
    const drop = dragEvent(["night-owl-1.0.0.zip", "lamp.dll"]);
    onDrop(drop);
    expect(got).toEqual([["night-owl-1.0.0.zip", "lamp.dll"]]);
    expect(drop.prevented && drop.stopped).toBe(true); // the window's own drop never sees it
  } finally { globalThis.setTimeout = realSet; }
});

test("text or links dragged over the page are not a drop; nothing is taken while a drop is held back", () => {
  const got: string[][] = [];
  const d = probe((p) => got.push(p));
  const text = dragEvent([], ["text/plain"]);
  (d.props.onDragOver as Handler)(text);
  expect(text.prevented).toBe(false);
  (d.props.onDrop as Handler)(dragEvent([]));
  expect(got).toEqual([]);
  // the Add mods dialog is open (or another drop is being read): the page takes nothing
  const held = probe((p) => got.push(p), false);
  const drop = dragEvent(["night-owl-1.0.0.zip"]);
  (held.props.onDrop as Handler)(drop);
  expect(got).toEqual([]);
  expect(drop.prevented).toBe(true); // and the browser does not open the file instead
});

test("a desktop drop lands inside the page by the window's physical pixels", () => {
  const r = { left: 100, right: 500, top: 50, bottom: 450 };
  expect(dropInside(r, { x: 200, y: 100 })).toBe(true);
  expect(dropInside(r, { x: 50, y: 100 })).toBe(false);
  // a 150% display: Tauri's position is physical pixels, the page's box is CSS pixels
  expect(dropInside(r, { x: 600, y: 600 }, 1.5)).toBe(true);
  expect(dropInside(r, { x: 600, y: 600 }, 1)).toBe(false);
  expect(dropInside(undefined, { x: 1, y: 1 })).toBe(false);
  expect(dropInside(r, undefined)).toBe(false);
});

test("the veil names the server the drop goes to, or says a remote server can't take it", () => {
  const html = renderToStaticMarkup(<ServerDropVeil name="Ember Isles" />);
  expect(html).toContain("Drop to add");
  expect(html).toContain("into Ember Isles&#x27;s folder");
  expect(html).toContain('aria-hidden="true"');
  expect(renderToStaticMarkup(<ServerDropVeil name="Frostwood" remote />)).toContain("This server is on another computer");
});

// ---------------------------------------------------------------- the plan's rows and choices

test("each row says what happens, where the mod goes and why it can't", () => {
  const update = renderToStaticMarkup(<PlanRow item={item("isle-icons", { action: "update", replaces: "1.1.0", live: "hot" })} />);
  expect(update).toContain("Update");
  expect(update).toContain("→ kiln/mods/isle-icons");
  expect(update).toContain("Replaces 1.1.0.");
  expect(update).toContain("Loads into the running server at once.");
  const refused = renderToStaticMarkup(<PlanRow item={item("more-hotbars", { action: "refused", to: null, clientOnly: true, reason: "Made for the game client only: a dedicated server does not run it." })} />);
  expect(refused).toContain("Can&#x27;t go here");
  expect(refused).toContain("Made for the game client only");
  expect(refused).not.toContain("→");
  const off = renderToStaticMarkup(<PlanRow item={item("fps-unlock", { action: "update", to: "kiln/native/fps-unlock", staysOff: true, replaces: "2.0.0" })} />);
  expect(off).toContain("Stays off, as the server&#x27;s copy is.");
  expect(renderToStaticMarkup(<PlanRow item={item("lamp", { action: "same" })} />)).toContain("There already");
});

const plan = (items: ServerAddItem[], running = false): ServerAddPlan => ({ items, skipped: [], notes: [], running });

test("only new mods and updates are installed; a running server's need is the strongest of theirs", () => {
  const p = plan([
    item("night-owl", { live: "hot" }),
    item("isle-icons", { action: "update", replaces: "1.1.0", live: "hot" }),
    item("lamp", { action: "same" }),
    item("hud", { action: "refused", clientOnly: true }),
  ], true);
  const g = planGroups(p);
  expect([g.install.length, g.same.length, g.refused.length]).toEqual([2, 1, 1]);
  expect(installEntries(p).map((r) => r.id)).toEqual(["night-owl", "isle-icons"]);
  expect(liveNeed(p)).toBe("hot");
  const restart = plan([item("night-owl", { live: "hot" }), item("lamp", { entry: ref("lamp", "native"), live: "restart" })], true);
  expect(liveNeed(restart)).toBe("restart");
  const stop = plan([...restart.items, item("tweaks", { entry: ref("tweaks", "set"), live: "stop" })], true);
  expect(liveNeed(stop)).toBe("stop");
  expect(needStop(stop).map((i) => i.name)).toEqual(["tweaks"]);
  // stopped, or nothing goes in: nothing to wait for
  expect(liveNeed({ ...stop, running: false })).toBe(null);
  expect(liveNeed(plan([item("lamp", { action: "same" })], true))).toBe(null);
  expect(liveNeed(undefined)).toBe(null);
});

test("the profile is offered a client-only mod instead, and a mod players need as well, once per mod", () => {
  const game = ref("town-portals", "kiln", "2.0.3");
  const p = plan([
    item("hud", { action: "refused", clientOnly: true, side: "client", clients: "mod", profileEntry: ref("hud") }),
    item("town-portals", { clients: "mod", profileEntry: { ...game, hash: "kdh1:client-copy" } }),
    item("big-stacks", { clients: "none" }),
    item("plugin", { action: "refused", reason: "Kiln plugin DLLs are not placed on servers from here." }),
    item("isle-weather", { action: "same", clients: "mod", profileEntry: ref("isle-weather") }),
    item("isle-weather", { action: "same", clients: "mod", profileEntry: ref("isle-weather") }),
  ]);
  const offers = profileOffers(p);
  expect(offers.map((o) => [o.item.name, o.why])).toEqual([["hud", "instead"], ["town-portals", "also"], ["isle-weather", "also"]]);
  // the game's copy of a two-copy download, not the server's
  expect(offers[1].entry.hash).toBe("kdh1:client-copy");
  // players need it, so "also" starts ticked; a client-only mod dropped on the server waits for the player
  expect(offers.map(offerDefault)).toEqual([false, true, true]);
  expect(new Set(offers.map((o) => entryKey(o.entry))).size).toBe(3);
});

test("a remote server is one with no folder here", () => {
  expect(isRemote({ kind: "remote" })).toBe(true);
  expect(isRemote({ kind: "local", runner: "remote" })).toBe(true);
  expect(isRemote({ kind: "local", runner: "kilnctl" })).toBe(false);
  expect(isRemote(undefined)).toBe(false);
});

// ---------------------------------------------------------------- a modpack in the drop (0.2.0-dev.32.3)

const pk = (o: Partial<DroppedPack> = {}): DroppedPack => ({ name: "Ember Isle", version: "1.2.0", file: "ember-isle-1.2.0.kilnpack", format: 2, forPlayers: false, ...o });
const sk = (id: string, why: PackSkipped["why"], o: Partial<PackSkipped> = {}): PackSkipped => ({ entry: ref(id), name: id.replace(/-/g, " "), pack: "Ember Isle", why, ...o });

test("a direct pack preview names both excluded and switched-off parts with their reasons", () => {
  const html = renderToStaticMarkup(<MemoryRouter><PackPlanPreview testid="pack" server="srv" onLeave={() => {}} plan={{
    name: "Pack", version: "1.0", running: false, add: [], remove: [], refused: [], notNeeded: [], leftOut: [],
    kiln: { needs: null, has: null, ok: true }, packSkipped: [sk("client-hud", "client"), sk("night-sky", "off")],
  }} /></MemoryRouter>);
  expect(html).toContain("client hud");
  expect(html).toContain("Client-side mods");
  expect(html).toContain("night sky");
  expect(html).toContain("Optional, off in the pack");
});

test("a dropped pack's skipped mods are grouped by why, client-side mods first, per pack", () => {
  const p: Pick<ServerAddPlan, "packs" | "packSkipped"> = {
    packs: [pk(), pk({ name: "Frost Run", file: "frost.kilnpack" })],
    packSkipped: [sk("night-sky", "off"), sk("xhl-lantern", "refused", { reason: "XHL companions require original-folder receipt placement." }), sk("isle-hud", "client"),
      sk("frost-hud", "client", { pack: "Frost Run" }), sk("warden", "absent")],
  };
  const s = packSections(p);
  expect(s.map((x) => [x.pack.name, x.count])).toEqual([["Ember Isle", 4], ["Frost Run", 1]]);
  expect(s[0].groups.map((g) => [g.why, g.mods.map((m) => m.entry.id)])).toEqual([["client", ["isle-hud"]], ["refused", ["xhl-lantern"]], ["absent", ["warden"]], ["off", ["night-sky"]]]);
  // an older backend sends neither field
  expect(packSections({})).toEqual([]);
  expect(packSections(undefined)).toEqual([]);
});

test("a pack's section names the mods (ids on hover only), the reasons, a pack made for players and what is not applied", () => {
  const qc = new QueryClient();
  const render = (pack: DroppedPack, skipped: PackSkipped[]) =>
    renderToStaticMarkup(<QueryClientProvider client={qc}><PackSection section={packSections({ packs: [pack], packSkipped: skipped })[0]} /></QueryClientProvider>);
  const html = render(pk({ notApplied: ["settings", "layer"] }), [
    sk("isle-hud", "client", { name: "Isle HUD" }), sk("xhl-lantern", "refused", { name: "XHL Lantern", reason: "XHL companions require original-folder receipt placement." }),
  ]);
  expect(html).toContain("Modpack Ember Isle 1.2.0");
  expect(html).toContain("Skipped from Ember Isle (2)");
  expect(html).toContain("Client-side mods: players install these with the pack");
  expect(html).toContain("<b>Isle HUD</b>");
  expect(html).toContain('title="isle-hud"');
  expect(html).not.toContain(">isle-hud<");
  expect(html).toContain("Can&#x27;t go on a server");
  expect(html).toContain("XHL companions require original-folder receipt placement.");
  expect(html).toContain("Not applied: its game settings, its own data changes (pack layer).");
  expect(html).not.toContain("made for players");
  // a pack file put together for players' launchers (Crucible's download), and a server's modpack for players
  const client = render(pk({ forPlayers: true }), [sk("warden", "absent", { name: "Warden" })]);
  expect(client).toContain("This pack file was made for players");
  expect(client).toContain("Get the server pack from its author");
  expect(client).toContain("Not in this pack file");
  expect(render(pk({ forPlayers: true, format: 1 }), [])).toContain("the mods players need, not the mods only that server runs");
});

test("the server picker offers both single mods and modpacks", () => {
  const takes = (ext: string) => PICK.filters[0].extensions.some(pattern => new RegExp(`^${pattern}$`, "i").test(ext));
  expect(takes("kiln")).toBe(true);
  expect(takes("kilnpack")).toBe(true);
});

test("leftOutOf collects refused kinds, skipped files and skipped pack parts, and LeftOutBanner renders them visibly with reasons", () => {
  const p: ServerAddPlan = {
    items: [
      item("tamer", { entry: ref("tamer", "emf"), to: "emf/mods/tamer" }),
      item("my-plugin", { entry: ref("my-plugin", "plugin"), name: "My Plugin", action: "refused", to: null, reason: "Kiln plugin DLLs are not placed on servers from here." }),
      item("xhl-comp", { entry: ref("xhl-comp", "xhl"), name: "XHL Comp", action: "refused", to: null, reason: "XHL companions require profile activation." }),
      item("hud-emf", { entry: ref("hud-emf", "emf"), name: "HUD EMF", action: "refused", to: null, clientOnly: true, reason: "Made for the game client only: a dedicated server does not run it." }),
    ],
    skipped: [{ path: "/tmp/bundle.kiln/extra.txt", reason: "No mod manifest found" }],
    notes: [],
    running: false,
    packs: [pk()],
    packSkipped: [sk("xhl-pack", "refused", { entry: ref("xhl-pack", "xhl"), name: "XHL Pack", reason: "XHL companions require profile activation." })],
  };
  const left = leftOutOf(p);
  expect(left.map((x) => [x.name, x.source])).toEqual([
    ["My Plugin", "refused"],
    ["XHL Comp", "refused"],
    ["HUD EMF", "refused"],
    ["extra.txt", "skipped"],
    ["XHL Pack", "pack"],
  ]);
  const html = renderToStaticMarkup(<LeftOutBanner title="Left out (5)" parts={left} testid="add-left-out" />);
  expect(html).toContain('data-testid="add-left-out"');
  expect(html).toContain("Left out (5)");
  expect(html).toContain("My Plugin");
  expect(html).toContain("Kiln plugin DLLs are not placed on servers from here.");
  expect(html).toContain("XHL Comp");
  expect(html).toContain("HUD EMF");
  expect(html).toContain("extra.txt");
  expect(html).toContain("No mod manifest found");
  expect(html).toContain("XHL Pack");
  expect(html).not.toContain("<details");
});

test("repeated reports of a skipped part appear once and different paths remain distinct", () => {
  const refusal = item("hud", { action: "refused", reason: "client" });
  const file = { path: "/a/readme.txt", reason: "no mod" };
  const part = sk("hud", "client");
  const rows = leftOutOf({ items: [refusal, refusal], skipped: [file, file, { ...file, path: "/b/readme.txt" }], packSkipped: [part, part] });
  expect(rows.map((r) => r.source)).toEqual(["refused", "skipped", "skipped", "pack"]);
  expect(new Set(rows.map((r) => r.key)).size).toBe(rows.length);
});
