import { expect, test } from "bun:test";
import Ajv2020 from "ajv/dist/2020";
import addFormats from "ajv-formats";
import { renderToStaticMarkup } from "react-dom/server";
import common from "../../schema/common.schema.json";
import configSchema from "../../schema/config-schema.schema.json";
import example from "../../schema/examples/config-schema.json";
import type { SchemaSnapshot, SnapshotEntry } from "../src/api/shared";
import { SchemaForm, unusedFor, type SchemaFormProps } from "../src/ui/SchemaForm";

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

test("the format-1 example supports hiding by default and an optional boolean greyed flag", () => {
  const ajv = new Ajv2020({ strict: false });
  addFormats(ajv);
  ajv.addSchema(common);
  const validate = ajv.compile(configSchema);
  expect(validate(example)).toBe(true);
  const hidden = { path: "limits.mode", values: ["materials"] };
  const withHint = (showWhen: unknown) => ({ ...example, sections: [{ ...example.sections[1], showWhen }] });
  expect(validate(withHint(hidden))).toBe(true);
  expect(validate(withHint({ ...hidden, greyed: "no" }))).toBe(false);
});

test("the launcher and in-game form share a single short hint in every language", async () => {
  for (const lang of ["de", "en", "es", "fr", "it", "ja", "ko", "pl", "pt-BR", "ru", "zh-CN"]) {
    const game = (await Bun.file(new URL(`../../runtime/locales/${lang}.json`, import.meta.url)).json()).settingspage;
    const form = (await Bun.file(new URL(`../src/i18n/${lang}.json`, import.meta.url)).json()).ui.schemaForm;
    expect(game.needs).toEqual({ line: form.needs });
    expect(form.needs.match(/\{\w+\}/g)?.sort()).toEqual(["{setting}", "{value}"]);
    expect([form.on, form.off]).toEqual([game.on, game.off]);
  }
});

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
  expect(html).toContain('<span class="k-sform-section-title">Stack limits</span></button><span class="k-hint">Stack limits</span>');
  expect(html).toContain('<span class="k-sform-section-title">Chat History</span></button><span class="k-hint">Chat history settings</span>');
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

const lamp = (path: string) => [
  entry(`${path}.motion`, { type: "enum", default: "Still", options: ["Still", "Fountain", "Cascade"] }),
  entry(`${path}.height`, { type: "float", default: 3, showWhen: { path: `${path}.motion`, values: ["Fountain", "Cascade"], greyed: true } }),
  entry(`${path}.drops`, { showWhen: { path: `${path}.height`, values: [3], greyed: true } }),
  entry(`${path}.ownLook`, { type: "bool", default: false }),
  entry(`${path}.look`, { type: "string", default: "", showWhen: { path: `${path}.ownLook`, values: [true] } }),
];
const lamps = snapshot([section("first"), { ...section("second"), collapsed: true }], [...lamp("first"), ...lamp("second")]);
const form = (props: Partial<SchemaFormProps>) => renderToStaticMarkup(<SchemaForm schema={lamps} values={{}} onChange={() => {}} {...props} />);
const row = (html: string, path: string) => html.split('<div class="k-sform-row').find((r) => r.includes(`<span class="k-sform-key">${path}</span>`));

test("a setting that is not used now is greyed out with its line, off, and follows the values in the form", () => {
  const height = row(form({}), "first.height")!;
  expect(height).toStartWith(" unused");
  expect(height).toContain('<span id="sf-first-height-needs" class="k-hint k-sform-needs">Only with Motion: Fountain / Cascade</span>');
  expect(height).toContain("disabled");
  expect(row(form({}), "first.drops")).toContain("Only with Motion:");  // what it needs is not used itself
  expect(row(form({}), "first.look")).toBeUndefined();
  const on = form({ values: { first: { motion: "cascade", ownLook: true } } });
  expect(row(on, "first.height")).not.toContain("Only with");
  expect(row(on, "first.height")).not.toContain("disabled");
  expect(row(on, "first.drops")).not.toContain("Only with");
  expect(row(on, "first.look")).toBeDefined();
  expect(row(form({ values: { first: { motion: "Fountain", height: 4 } } }), "first.drops")).toContain("Only with Height: 3");
});

test("a filter finds a setting that is left out and shows it greyed out, in a closed section too", () => {
  const html = form({ filter: "look" });
  expect(row(html, "first.look")).toContain("Only with Own Look: On");
  expect(row(html, "second.look")).toBeDefined();
  expect(html).not.toContain("aria-expanded");
});

test("sections open and close by a button, start as the mod says and keep what the player did", () => {
  const folds = (html: string) => [...html.matchAll(/class="k-sform-fold" aria-expanded="(true|false)"/g)].map((m) => m[1]);
  expect(folds(form({}))).toEqual(["true", "false"]);
  expect(row(form({}), "second.motion")).toBeUndefined();
  const kept = form({ folds: new Map([["shaper/first", false], ["shaper/second", true]]) });
  expect(folds(kept)).toEqual(["false", "true"]);
  expect(row(kept, "first.motion")).toBeUndefined();
  expect(row(kept, "second.motion")).toBeDefined();
  // one group: nothing to close, and it is open
  const one = form({ schema: snapshot([{ ...section("second"), collapsed: true }], lamp("second")) });
  expect(folds(one)).toEqual([]);
  expect(row(one, "second.motion")).toBeDefined();
});

