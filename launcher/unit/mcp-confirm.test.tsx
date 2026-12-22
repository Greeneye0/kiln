// The AI assistants' confirm popup (components/McpConfirmDialog.tsx, shell/mcpConfirm.ts; src-tauri/src/mcp/confirm.rs):
// the questions open when the page loads come from mcp_status, `kiln://mcp-confirm` adds and takes them away, one shows
// at a time with a countdown, No has the first focus on the desktop and the Deck and Yes never does, and every locale
// says the questions in its own words.
import { afterEach, expect, test } from "bun:test";
import { renderToStaticMarkup } from "react-dom/server";
import type { KilnEvents, McpAsk, McpStatus } from "../src/api/commands";
import { ARM_MS, DeckMcpButtons, McpAskBody, McpButtons, useArmed } from "../src/components/McpConfirmDialog";
import { dialogFirst } from "../src/deck/ui";
import { t } from "../src/i18n";
import en from "../src/i18n/en.json";
import { flatten } from "../src/i18n/format";
import { addAsk, answerAsk, askText, mountMcpConfirmHost, onConfirmEvent, resetMcpAsksForTests, secondsLeft, useMcpAsks } from "../src/shell/mcpConfirm";
import { NotifyMemory, mcpAskEvent, routeOf } from "../src/shell/trayNotify";
import { fmtTime } from "../src/ui/format";
import { readdirSync, readFileSync } from "node:fs";
import { join } from "node:path";

afterEach(() => resetMcpAsksForTests());

const ask = (id: string, over: Partial<McpAsk> = {}): McpAsk => ({
  id, tool: "server_remove", title: "Remove the server Lab from the launcher?", details: ["Folder: /srv/lab", "Its folder and the world in it stay on disk."],
  timeoutS: 120, key: "server_remove", args: { server: "Lab" },
  lines: [{ key: "folder", args: { path: "/srv/lab" } }, { key: "keepsFiles", args: {} }], expiresAt: Date.now() + 120_000, ...over,
});

const status = (pending: McpAsk[]) => async () => ({ pending } as unknown as McpStatus);
const flush = () => new Promise((r) => setTimeout(r, 0));
const ids = () => useMcpAsks.getState().asks.map((a) => a.id);

test("the questions open when the page loads are shown; the event adds and takes away the rest, oldest first", async () => {
  let handler: ((p: KilnEvents["kiln://mcp-confirm"]) => void) | null = null;
  let listening = 0;
  const unmount = mountMcpConfirmHost(async (h) => { handler = h; listening++; return () => { listening--; }; }, status([ask("a1")]));
  // a second host (the Deck's) shares the one listener
  const second = mountMcpConfirmHost(async () => { throw new Error("a second listener"); }, status([]));
  await flush();
  expect(listening).toBe(1);
  expect(ids()).toEqual(["a1"]);
  handler!({ state: "ask", ...ask("a2") });
  handler!({ state: "ask", ...ask("a2") }); // the same question twice: shown once
  expect(ids()).toEqual(["a1", "a2"]);
  handler!({ state: "gone", id: "a1" });
  expect(ids()).toEqual(["a2"]);
  // a pending list read before a1 went never brings it back
  addAsk(ask("a1"));
  expect(ids()).toEqual(["a2"]);
  second();
  expect(listening).toBe(1);
  unmount();
  expect(listening).toBe(0);
});

test("a listener that comes after the last host went is dropped at once", async () => {
  let stopped = false;
  let resolve: (u: () => void) => void = () => {};
  const unmount = mountMcpConfirmHost(() => new Promise((r) => { resolve = r; }), status([]));
  unmount();
  resolve(() => { stopped = true; });
  await flush();
  expect(stopped).toBe(true);
});

