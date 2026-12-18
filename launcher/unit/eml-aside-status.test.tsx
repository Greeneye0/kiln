// EML's row of the Engines view while kiln-eml stood aside (kiln/state/eml.json `phase: "aside"`, src/components/EngineStatus.tsx
// emlAside). Player report KR-9ADC (0.2.0-dev.33.16): the row said the raw English word "aside", flat grey, in every
// language (read in Russian as "my EML mods are off"), and said it as well when ShroudForge, which runs those mods, had
// failed its startup pass, so the EML mods had not loaded at all.
import { afterEach, beforeEach, expect, test } from "bun:test";
import { renderToStaticMarkup } from "react-dom/server";
import { MemoryRouter } from "react-router-dom";
import type { EngineStatus, SfStartupNote } from "../src/api/commands";
import { EngineRow, emlAside } from "../src/components/EngineStatus";
import { registerLocale, setLanguage, t } from "../src/i18n";
import en from "../src/i18n/en.json" with { type: "json" };
import ru from "../src/i18n/ru.json" with { type: "json" };

beforeEach(() => setLanguage("en"));
afterEach(() => setLanguage("en"));

const GAME = "C:/Games/Enshrouded";
// kiln-eml's `aside` words (gpl/kiln-eml plugin.rs): Kiln's hosted ShroudForge asked it (eml_stand_aside), or a loader in
// the process patched the game files (loaded_loaders)
const HOSTED = "ShroudForge owns startup asset patching and runs EML packages in its mods folder";
const SF_LOADER = `${GAME}/dbghelp.dll is loaded: ShroudForge's loader (it runs EML packages itself) patched the game files this start`;
const EML_LOADER = `${GAME}/dbghelp.dll is loaded: EML's own loader patched the game files this start`;
const MODS = [{ id: "quiver-slots", state: "own-loader", reason: "runs under ShroudForge (hosted by Kiln): its ShroudForge switch is on" }];

const eml = (aside: string | null, extra: Partial<EngineStatus> = {}, state: Record<string, unknown> = {}): EngineStatus => ({
  kind: "eml", plugin: "kiln-eml", file: `${GAME}/kiln/state/eml.json`,
  state: { pid: 412, phase: "aside", ...(aside ? { aside } : {}), mods: MODS, ...state }, ...extra,
} as EngineStatus);
const sfRow = (state: Record<string, unknown>, extra: Partial<EngineStatus> = {}): EngineStatus => ({
  kind: "shroudforge", plugin: "kiln-shroudforge", file: `${GAME}/kiln/state/shroudforge.json`, state, ...extra,
} as EngineStatus);
// sf_startup.rs: the whole failure on ShroudForge's row, a pointer on EML's (EngineNotes::of)
const FAILURE = { error: "pregame phase failed: Access denied. (os error 5)", ownLoader: false, mods: ["bone-caller"] };
const SF_NOTE = { ...FAILURE, text: "ShroudForge 1.7.9, hosted by Kiln, could not write its mods' changes into the game's data files" } as SfStartupNote;
const EML_NOTE = { ...FAILURE, text: "ShroudForge's startup pass failed at its last start, so the changes of the EML mods it runs are not in the game data either (ShroudForge's line says why)" } as SfStartupNote;