test("a closed section says what is off its default, refused or waiting for a restart", () => {
  const head = (props: Partial<SchemaFormProps>) => form(props).split('class="k-sform-section"')[2];
  expect(head({})).not.toContain("k-word-sm");
  const values = { second: { ownLook: true } };
  expect(head({ values })).toContain(">Changed<");
  expect(head({ values, pending: ["second.ownLook"] })).toContain(">Pending<");
  const both = head({ values, pending: ["second.ownLook"], errors: [{ path: "second.height", message: "no" }] });
  expect(both).toContain(">Pending<");
  expect(both).toContain(">Invalid value<");
  expect(both).not.toContain(">Changed<");
});

test("a section's condition counts for everything in it, and values are compared as their type", () => {
  const s = snapshot([{ ...section("a"), showWhen: { path: "on", values: [true] } }], [
    entry("on", { type: "bool", default: true }), entry("size", { type: "float", default: 0.1 }), entry("wait", { type: "duration", default: "5m" }),
    entry("a.x", { showWhen: { path: "size", values: [0.3] } }), entry("a.y", { showWhen: { path: "wait", values: ["300s"] } }), entry("a.z", { showWhen: { path: "gone", values: [1] } }),
  ]);
  expect(unusedFor(s, {}, "a.x")?.needs.path).toBe("size");
  expect(unusedFor(s, { size: 0.1 + 0.2 }, "a.x")).toBeNull();
  expect(unusedFor(s, {}, "a.y")).toBeNull();
  expect(unusedFor(s, {}, "a.z")).toBeNull();
  expect(unusedFor(s, { on: false }, "a.y")).toEqual({ needs: { path: "on", values: [true] }, hidden: true });
});

test("unknown or incomplete display hints leave controls usable", () => {
  for (const hint of [{ values: [1] }, { path: "a", values: [] }, { path: "a", values: [null] },
    { path: "a", values: [{}] }, { path: "a", values: [true] }, { path: "b", values: [2] }]) {
    const s = snapshot([], [entry("a"), entry("b", { showWhen: hint as SnapshotEntry["showWhen"] })]);
    expect(unusedFor(s, {}, "b")).toBeNull();
  }
  const future = snapshot([section("a"), { ...section("b"), collapsed: "sometimes" as unknown as boolean }], [entry("a.x"), entry("b.x")]);
  expect(row(render(future), "b.x")).toBeDefined();
});

test("a valid long chain reaches the first condition, a cycle does not disable the form", () => {
  const chain = snapshot([], Array.from({ length: 24 }, (_, i) => entry("k" + i, {
    showWhen: i ? { path: "k" + (i - 1), values: [1] } : undefined,
  })));
  expect(unusedFor(chain, { k0: 2 }, "k23")?.needs.path).toBe("k0");
  chain.entries[0].showWhen = { path: "k23", values: [1] };
  expect(unusedFor(chain, { k0: 2 }, "k1")).toBeNull();
});

test("a controller's missing value uses its default, nearby numbers do not match", () => {
  for (const [type, value, near] of [["int", 1000000, 1000001], ["float", 0, 1e-8]] as const) {
    const s = snapshot([], [entry("a", { type, default: value }), entry("b", { showWhen: { path: "a", values: [value] } })]);
    expect(unusedFor(s, {}, "b")).toBeNull();
    expect(unusedFor(s, { a: near }, "b")?.needs.path).toBe("a");
  }
});

test("uncaptioned rows do not turn a single section into a folding one", () => {
  const one = snapshot([{ ...section("only"), collapsed: true }], [entry("root"), entry("only.size")]);
  expect(render(one)).not.toContain("aria-expanded");
  expect(row(render(one), "only.size")).toBeDefined();
});

test("a hidden entry only counts towards its closed section when a warning needs showing", () => {
  const head = (props: Partial<SchemaFormProps>) => form(props).split('class="k-sform-section"')[2];
  expect(head({ values: { second: { look: "custom" } } })).not.toContain(">Changed<");
  const both = head({ errors: [{ path: "second.look", message: "no" }], pending: ["second.look"] });
  expect(both).toContain(">Invalid value<");
  expect(both).toContain(">Pending<");
});

test("conditions hide rows and whole sections by default, keeping errors and matching searches readable", () => {
  const flag = entry("enabled", { type: "bool", default: false });
  const needs = { path: "enabled", values: [true] };
  const schema = snapshot([{ ...section("water"), showWhen: needs }, section("other")], [
    flag, entry("water.amount"), entry("other.height", { showWhen: needs }), entry("other.size"),
  ]);
  const off = form({ schema });
  expect(titles(off)).toEqual(["Other"]);
  expect(row(off, "other.height")).toBeUndefined();
  expect(row(form({ schema, filter: "height" }), "other.height")).toContain("Only with Enabled: On");
  const bad = row(form({ schema, errors: [{ path: "water.amount", message: "Bad amount" }] }), "water.amount");
  expect(bad).toContain("Only with Enabled: On");
  expect(bad).toContain("Bad amount");
  expect(bad).toContain("disabled");
  expect(row(form({ schema, values: { enabled: true } }), "other.height")).toBeDefined();
});

