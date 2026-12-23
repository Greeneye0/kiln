// The help lines of Settings' kiln.json rows and upscaler downloads (pages/settings/kilnHelp.ts): the schema and the
// component list have them in English, and each has its text in the language files. Did you change a comment in the
// schema (src/data/kiln-json.snapshot.json) or add a row? The first test says what to do, one sentence per row.
import { afterAll, expect, test } from "bun:test";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import type { SchemaSnapshot } from "../src/api/commands";
import { graphicsLabels, graphicsSchema } from "../src/components/GraphicsSettings";
import snapshot from "../src/data/kiln-json.snapshot.json";
import vendors from "../src/data/vendor-components.json";
import { registerLocale, resetLocalesForTests, setLanguage } from "../src/i18n";
import de from "../src/i18n/de.json";
import en from "../src/i18n/en.json";
import es from "../src/i18n/es.json";
import { flatten } from "../src/i18n/format";
import fr from "../src/i18n/fr.json";
import it from "../src/i18n/it.json";
import ja from "../src/i18n/ja.json";
import ko from "../src/i18n/ko.json";
import pl from "../src/i18n/pl.json";
import ptBR from "../src/i18n/pt-BR.json";
import ru from "../src/i18n/ru.json";
import zhCN from "../src/i18n/zh-CN.json";
import { KILN_HELP, enablesText, translated, withHelp } from "../src/pages/settings/kilnHelp";
import { kilnGroupOf, kilnLabels, kilnSchema } from "../src/pages/settings/searchIndex";
import { SchemaForm, commentHead } from "../src/ui/SchemaForm";

const schema = snapshot as unknown as SchemaSnapshot;
const EN = flatten(en);
const LOCALES: [string, unknown][] = [["de", de], ["es", es], ["fr", fr], ["it", it], ["ja", ja], ["ko", ko], ["pl", pl], ["pt-BR", ptBR], ["ru", ru], ["zh-CN", zhCN]];
const rows = schema.entries.filter((e) => e.comment && kilnGroupOf(e.path));
const forms = () => [...kilnSchema(schema, "kiln").entries, ...kilnSchema(schema, "kilnjson").entries, ...graphicsSchema(schema).entries];

afterAll(resetLocalesForTests);

/** What to do for rows whose English words changed or have no key yet, one sentence per row (none: nothing to do). */
function toDo(entries: { path: string; comment?: string | null }[], english: Record<string, string>): string[] {
  return entries.flatMap(({ path, comment }) => {
    const key = KILN_HELP[path];
    if (!key) return [`${path} is new: give it a key in KILN_HELP (src/pages/settings/kilnHelp.ts) and put its comment into src/i18n/en.json there; the other languages can follow later.`];
    if (english[key] === comment) return [];
    const old = LOCALES.filter(([, file]) => flatten(file)[key] !== undefined).map(([tag]) => tag);
    return [`${path} has a new comment: put it into src/i18n/en.json at ${key}${old.length ? `, and take that key out of ${old.join(", ")} (they translate the old words; English shows until they have the new ones)` : ""}.`];
  });
}

test("every kiln.json row of Settings has its help line in en.json, word for word", () => {
  expect(toDo(rows, EN)).toEqual([]);
  expect(Object.keys(KILN_HELP).filter((p) => !rows.some((e) => e.path === p)), "no such row any more: remove it from KILN_HELP and the language files").toEqual([]);
  for (const c of vendors.components)
    expect(EN[`settings.upscalers.enables.${c.vendor}`], `${c.id}: put its "enables" into src/i18n/en.json at settings.upscalers.enables.${c.vendor}, and take that key out of the other languages until they have the new words`).toBe(c.enables);
});

test("a changed comment and a new row say what to do, and show in English until it is done", () => {
  const [say] = toDo([{ path: "ui.scale", comment: "Size of the UI, in steps of a quarter" }], EN);
  expect(say).toContain("ui.scale has a new comment: put it into src/i18n/en.json at settings.kilnGame.help.scale, and take that key out of de, es,");
  expect(toDo([{ path: "ui.brandNew", comment: "New" }], EN)[0]).toContain("ui.brandNew is new");
  registerLocale("de", de);
  setLanguage("de");
  const changed = { ...schema, entries: [{ ...schema.entries.find((e) => e.path === "ui.scale")!, comment: "Size of the UI, in steps of a quarter" }] };
  expect(withHelp(changed).entries[0].comment).toBe("Size of the UI, in steps of a quarter");
});

