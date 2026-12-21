// (0.2.0-dev.33.25, HTR) A "done" notice never shows Undo as its only button. HTR added Shaper 1.6.1 through the
// Library's Add (shell/drop.tsx: "Updated Shaper: 1.6.0 → 1.6.1", actions [Undo]) and nearly clicked Undo by reflex,
// taking it for OK. A notice with an Undo (ToastAction.undo, `undoAction`) now shows a plain OK first, as its primary
// button; the other buttons keep their order after it and Undo goes last, quiet (ghost). OK only closes (onClosed runs,
// never Undo); a notice without Undo is drawn as before; the folded "Earlier" notices follow the same rule; a card's
// life time is unchanged (8 s with buttons, or the caller's ms).
import { afterEach, beforeEach, expect, test } from "bun:test";
import { readdirSync, readFileSync, statSync } from "node:fs";
import { join } from "node:path";
import { renderToStaticMarkup } from "react-dom/server";
import { setLanguage } from "../src/i18n";
import { ToastCard, toast, toastButtons, undoAction, useToasts, type ToastItem } from "../src/ui/Toast";

const reset = () => useToasts.setState({ items: [], closedAll: null });
beforeEach(() => { setLanguage("en"); reset(); });
afterEach(reset);

const items = () => useToasts.getState().items;
const close = (id: number) => useToasts.getState().close(id);

/** The labelled buttons a card draws (not its ×), in DOM order, with their classes. */
function buttons(item: ToastItem): { label: string; cls: string[] }[] {
  const html = renderToStaticMarkup(<ToastCard item={item} close={() => {}} />);
  return [...html.matchAll(/<button[^>]*class="([^"]*)"[^>]*>([^<]*)<\/button>/g)]
    .filter((m) => m[1].split(" ").includes("k-btn"))
    .map((m) => ({ label: m[2], cls: m[1].split(" ") }));
}

test("HTR's screen: an update through the Library's Add with no Details shows OK first and Undo quiet after it", () => {
  let undone = 0;
  toast.ok("Updated Shaper: 1.6.0 → 1.6.1", "On next Play.", { actions: [undoAction(() => undone++)] });
  const b = buttons(items()[0]);
  expect(b.map((x) => x.label)).toEqual(["OK", "Undo"]);
  expect(b[0].cls).toContain("k-btn-primary");
  expect(b[1].cls).toContain("k-btn-ghost");
  expect(b[1].cls).toContain("k-toast-undo");
  expect(b[1].cls).not.toContain("k-btn-primary");
  expect(undone).toBe(0);
});

test("OK closes the notice, runs its onClosed and never Undo", () => {
  const ran: string[] = [];
  toast.ok("Added Night Owl", undefined, { onClosed: () => ran.push("closed"), actions: [undoAction(() => ran.push("undo"))] });
  const [ok] = toastButtons(items()[0], close);
  expect(ok.ok).toBe(true);
  ok.run();
  expect(items()).toEqual([]);
  expect(ran).toEqual(["closed"]);
});

test("Undo still runs, and closes the notice", () => {
  const ran: string[] = [];
  toast.ok("Added Night Owl", undefined, { onClosed: () => ran.push("closed"), actions: [undoAction(() => ran.push("undo"))] });
  const b = toastButtons(items()[0], close);
  expect(b.map((x) => x.label)).toEqual(["OK", "Undo"]);
  b[1].run();
  expect(items()).toEqual([]);
  expect(ran).toEqual(["closed", "undo"]);
});

test("a notice without actions, or with actions but no Undo, is drawn as before (no OK)", () => {
  toast.ok("Saved");
  expect(toastButtons(items()[0], close)).toEqual([]);
  expect(buttons(items()[0])).toEqual([]);
  reset();
  toast.ok("Added Night Owl, switched off", undefined, { actions: [{ label: "Show", onClick: () => {} }, { label: "Details", onClick: () => {} }] });
  expect(buttons(items()[0])).toEqual([{ label: "Show", cls: ["k-btn", "k-btn-s"] }, { label: "Details", cls: ["k-btn", "k-btn-s"] }]);
});

test("an error is unchanged unless it has an Undo", () => {
  toast.error({ code: "io", message: "denied" }, "Could not remove A");
  expect(toastButtons(items()[0], close)).toEqual([]);
  reset();
  useToasts.getState().push({ kind: "err", title: "Could not add", actions: [{ label: "Retry", onClick: () => {} }] });
  expect(buttons(items()[0]).map((x) => x.label)).toEqual(["Retry"]);
  reset();
  useToasts.getState().push({ kind: "err", title: "Half done", actions: [undoAction(() => {})] });
  expect(buttons(items()[0]).map((x) => x.label)).toEqual(["OK", "Undo"]);
});

