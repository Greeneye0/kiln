// A mod's settings in the launcher's language (kiln#505): the words the offline config editor shows for a Kiln config, from
// the `config.*` texts of the mod's locales/<language>.json (config_texts). The order is the game's (Kiln.Ui SettingsWords.cs,
// ModLocale.TryGetIn): in each language of the lookup order (lookupOrder, then en-us) the config's own key
// (`config.<file>/<path>...`), then the mod's for that path (`config.<path>...`), then the texts for the setting in every
// section (`config.<file>/*.<end>`, `config.*.<end>`, the longer end first); only then the next language. A blank text counts
// as missing; names, options and captions are one line, descriptions keep their line breaks; `{{` and `}}` are braces.
// Without a text the form keeps its own words (the key in words, the [Comment]). Keys: docs/kiln/config.md.
import type { ConfigTexts, SchemaSnapshot } from "../api/commands";
import { fill, lookupOrder } from "../i18n/format";

/** What SchemaForm and the file list take: per path the words found, none where the mod has no text. */
export interface SettingsWords {
  labels: Record<string, string>;
  descriptions: Record<string, string>;
  optionLabels: Record<string, Record<string, string>>;
  /** Per section path and each of its levels ("map", "map.compass"). */
  sectionLabels: Record<string, string>;
  /** Per section path: the line beside its caption. */
  sectionDescriptions: Record<string, string>;
  /** The config's caption, `config.<file>/name` (a mod with several configs); null without one. */
  file: string | null;
}

const PREFIX = "config.";
// eslint-disable-next-line no-control-regex
const CONTROL = /[\u0000-\u001f\u007f-\u009f]/;

/** A text as the game shows it (Locale.cs Clean): null when blank. */
export function cleanText(raw: string | undefined, singleLine: boolean): string | null {
  if (!raw) return null;
  let s = raw;
  if (/^\s|\s$/.test(raw) || CONTROL.test(raw)) {
    let out = "", space = false;
    for (let i = 0; i < raw.length; i++) {
      const c = raw[i];
      if (singleLine) {
        if (c === "\r" || c === "\n" || c === "\t" || c === " ") {
          if (out.length > 0 && !space) { out += " "; space = true; }
        } else if (!CONTROL.test(c)) { out += c; space = false; }
      } else if (c === "\r") {
        if (raw[i + 1] === "\n") i++;
        out += "\n";
      } else if (c === "\n") out += "\n";
      else if (c === "\t") out += " ";
      else if (!CONTROL.test(c)) out += c;
    }
    s = out.trim();
    if (!s) return null;
  }
  return s.indexOf("{") < 0 && s.indexOf("}") < 0 ? s : fill(s, []);
}

/** The languages asked, in order: the launcher's, its relatives, English (Locale.cs adds en-us after en). */
export function chainOf(language: string): string[] {
  const chain = lookupOrder(language);
  if (!chain.includes("en-us")) chain.push("en-us");
  return chain;
}

// SettingsWords.Stars: "fountain.colour.tint" → <file>/*.colour.tint, <file>/*.tint, *.colour.tint, *.tint; none outside a section
function stars(file: string, path: string, what: string): string[] {
  if (path.indexOf(".") < 0) return [];
  const keys: string[] = [];
  const add = (prefix: string) => {
    for (let dot = path.indexOf("."); dot >= 0; dot = path.indexOf(".", dot + 1)) keys.push(prefix + "*" + path.slice(dot) + what);
  };
  if (file) add(PREFIX + file + "/");
  add(PREFIX);
  return keys;
}

// by path without Object's own names: a setting may be called `constructor`, and one without a text must find none
const byPath = <T>(): Record<string, T> => Object.create(null) as Record<string, T>;

/** The words of one config's settings in `language`, from its mod's texts. Empty without texts. */
export function settingsWords(texts: ConfigTexts | null | undefined, schema: SchemaSnapshot | null | undefined, language: string): SettingsWords {
  const words: SettingsWords = { labels: byPath(), descriptions: byPath(), optionLabels: byPath(), sectionLabels: byPath(), sectionDescriptions: byPath(), file: null };
  const languages = texts?.languages ?? {};
  if (!texts || Object.keys(languages).length === 0) return words;
  const file = texts.file;
  const chain = chainOf(language).filter((l) => languages[l]);
  const find = (path: string, what: string, singleLine: boolean): string | null => {
    const key = PREFIX + path + what;
    const keys = [file ? PREFIX + file + "/" + path + what : key, ...(file ? [key] : []), ...stars(file, path, what)];
    for (const l of chain)
      for (const k of keys) {
        const found = cleanText(languages[l][k], singleLine);
        if (found !== null) return found;
      }
    return null;
  };
  if (file) {
    for (const l of chain) {
      const found = cleanText(languages[l][PREFIX + file + "/name"], true);
      if (found !== null) { words.file = found; break; }
    }
  }
  if (!schema) return words;
  for (const e of schema.entries) {
    const name = find(e.path, ".name", true);
    if (name !== null) words.labels[e.path] = name;
    const description = find(e.path, ".description", false);
    if (description !== null) words.descriptions[e.path] = description;
    for (const option of e.options ?? []) {
      const said = find(e.path, ".options." + option, true);
      if (said !== null) (words.optionLabels[e.path] ??= byPath())[option] = said;
    }
  }
  for (const s of schema.sections ?? []) {
    const description = find(s.path, ".description", false);
    if (description !== null) words.sectionDescriptions[s.path] = description;
    const parts = s.path.split(".");
    for (let i = 1; i <= parts.length; i++) {
      const level = parts.slice(0, i).join(".");
      if (level in words.sectionLabels) continue;
      const name = find(level, ".name", true);
      if (name !== null) words.sectionLabels[level] = name;
    }
  }
  return words;
}