const rows = (html: string) => html.split('<div class="k-sform-row').slice(1).map((r) => {
  const depth = Number(/^[^>]*--k-depth:(\d)/.exec(r)?.[1] ?? 0), arrow = /<(button|span)[^>]*class="k-sform-arrow"([^>]*)>/.exec(r);
  const down = arrow && r.includes("lucide-chevron-down");
  return "-".repeat(depth) + (arrow ? down ? "v" : ">" : "") + /k-sform-key">([^<]*)</.exec(r)![1];
});
const on = (path: string, extra = {}) => ({ type: "bool" as const, default: false, showWhen: { path, values: [true], ...extra } });
const water = snapshot([], [
  entry("early", on("motion")), entry("motion", { type: "bool", default: false }), entry("between"), entry("spray", on("motion")),
  entry("drops", on("spray")), entry("tiny", on("drops")), entry("tinier", on("tiny")), entry("last"),
]);
const kept = (path: string, open: boolean, value: unknown) => new Map([[`shaper//${path}`, { open, at: JSON.stringify(value) }]]);

test("what a setting controls is drawn under it in the class's order, two indents at most", () => {
  expect(rows(form({ schema: water }))).toEqual([">motion", "between", "last"]);
  expect(rows(form({ schema: water, values: { motion: true } }))).toEqual(["vmotion", "-early", "->spray", "between", "last"]);
  expect(rows(form({ schema: water, values: { motion: true, spray: true, drops: true, tiny: true } })))
    .toEqual(["vmotion", "-early", "-vspray", "--vdrops", "--vtiny", "--tinier", "between", "last"]);
  expect(rows(form({ schema: water, filter: "drops" }))).toEqual(["drops"]);
  expect(rows(form({ schema: water, filter: "s" }))).toEqual(["spray", "-drops", "last"]);
});

test("an arrow whose rows are not used is a hint, a turned one puts them away until its setting has another value", () => {
  const button = '<button type="button" class="k-sform-arrow"';
  expect(form({ schema: water })).not.toContain(button);
  const used = form({ schema: water, values: { motion: true } });
  expect(row(used, "motion")).toContain(button);
  expect(row(used, "spray")).not.toContain(button);
  expect(row(form({ schema: water, values: { motion: true }, folds: kept("motion", false, true) }), "motion")).toContain(button);
  expect(rows(form({ schema: water, values: { motion: true, spray: true }, folds: kept("motion", false, true) }))).toEqual([">motion", "between", "last"]);
  const folds = kept("motion", false, true);
  expect(rows(form({ schema: water, folds }))).toEqual([">motion", "between", "last"]);
  expect(folds.size).toBe(0);  // Motion changed: forgotten
  // an error, a pending restart and a value that is no longer valid show all the same, and the arrow says so
  const closed = { schema: water, values: { motion: true }, folds: kept("motion", false, true) };
  expect(rows(form({ ...closed, errors: [{ path: "early", message: "no" }] }))).toEqual(["vmotion", "-early", "between", "last"]);
  expect(rows(form({ ...closed, pending: ["spray"] }))).toEqual(["vmotion", "->spray", "between", "last"]);
  expect(rows(form({ ...closed, values: { motion: true, early: 3 } }))).toEqual(["vmotion", "-early", "between", "last"]);
});

test("greyed rows stay under a downward arrow, a section and a controller elsewhere move nothing", () => {
  const grey = snapshot([], [entry("seed", on("glow", { greyed: true })), entry("glow", { type: "bool", default: false })]);
  const html = form({ schema: grey });
  expect(rows(html)).toEqual(["vglow", "-seed"]);
  expect(row(html, "glow")).not.toContain("aria-expanded");  // nothing it could put away
  const gated = snapshot([{ ...section("a"), showWhen: { path: "on", values: [true] } }, section("b")], [
    entry("on", { type: "bool", default: true }), entry("a.y", on("a.x")), entry("a.x", { type: "bool", default: true }), entry("b.z", on("on")), entry("b.w"),
  ]);
  expect(rows(form({ schema: gated }))).toEqual(["on", "va.x", "-a.y", "b.z", "b.w"]);
  expect(form({ schema: gated })).toContain('class="k-sform tree"');
  expect(form({ schema: snapshot([], [entry("a"), entry("b")]) })).toContain('class="k-sform"');
  const circle = snapshot([], [entry("a", on("b")), entry("b", on("a")), entry("c")]);
  expect(rows(form({ schema: circle })).map((r) => r.replace(/[->v]/g, "")).sort()).toEqual(["a", "b", "c"]);
});
