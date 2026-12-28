// A mod's settings in the launcher's language (kiln#505): the order the game picks a text in (Kiln.Ui SettingsWords.cs), the
// cleaning of a text (Locale.cs), and what the editor gets without texts.
import { expect, test } from "bun:test";
import type { ConfigTexts, SchemaSnapshot } from "../src/api/commands";
import { chainOf, cleanText, settingsWords } from "../src/shell/settingsWords";

const schema = {
  format: 1, source: "kiln", file: "pickup-server.json", id: "pickup-server", mod: "pickup",
  sections: [{ path: "limits", comment: "What you keep", synced: false }, { path: "fountain.colour", comment: null, synced: false }],
  entries: [
    { path: "enabled", type: "bool", comment: "Pick things up", default: true, requiresRestart: false, synced: false },
    { path: "mode", type: "enum", comment: null, default: "TakeAll", requiresRestart: false, synced: false, options: ["TakeAll", "LeaveRest"] },
    { path: "limits.yourLimit", type: "int", comment: null, default: 3, requiresRestart: false, synced: false },
    { path: "fountain.colour.tint", type: "string", comment: null, default: "", requiresRestart: false, synced: false },
    { path: "red.enabled", type: "bool", comment: null, default: true, requiresRestart: false, synced: false },
  ],
} as unknown as SchemaSnapshot;

const texts = (languages: ConfigTexts["languages"], file = "server"): ConfigTexts => ({ mod: "pickup", file, languages });

test("the config's own key, then the mod's, then the setting in every section, in each language before the next", () => {
  const w = settingsWords(texts({
    de: {
      "config.enabled.name": "Aufheben",
      "config.server/enabled.name": "Aufheben (Server)",
      "config.mode.options.TakeAll": "Alles nehmen",
      "config.*.tint.name": "Farbton",
      "config.server/name": "Server-Einstellungen",
    },
    en: {
      "config.mode.name": "Mode",
      "config.mode.options.LeaveRest": "Leave the rest",
      "config.fountain.colour.tint.name": "Tint (English)",
      "config.limits.name": "Limits",
      "config.limits.yourLimit.description": "How many\r\nyou keep",
      "config.*.enabled.name": "On",
      "config.limits.description": "What stays in the chest",
      "config.server/name": "Server settings",
    },
  }), schema, "de-DE");
  expect(w.labels.enabled).toBe("Aufheben (Server)");  // the file's own key first
  expect(w.labels.mode).toBe("Mode");  // no German: English
  expect(w.optionLabels.mode).toEqual({ TakeAll: "Alles nehmen", LeaveRest: "Leave the rest" });
  expect(w.labels["fountain.colour.tint"]).toBe("Farbton");  // a German star text before an English own one
  expect(w.labels["red.enabled"]).toBe("On");  // a star text names a setting in a section
  expect(w.labels["limits.yourLimit"]).toBeUndefined();  // no text: the form's own words
  expect(w.descriptions["limits.yourLimit"]).toBe("How many\nyou keep");  // descriptions keep their line breaks
  expect(w.descriptions.enabled).toBeUndefined();  // the [Comment] stays
  expect(w.sectionLabels).toEqual({ limits: "Limits" });
  expect(w.sectionDescriptions).toEqual({ limits: "What stays in the chest" });  // none for a section without a text
  expect(w.file).toBe("Server-Einstellungen");
});

test("the mod's main config has no file part, and a star text never names a setting outside every section", () => {
  const w = settingsWords(texts({ en: { "config.*.enabled.name": "On", "config.server/enabled.name": "Not this file's", "config.enabled.description": "Desc" } }, ""),
    schema, "en");
  expect(w.labels.enabled).toBeUndefined();
  expect(w.labels["red.enabled"]).toBe("On");
  expect(w.descriptions.enabled).toBe("Desc");
  expect(w.file).toBeNull();
});

test("the longer end of a star wins, and a blank text counts as missing", () => {
  const w = settingsWords(texts({ fr: { "config.*.tint.name": "   " }, en: { "config.*.tint.name": "Tint", "config.*.colour.tint.name": "Colour tint" } }), schema, "fr");
  expect(w.labels["fountain.colour.tint"]).toBe("Colour tint");
});

test("names are one line, braces are written once, and no texts give no words", () => {
  expect(cleanText("  Pick\n up\t\tthings ", true)).toBe("Pick up things");
  expect(cleanText("Line\r\nnext\tend", false)).toBe("Line\nnext end");
  expect(cleanText("Uses {{braces}} and {name}", true)).toBe("Uses {braces} and {name}");
  expect(cleanText(" \n ", false)).toBeNull();
  expect(cleanText(undefined, true)).toBeNull();
  expect(chainOf("es-MX")).toEqual(["es-mx", "es-419", "es", "en", "en-us"]);
  const none = { labels: {}, descriptions: {}, optionLabels: {}, sectionLabels: {}, sectionDescriptions: {}, file: null };
  expect(settingsWords(null, schema, "de")).toEqual(none);
  expect(settingsWords(texts({}), schema, "de")).toEqual(none);
  expect(settingsWords({ mod: null, file: "", languages: {} }, schema, "de")).toEqual(none);
});

test("a setting, section or option called like one of Object's own names keeps the code's words without a text", () => {
  const odd = { ...schema, sections: [{ path: "valueOf", comment: null, synced: false }], entries: [
    { path: "constructor", type: "enum", comment: null, default: "toString", requiresRestart: false, synced: false, options: ["toString", "Far"] },
  ] } as unknown as SchemaSnapshot;
  for (const t of [null, texts({ en: { "config.constructor.options.Far": "Far away", "config.valueOf.name": "Value" } })]) {
    const w = settingsWords(t, odd, "en");
    expect(w.labels["constructor"]).toBeUndefined();
    expect(w.descriptions["constructor"]).toBeUndefined();
    expect(w.optionLabels["constructor"]?.["toString"]).toBeUndefined();
    expect(w.optionLabels["constructor"]?.["Far"]).toBe(t ? "Far away" : undefined);
    expect(w.sectionLabels["valueOf"]).toBe(t ? "Value" : undefined);
  }
});
