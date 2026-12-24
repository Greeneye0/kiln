import { expect, test } from "bun:test";
import { renderToStaticMarkup } from "react-dom/server";
import type { SchemaSnapshot, SnapshotEntry } from "../src/api/shared";
import { SchemaForm } from "../src/ui/SchemaForm";

const entry = (path: string, extra: Partial<SnapshotEntry> = {}): SnapshotEntry => ({
  path, type: "int", comment: null, default: 1, requiresRestart: false, synced: false, ...extra,
});
const section = (path: string, comment: string | null = null) => ({ path, comment, synced: false });
const snapshot = (sections: SchemaSnapshot["sections"], entries: SnapshotEntry[]): SchemaSnapshot => ({
  format: 1, source: "kiln", file: "shaper.json", valueFormat: "jsonc", id: "shaper", mod: "shaper",
  modVersion: null, kind: "server", written: null, kiln: null, sections, entries,
});
const render = (schema: SchemaSnapshot, filter?: string) => renderToStaticMarkup(
  <SchemaForm schema={schema} values={{}} filter={filter} onChange={() => { throw new Error("render must not commit"); }} />,
);
const titles = (html: string) => [...html.matchAll(/class="k-sform-section-title">([^<]*)<\/span>/g)].map((m) => m[1]);
const labels = (html: string) => [...html.matchAll(/<label[^>]*>([^<]*)<\/label>/g)].map((m) => m[1]);

const tiers = ["admin", "trusted", "builder", "limited"];
const tierNames = ["Admin", "Trusted", "Builder", "Limited"];
const settings = ["digRadius", "buildRadius", "limits"];
const settingNames = ["Dig Radius", "Build Radius", "Limits"];
const nested = snapshot(
  [section("tuning"), ...tiers.flatMap((tier) => [
    section(`tuning.${tier}`, `Settings for ${tier}`),
    ...settings.map((setting) => section(`tuning.${tier}.${setting}`, `Help for ${tier} ${setting}`)),
  ])],
  tiers.flatMap((tier) => settings.flatMap((setting) => [
    entry(`tuning.${tier}.${setting}.override`, { type: "bool", default: false }),
    entry(`tuning.${tier}.${setting}.value`),
  ])),
);

test("three-level Shaper sections with identical leaf names have unique titles containing their tier", () => {
  const html = render(nested);
  const headings = titles(html);
  expect(headings).toHaveLength(tiers.length * settings.length);
  expect(new Set(headings).size).toBe(headings.length);
  expect(headings).toEqual(tierNames.flatMap((tier) => settingNames.map((setting) => `Tuning · ${tier} · ${setting}`)));
  for (const [i, tier] of tiers.entries()) {
    expect(headings.slice(i * settings.length, (i + 1) * settings.length).every((title) => title.includes(tierNames[i]))).toBe(true);
    for (const setting of settings) expect(html).toContain(`Help for ${tier} ${setting}`);
  }
  // The context belongs in the section title, not every Override / Value row.
  expect(labels(html)).toEqual(tiers.flatMap(() => settings.flatMap(() => ["Override", "Value"])));
});

test("filtered nested sections keep their tier context without relying on an empty parent heading", () => {
  const html = render(nested, "digRadius");
  expect(titles(html)).toEqual(tierNames.map((tier) => `Tuning · ${tier} · Dig Radius`));
  expect(new Set(titles(html)).size).toBe(tiers.length);
  expect(labels(html)).toEqual(tiers.flatMap(() => ["Override", "Value"]));
});

test.each(["override", "value"])("filtering by a row's own name (%s) keeps the matching rows and their full headings", (name) => {
  const html = render(nested, `  ${name.toUpperCase()}  `);
  expect(titles(html)).toEqual(tierNames.flatMap((tier) => settingNames.map((setting) => `Tuning · ${tier} · ${setting}`)));
  expect(labels(html)).toEqual(tiers.flatMap(() => settings.map(() => name === "override" ? "Override" : "Value")));
});

test("eight-level sections retain every ancestor in their headings", () => {
  const parts = ["tuning", "admin", "worldSettings", "terrain", "tools", "digging", "limits", "digRadius"];
  const paths = parts.map((_, i) => parts.slice(0, i + 1).join("."));
  const html = render(snapshot(paths.map((path) => section(path)), [entry(`${paths.at(-1)}.value`)]));
  expect(titles(html)).toEqual(["Tuning · Admin · World Settings · Terrain · Tools · Digging · Limits · Dig Radius"]);
  expect(labels(html)).toEqual(["Value"]);
});

