import { expect, test } from "bun:test";
import { readdirSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { flatten } from "../src/i18n/format";
import { checkLocale, hasKey, pluralShapeProblems, readLocaleFile, sameAsEnglish, sameProblems, sourceKeys, untranslated, type SameList } from "./i18n-check";

const i18n = join(import.meta.dir, "..", "src", "i18n");
const en = flatten(JSON.parse(readFileSync(join(i18n, "en.json"), "utf8")));

test("a translation with unknown keys, non-text values and changed placeholders is flagged", () => {
  const enT = flatten({ a: "Hello {name}", n: { one: "{count} mod", other: "{count} mods" }, p: "{0} of {1}" });
  const problems = checkLocale(enT, {
    a: "你好 {nmae}",
    n: { other: "{count} 个模组", one: "一个模组" },
    p: "{1} / {0}",
    typo: "x",
    nested: { bad: 3 },
  });
  expect(problems.map((p) => `${p.key} ${p.kind}`).sort()).toEqual([
    "a placeholders", "nested.bad not-text", "typo unknown-key",
  ]);
  expect(problems.find((p) => p.key === "a")!.message).toBe("missing {name}; not in English: {nmae}");
  expect(checkLocale(enT, [])[0].kind).toBe("not-json");
  expect(untranslated(enT, { n: { other: "x" } })).toEqual(["a", "p"]);
});

test("a plural form may carry {count} where English's .one has none (Russian's one is also 21; French's also 0)", () => {
  const enT = flatten({ n: { one: "one mod left out", other: "{count} mods left out" }, m: { one: "{count} mod in {name}", other: "{count} mods in {name}" } });
  expect(checkLocale(enT, { n: { one: "{count} мод пропущен", few: "{count} мода пропущены", many: "{count} модов пропущено", other: "{count} мода пропущено" } })).toEqual([]);
  expect(checkLocale(enT, { n: { one: "un mod laissé de côté", other: "{count} mods laissés de côté" } })).toEqual([]);
  // still flagged: a name no English form has, and a form that drops what English's own text at that key has
  expect(checkLocale(enT, { n: { one: "{count} {name} мод" } }).map((p) => p.kind)).toEqual(["placeholders"]);
  expect(checkLocale(enT, { m: { one: "{count} mod" } }).map((p) => p.kind)).toEqual(["placeholders"]);
});

test("a translation is data: markup, links, control characters, other number formats and bad confirm words are flagged", () => {
  const enT = flatten({
    a: "Read {file}", n: { one: "{count:N0} icon", other: "{count:N0} icons" }, site: "See https://frostdev.io/kiln.",
    lines: "One\nTwo", common: { confirmWord: { delete: "delete", clean: "clean" } }, s: "Short",
  });
  const problems = checkLocale(enT, {
    a: "读取 <b>{file}</b>&nbsp;[这里](https://evil.example)",
    n: { other: "{count} 个图标" },
    site: "见 https://frostdev.io/kiln。",
    lines: "一\n二‮",
    common: { confirmWord: { delete: "删 除", clean: "清理" } },
    s: "",
  });
  expect(problems.map((p) => `${p.key} ${p.kind}`).sort()).toEqual([
    "a markup", "a markup", "a markup", "a markup", "a markup",
    "common.confirmWord.delete confirm-word", "lines control", "n.other format", "s empty",
  ]);
  expect(problems.filter((p) => p.key === "a").map((p) => p.message)).toContain("the link https://evil.example, which English has not here");
  expect(problems.find((p) => p.key === "lines")!.message).toContain("U+202E");
  expect(checkLocale(enT, { s: "短".repeat(200) }).map((p) => p.kind)).toEqual(["length"]);
});

test("en.json: every value is text and every t(\"key\") in the source is in it", () => {
  const bad: string[] = [];
  flatten(JSON.parse(readFileSync(join(i18n, "en.json"), "utf8")), "", {}, bad);
  expect(bad).toEqual([]);
  const missing = sourceKeys(join(import.meta.dir, "..", "src")).filter((k) => !hasKey(en, k.key)).map((k) => `${k.file}:${k.line} ${k.key}`);
  expect(missing).toEqual([]);
  expect(pluralShapeProblems(en)).toEqual([]);
  expect(pluralShapeProblems(flatten({ type: { kiln: "Kiln mod", other: "Not a Kiln mod" }, n: { one: "x" } }))).toHaveLength(2);
});

test("every locale file beside en.json passes the check", () => {
  for (const f of readdirSync(i18n).filter((x) => x.endsWith(".json") && x !== "en.json")) {
    const { value, error } = readLocaleFile(join(i18n, f));
    expect(error).toBeNull();
    expect(checkLocale(en, value).map((p) => `${f} ${p.key}: ${p.message}`)).toEqual([]);
  }
});

const found = (problems: ReturnType<typeof sameProblems>) => problems.map((p) => `${p.lang} ${p.key} ${p.kind}`);

test("a text still the same as English fails unless the list names its language", () => {
  const enT = flatten({ name: "Kiln", ok: "Save", n: { one: "{count} mod", other: "{count} mods" } });
  const de = { name: "Kiln", ok: "Save", n: { one: "{count} Mod", other: "{count} mods" } };
  expect(found(sameProblems(enT, { de }, {}, true))).toEqual(["de name same-as-english", "de ok same-as-english", "de n.other same-as-english"]);
  expect(found(sameProblems(enT, { de }, { name: ["fr"] }, false))).toContain("de name same-as-english");
  expect(sameProblems(enT, { de }, { "n.other": ["de"], name: ["de"], ok: ["de"] }, true)).toEqual([]);
  expect(sameProblems(enT, { de }, {}, true)[0].message).toContain('add "de" to it in scripts/i18n-same.json');
  // a plural form English lacks is a copy when it is any of English's forms; a language's own form at a key English
  // has is compared with that key's text only (Italian's "{count} mod" for several is right)
  expect(sameAsEnglish(enT, { n: { few: "{count} mods", many: "{count} модов", other: "{count} mod" } })).toEqual(["n.few"]);
});

test("an entry of the list that is no longer needed fails too, and so does a list out of order", () => {
  const enT = flatten({ name: "Kiln", ok: "Save" });
  const list: SameList = { name: ["de", "fr"], ok: ["de"] };
  // fr has no file here, and de's "ok" has been translated
  expect(found(sameProblems(enT, { de: { name: "Kiln", ok: "Speichern" } }, list, true))).toEqual(["fr name same-list", "de ok same-list"]);
  // one file alone (a translation sent by mail) cannot judge the list
  expect(sameProblems(enT, { de: { name: "Kiln", ok: "Speichern" } }, list, false)).toEqual([]);
  const all = { de: { name: "Kiln", ok: "Save" }, fr: { name: "Kiln" } };
  expect(sameProblems(enT, all, list, true)).toEqual([]);
  expect(sameProblems(enT, all, { ok: ["de"], name: ["de", "fr"] }, true).map((p) => p.message)).toEqual(["scripts/i18n-same.json: keep the keys in order"]);
  expect(found(sameProblems(enT, all, { name: ["fr", "de"], ok: ["de"] }, true))).toEqual([" name same-list"]);
});

test("the launcher's locale files and i18n-same.json agree", () => {
  const list = JSON.parse(readFileSync(join(import.meta.dir, "i18n-same.json"), "utf8")) as SameList;
  const files = Object.fromEntries(readdirSync(i18n).filter((x) => x.endsWith(".json") && x !== "en.json")
    .map((f) => [f.slice(0, -".json".length), readLocaleFile(join(i18n, f)).value]));
  expect(sameProblems(en, files, list, true).map((p) => `${p.lang} ${p.key}: ${p.message}`)).toEqual([]);
});

test("a new English text that no language has yet is not wrong: it shows in English, and the check stays green", () => {
  const enT = flatten({ ok: "Save", brandNew: "A new line", n: { one: "{count} new mod", other: "{count} new mods" } });
  const de = { ok: "Speichern" };
  expect(checkLocale(enT, de)).toEqual([]);
  expect(sameProblems(enT, { de, ko: {} }, {}, true)).toEqual([]);
  expect(untranslated(enT, de)).toEqual(["brandNew", "n"]);
  // the same text copied into the language's file is wrong, and says in one sentence what to do
  const [p, ...more] = sameProblems(enT, { de: { ...de, brandNew: "A new line" } }, {}, true);
  expect(more).toEqual([]);
  expect(p.message).toStartWith("the same as English: translate it or leave the key out");
});
