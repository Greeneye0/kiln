// (0.2.0-dev.33.12 Round 4C) The refresh's words in all 11 languages: every Hearth Dusk text (newLook.*), the toasts'
// Close All, the Servers > Mods mixed-engine line and the drop toasts' paired-settings line are in every shipped locale
// file as non-empty text with English's placeholders (no language falls back to English for the new look), each plural
// has every form a whole count can pick in that language (Polish and Russian one/few/many), and the hidden forge words
// (newLook.egg.cmd.*) each name their own command in the palette, with the bellows tip naming the local word.
import { describe, expect, test } from "bun:test";
import { readFileSync } from "node:fs";
import { join } from "node:path";
import { flatten, placeholders, pluralBase, PLURAL_FORMS } from "../src/i18n/format";
import { FORGE_COMMANDS, matchForgeCommand, type ForgeCommand } from "../src/shell/forgeEggs";

const LOCALES = ["en", "de", "es", "fr", "it", "ja", "ko", "pl", "pt-BR", "ru", "zh-CN"] as const;
const dir = join(import.meta.dir, "..", "src", "i18n");
const tables = Object.fromEntries(LOCALES.map((tag) => [tag, flatten(JSON.parse(readFileSync(join(dir, `${tag}.json`), "utf8")))])) as Record<
  (typeof LOCALES)[number],
  Record<string, string>
>;
const en = tables.en;

/** The 33.12 texts outside newLook.*: Close All (O1/O3), the mixed Kiln + other-engine server line, the paired-settings
 *  line of the drop toasts. */
const EXTRA = [
  "ui.toast.closeAll", "ui.toast.closeAllAria", "ui.toast.closedAll", "ui.toast.closeAllCount",
  "servers.mods.sayLiveMixed", "servers.mods.otherEngines", "servers.mods.engineOn", "servers.mods.engineOnTip",
  "shell.drop.pairSettings", "shell.drop.pairSettingsOf",
];
const bases = [...new Set(Object.keys(en).filter((k) => k.startsWith("newLook.") || EXTRA.includes(pluralBase(k))).map(pluralBase))];
const isPlural = (base: string) => en[base] === undefined;

/** The plural forms a whole count (0..200) picks in `tag`, plus `other` (fractions, and every lookup's last resort). */
function formsFor(tag: string): string[] {
  const rules = new Intl.PluralRules(tag);
  const picked = new Set<string>(["other"]);
  for (let n = 0; n <= 200; n++) picked.add(rules.select(n));
  return PLURAL_FORMS.filter((f) => picked.has(f));
}
const sorted = (xs: string[]) => [...new Set(xs)].sort();

describe("the refresh's texts in every language", () => {
  test("the walk covers the new look and its 33.12 neighbours", () => {
    expect(bases.length).toBeGreaterThan(150);
    for (const b of EXTRA) expect(bases, b).toContain(b);
    expect(bases.filter(isPlural).length).toBeGreaterThanOrEqual(10);
  });

  for (const tag of LOCALES) {
    test(`${tag}: every key is text with English's placeholders`, () => {
      const tbl = tables[tag];
      const problems: string[] = [];
      for (const base of bases) {
        if (!isPlural(base)) {
          const text = tbl[base];
          if (typeof text !== "string" || text.trim() === "") { problems.push(`${base}: missing or empty`); continue; }
          if (sorted(placeholders(text)).join() !== sorted(placeholders(en[base])).join())
            problems.push(`${base}: {${sorted(placeholders(text)).join("} {")}} vs English {${sorted(placeholders(en[base])).join("} {")}}`);
          continue;
        }
        for (const form of formsFor(tag)) {
          const key = `${base}.${form}`;
          const text = tbl[key];
          if (typeof text !== "string" || text.trim() === "") { problems.push(`${key}: missing or empty`); continue; }
          // the form's English twin (Russian's few/many answer to English's other); a `one` may leave out {count}
          const want = sorted(placeholders(en[key] ?? en[`${base}.other`]));
          const have = sorted(placeholders(text));
          const ok = have.join() === want.join() || (form === "one" && have.join() === want.filter((p) => p !== "count").join());
          if (!ok) problems.push(`${key}: {${have.join("} {")}} vs English {${want.join("} {")}}`);
        }
      }
      expect(problems).toEqual([]);
    });
  }

  test("Polish and Russian plurals have one, few, many and other", () => {
    for (const tag of ["pl", "ru"] as const) {
      expect(formsFor(tag)).toEqual(["one", "few", "many", "other"]);
      for (const base of bases.filter(isPlural)) for (const f of ["one", "few", "many", "other"]) expect(tables[tag][`${base}.${f}`], `${tag} ${base}.${f}`).toBeTruthy();
    }
  });

  test("no language keeps a new-look text in English (names and short symbols aside)", () => {
    const same = new Set(["Kiln", "Esc", "Doctor", "Steam Deck", "Runtime", "Mods", "Mod", "Server", "Version", "Details", "Pages", "Actions"]);
    for (const tag of LOCALES.filter((t) => t !== "en")) {
      const copied = bases.filter((b) => !isPlural(b) && tables[tag][b] === en[b] && !same.has(en[b]) && !/^[{}\s\w]*Kiln[\w\s{}]*$/.test(en[b]) && en[b].length > 6);
      expect(copied, tag).toEqual([]);
    }
  });
});

describe("the hidden forge words in every language", () => {
  for (const tag of LOCALES) {
    test(`${tag}: each word names its own command, typed exactly`, () => {
      const tbl = tables[tag];
      const words = Object.fromEntries(FORGE_COMMANDS.map((c) => [c, tbl[`newLook.egg.cmd.${c}`]])) as Record<ForgeCommand, string>;
      for (const cmd of FORGE_COMMANDS) {
        expect(words[cmd], `${tag} ${cmd}`).toBeTruthy();
        for (const w of words[cmd].split("|")) {
          expect(w, `${tag} ${cmd}: one word, no spaces`).toMatch(/^\S+$/u);
          expect(matchForgeCommand(w, words), `${tag} ${cmd} "${w}"`).toBe(cmd);
          expect(matchForgeCommand(w.toLocaleUpperCase(), words), `${tag} ${cmd} "${w}" in capitals`).toBe(cmd);
        }
        // English stays a key everywhere
        expect(matchForgeCommand(cmd, words)).toBe(cmd);
      }
      // the rare tip names the word that works in this language
      const bellows = words.bellows.split("|");
      expect(bellows.some((w) => tbl["newLook.egg.tipBellows"].includes(w)), `${tag} tipBellows names ${bellows.join("|")}`).toBe(true);
    });
  }
});
