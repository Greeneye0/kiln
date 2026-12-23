// Servers > Settings in the player's language: the rows, options, presets and rights come from the backend in English
// (crates/kiln-manage/src/server/settings.rs, read here as it is); the page shows the launcher's words for each, keeps the
// identifiers it sends, and shows the backend's own text for one the launcher does not know.
import { afterAll, expect, test } from "bun:test";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { readFileSync } from "node:fs";
import { join } from "node:path";
import { renderToStaticMarkup } from "react-dom/server";
import { MemoryRouter, Route, Routes } from "react-router-dom";
import { GAME_SETTINGS, groupLabel } from "../src/admin/gameSettings";
import { hasKey, registerLocale, resetLocalesForTests, setLanguage } from "../src/i18n";
import de from "../src/i18n/de.json";
import ServerSettingsPage from "../src/pages/servers/ServerSettingsPage";
import { sk, type GameSettingSpec } from "../src/pages/servers/serverApi";
import { presetLabel, rightLabel, settingWords } from "../src/pages/servers/settingsWords";
import { Slider, typedNumber } from "../src/ui/Form";

const rust = readFileSync(join(import.meta.dir, "../../crates/kiln-manage/src/server/settings.rs"), "utf8");
const between = (from: string, to: string) => rust.slice(rust.indexOf(from), rust.indexOf(to, rust.indexOf(from)));
const strings = (s: string) => [...s.matchAll(/"([^"]*)"/g)].map((m) => m[1]);

