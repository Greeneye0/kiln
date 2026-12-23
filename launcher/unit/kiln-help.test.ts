// The help lines of Settings' kiln.json rows and upscaler downloads (pages/settings/kilnHelp.ts): the core and the
// component list write them in English, so each has its text in the language files. Every row the three forms draw has
// its key, en.json holds the same words, a translation shows in the row and its short line, and a wording en.json does
// not hold shows as it came.
import { afterAll, expect, test } from "bun:test";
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
import { KILN_HELP, enablesText, translated } from "../src/pages/settings/kilnHelp";
import { kilnGroupOf, kilnLabels, kilnSchema } from "../src/pages/settings/searchIndex";
import { commentHead } from "../src/ui/SchemaForm";

const schema = snapshot as unknown as SchemaSnapshot;
const EN = flatten(en);
const LOCALES: [string, unknown][] = [["de", de], ["es", es], ["fr", fr], ["it", it], ["ja", ja], ["ko", ko], ["pl", pl], ["pt-BR", ptBR], ["ru", ru], ["zh-CN", zhCN]];
const rows = schema.entries.filter((e) => e.comment && kilnGroupOf(e.path));
const forms = () => [...kilnSchema(schema, "kiln").entries, ...kilnSchema(schema, "kilnjson").entries, ...graphicsSchema(schema).entries];

afterAll(resetLocalesForTests);

test("every kiln.json row of Settings has its help line in en.json, word for word", () => {
  expect(Object.keys(KILN_HELP).sort()).toEqual(rows.map((e) => e.path).sort());
  for (const e of rows) expect(EN[KILN_HELP[e.path]], `${e.path}: put the schema's comment into src/i18n/en.json under ${KILN_HELP[e.path]}`).toBe(e.comment!);
  for (const c of vendors.components) expect(EN[`settings.upscalers.enables.${c.vendor}`], c.id).toBe(c.enables);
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
      const text = own[KILN_HELP[e.path]];
      expect(text, `${tag} ${e.path}`).toBeDefined();
      expect(e.comment, `${tag} ${e.path}`).toBe(text);
      const head = commentHead(text, labels[e.path]);
      expect(head?.endsWith("…") ?? false, `${tag} ${e.path}: ${head}`).toBe(false);
    }
    for (const c of vendors.components) expect(enablesText(c), `${tag} ${c.id}`).toBe(own[`settings.upscalers.enables.${c.vendor}`]);
    expect(labels.developer_debugging, tag).toBe(own["settings.kilnFile.labels.developerDebugging"]);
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