test("the countdown counts whole seconds to expiresAt, and says how many more wait", () => {
  const now = 1_800_000_000_000;
  const a = ask("c", { expiresAt: now + 42_300 });
  expect(secondsLeft(a, now)).toBe(43);
  expect(secondsLeft(a, now + 42_300)).toBe(0);
  expect(secondsLeft(a, now + 99_000)).toBe(0);
  const html = renderToStaticMarkup(<McpAskBody ask={a} waiting={2} now={now} />);
  expect(html).toContain(t("mcpConfirm.countdown", { seconds: 43 }));
  expect(html).toContain("43 s left. No answer means No.");
  expect(html).toContain("2 more questions are waiting.");
  expect(html).toContain("Remove the server Lab from the launcher?");
  expect(html).toContain("Folder: /srv/lab");
  expect(html).toContain("Tool: server_remove");
  expect(renderToStaticMarkup(<McpAskBody ask={a} waiting={0} now={now} />)).not.toContain("data-testid=\"mcp-confirm-waiting\"");
  expect(renderToStaticMarkup(<McpAskBody ask={a} waiting={1} now={now} />)).toContain("1 more question is waiting.");
});

test("No has the first focus, on the desktop and the Deck; Yes never has it and waits a moment before it works", () => {
  const buttons = (html: string) => [...html.matchAll(/<button([^>]*)>([^<]*)</g)].map((m) => ({
    label: m[2], focus: /data-autofocus|data-deck-autofocus/.test(m[1]), disabled: /\sdisabled=""/.test(m[1]),
    primary: /class="[^"]*\bprimary\b/.test(m[1]), danger: /class="[^"]*\bdanger\b/.test(m[1]),
  }));
  for (const armed of [false, true]) {
    const desk = buttons(renderToStaticMarkup(<McpButtons armed={armed} answer={() => {}} />));
    expect(desk.map((b) => [b.label, b.focus, b.disabled])).toEqual([["No", true, false], ["Yes, do it", false, !armed]]);
    const deck = buttons(renderToStaticMarkup(<DeckMcpButtons armed={armed} answer={() => {}} />));
    expect(deck).toEqual([
      { label: "No", focus: true, disabled: false, primary: false, danger: false },
      { label: "Yes, do it", focus: false, disabled: !armed, primary: false, danger: true },
    ]);
  }
  // the Deck's dialog gives the first focus by data-deck-autofocus, then the primary button: No either way
  const no = { hasAttribute: (n: string) => n === "data-deck-autofocus", classList: { contains: () => false } } as unknown as HTMLElement;
  const yes = { hasAttribute: () => false, classList: { contains: (c: string) => c === "danger" } } as unknown as HTMLElement;
  expect(dialogFirst([no, yes])).toBe(no);
  expect(dialogFirst([yes, no])).toBe(no);
  // the desktop Modal focuses [data-autofocus] first; Escape and a click beside it close it (No)
  const src = readFileSync(join(import.meta.dirname, "..", "src", "components", "McpConfirmDialog.tsx"), "utf8");
  // both dialogs (desktop and Deck): closing is No, and only the two Yes buttons say Yes
  expect(src.match(/onClose=\{\(\) => answer\(false\)\}/g)?.length).toBe(2);
  expect(src.match(/answer\(true\)/g)?.length).toBe(2);
  expect(src).not.toMatch(/autoFocus[^>]*answer\(true\)/);
  const modal = readFileSync(join(import.meta.dirname, "..", "src", "ui", "Modal.tsx"), "utf8");
  expect(modal).toContain('querySelector<HTMLElement>("[data-autofocus]")');
});

test("Yes is off when a question first shows, for a second (the owner's call, 12-10)", () => {
  expect(ARM_MS).toBe(1000);
  // the first render of a question (each question remounts by its id): not armed
  const Probe = () => <i>{String(useArmed())}</i>;
  expect(renderToStaticMarkup(<Probe />)).toBe("<i>false</i>");
});

test("an answer leaves the page at once and goes to mcp_confirm_answer; one the backend no longer has is fine", async () => {
  addAsk(ask("x"));
  addAsk(ask("y"));
  const sent: [string, boolean][] = [];
  await answerAsk("x", false, async (id, yes) => { sent.push([id, yes]); });
  await answerAsk("y", true, async (id, yes) => { sent.push([id, yes]); throw { code: "not_found" }; });
  expect(sent).toEqual([["x", false], ["y", true]]);
  expect(ids()).toEqual([]);
});