test("other actions keep their order after OK; only Undo moves, last and quiet", () => {
  // drop.tsx:177 with Details; drop.tsx:135 (picked profile): Load it, then Undo; catalogInstall: Undo, Get <requirement>
  toast.ok("Updated Shaper: 1.6.0 → 1.6.1", "On next Play.", { actions: [undoAction(() => {}), { label: "Details", onClick: () => {} }] });
  toast.ok("Added Shaper to Ember run", undefined, { actions: [{ label: "Load it", onClick: () => {} }, undoAction(() => {})] });
  toast.ok("Added Lantern Glow", undefined, { actions: [undoAction(() => {}), { label: "Get Ember Core", onClick: () => {} }, { label: "Get Hearth", onClick: () => {} }] });
  const [a, b, c] = items().map(buttons);
  expect(a.map((x) => x.label)).toEqual(["OK", "Details", "Undo"]);
  expect(b.map((x) => x.label)).toEqual(["OK", "Load it", "Undo"]);
  expect(c.map((x) => x.label)).toEqual(["OK", "Get Ember Core", "Get Hearth", "Undo"]);
  for (const card of [a, b, c]) {
    expect(card[0].cls).toContain("k-btn-primary");
    expect(card.filter((x) => x.cls.includes("k-btn-primary")).length).toBe(1);
    expect(card.at(-1)!.cls).toContain("k-btn-ghost");
    for (const mid of card.slice(1, -1)) expect(mid.cls).toEqual(["k-btn", "k-btn-s"]);
  }
});

test("Undo is never the only labelled button, with the card's detail (buttons under it) or without", () => {
  toast.ok("Zoom Out is back on 0.1.0", "Its settings come back with it.", { actions: [undoAction(() => {})] });
  toast.ok("Switched off 2 mods", undefined, { actions: [undoAction(() => {})] });
  for (const i of items()) expect(buttons(i).map((x) => x.label)).toEqual(["OK", "Undo"]);
});

test("the folded Earlier notices follow the same rule: OK first, Undo quiet; OK closes one without its Undo", () => {
  const ran: string[] = [];
  for (let i = 0; i < 10; i++)
    toast.info(`Kept ${i}`, `detail ${i}`, { ms: 0, onClosed: () => ran.push(`closed ${i}`), actions: [undoAction(() => ran.push(`undo ${i}`))] });
  const fold = items()[0];
  expect(fold.folded?.length).toBe(3);
  const html = renderToStaticMarkup(<ToastCard item={fold} close={() => {}} />);
  const labels = [...html.matchAll(/<button[^>]*class="([^"]*)"[^>]*>([^<]*)<\/button>/g)].filter((m) => m[1].includes("k-btn")).map((m) => `${m[2]}:${m[1].includes("k-btn-primary") ? "primary" : m[1].includes("k-btn-ghost") ? "ghost" : "plain"}`);
  expect(labels).toEqual(Array.from({ length: 3 }, () => ["OK:primary", "Undo:ghost"]).flat());
  // OK on the first folded notice closes it (its onClosed), never its Undo
  const first = fold.folded![0];
  toastButtons(first, close)[0].run();
  expect(ran).toEqual(["closed 0"]);
  expect(items()[0].folded?.map((f) => f.title)).toEqual(["Kept 1", "Kept 2"]);
});

test("OK does not make a notice last longer: 8 s with buttons, or the caller's ms", () => {
  const orig = globalThis.setTimeout;
  const delays: number[] = [];
  globalThis.setTimeout = ((_: () => void, ms?: number) => { delays.push(ms ?? 0); return 0; }) as unknown as typeof setTimeout;
  try {
    toast.ok("Updated Shaper: 1.6.0 → 1.6.1", undefined, { actions: [undoAction(() => {})] });
    toast.ok("Cinder Trails is installed", undefined, { actions: [undoAction(() => {})], ms: 12_000 });
    toast.ok("Saved");
  } finally { globalThis.setTimeout = orig; }
  expect(delays).toEqual([8000, 12_000, 2600]);
});

test("Close all never runs Undo (nor OK's own action: there is none); onClosed runs", () => {
  const ran: string[] = [];
  for (let i = 0; i < 3; i++) toast.ok(`Updated ${i}`, undefined, { ms: 0, onClosed: () => ran.push(`closed ${i}`), actions: [undoAction(() => ran.push(`undo ${i}`))] });
  expect(useToasts.getState().closeAll(items().map((i) => i.id))).toBe(3);
  expect(ran).toEqual(["closed 0", "closed 1", "closed 2"]);
});

test("undoAction: the common Undo label by default, a caller's own label kept, marked as an Undo", () => {
  const f = () => {};
  expect(undoAction(f)).toEqual({ label: "Undo", onClick: f, undo: true });
  expect(undoAction(f, "Put it back")).toEqual({ label: "Put it back", onClick: f, undo: true });
});

// every Undo a notice offers goes through the marker (undoAction): an Undo spelled as a plain action would be drawn
// alone again, loud, the way HTR nearly clicked it
test("no toast action spells an Undo without the marker", () => {
  const src = join(import.meta.dir, "..", "src");
  const files: string[] = [];
  const walk = (d: string) => {
    for (const n of readdirSync(d)) {
      const p = join(d, n);
      if (statSync(p).isDirectory()) walk(p);
      else if (/\.tsx?$/.test(n)) files.push(p);
    }
  };
  walk(src);
  const bare = files.flatMap((f) => readFileSync(f, "utf8").split("\n").map((l, i) => [f, i + 1, l] as const))
    .filter(([, , l]) => /\{\s*label:\s*t\("[\w.]*\.undo"\)/.test(l))
    .map(([f, n]) => `${f.slice(src.length + 1)}:${n}`);
  expect(bare).toEqual([]);
});
