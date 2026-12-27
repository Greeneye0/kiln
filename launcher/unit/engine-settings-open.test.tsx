// The Settings window's "Open <file>" button (sosmic, 0.2.0-dev.31.25): it opens the file the engine reads once it is
// there (`openFile`), else a plain line; ShroudForge's Library copy is never offered. Since 0.2.0-dev.32.1 (kiln#164
// follow-up: it showed the file in Dolphin) a "Show in folder" button beside it does that.
import { expect, test } from "bun:test";
import { renderToStaticMarkup } from "react-dom/server";
import { SettingsFileOpen, settingsGroups } from "../src/components/EngineSettings";
import { SchemaForm } from "../src/ui/SchemaForm";
import type { EngineSettings } from "../src/api/commands";

const st = (more: Partial<EngineSettings> = {}): EngineSettings => ({
  kind: "shroudtopia", id: "Fly Mode", format: "shroudtopia.json", file: "/data/profiles/p1/config/shroudtopia/shroudtopia.json",
  schema: { type: "object", properties: {} }, values: {}, note: null, ...more,
});
const sf = (more: Partial<EngineSettings> = {}): EngineSettings => ({
  kind: "shroudforge", id: "better-chests", format: "extended.mod.json", file: "/data/library/shroudforge/better-chests/1.0.0+abcd/extended.mod.json",
  schema: { type: "object", properties: {} }, values: {}, note: null, ...more,
});
const render = (s: EngineSettings) => renderToStaticMarkup(<SettingsFileOpen s={s} />);

test("ShroudForge keeps an enabledWhen chain greyed even across settings groups", () => {
  const settings = sf({
    schema: { type: "object", properties: {
      on: { type: "boolean" },
      water: { type: "boolean", "x-kiln-enabled-when": { setting: "on", equals: true } },
      detail: { type: "boolean", "x-kiln-group": "Water", "x-kiln-enabled-when": { setting: "water", equals: true } },
    } },
    values: { on: false, water: true, detail: true },
  });
  const group = settingsGroups(settings).find((g) => g.title === "Water")!;
  const html = renderToStaticMarkup(<SchemaForm schema={group.schema} conditionEntries={group.controllers} values={settings.values} onChange={() => {}} />);
  expect(html).toContain("Only with On: On");
  expect(html).toContain("disabled");
  expect(html).not.toContain('id="sf-water"');
});

test("shroudtopia.json: an Open button once it exists, else a plain line", () => {
  const open = render(st({ openFile: "/data/profiles/p1/config/shroudtopia/shroudtopia.json" }));
  expect(open).toContain("<button");
  expect(open).toContain("Open shroudtopia.json");
  expect(open).toContain(">Show in folder</button>");
  expect(open.match(/<button/g)?.length).toBe(2);
  const missing = render(st());
  expect(missing).not.toContain("<button");
  expect(missing).toContain("shroudtopia.json doesn&#x27;t exist yet");
});

test("ShroudForge: the game's copy opens; the Library copy is never offered", () => {
  const game = render(sf({ file: "/game/mods/better-chests/extended.mod.json", openFile: "/game/mods/better-chests/extended.mod.json" }));
  expect(game).toContain("Open extended.mod.json");
  expect(game).toContain(">Show in folder</button>");
  const library = render(sf());
  expect(library).not.toContain("<button");
  expect(library).not.toContain("Show in folder");
  expect(library).toContain("isn&#x27;t in the game&#x27;s mods folder yet");
});

test("kinds without a settings file show nothing", () => {
  expect(render({ ...st(), kind: "emf", format: "none", file: null })).toBe("");
});