test("the question is said in the locale's words, the backend's English where en.json has no key", () => {
  expect(askText(ask("k"))).toEqual({ title: "Remove the server Lab from the launcher?", lines: ["Folder: /srv/lab", "Its folder and the world in it stay on disk."] });
  const newer = ask("n", { key: "server_explode", title: "Explode the server Lab?", lines: [{ key: "boom", args: {} }], details: ["Boom."] });
  expect(askText(newer)).toEqual({ title: "Explode the server Lab?", lines: ["Boom."] });
  const when = "2026-12-10T05:00:00Z";
  const saves = ask("s", { key: "saves_restore", args: { when }, lines: [{ key: "saves", args: {} }, { key: "game", args: { path: "/g" } }] });
  expect(askText(saves).title).toBe(`Restore the save backup from ${fmtTime(when)}?`);
  expect(askText(saves).lines).toEqual(["The game's current saves are replaced by the backup's.", "Game: /g"]);
});

test("onConfirmEvent takes the event's payload as the backend sends it", () => {
  onConfirmEvent({ state: "ask", ...ask("e") });
  expect(useMcpAsks.getState().asks[0]).not.toHaveProperty("state");
  onConfirmEvent({ state: "gone", id: "e" });
  expect(ids()).toEqual([]);
});

test("every locale has every mcpConfirm text, in its own words", () => {
  const english = flatten(en as never) as Record<string, string>;
  const keys = Object.keys(english).filter((k) => k.startsWith("mcpConfirm."));
  expect(keys.length).toBeGreaterThan(40);
  const dir = import.meta.dir + "/../src/i18n/";
  const files = readdirSync(dir).filter((f) => f.endsWith(".json") && f !== "en.json");
  expect(files.length).toBe(10);
  for (const f of files) {
    const table = flatten(JSON.parse(readFileSync(dir + f, "utf8"))) as Record<string, string>;
    const plural = (k: string) => k.replace(/\.(one|other)$/, "");
    for (const k of keys) expect(typeof (table[k] ?? table[plural(k) + ".other"]), `${f} ${k}`).toBe("string");
    // a few are the same word in English ("No", "Mods: {names}"); the rest are the locale's own
    const same = keys.filter((k) => table[k] === english[k]);
    expect(same.length, `${f}: ${same.join(", ")}`).toBeLessThanOrEqual(3);
    // the Settings row says packages not built here ask too
    expect(table["settings.rows.mcpMore"], f).not.toBe(english["settings.rows.mcpMore"]);
  }
  expect(english["settings.rows.mcpMore"]).toContain("mods or packs not built on this PC");
});

test("the dialog is mounted in the desktop shell and on the Deck", () => {
  const shell = readFileSync(join(import.meta.dirname, "..", "src", "shell", "AppShell.tsx"), "utf8");
  expect(shell).toContain("<McpConfirmHost />");
  const deck = readFileSync(join(import.meta.dirname, "..", "src", "deck", "DeckApp.tsx"), "utf8");
  expect(deck).toContain("<DeckMcpConfirmHost />");
});

test("a question while the launcher is out of sight is a desktop notification: once, the question itself, no page change", () => {
  const e = mcpAskEvent(ask("n1"));
  expect(e).toEqual({ key: "mcp-ask:n1", target: "ask", title: t("mcpConfirm.heading"), body: "Remove the server Lab from the launcher?" });
  // each question once (a page that sends again sends nothing new), a newer one its own
  const m = new NotifyMemory();
  expect(m.take([e]).length).toBe(1);
  expect(m.take([mcpAskEvent(ask("n1")), mcpAskEvent(ask("n2"))]).map((x) => x.key)).toEqual(["mcp-ask:n2"]);
  // a click brings the launcher forward where it was: the popup shows on every page
  expect(routeOf("ask")).toBeNull();
  expect(routeOf("notice")).toBe("/");
});