test("list entries remain lists under distinct nested section headings", () => {
  const html = render(snapshot(
    [section("tuning.admin"), section("tuning.trusted")],
    [entry("tuning.admin.allowedItems", { type: "list<string>", default: ["stone", "wood"] }),
      entry("tuning.trusted.allowedItems", { type: "list<string>", default: ["clay"] })],
  ));
  expect(titles(html)).toEqual(["Tuning · Admin", "Tuning · Trusted"]);
  expect(labels(html)).toEqual(["Allowed Items", "Allowed Items"]);
  expect(html.match(/class="k-chip"/g)).toHaveLength(3);
  for (const item of ["stone", "wood", "clay"]) expect(html).toContain(`>${item}<button`);
});

test("indexed path segments retain their indices in nested section headings", () => {
  const paths = ["profiles[0].tuning.digRadius", "profiles[1].tuning.digRadius"];
  const html = render(snapshot(paths.map((path) => section(path)), paths.map((path) => entry(`${path}.value`))));
  expect(titles(html)).toEqual(["Profiles[0] · Tuning · Dig Radius", "Profiles[1] · Tuning · Dig Radius"]);
  expect(labels(html)).toEqual(["Value", "Value"]);
});

test("dotted paths humanize each segment using the existing formatter and escape odd characters", () => {
  const path = "outer_root.role-name.règles.<digRadius&>";
  const html = render(snapshot([section(path)], [entry(`${path}.value`)]));
  expect(titles(html)).toEqual(["Outer root · Role name · Règles · &lt;dig Radius&amp;&gt;"]);
  expect(labels(html)).toEqual(["Value"]);
  expect(html).not.toContain("<digRadius");
});

test("parent sections with their own rows keep their comments and synced marker alongside nested sections", () => {
  const html = render(snapshot(
    [section("tuning", "Global tuning & help"),
      { ...section("tuning.admin", "Admin settings\nUse with care"), synced: true },
      section("tuning.admin.digRadius", "Radius help")],
    [entry("tuning.enabled", { type: "bool", default: true }), entry("tuning.admin.enabled", { type: "bool", default: true }),
      entry("tuning.admin.digRadius.value", { comment: "Value help" })],
  ));
  expect(titles(html)).toEqual(["Tuning", "Tuning · Admin", "Tuning · Admin · Dig Radius"]);
  expect(labels(html)).toEqual(["Enabled", "Enabled", "Value"]);
  for (const comment of ["Global tuning &amp; help", "Admin settings\nUse with care", "Radius help", "Value help"]) expect(html).toContain(comment);
  expect(html.match(/class="k-word-sm k-tone-info"/g)).toHaveLength(1);
});

test("flat configs retain their existing headings, comments, and field labels", () => {
  const flat = snapshot(
    [section("stack_limits", "Stack limits"), section("chatHistory", "Chat history settings")],
    [entry("enabled", { type: "bool", default: true }), entry("stack_limits.maxStacks"), entry("chatHistory.line-count")],
  );
  const html = render(flat);
  expect(titles(html)).toEqual(["Stack limits", "Chat History"]);
  expect(labels(html)).toEqual(["Enabled", "Max Stacks", "Line count"]);
  expect(html).toContain('<span class="k-sform-section-title">Stack limits</span><span class="k-hint">Stack limits</span>');
  expect(html).toContain('<span class="k-sform-section-title">Chat History</span><span class="k-hint">Chat history settings</span>');
  expect(html).not.toContain(" · ");
  expect(titles(render(snapshot([], flat.entries)))).toEqual([]);
  expect(labels(render(snapshot([], flat.entries)))).toEqual(labels(html));
});

test("ServerReads entries show the server-reads line while other entries omit it", () => {
  const html = render(snapshot(
    [section("camera")],
    [entry("camera.fov", { comment: "Field of view", serverReads: true }), entry("camera.hud", { serverReads: false }), entry("camera.bob")],
  ));
  expect(html).toContain('<span id="sf-camera-fov-reads" class="k-hint">The server you play on can read this setting.</span>');
  expect(html).not.toContain("sf-camera-hud-reads");
  expect(html).not.toContain("sf-camera-bob-reads");
});