const render = (s: EngineStatus, sf?: EngineStatus) => renderToStaticMarkup(<MemoryRouter><EngineRow s={s} sf={sf} /></MemoryRouter>);
/** Text as a player reads it (entities back). */
const unescape = (s: string) => s.replace(/&#x27;/g, "'").replace(/&quot;/g, '"').replace(/&amp;/g, "&");
/** The row's state word: its text and its tone. */
function headWord(html: string): { text: string; tone: string } {
  const m = html.match(/<span class="k-word-sm k-tone-(\w+)">([^<]*)<\/span>/);
  expect(m).not.toBeNull();
  return { tone: m![1], text: unescape(m![2]) };
}
/** The row's text as a player reads it (tags out). */
const shown = (html: string) => unescape(html.replace(/<[^>]+>/g, " "));

test("EML aside under a healthy hosted ShroudForge: handled by ShroudForge, not the raw word, not grey", () => {
  const healthy = sfRow({ pid: 412, mode: "hosted", runtime: "running", startupPrepared: true });
  expect(emlAside(eml(HOSTED), healthy)).toEqual({ to: "shroudforge", failed: false });
  const html = render(eml(HOSTED), healthy);
  expect(headWord(html)).toEqual({ text: "handled by ShroudForge", tone: "info" });
  expect(html).not.toContain(">aside<");
  expect(html).not.toContain("data-startup-failed");
  // ShroudForge's own loader carrying EML (no ShroudForge row to read): the same word
  expect(headWord(render(eml(SF_LOADER, {}, { loaders: [`${GAME}/dbghelp.dll`] })))).toEqual({ text: "handled by ShroudForge", tone: "info" });
  // an older file with only a reason that names ShroudForge's loader (tests/sf-startup.spec.ts)
  expect(emlAside(eml(null, {}, { reason: "dbghelp.dll is loaded: ShroudForge's loader runs the EML packages itself" }))?.to).toBe("shroudforge");
});

test("EML aside to ShroudForge whose startup pass failed: a warning that the EML mods did not load, pointing at ShroudForge", () => {
  // the backend's pointer on EML's row (sf_startup.rs EngineNotes::of)
  const withNote = eml(HOSTED, { startupFailed: EML_NOTE });
  const failedSf = sfRow({ pid: 412, mode: "failed", runtime: "stopped", startupPrepared: false }, { startupFailed: SF_NOTE });
  expect(emlAside(withNote, failedSf)).toEqual({ to: "shroudforge", failed: true });
  const html = render(withNote, failedSf);
  expect(headWord(html)).toEqual({ text: "not loaded: ShroudForge failed", tone: "warn" });
  expect(html).toContain('class="k-hint k-tone-warn" data-startup-failed="" data-eml-sf-failed=""');
  expect(shown(html)).toContain("so the EML mods it runs did not load either");
  expect(shown(html)).toContain("ShroudForge's line says why");
  expect(html).not.toContain(">aside<");
  expect(html).not.toContain("k-tone-idle");
  // the EML row's own note alone says it (no ShroudForge row passed)
  expect(emlAside(withNote)).toEqual({ to: "shroudforge", failed: true });
  // ShroudForge's row alone says it: its note, or its state file of the same start (its preparation failed after it
  // took the writer from kiln-eml)
  expect(emlAside(eml(HOSTED), sfRow({ pid: 412, mode: "hosted" }, { startupFailed: SF_NOTE }))?.failed).toBe(true);
  const prepFailed = sfRow({ pid: 412, mode: "failed", runtime: "stopped", startupPrepared: false });
  expect(emlAside(eml(HOSTED), prepFailed)).toEqual({ to: "shroudforge", failed: true });
  expect(headWord(render(eml(HOSTED), prepFailed)).tone).toBe("warn");
  // ... but not ShroudForge's file of another start, nor a failure after a pass that ran
  expect(emlAside(eml(HOSTED), { ...prepFailed, state: { pid: 999, mode: "failed", startupPrepared: false } })?.failed).toBe(false);
  expect(emlAside(eml(HOSTED), sfRow({ pid: 412, mode: "failed", runtime: "stopped", startupPrepared: true }))?.failed).toBe(false);
});

test("EML aside for a loader other than ShroudForge: a localized word for who runs them, never a ShroudForge failure", () => {
  const own = eml(EML_LOADER, {}, { loaders: [`${GAME}/dbghelp.dll`] });
  const failedSf = sfRow({ pid: 412, mode: "failed", startupPrepared: false }, { startupFailed: SF_NOTE });
  // ShroudForge's failure is not EML's when EML's own loader ran the EML mods
  expect(emlAside(own, failedSf)).toEqual({ to: "eml", failed: false });
  expect(headWord(render(own, failedSf))).toEqual({ text: "handled by EML's own loader", tone: "info" });
  expect(render(own, failedSf)).not.toContain("data-startup-failed");
  // a file that names neither
  const other = eml("someone", {}, {});
  expect(emlAside(other)).toEqual({ to: "other", failed: false });
  expect(headWord(render(other))).toEqual({ text: "handled by another loader", tone: "info" });
  // not EML's row, or not aside: none of this
  expect(emlAside(eml(HOSTED, {}, { phase: "done" }))).toBeNull();
  expect(emlAside({ ...sfRow({ mode: "hosted" }) })).toBeNull();
  expect(emlAside(eml(HOSTED, { error: "not JSON" }))).toBeNull();
});

test("Russian: every EML aside word and the failure line are translated, with no raw \"aside\"", () => {
  registerLocale("ru", ru);
  setLanguage("ru");
  const keys = ["shroudforge", "eml", "another", "sfFailed", "sfFailedText"].map((k) => `engineStatus.emlAside.${k}`);
  for (const k of keys) {
    expect(t(k)).not.toBe(k);
    expect(t(k)).not.toBe((en.engineStatus.emlAside as Record<string, string>)[k.split(".").pop()!]);
  }
  const healthy = render(eml(HOSTED), sfRow({ pid: 412, mode: "hosted", startupPrepared: true }));
  expect(headWord(healthy)).toEqual({ text: "запускает ShroudForge", tone: "info" });
  const failed = render(eml(HOSTED, { startupFailed: EML_NOTE }), sfRow({ pid: 412, mode: "failed", startupPrepared: false }, { startupFailed: SF_NOTE }));
  expect(headWord(failed)).toEqual({ text: "не загружены: сбой ShroudForge", tone: "warn" });
  expect(shown(failed)).toContain("Стартовый проход ShroudForge не удался при последнем запуске");
  // the backend's English pointer is not shown on EML's row
  expect(shown(failed)).not.toContain(EML_NOTE.text);
  expect(headWord(render(eml(EML_LOADER))).text).toBe("запускает собственный загрузчик EML");
  expect(headWord(render(eml("someone"))).text).toBe("запускает другой загрузчик");
  for (const html of [healthy, failed, render(eml(EML_LOADER)), render(eml("someone"))]) {
    expect(html).not.toMatch(/>\s*aside\s*</);
    expect(headWord(html).text).not.toMatch(/\baside\b/i);
  }
  // any other engine's "aside" word is the launcher's "stepped aside", translated too
  const plain = render({ kind: "flame", plugin: "kiln-flame", file: "", state: { status: "aside" } } as unknown as EngineStatus);
  expect(headWord(plain).text).toBe("уступил место");
});