test("in every language the rows show their own help, and the short line is a whole clause", () => {
  for (const [tag, file] of LOCALES) {
    registerLocale(tag, file);
    setLanguage(tag);
    const own = flatten(file);
    const labels = { ...kilnLabels(), ...graphicsLabels() };
    const shown = forms();
    expect(shown.map((e) => e.path).sort()).toEqual(Object.keys(KILN_HELP).sort());
    for (const e of shown) {
      // a language may lack one (a new row, a changed comment): English then
      const text = own[KILN_HELP[e.path]] ?? EN[KILN_HELP[e.path]];
      expect(e.comment, `${tag} ${e.path}`).toBe(text);
      const head = commentHead(text, labels[e.path]);
      expect(head?.endsWith("…") ?? false, `${tag} ${e.path}: ${head}`).toBe(false);
    }
    for (const c of vendors.components) {
      const key = `settings.upscalers.enables.${c.vendor}`;
      expect(enablesText(c), `${tag} ${c.id}`).toBe(own[key] ?? EN[key]);
    }
  }
});

test("a wording the files do not hold shows as it came", () => {
  registerLocale("de", de);
  setLanguage("de");
  expect(translated(KILN_HELP["graphics.fpsCap"], "A newer core's words")).toBe("A newer core's words");
  expect(translated(undefined, "A new row")).toBe("A new row");
  expect(enablesText({ vendor: "nvidia", enables: "DLSS." })).toBe("DLSS.");
});

test("the short line ends a Japanese or Chinese sentence at its own full stop", () => {
  const first = "これは十二文字より長い最初の文です。";
  expect(commentHead(first + "あ".repeat(90))).toBe(first);
});

test("a Japanese, Chinese or Korean character counts twice: a short sentence is cut off the next, never broken", () => {
  const first = "これは十二文字より長い最初の文です。";
  expect(commentHead(first + "あ".repeat(40))).toBe(first);
  expect(commentHead("채팅 ".repeat(20))).toBeNull();
});

test("a 。 inside brackets or quotation marks ends no sentence, and full-width brackets stay in the line", () => {
  const quoted = "「はい。」を押すと次の起動からこの設定が使われます。";
  expect(commentHead(quoted + "あ".repeat(60))).toBe(quoted);
  expect(commentHead("これは十二文字より長い最初の文です（括弧の中。まだ続く）。" + "あ".repeat(60))).toBe("これは十二文字より長い最初の文です（括弧の中。まだ続く）。");
  // the shipped Chinese: the first sentence alone, not two with the brackets taken out
  const theme = flatten(zhCN)["settings.kilnGame.help.theme"];
  expect(commentHead(theme)).toBe(theme.slice(0, theme.indexOf("。") + 1));
});

test("a text with nowhere to cut, a URL, a decimal point, an emoji", () => {
  // Latin: at the last space before the line's end, as before
  expect(commentHead("word ".repeat(30).trim())).toBe(`${"word ".repeat(16).trim()}…`);
  expect(commentHead(`https://example.org/${"a".repeat(100)}`)).toBe(`https://example.org/${"a".repeat(60)}…`);
  expect(commentHead(`Scales by 0.75 at most and no further. ${"More words here ".repeat(6)}`)).toBe("Scales by 0.75 at most and no further.");
  // an emoji at the cut goes whole
  expect(commentHead(`${"a".repeat(79)}🔥${"b".repeat(30)}`)).toBe(`${"a".repeat(79)}…`);
  // Chinese with no full stop: whole while it has few characters
  expect(commentHead("字".repeat(80))).toBeNull();
  expect(commentHead("字".repeat(120))).toBe(`${"字".repeat(80)}…`);
});

test("a mod's own settings show every help line whole, in English and in other scripts", () => {
  const texts = ["How far the light reaches. In metres.", "この設定はモッドの明かりの届く距離です。大きいほど遠くまで届きます。重い場合は小さくしてください。既定は 20 です。",
    "模组灯光的照射距离。数值越大照得越远。如果卡顿请调小。默认值为 20。模组灯光的照射距离。", "모드 조명이 닿는 거리입니다. 클수록 멀리 닿습니다. 느리면 줄이세요. 기본값은 20입니다."];
  const own = { ...schema, sections: [], entries: texts.map((comment, i) => ({ path: `row${i}`, type: "bool", comment, default: true, requiresRestart: false, synced: false })) } as unknown as SchemaSnapshot;
  const html = renderToStaticMarkup(createElement(SchemaForm, { schema: own, values: {}, onChange: () => {} }));
  for (const x of texts) expect(html).toContain(`>${x}</span>`);
  expect(html).not.toContain("k-sform-more");
});