/** The Rust list's rows, one per call of its builders. */
function rustSettings(): GameSettingSpec[] {
  const list = between("pub fn game_settings()", "pub const PRESETS");
  const rows = list.split(/\n {8}(?=(?:f|b|e|m)\(|json!)/).slice(1).map((call): GameSettingSpec => {
    if (call.startsWith("json!")) {
      const field = (name: string) => new RegExp(`"${name}": "?([^",}]*)`).exec(call)![1];
      return { key: field("key"), group: field("group"), label: field("label"), kind: "int", min: Number(field("min")), max: Number(field("max")), hint: field("hint") };
    }
    const [key, group, label] = strings(call);
    const hint = strings(call).at(-1)!;
    const range = /", ([\d.]+), ([\d.]+), "/.exec(call);
    const options = /&\[([^\]]*)\]/.exec(call);
    const kind = ({ f: "factor", b: "bool", e: "enum", m: "minutes" } as const)[call[0] as "f" | "b" | "e" | "m"];
    return { key, group, label, kind, hint, ...(range ? { min: Number(range[1]), max: Number(range[2]) } : {}), ...(options ? { options: strings(options[1]) } : {}) };
  });
  return rows;
}
const settings = rustSettings();
const presets = strings(between("pub const PRESETS", ";").split("= ")[1]);
const rights = [...between("pub const PERMISSIONS", "];").matchAll(/\("(\w+)", "(\w+)", "([^"]*)"\)/g)].map((m) => ({ key: m[1], field: m[2], label: m[3] }));

registerLocale("de", de);
afterAll(() => resetLocalesForTests());

const esc = (s: string) => s.replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;").replace(/"/g, "&quot;").replace(/'/g, "&#x27;");

test("the Rust list is read whole", () => {
  // a row written in a way this file does not read would be missing without a word
  expect(settings.length).toBe(between("pub fn game_settings()", "pub const PRESETS").match(/^ {8}[a-z]/gm)!.length);
  expect(settings.map((s) => s.key).sort()).toEqual(GAME_SETTINGS.map((s) => s.key).sort());
  expect(presets).toContain("Custom");
  expect(rights.length).toBe(5);
});

test("every row, option, preset and right of the backend has the launcher's words; English reads as the backend's", () => {
  setLanguage("en");
  for (const s of settings) {
    const words = settingWords(s);
    expect([s.key, words.label]).toEqual([s.key, s.label]);
    if (s.hint) expect([s.key, words.hint]).toEqual([s.key, s.hint]);
    expect(GAME_SETTINGS.find((x) => x.key === s.key)!.group).toBe(s.group);
  }
  for (const p of presets) expect([p, hasKey(`servers.control.settings.preset.${p}`)]).toEqual([p, true]);
  setLanguage("de");
  const g = de.admin.gameSettings as unknown as Record<string, string> & { option: Record<string, string>; group: Record<string, string> };
  for (const s of settings) {
    const words = settingWords(s);
    expect(words.label).toBe(g[s.key]);
    if (s.hint) expect([s.key, words.hint]).not.toEqual([s.key, s.hint]);
    expect(Object.values(g.group)).toContain(groupLabel(s.group));
    expect(words.options.map((o) => o.value)).toEqual(s.options ?? []);
    for (const o of words.options) expect(Object.values(g.option)).toContain(o.label);
  }
  expect(presets.map(presetLabel)).toEqual(presets.map((p) => (de.servers.control.settings.preset as Record<string, string>)[p]));
  for (const r of rights) expect(rightLabel(r)).not.toBe(r.label);
});

test("what the launcher does not know shows the backend's text", () => {
  setLanguage("de");
  const words = settingWords({ key: "newThing", group: "Player", label: "New thing", kind: "enum", options: ["SomeValue"], hint: "Why" });
  expect(words).toEqual({ label: "New thing", hint: "Why", options: [{ value: "SomeValue", label: "Some Value" }] });
  expect(groupLabel("Somewhere")).toBe("Somewhere");
  expect(presetLabel("Brutal")).toBe("Brutal");
  expect(rightLabel({ key: "canFly", label: "Fly" })).toBe("Fly");
});

test("a number box reads and takes the language's decimals", () => {
  setLanguage("de");
  const html = renderToStaticMarkup(<Slider value={0.5} min={0.25} max={4} onCommit={() => {}} />);
  expect(html).toMatch(/<input[^>]*class="k-input k-num"[^>]*value="0,5"/);
  expect(html).toMatch(/<input[^>]*type="range"[^>]*value="0.5"/);
  expect(["0,5", "0.5", "-1,25", "3"].map(typedNumber)).toEqual([0.5, 0.5, -1.25, 3]);
  for (const none of ["", " ", ",", "1,2,3", "a"]) expect(typedNumber(none)).toBeNaN();
});

test("the page in German: German words and numbers, the identifiers as the values", () => {
  setLanguage("de");
  const values = {
    name: "Lab", gameSettingsPreset: "Survival", userGroups: [{ name: "Admin", password: "pw" }],
    gameSettings: Object.fromEntries(settings.map((s) => [s.key, s.kind === "bool" ? true : s.kind === "enum" ? s.options![0] : s.kind === "minutes" ? 600e9 : 1])),
  };
  const qc = new QueryClient();
  qc.setQueryData(sk.settings("lab"), { path: "enshrouded_server.json", values, running: false, schema: { gameSettings: settings, presets, permissions: rights } });
  const html = renderToStaticMarkup(
    <QueryClientProvider client={qc}>
      <MemoryRouter initialEntries={["/servers/lab/settings"]}>
        <Routes><Route path="/servers/:id/settings" element={<ServerSettingsPage />} /></Routes>
      </MemoryRouter>
    </QueryClientProvider>,
  );
  for (const s of settings) {
    const words = settingWords(s);
    expect(html).toContain(`>${esc(words.label)}${s.kind === "factor" ? ": 1,00" : ""}`);
    for (const o of words.options) expect(html).toMatch(new RegExp(`<option value="${o.value}"( selected="")?>${esc(o.label)}</option>`));
  }
  expect(html).toContain("0,25 bis 4");
  expect(html).toContain('<option value="Survival" selected="">Überleben</option>');
  for (const r of rights) expect(html).toContain(esc(rightLabel(r)));
  for (const english of ["Health:", "Gear durability", "What goes into your tombstone", "Kick &amp; ban", ">Player<", ">Enemies<"]) expect(html).not.toContain(english);
});
