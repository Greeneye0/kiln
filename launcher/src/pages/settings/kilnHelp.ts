// The help lines of the kiln.json rows are the schema's comments (src/data/kiln-json.snapshot.json, built into the
// launcher), and what an upscaler download enables is the component list's text (vendor-components.json): both are
// English. Each has its text in the language files, at the key below.
//
// A translation is shown only for exactly the English words en.json holds at that key. A comment with other words shows
// as it came, in English: rather no translation than one that is not true for this Kiln. So when you change a comment,
// put the new words into en.json and take the key out of the other languages (they translate the old words; the row is
// in English there until somebody translates the new ones). unit/kiln-help.test.ts says which keys.
import en from "../../i18n/en.json" with { type: "json" };
import { t } from "../../i18n";
import { flatten } from "../../i18n/format";
import type { SchemaSnapshot } from "../../api/commands";

const ENGLISH = flatten(en);

/** kiln.json path -> the key of its help line (every row of the three forms has one). */
export const KILN_HELP: Record<string, string> = {
  "ui.look": "settings.kilnGame.help.look",
  "ui.theme": "settings.kilnGame.help.theme",
  "ui.background": "settings.kilnGame.help.background",
  "ui.scale": "settings.kilnGame.help.scale",
  "ui.chatHistory": "settings.kilnGame.help.chatHistory",
  "ui.chatCompletion": "settings.kilnGame.help.chatCompletion",
  "ui.offlineChat": "settings.kilnGame.help.offlineChat",
  "ui.chatLinks": "settings.kilnGame.help.chatLinks",
  "ui.chatClicks": "settings.kilnGame.help.chatClicks",
  "ui.chatLog": "settings.kilnGame.help.chatLog",
  "ui.wheelRings": "settings.kilnGame.help.wheelRings",
  "ui.outlines": "settings.kilnGame.help.outlines",
  "ui.kilnMenusAndNotices": "settings.kilnGame.help.kilnMenusAndNotices",
  "ui.opacity": "settings.kilnFile.help.opacity",
  "ui.overlay": "settings.kilnFile.help.overlay",
  "policy": "settings.kilnFile.help.policy",
  "log_level": "settings.kilnFile.help.logLevel",
  "clr": "settings.kilnFile.help.clr",
  "plugins": "settings.kilnFile.help.plugins",
  "native.policy": "settings.kilnFile.help.nativePolicy",
  "developer_debugging": "settings.kilnFile.help.developerDebugging",
  "mods.fault_limit": "settings.kilnFile.help.faultLimit",
  "mods.fault_window_s": "settings.kilnFile.help.faultWindow",
  "mods.stop_timeout_ms": "settings.kilnFile.help.stopTimeout",
  "mods.test_timeout_s": "settings.kilnFile.help.testTimeout",
  "mods.crash_reports": "settings.kilnFile.help.crashReports",
  "graphics.fpsCap": "settings.graphics.help.fpsCap",
  "graphics.dlssPreset": "settings.graphics.help.dlssPreset",
  "graphics.dlssScale": "settings.graphics.help.dlssScale",
  "graphics.dlssRenderScale": "settings.graphics.help.dlssRenderScale",
  "graphics.dlssQualityScale": "settings.graphics.help.dlssQualityScale",
  "graphics.dlssBalancedScale": "settings.graphics.help.dlssBalancedScale",
  "graphics.dlssPerformanceScale": "settings.graphics.help.dlssPerformanceScale",
  "graphics.dlssUltraPerformanceScale": "settings.graphics.help.dlssUltraPerformanceScale",
  "graphics.readout": "settings.graphics.help.readout",
  "ui.subsurface": "settings.graphics.help.subsurface",
};

/** `english` in the launcher's language when `key` holds exactly it in en.json; else as it is. */
export function translated(key: string | undefined, english: string): string {
  return key !== undefined && ENGLISH[key] === english ? t(key) : english;
}

/** The schema with its entries' help lines in the launcher's language. */
export function withHelp(schema: SchemaSnapshot): SchemaSnapshot {
  return { ...schema, entries: schema.entries.map((e) => (e.comment ? { ...e, comment: translated(KILN_HELP[e.path], e.comment) } : e)) };
}

/** What an upscaler download enables, in the launcher's language. */
export function enablesText(c: { vendor: string; enables: string }): string {
  return translated(`settings.upscalers.enables.${c.vendor}`, c.enables);
}
