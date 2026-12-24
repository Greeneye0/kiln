import { betaBuild, betaBuildNote } from "./betaBuild";
import { stopIds } from "./stoppedStart";
import type { GreeneyeIssue, LibraryReport } from "../api/commands";
// The one list of mods the main screen and the Deck's Mods screen show (docs/kiln/launcher/app.md, "Play"): every
// Library entry of every kind, the loaded profile's entries the Library lacks, and the mods a player put in the game
// folder that the launcher did not place (kiln_manage::found). A row is on when its mod is in the loaded profile and
// enabled; a game-folder row has no switch (only its state and fix). One short note per row, only when there is
// something to say. Pure: shell/useMods.ts reads the queries and the edits.
import type { BootState, EmfDepProblem, FoundMod, Json, LibraryEntry, LibraryRef, LibraryVersion, ModAge, ModAgeView, ModKind, ModSet, NativePlanEntry, OwnLoader, Profile, ProfileMod, ResolvePreview, RetainedPlacement, Side } from "../api/commands";
import { KIND_SHORT, MOD_KINDS, NOT_RUNNING_KINDS } from "../api/kinds";
import { formatLocale, t } from "../i18n";
import { DROPIN_KINDS as DROPIN_SWITCH_KINDS, dropinKinds } from "../pages/profiles/dropins";

export type NoteTone = "info" | "warn" | "err" | "idle";
export interface ModNote {
  text: string;
  tone: NoteTone;
  title?: string;
  /** What to do about it, in a sentence (the title has it too). */
  hint?: string;
  /** Where to get what is missing, or where to fix it: a link the row shows beside the note. `url` opens in the browser;
   *  `to` is a launcher page, a link since its header tab may be hidden (Settings > General > Tabs, shell/navTabs.ts). */
  link?: { label: string; url?: string; to?: string; title?: string };
}

/** The note's "Open Runtime": Runtime installs Kiln's parts (GreenEye support, the admin part), and its tab is hidden by
 *  default. */
const openRuntime = (): NonNullable<ModNote["link"]> => ({ label: t("common.openRuntime"), to: "/runtime" });

export interface ModRow {
  /** "<kind>/<id>" for a Library or profile entry, "found:<path>" for a mod in the game folder. */
  key: string;
  kind: ModKind | null;
  id: string;
  name: string;
  /** The version in the profile, else the Library's newest; a game-folder mod's own (null when it gives none). */
  version: string | null;
  /** In the loaded profile and enabled. */
  on: boolean;
  /** The loaded profile's entry (on or off), null when the profile does not list it. */
  entry: ProfileMod | null;
  /** The Library's entry, null when the Library lacks it (a profile entry whose files are gone, a game-folder mod). */
  lib: LibraryEntry | null;
  /** A mod in the game folder that the launcher did not place. */
  found: FoundMod | null;
  /** (kiln#352) Game-folder copies of this profile entry's mod (found_scan's `inProfile` with this entry's kind and id):
   *  the row shows them, and the copies' own rows leave the list ([`displayRows`]). */
  duplicates?: FoundMod[];
  /** (kiln#352) On a game-folder copy's row: the key of the profile row that shows it. */
  duplicateOf?: string;
  /** (kiln#352) Which copy the current run loaded, when the run's own state file says so for certain (Kiln and native). */
  liveCopy?: "profile" | "dropin";
  /** (kiln#352) Who picks the copy that loads at the next start ([`nextCopyRule`]). */
  duplicateNext?: DuplicateNext;
  /** A game-folder mod's own art (found_icons: launcher-icon.png, then its icon), a PNG data URL; absent: none or not read yet. */
  folderIcon?: string;
  note: ModNote | null;
  /** On, and it will not run in this game: why, in a few words (the count's exceptions). */
  wontRun: string | null;
  /** The Library version this row uses (the profile's, else the newest) was changed in its folder since its import:
   *  the entry to give library_take_over ("Use the changed files"). */
  changed: LibraryRef | null;
  /** On, a Kiln mod for the server side: it starts with the player's own world. */
  withWorld: boolean;
  /** On, and it stays off in this game (the game's kiln.json turns off mods that start with your world). */
  staysOff: boolean;
  /** (0.2.0-dev.32.17) Made before the current game update (mod_age): a warning only, never a block. It is the row's
   *  `note` when the row has nothing else to say; else the row shows it beside that note. */
  age?: ModNote | null;
  /** The mod was built with a test build of a release this game does not run (shell/betaBuild.ts): said beside the row's
   *  note, on or off, never a block. */
  beta?: ModNote | null;
  /** Most recent matching boot, including one that has already exited. Never a current grant. */
  lastLibrary?: LibraryReport;
  /** On, and this very version failed at the last start. */
  failedLast?: boolean;
  /** Validated, exact-version link to the gameplay row. */
  settingsFor?: string;
  /** Uniquely paired Kiln settings companion displayed inside this gameplay row (#317). */
  pairedCompanion?: ModRow;
  /** Gameplay row key ("<kind>/<id>") that absorbs this companion row in player-facing lists. */
  pairedInto?: string;
  /** True when the player explicitly opted out of `pairedCompanion` (or kept gameplay in profile without it). */
  companionOptedOut?: boolean;
  /** Installed, eligible gameplay row that is currently off while this declared settings row is on. */
  restoreTarget?: { key: string; kind: ModKind; id: string; name: string };
  /** The other package a first add would bring into this profile. */
  firstAdd?: LibraryRef;
  greeneye?: GreeneyeIssue;
  /** True only when `lastLibrary` comes from the currently running game process (`!launch.stale`). */
  lastLibraryLive?: boolean;
  /** Static preview refusal or skip reason from `profile_resolve`, kept separate from live/past boot records. */
  previewReason?: string;
}

export interface ModInputs {
  library: LibraryEntry[];
  /** The loaded profile; null: none is loaded (or not read yet). */
  profile: Profile | null;
  /** The client preview of the loaded profile for this game (profile_resolve). */
  preview: ResolvePreview | null;
  /** found_scan of the loaded profile. */
  found: FoundMod[];
  /** found_scan's engines' own loaders in the game folder (FoundReport.loaders); absent: none, or not read. */
  loaders?: OwnLoader[];
  /** found_icons of the loaded profile: PNG data URLs by FoundMod.path (a mod without art is left out). */
  foundIcons?: Record<string, string>;
  /** launch_state: the last start's mods.json and native.json. */
  launch: BootState | null;
  /** Folders the last activation left in the game folder (Activation.retained). */
  retained: RetainedPlacement[];
  /** XHL-Core recognized in this game (engine_status); null: not known. */
  xhlHost: boolean | null;
  /** GreenEye support is turned off in Runtime in this game (engine_status: the greeneye row's prerequisite,
   *  kiln_manage::install::greeneye_off): its mods do not run. A note, never a refused start. */
  greeneyeOff?: boolean;
  greeneye?: GreeneyeIssue;
  /** kiln/state/emf.json of this game (engine_status): what kiln-emf decided at the last start; null: not read. */
  emfState?: Json | null;
  /** mod_age of this game: the Library versions and game-folder mods made before its current update; null: not read. */
  age?: ModAgeView | null;
  /** The Kiln runtime in this game (its receipt's version); absent: none, or not read yet. */
  kiln?: string | null;
}

export function greeneyeText(issue: GreeneyeIssue) {
  switch (issue) {
    case "off": return t("companions.off");
    case "missing": return t("companions.missing");
    case "modified": return t("companions.modified");
    case "unverified": return t("companions.unverified");
  }
}

const lower = (s: string) => s.toLowerCase();
const normName = (s: string) => s.trim().toLowerCase();

/** Real engine of a row (Library/profile kind, or game-folder detected kind). */
export function rowKind(r: Pick<ModRow, "kind" | "found">): ModKind | null {
  return r.kind ?? r.found?.kind ?? null;
}

/** Normalized display names shared across more than one real engine in `rows`. */
export function crossEngineNames(rows: readonly Pick<ModRow, "name" | "kind" | "found">[]): Set<string> {
  const kindsByName = new Map<string, Set<ModKind>>();
  for (const r of rows) {
    const kind = rowKind(r);
    const norm = normName(r.name);
    if (!kind || !norm) continue;
    let set = kindsByName.get(norm);
    if (!set) { set = new Set(); kindsByName.set(norm, set); }
    set.add(kind);
  }
  const shared = new Set<string>();
  for (const [norm, kinds] of kindsByName) if (kinds.size > 1) shared.add(norm);
  return shared;
}

/** True when `r` shares its display name with another entry on a different real engine. */
export function isCrossEngineSameName(r: Pick<ModRow, "name" | "kind" | "found">, shared: ReadonlySet<string>): boolean {
  return !!rowKind(r) && shared.has(normName(r.name));
}

/** Real engine and id tag ("Greeneye · unlock-map-markers"). */
export function engineIdLabel(kind: ModKind, id: string): string {
  return t("companions.engineId", { engine: KIND_SHORT[kind], id });
}

/** Base label: prefixes declared settings packages only; never infers roles from names. */
export function rowBaseLabel(r: Pick<ModRow, "name" | "settingsFor">): string {
  return r.settingsFor ? t("companions.label", { name: r.name }) : r.name;
}

/** Display/accessible label: adds real engine and id when another engine shares this display name. */
export function rowLabel(
  r: Pick<ModRow, "name" | "id" | "kind" | "found" | "settingsFor">,
  shared: ReadonlySet<string>,
): string {
  const base = rowBaseLabel(r);
  const kind = rowKind(r);
  return kind && shared.has(normName(r.name))
    ? t("companions.sameName", { name: base, engine: KIND_SHORT[kind], id: r.id })
    : base;
}

/** Remaining rows that share a display name with one of `removing` on a different real engine.
 *  States only known engine/id identity — never infers a dependency or role. */
export function sameNameCounterparts(
  removing: readonly ModRow[],
  allRows: readonly ModRow[],
  excludedKeys: ReadonlySet<string> = new Set(),
): ModRow[] {
  const removingKeys = new Set(removing.map((r) => r.key));
  const kindsByName = new Map<string, Set<ModKind>>();
  for (const r of removing) {
    const kind = rowKind(r);
    const norm = normName(r.name);
    if (!kind || !norm) continue;
    let set = kindsByName.get(norm);
    if (!set) { set = new Set(); kindsByName.set(norm, set); }
    set.add(kind);
  }
  if (!kindsByName.size) return [];
  return allRows.filter((other) => {
    if (removingKeys.has(other.key) || excludedKeys.has(other.key)) return false;
    const otherKind = rowKind(other);
    const norm = normName(other.name);
    if (!otherKind || !norm) return false;
    const removedKinds = kindsByName.get(norm);
    return !!removedKinds && [...removedKinds].some((k) => k !== otherKind);
  });
}

export interface CompanionPair {
  gameplay: ModRow;
  settings: ModRow[];
}

/** Declared settings companions that are currently enabled and would stay on without gameplay when `switchingOff` turn off. */
export function enabledSettingsLeftBehind(switchingOff: readonly ModRow[], allRows: readonly ModRow[]): CompanionPair[] {
  const activeOff = switchingOff.filter((r) => !r.found && r.on && !!r.entry);
  if (!activeOff.length) return [];
  const offKeys = new Set(activeOff.map((r) => r.key));
  const seen = new Set<string>();
  const out: CompanionPair[] = [];
  for (const gameplay of activeOff) {
    if (!gameplay.kind || !gameplay.lib || gameplay.settingsFor || NOT_RUNNING_KINDS.includes(gameplay.kind) || seen.has(gameplay.key)) continue;
    seen.add(gameplay.key);
    const settings = allRows.filter(
      (s) => s.kind === "kiln" && !s.found && s.on && s.settingsFor === gameplay.key && !offKeys.has(s.key),
    );
    if (settings.length) out.push({ gameplay, settings });
  }
  return out;
}

/** Plain explanation for switching gameplay off while declared settings stay enabled. */
export function switchOffCompanionMessage(pairs: readonly CompanionPair[], shared: ReadonlySet<string>): { title: string; detail: string } {
  const title = pairs.length === 1
    ? t("companions.switchedOffTitle", { name: rowLabel(pairs[0].gameplay, shared) })
    : t("mods.list.switchedOff", { count: pairs.length });
  const detail = pairs.map((p) => t("companions.switchedOffDetail", {
    count: p.settings.length,
    settings: names(p.settings.map((s) => rowLabel(s, shared))),
    gameplay: rowLabel(p.gameplay, shared),
  })).join(" ");
  return { title, detail };
}

/** The version the launcher picks by itself for a mod (the row's version when the profile lacks it, a switch, All on,
 *  the server's sync dialog): the Library's newest that is not kept for a roll back. A kept version is only ever
 *  picked by hand (Roll back to, Use). None when only kept versions are left. Of several copies of that version (one
 *  download's game and dedicated-server copies, `source.packagedFor`), the one packed for `side`, else one packed for
 *  neither side; the Library's order decides among the rest. */
export function defaultVersion(lib: LibraryEntry | null | undefined, side: "client" | "server" = "client"): LibraryVersion | undefined {
  const newest = lib?.versions.find((v) => !v.kept);
  if (!newest) return undefined;
  const fit = (v: LibraryVersion) => (v.source?.packagedFor === side ? 2 : v.source?.packagedFor ? 0 : 1);
  const copies = lib!.versions.filter((v) => !v.kept && v.version === newest.version);
  return copies.reduce((best, v) => (fit(v) > fit(best) ? v : best), newest);
}
const byName = (a: ModRow, b: ModRow) => a.name.localeCompare(b.name, undefined, { sensitivity: "base" }) || a.key.localeCompare(b.key);

/** "missing dependency ui-lib ^1.0" → "ui-lib ^1.0" (the note says "Needs ui-lib ^1.0"). */
function needs(reason: string): string | null {
  const m = /missing (?:dependency|requirement) ([^\s,;]+)(?: ([^\s,;]+))?/i.exec(reason);
  return m ? `${m[1]}${m[2] ? ` ${m[2]}` : ""}` : null;
}

/** A native entry of the preview that runs from the game folder: Kiln places its package there at activation and the
 *  game loads it itself (a powrprof.dll plugin loader, .asi plugins), not Kiln. It is on, and its reason says how
 *  (kiln_manage::profile::NativePlanEntry); an entry that is off has the reason it does not load. */
export function fromGameFolder(n: NativePlanEntry): boolean {
  return n.enabled && !!n.reason;
}

/** "placed in the game folder at activation: …" → "Placed in the game folder at activation: ….". */
function asSentence(s: string): string {
  const x = s.trim();
  return x ? `${x[0].toUpperCase()}${x.slice(1)}${/[.!?]$/.test(x) ? "" : "."}` : x;
}

/** The start before this one wrote mods.json and native.json: their failures, by id, when they belong to boot.json's run. */
function lastStartFailures(st: BootState | null): Map<string, { reason: string; version: string | null }> {
  const out = new Map<string, { reason: string; version: string | null }>();
  const boot = st?.boot;
  if (!boot) return out;
  const since = Date.parse(boot.written) - 2000;
  const same = (f: { pid: number; written: string } | null | undefined) => !!f && f.pid === boot.pid && Date.parse(f.written) >= since;
  if (!boot.safeIdle && boot.clr?.started !== false && same(st?.mods) &&
      (!boot.bootId || !st?.mods?.bootId || st.mods.bootId === boot.bootId))
    for (const m of st!.mods!.mods) if (m.state === "failed") out.set(`kiln/${m.id}`, { reason: m.reason ?? "failed", version: m.version ?? null });
  if (same(st?.native)) for (const m of st!.native!.mods) if (m.state === "failed") out.set(`native/${m.id}`, { reason: m.reason ?? "failed", version: m.version ?? null });
  return out;
}

const WITHDRAWN_REMEDY = "The consumer removed its listener. No action is needed.";
const PARTIAL_ACTIVE_PREFIX = "One listener is disabled. Another is still active. Fix the handler and reload.";
const PARTIAL_REGISTERED_PREFIX = "One listener is disabled. Another is still registered. Fix the handler and reload.";

/** Exact parity with Kiln.Host LibraryFact.Warn and kiln_manage::library_state::Member::is_issue. */
export function libraryMemberIssue(member: LibraryReport["members"][number]): boolean {
  const withdrawn = member.status === "Unbound" && member.remedy === WITHDRAWN_REMEDY;
  const partial = member.remedy.startsWith(PARTIAL_ACTIVE_PREFIX) || member.remedy.startsWith(PARTIAL_REGISTERED_PREFIX);
  return member.cycle || !!member.lastCallRefusal || partial || (!withdrawn && member.status !== "Ready" && member.status !== "Pending");
}

function libraryReports(st: BootState | null, profile: Profile | null) {
  const reports = new Map<string, LibraryReport>();
  const live = st?.stale === false;
  const boot = st?.boot, state = st?.mods;
  if (!boot || !state || state.format !== 1 || boot.safeIdle || boot.clr?.started === false ||
      state.pid !== boot.pid || state.side !== boot.side || state.bootId !== boot.bootId ||
      !(Date.parse(state.written) >= Date.parse(boot.written) - 2000)) return { reports, live: false };
  if (state.profile?.id && (state.profile.id !== profile?.id ||
      (state.profile.generation != null && state.profile.generation !== profile.generation))) return { reports, live: false };
  const seen = new Set<string>();
  for (const entry of state.mods) {
    // A duplicate rejected alongside a winner cannot be assigned to a row by name alone.
    const key = `${entry.source ?? "profile"}/${entry.id}`;
    if (seen.has(key)) { reports.delete(key); continue; }
    seen.add(key);
    const report = entry.library;
    if (report?.format === 1 && Array.isArray(report.members) && report.owner === entry.id && report.version === entry.version &&
        report.side === boot.side && (!state.api || state.api === report.api)) reports.set(key, report);
  }
  return { reports, live };
}

function addLibraryReport(row: ModRow, report?: LibraryReport, live = false) {
  if (!report || report.version !== row.version || row.changed) return;
  if (row.found ? row.found.state !== "loads" : !row.on || !row.entry || !integrationCopy(row)) return;
  row.lastLibrary = report;
  row.lastLibraryLive = live;
  const issues = report.members.filter(libraryMemberIssue);
  const problem = issues.find(m => !m.optional) ?? issues[0];
  if (problem) row.note ??= {
    text: t(live
      ? (problem.optional ? "shell.mods.optionalIntegrationLive" : "shell.mods.integrationIssueLive")
      : (problem.optional ? "shell.mods.optionalIntegration" : "shell.mods.integrationIssue")),
    tone: problem.optional ? "info" : "warn", title: problem.summary,
  };
}

/** One EMF mod's dependency problem (kiln_manage::emf_deps, from the mod.json before Play) as the row's note, and the
 *  count line's why: "Needs EMF's lua mod >=1.36, which isn't installed.", with how to get it. */
export function emfDepNote(p: EmfDepProblem): { note: ModNote; why: string } {
  const name = p.dep === "lua" && p.withEmf ? t("shell.mods.emfLua") : p.depName ?? p.dep;
  const range = p.range.trim();
  const dep = range && range !== "*" ? `${name} ${range}` : name;
  const found = p.found ?? "";
  // what gets the player what is missing: EMF's own mods come with EMF's release zip
  const getIt = p.state === "missing" || p.state === "tooOld";
  // a lua newer than EMF's release: only Kiln has it (kiln_manage::emf_deps KILN_LUA)
  const kilnLua = p.dep === "lua" && !p.withEmf ? t("shell.mods.emfLuaKiln") : undefined;
  let text: string, why: string, hint: string | undefined;
  switch (p.state) {
    case "missing": text = t("shell.mods.emfMissing", { dep }); why = t("shell.mods.emfWhyMissing", { dep }); hint = p.withEmf ? t("shell.mods.emfWithEmf") : kilnLua; break;
    case "off": text = t("shell.mods.emfOff", { dep }); why = t("shell.mods.emfWhyOff", { dep }); hint = kilnLua ?? t("shell.mods.emfSwitchOn"); break;
    case "notLoading": text = t("shell.mods.emfNotLoading", { dep }); why = t("shell.mods.emfWhyNotLoading", { dep }); hint = kilnLua ?? t("shell.mods.emfNotLoadingTip"); break;
    case "tooOld": text = t("shell.mods.emfTooOld", { dep, found }); why = t("shell.mods.emfWhyVersion", { dep, found }); hint = p.withEmf ? t("shell.mods.emfUpdateWithEmf") : kilnLua; break;
    default: text = t("shell.mods.emfTooNew", { dep, found }); why = t("shell.mods.emfWhyVersion", { dep, found }); hint = t("shell.mods.emfTooNewTip"); break;
  }
  // one of EMF's own mods: EMF's page, never a link a mod.json gives for it
  const url = p.withEmf ? EMF_PAGE : p.url;
  const link = getIt && url
    ? { label: p.withEmf ? t("shell.mods.emfGet") : t("shell.mods.emfModPage"), url, title: p.withEmf ? t("shell.mods.emfGetTip") : t("shell.mods.emfModPageTip", { dep: name }) }
    : undefined;
  const title = [text, hint, p.reason ? t("shell.mods.emfSays", { reason: p.reason }) : ""].filter(Boolean).join(" ");
  return { note: { text, tone: "warn", title, hint, link }, why: getIt && p.withEmf ? t("shell.mods.emfWhyWithEmf", { why }) : why };
}

/** EMF's "1", "1.2" or "1.2.3" as three numbers ("1.0" and "1.0.0" are one version); null: not EMF's form. */
const emfVersion = (v: string | null | undefined) => (v && /^\d+(\.\d+){0,2}$/.test(v) ? [...v.split("."), "0", "0"].slice(0, 3).map(Number).join(".") : null);

/** EMF's own page, where its release zip is (kiln_manage::emf_deps::EMF_PAGE): the only page "Get EMF" opens. */
export const EMF_PAGE = "https://github.com/matenm/emf-enshrouded";

/** Does the preview judge this kiln-emf rejection again, from the mod.json and the profile (kiln_manage::emf_deps)? A
 *  dependency that is not installed, one the profile switched off, a version out of range. Not what it cannot see: a
 *  dependency that did not load, one EMF's ini or its mod.json keeps off ("switched off (enabled=0)"), the EMF API
 *  version, a missing DLL. `reasonOf`: emf.json's reason for each mod, by its id. */
function previewJudges(reason: string, reasonOf: Map<string, string>): boolean {
  if (/^needs [^\s,]+, which is not installed$/.test(reason)) return true;
  const off = /^needs ([^\s,]+), which is switched off$/.exec(reason);
  if (off) return reasonOf.get(off[1]) === "switched off in the profile";
  return /^needs [^\s,]+ .*\), found [^\s:]+: too (old|new)\b/.test(reason);
}

const limitedPrefix = "Some features are not available on Kiln yet: ";
const limitedNote = (reason: string): ModNote => ({ text: t("shell.mods.emfLimitedLast"), tone: "warn",
  title: t("shell.mods.emfLimitedReason", { functions: reason.slice(limitedPrefix.length) }) });

/** kiln/state/emf.json's rejected and failed profile mods (by profile entry id), when the file belongs to the last start
 *  (written after that run's game started, as boot.json says); `judged`: the preview judges that reason again. */
function lastEmfStart(state: Json | null | undefined, st: BootState | null): Map<string, { status: string; reason: string; version: string | null; judged: boolean }> {
  const out = new Map<string, { status: string; reason: string; version: string | null; judged: boolean }>();
  const boot = st?.boot;
  if (!boot || !state || typeof state !== "object" || Array.isArray(state)) return out;
  const s = state as Record<string, Json>;
  const since = Date.parse(boot.started ?? boot.written) - 2000;
  if (typeof s.updatedUnixMs !== "number" || !(s.updatedUnixMs >= since) || !Array.isArray(s.mods)) return out;
  const reasonOf = new Map<string, string>();
  for (const m of s.mods) {
    const r = m && typeof m === "object" && !Array.isArray(m) ? (m as Record<string, Json>) : null;
    if (r && typeof r.id === "string" && typeof r.reason === "string") reasonOf.set(r.id, r.reason);
  }
  for (const m of s.mods) {
    if (!m || typeof m !== "object" || Array.isArray(m)) continue;
    const r = m as Record<string, Json>;
    const id = typeof r.profileId === "string" && r.profileId ? r.profileId : r.origin === "profile" && typeof r.id === "string" ? r.id : null;
    const reason = typeof r.reason === "string" ? r.reason : "";
    const limited = r.status === "loaded" && reason.startsWith(limitedPrefix);
    const key = id ?? (limited && r.origin === "legacy" && typeof r.source === "string" ? `found:emf/mods/${lower(r.source.replace(/\\$/, ""))}` : null);
    if (!key || (r.status !== "rejected" && r.status !== "failed" && r.status !== "loaded") || (r.status === "loaded" && !limited)) continue;
    out.set(key, { status: r.status, reason, version: typeof r.version === "string" ? r.version : null, judged: r.status === "rejected" && previewJudges(reason, reasonOf) });
  }
  return out;
}

/** Why a kind's mods do not run yet, when there is a word for it. */
const notYet = (kind: ModKind): string | undefined => (kind === "ember" ? t("shell.mods.emberNoAbi") : undefined);

/** The rows, Library and profile entries first (by name), then the game folder's (by name). */
/** A day as the age note says it ("2 Dec 2026", in the launcher's language; UTC). */
function ageDay(at: string | undefined): string | null {
  if (!at) return null;
  const d = new Date(at);
  return Number.isNaN(d.getTime()) ? null : d.toLocaleDateString(formatLocale() ?? "en-GB", { day: "numeric", month: "short", year: "numeric", timeZone: "UTC" });
}

/** mod_age's note (0.2.0-dev.32.17): a mod made before the current game update, in plain words on the row; its title has
 *  the whole sentence, what says so and the game update's date. "Likely" when only its files' dates say so. Never a block. */
export function ageNote(a: ModAge, game: ModAgeView["game"]): ModNote {
  const made = ageDay(a.made);
  const update = ageDay(game?.linked);
  const facts = a.signal === "builds" ? t("shell.mods.olderGameBuilds")
    : !made ? ""
    : a.signal === "sigs" ? t("shell.mods.olderGameSigs", { date: made })
    : a.signal === "files" ? t("shell.mods.olderGameFiles", { date: made })
    : t("shell.mods.olderGameBuilt", { date: made });
  const when = !update ? "" : game?.build ? t("shell.mods.olderGameUpdateBuild", { date: update, build: game.build }) : t("shell.mods.olderGameUpdate", { date: update });
  return {
    text: t(a.soft ? "shell.mods.olderGameLikely" : "shell.mods.olderGame"),
    tone: "warn",
    title: [t(a.soft ? "shell.mods.olderGameLikelyTip" : "shell.mods.olderGameTip"), facts, when].filter(Boolean).join(" "),
  };
}

export function buildRows(x: ModInputs): ModRow[] {
  const p = x.profile;
  const rejected = new Map((x.preview?.kiln.rejected ?? []).map((r) => [r.id, r]));
  const world = new Set(x.preview?.withWorld ?? []);
  const native = new Map((x.preview?.native ?? []).map((n) => [n.id, n]));
  const failed = lastStartFailures(x.launch);
  const { reports: libraries, live: librariesLive } = libraryReports(x.launch, p);
  const emfDeps = new Map((x.preview?.emf ?? []).map((p) => [p.id, p]));
  const emfLast = lastEmfStart(x.emfState, x.launch);
  const retained = x.retained.map((r) => ({ base: lower(r.path.split(/[\\/]/).filter(Boolean).pop() ?? ""), r }));
  const rows: ModRow[] = [];
  const seen = new Set<string>();
  // Ignore old date-only payloads too: artifact age does not establish game compatibility.
  const ages = (x.age?.mods ?? []).filter((a) => a.signal === "builds" || a.signal === "sigs");

  const add = (kind: ModKind, id: string, lib: LibraryEntry | null, entry: ProfileMod | null) => {
    const key = `${kind}/${id}`;
    if (seen.has(key)) return;
    seen.add(key);
    const on = !!entry?.enabled;
    const row: ModRow = {
      key, kind, id, name: lib?.name ?? id, version: entry?.version ?? defaultVersion(lib)?.version ?? null, on, entry, lib, found: null,
      note: null, wontRun: null, withWorld: false, staysOff: false, changed: null,
    };
    if (on) {
      const fail = failed.get(key);
      if (!lib) {
        row.wontRun = t("shell.mods.notInLibraryWhy");
        row.note = { text: t("shell.mods.notInLibrary"), tone: "err", title: t("shell.mods.notInLibraryTip") };
      } else if (NOT_RUNNING_KINDS.includes(kind)) {
        row.wontRun = notYet(kind) ?? t("shell.mods.loaderCannot");
        row.note = { text: t("shell.mods.notYet"), tone: "idle", title: t("shell.mods.notYetTip", { why: row.wontRun }) };
      } else if (kind === "xhl" && x.xhlHost === false) {
        row.wontRun = t("shell.mods.xhlWhy");
        row.note = { text: t("shell.mods.needsXhl"), tone: "warn", title: t("shell.mods.xhlTip") };
      } else if (kind === "greeneye" && x.greeneye) {
        row.greeneye = x.greeneye;
        row.wontRun = greeneyeText(x.greeneye);
        row.note = { text: row.wontRun, tone: "warn", title: x.greeneye === "missing" ? t("companions.quarantine") : row.wontRun, link: openRuntime() };
      } else if (kind === "greeneye" && x.greeneyeOff) {
        row.wontRun = t("shell.mods.greeneyeOffWhy");
        row.note = { text: t("shell.mods.greeneyeOff"), tone: "idle", title: t("shell.mods.greeneyeOffTip"), link: openRuntime() };
      } else if (kind === "kiln" && x.preview) {
        const r = rejected.get(id);
        if (world.has(id)) {
          row.withWorld = true;
          row.note = { text: t("shell.mods.withWorld"), tone: "info", title: r?.reason };
        } else if (r && r.state === "skipped") {
          row.staysOff = true;
          row.previewReason = r.reason;
          row.note = { text: t("shell.mods.offHere"), tone: "warn", title: r.reason };
        } else if (r && r.state !== "disabled") {
          const dep = needs(r.reason);
          row.previewReason = r.reason;
          row.wontRun = dep ? t("shell.mods.itNeeds", { dep }) : r.reason;
          row.note = { text: dep ? t("shell.mods.needs", { dep }) : t("shell.mods.willNotRun"), tone: "warn", title: r.reason };
        }
      } else if (kind === "emf" && emfDeps.has(id)) {
        // before Play, from the mod.json: what is missing and how to get it
        const n = emfDepNote(emfDeps.get(id)!);
        row.wontRun = n.why;
        row.note = n.note;
      } else if (kind === "emf" && emfLast.has(id)) {
        // what kiln-emf said at the last start, for the same version; a reason the preview judges again and now finds
        // nothing in (the player added the dependency, switched it on or updated it since) is not said again
        const last = emfLast.get(id)!;
        const same = emfVersion(last.version) === emfVersion(row.version);
        if (same && !(x.preview && last.judged)) {
          row.note = last.status === "loaded"
            ? limitedNote(last.reason)
            : last.status === "failed"
            ? { text: t("shell.mods.failedLast"), tone: "err", title: asSentence(last.reason) }
            : { text: t("shell.mods.emfRejectedLast"), tone: "warn", title: asSentence(last.reason) };
        }
      } else if (kind === "native") {
        const n = native.get(id);
        if (n?.reason && fromGameFolder(n)) row.note = { text: t("shell.mods.fromGameFolder"), tone: "info", title: asSentence(n.reason) };
        else if (n?.reason) { row.wontRun = n.reason; row.note = { text: t("shell.mods.willNotRun"), tone: "warn", title: n.reason }; }
      }
      if (fail) {
        row.note = { text: t("shell.mods.failedLast"), tone: "err", title: fail.reason };
        row.failedLast = fail.version === row.version;
      }
    } else {
      const names = [lower(id), ...(lib?.versions.map((v) => lower(v.manifestId ?? "")) ?? [])].filter(Boolean);
      const kept = retained.find((k) => names.includes(k.base));
      if (kept) row.note = { text: t("shell.mods.leftInFolder"), tone: "warn", title: kept.r.reason };
    }
    // its files were changed in its Library folder (a mod.json edited by hand): what Play would refuse, so it comes first
    const used = entry ? lib?.versions.find((v) => v.hash === entry.hash && v.version === entry.version) : defaultVersion(lib);
    // an EML mod whose package carried a modified EML loader (Holster Toggle's dbghelp.dll): only its EML part runs
    if (on && !row.note && used?.loaderPart) {
      row.note = { text: t("shell.mods.partly"), tone: "warn", title: asSentence(used.loaderPart) };
    }
    const target = used?.settingsFor;
    if (kind === "kiln" && target) row.settingsFor = `${target.engine}/${target.id}`;
    const partner = used?.companion;
    if (!entry && partner && !p?.mods[partner.kind]?.some((m) => m.id === partner.id)) row.firstAdd = partner;
    // an add-on (kiln_manage::addons): no mod of its own, its files go into its mod's folder with that mod, so it does
    // nothing while that mod is off (said under another note too: the row would otherwise count as running)
    const addon = used?.addonFor;
    if (addon) {
      const withMod = !!p?.mods[kind]?.some((m) => m.id === addon.id && m.enabled);
      if (on && !withMod) {
        row.wontRun ??= t("shell.mods.addonNeedsWhy", { name: addon.name });
        row.note ??= { text: t("shell.mods.needs", { dep: addon.name }), tone: "warn", title: t("shell.mods.addonNeedsTip", { name: addon.name }) };
      } else {
        row.note ??= { text: t("shell.mods.addonFor", { name: addon.name }), tone: "info", title: t("shell.mods.addonForTip", { name: addon.name, folder: addon.folder }) };
      }
    }
    if (on && kind === "kiln" && x.found.some(f => f.reason === "package-folder-conflict" && f.profileMod === id)) {
      row.wontRun = t("shell.mods.folderWins");
      row.note = { text: row.wontRun, title: row.wontRun, tone: "warn" };
    }
    if (used?.changed) {
      row.changed = { kind, id, version: used.version, hash: used.hash };
      row.note = { text: t("shell.mods.changed"), tone: "warn", title: t("shell.mods.changedTip") };
    }
    if (kind === "kiln") addLibraryReport(row, libraries.get(`profile/${id}`), librariesLive);
    // made before the current game update (mod_age): the version this row uses; on or off, it says so before Play
    const age = used && ages.find((a) => !a.path && a.kind === kind && a.id === id && a.hash === used.hash);
    if (age) {
      row.age = ageNote(age, x.age?.game ?? null);
      row.note ??= row.age;
    }
    const built = kind === "kiln" ? (used?.manifest as { kilnBuild?: { version?: unknown } } | null | undefined)?.kilnBuild?.version : undefined;
    const beta = typeof built === "string" && x.kiln ? betaBuild(built, x.kiln) : null;
    if (beta) row.beta = betaBuildNote(beta);
    rows.push(row);
  };

  for (const kind of MOD_KINDS) {
    const entries = p?.mods[kind] ?? [];
    for (const l of x.library.filter((e) => e.kind === kind)) add(kind, l.id, l, entries.find((m) => m.id === l.id) ?? null);
    for (const m of entries) add(kind, m.id, null, m);
  }
  rows.sort(byName);
  const byKey = new Map(rows.map((r) => [r.key, r]));
  for (const r of rows) {
    if (!r.settingsFor) continue;
    const game = byKey.get(r.settingsFor);
    const id = r.settingsFor.replace("/", ":");
    const selected = game?.entry;
    const installed = game?.lib?.versions.find((v) => v.hash === selected?.hash && v.version === selected.version);
    const usableGameVersion = (v: LibraryVersion | undefined) =>
      !!v && !v.changed && v.side !== "server" && v.source?.packagedFor !== "server" && !v.addonFor;
    const targetIsSettings = !!game && (!!game.settingsFor || hasRawSettingsFor(game));
    const ready = usableGameVersion(installed)
      && game?.on && !targetIsSettings && !game.wontRun && !game.changed && !game.staysOff;
    if (r.on && !ready) {
      const inactive = t("companions.inactive", { id });
      if (!r.wontRun) {
        r.wontRun = inactive;
        if (!r.changed && r.note?.tone !== "err") {
          r.note = { text: inactive, tone: "warn", title: game?.wontRun ?? inactive };
          const canRestore = !!game && !game.on && !game.found && !targetIsSettings && !!game.kind && !NOT_RUNNING_KINDS.includes(game.kind)
            && (selected ? usableGameVersion(installed) : usableGameVersion(defaultVersion(game.lib)));
          if (canRestore && game.kind) r.restoreTarget = { key: game.key, kind: game.kind, id: game.id, name: game.name };
        }
      }
    } else if (r.entry && !selected) {
      const missingText = t("companions.missingTarget", { id });
      if (!r.changed && r.note?.tone !== "err") {
        r.note = { text: missingText, tone: "warn", title: missingText };
        const canRestore = !!game && !game.on && !game.found && !targetIsSettings && !!game.kind && !NOT_RUNNING_KINDS.includes(game.kind)
          && usableGameVersion(defaultVersion(game.lib));
        if (canRestore && game.kind) r.restoreTarget = { key: game.key, kind: game.kind, id: game.id, name: game.name };
      }
    } else r.note ??= { text: t("companions.controls", { id }), tone: "info" };
    if (targetIsSettings) delete r.firstAdd;
  }
  attachPairs(rows, p);

  // A previous boot reports the source class, but no game-folder path. Never
  // assign that observation to two local copies with the same owner.
  const folders = new Map<string, number>();
  for (const f of x.found)
    if (f.kind === "kiln" && f.id && f.state === "loads") folders.set(f.id, (folders.get(f.id) ?? 0) + 1);
  const folder: ModRow[] = x.found.map((f) => {
    // a game-folder row's note is its state; the age note goes beside it
    const age = ages.find((a) => a.path === f.path);
    const last = f.kind === "emf" && f.state === "loads" ? emfLast.get(`found:${lower(f.path)}`) : null;
    const note = last && (f.version == null || emfVersion(f.version) === emfVersion(last.version)) ? limitedNote(last.reason) : foundNote(f);
    const row: ModRow = {
      key: `found:${f.path}`, kind: f.kind, id: f.id ?? f.name, name: f.name, version: f.version, on: false, entry: null, lib: null, found: f, folderIcon: x.foundIcons?.[f.path],
      note, wontRun: null, withWorld: false, staysOff: false, changed: null, age: age ? ageNote(age, x.age?.game ?? null) : null,
    };
    if (f.kind === "kiln" && f.id && folders.get(f.id) === 1) addLibraryReport(row, libraries.get(`dropin/${f.id}`), librariesLive);
    return row;
  });
  // The scanner resolves aliases and engine precedence. Never infer identity from a display name.
  for (const copy of folder) {
    const f = copy.found;
    if (f?.state !== "inProfile" || !f.kind || !f.profileMod) continue;
    const matches = rows.filter((r) => r.entry && r.kind === f.kind && r.id === f.profileMod);
    if (matches.length !== 1) continue;
    const owner = matches[0];
    (owner.duplicates ??= []).push(f);
    copy.duplicateOf = owner.key;
  }
  for (const row of rows) {
    if (!row.duplicates) continue;
    row.liveCopy = loadedCopy(row, x.launch, x.profile);
    row.duplicateNext = nextCopyRule(row.kind, x.loaders ?? [], x.profile);
  }
  attachFoundPairs(rows, folder);
  folder.sort(byName);
  return [...groupMods(rows).flat(), ...folder];
}

const normOptOut = (s: string) => s.trim().toLowerCase();

/** True when `optOuts` explicitly records `key` as opted out (trimmed, case-insensitive parity with Rust). */
export function hasCompanionOptOut(optOuts: readonly string[] | null | undefined, key: string): boolean {
  if (!optOuts?.length) return false;
  const want = normOptOut(key);
  return optOuts.some((entry) => normOptOut(entry) === want);
}

/** True when the player explicitly opted out of `companion` (or has `gameplay` in the profile without `companion`). */
export function isCompanionOptedOut(
  profile: Pick<Profile, "companionOptOuts"> | null | undefined,
  gameplay: Pick<ModRow, "on" | "entry">,
  companion: Pick<ModRow, "key" | "on" | "entry">,
): boolean {
  if (companion.on) return false;
  if (hasCompanionOptOut(profile?.companionOptOuts, companion.key)) return true;
  if (gameplay.on && !companion.on) return true;
  if (gameplay.entry && !companion.entry) return true;
  return false;
}

function hasRawSettingsFor(row: ModRow): boolean {
  if (row.kind !== "kiln") return false;
  const v = activeVersionForRow(row);
  const m = v?.manifest && typeof v.manifest === "object" && !Array.isArray(v.manifest) ? (v.manifest as Record<string, unknown>) : null;
  return !!m && "settingsFor" in m && m.settingsFor !== undefined;
}

/** Links unambiguous 1:1 declared settings companions onto their gameplay rows. Orphaned companions (in the profile
 *  without their target gameplay mod, or switched on while gameplay is off) remain unlinked so they stay visible. */
function attachPairs(rows: ModRow[], profile: Profile | null): void {
  const targeted = new Set(rows.map((r) => r.settingsFor).filter(Boolean));
  const byKey = new Map(rows.map((r) => [r.key, r]));
  const games = new Set(
    rows.filter((r) => !r.settingsFor && !hasRawSettingsFor(r) && !r.found && !!r.lib && !!r.kind && !NOT_RUNNING_KINDS.includes(r.kind)).map((r) => r.key),
  );
  const controls = new Map<string, ModRow | null>();
  for (const row of rows) {
    if (row.kind === "kiln" && row.settingsFor && !row.found && !targeted.has(row.key) && games.has(row.settingsFor)) {
      controls.set(row.settingsFor, controls.has(row.settingsFor) ? null : row);
    }
  }
  for (const [gameKey, companion] of controls) {
    if (!companion) continue;
    const gameplay = byKey.get(gameKey);
    if (!gameplay) continue;
    if (companion.entry && !gameplay.entry) continue;
    if (companion.on && !gameplay.on) continue;
    gameplay.pairedCompanion = companion;
    gameplay.companionOptedOut = isCompanionOptedOut(profile, gameplay, companion);
    companion.pairedInto = gameplay.key;
  }
}

/** (0.2.0-dev.33.12, kiln#317 follow-up) A Kiln settings companion found in the game folder (`FoundMod.settingsFor`)
 *  shows inside its gameplay mod's row, as a Library pair does, only when that is unambiguous: exactly one gameplay mod
 *  for `<engine>/<id>` (found in the game folder, or an entry of the loaded profile) and exactly one settings companion
 *  for it (found, or a Library entry: a Library companion keeps its own pairing, and the found one stays its own row).
 *  A game-folder copy of a mod the profile lists ("inProfile") is never a candidate: the profile's copy wins, as before.
 *  Game-folder rows stay as they are: no switch, the Game folder mark, nothing imported. Never by name. */
function attachFoundPairs(rows: readonly ModRow[], folder: readonly ModRow[]): void {
  const keyOf = (kind: ModKind, id: string) => `${kind}/${lower(id)}`;
  const gameplay = new Map<string, ModRow[]>();
  const companions = new Map<string, ModRow[]>();
  const push = (m: Map<string, ModRow[]>, k: string, r: ModRow) => m.set(k, [...(m.get(k) ?? []), r]);
  for (const r of folder) {
    const f = r.found;
    if (!f || f.state === "inProfile" || !f.kind || !f.id) continue;
    if (f.settingsFor) {
      if (f.kind === "kiln") push(companions, keyOf(f.settingsFor.engine, f.settingsFor.id), r);
    } else if (!NOT_RUNNING_KINDS.includes(f.kind)) push(gameplay, keyOf(f.kind, f.id), r);
  }
  for (const r of rows) {
    if (r.settingsFor) push(companions, lower(r.settingsFor), r);
    else if (r.entry && r.kind && !hasRawSettingsFor(r) && !NOT_RUNNING_KINDS.includes(r.kind)) push(gameplay, keyOf(r.kind, r.id), r);
  }
  for (const [key, comps] of companions) {
    const games = gameplay.get(key);
    if (comps.length !== 1 || games?.length !== 1) continue;
    const companion = comps[0], game = games[0];
    const target = companion.found?.settingsFor;
    if (!target || game.pairedCompanion || companion.pairedInto) continue;
    game.pairedCompanion = companion;
    // nothing to opt out of: the launcher does not switch a mod in the game folder
    game.companionOptedOut = false;
    companion.pairedInto = game.key;
    companion.settingsFor = `${target.engine}/${target.id}`;
  }
}

// A scan predicts the next start. Only say "loaded" for a unique result from the current game.
function loadedCopy(row: ModRow, launch: BootState | null, profile: Profile | null) {
  const boot = launch?.boot;
  if (!boot || launch.stale !== false || boot.safeIdle) return;
  const state = row.kind === "kiln" ? launch.mods : row.kind === "native" ? launch.native : null;
  if (!state || state.pid !== boot.pid || !(Date.parse(state.written) >= Date.parse(boot.written) - 2000)) return;
  if (row.kind === "kiln" && (boot.clr?.started === false || launch.mods?.bootId !== boot.bootId ||
    (launch.mods?.profile?.id && launch.mods.profile.id !== profile?.id))) return;
  const loaded = state.mods.filter((m) => m.id === row.id && m.state === "loaded");
  if (loaded.length !== 1) return;
  const copy = loaded[0];
  if (copy.source === "profile" && copy.version === row.entry?.version) return copy.source;
  if (copy.source === "dropin" && row.duplicates?.length === 1 && copy.version === row.duplicates[0].version) return copy.source;
}

/** Who picks the copy that loads at the next start when a profile entry and a game-folder copy are the same mod:
 *  - `profile`: Kiln's runner of that kind takes the profile's entries first, switched off ones included, and skips a
 *    game-folder copy with the same id (Kiln.Host LoadAll, kiln-core native_mods resolve(), kiln-greeneye, kiln-emf
 *    add_mod, kiln-flame, kiln-shroudtopia, kiln-dllmod, kiln-ember, kiln-eml; docs/kiln/engines/README.md rule 4);
 *  - `loader`: that engine's own loader is in the game folder: it reads only its folder, so the game-folder copy runs and
 *    the Library copy does not, whatever the profile says (README "The profile's mods while the own loader runs");
 *  - `engine`: the engine runs its folder itself and Kiln only places the profile's copy beside a player's folder
 *    (ShroudForge, SET, Enshwick, EML while ShroudForge runs it, shroudlink): which copy runs is that engine's choice. */
export type DuplicateNext = { by: "profile" } | { by: "engine" } | { by: "loader"; name: string; file: string };
const PROFILE_FIRST: readonly ModKind[] = ["kiln", "native", "greeneye", "emf", "flame", "shroudtopia", "dllmod", "ember", "eml"];

export function nextCopyRule(kind: ModKind | null, loaders: readonly OwnLoader[], profile: Profile | null): DuplicateNext {
  const own = kind ? loaders.find((l) => l.kinds.includes(kind)) : undefined;
  if (own) return { by: "loader", name: own.name, file: own.file };
  if (!kind || !PROFILE_FIRST.includes(kind)) return { by: "engine" };
  // a profile with a ShroudForge mod on makes Kiln host ShroudForge, which runs the EML packages of its own folder
  if (kind === "eml" && profile?.mods.shroudforge?.some((m) => m.enabled)) return { by: "engine" };
  return { by: "profile" };
}

/** The details' "Duplicate installation" block (kiln#352), null without game-folder copies. Only offer version-based
 *  removal when it identifies exactly the selected Library payload. `status` says which copy runs now (only from the
 *  current run's own record) or which loads at the next start (only where that is the engine's rule, [`nextCopyRule`]). */
export function duplicateDetails(row: ModRow) {
  const entry = row.entry;
  if (!entry || !row.duplicates?.length) return null;
  const versions = row.lib?.versions.filter((v) => v.version === entry.version) ?? [];
  const active = versions.find((v) => v.hash === entry.hash);
  const next = row.duplicateNext ?? { by: "profile" };
  return {
    active, copies: row.duplicates, version: entry.version,
    removable: !!active && versions.length === 1,
    status: row.liveCopy === "profile" ? t("shell.mods.liveProfile")
      : row.liveCopy === "dropin" ? t("shell.mods.liveFolder")
      : next.by === "loader" ? t("shell.mods.ownLoaderRuns", { loader: next.name, file: next.file })
      : next.by === "engine" ? t("shell.mods.engineDecides")
      : row.on && active && !row.wontRun ? t("shell.mods.profileWins") : t("shell.mods.profileInactive"),
  };
}

/** The remove dialog's words for "Remove Library copy" (kiln#352): only the Library version goes and the profile stops
 *  listing it; the game-folder copy stays, and (one copy, a rule Kiln knows) whether it then loads: by its kind's drop-in
 *  switch in the profile as it is after the removal, or always under the engine's own loader. `profile`: the loaded profile. */
export function duplicateRemovalNote(row: ModRow, profile: Profile | null): string[] {
  const copies = row.duplicates ?? [];
  if (!copies.length) return [];
  const lines = [t("shell.mods.removeCopyKeeps", { paths: names(copies.map((c) => c.path)), count: copies.length })];
  if (copies.length !== 1 || !row.kind) return lines;
  const kind = row.kind;
  const next = row.duplicateNext ?? { by: "profile" };
  // the engine's own loader reads its folder whatever the profile says; an engine that picks its copy itself: no promise
  if (next.by === "loader") return [...lines, t("shell.mods.removeCopyLoads")];
  if (next.by !== "profile" || !DROPIN_SWITCH_KINDS.includes(kind) || !profile) return lines;
  // the profile as it is after the removal (a profile from before dev.22 reads some engines' folders while it lists none)
  const after = { ...profile, mods: { ...profile.mods, [kind]: (profile.mods[kind] ?? []).filter((m) => m.id !== row.id) } };
  return [...lines, dropinKinds(after).includes(kind) ? t("shell.mods.removeCopyLoads") : t("shell.mods.removeCopyDropinsOff", { kind: KIND_SHORT[kind] })];
}

/** Player-facing mod list: paired settings companions are folded into their gameplay rows; standalone/orphan companions
 *  and independent mods stay as their own entries. */
export function displayRows(rows: readonly ModRow[]): ModRow[] {
  const keys = new Set(rows.map((r) => r.key));
  return rows.filter((r) => !r.pairedInto && !(r.duplicateOf && keys.has(r.duplicateOf)));
}

/** Surfaces independent problems on a paired settings companion (changed files, last-start failure, missing Kiln
 *  dependency, integration warning, etc.) while avoiding duplicate wording when gameplay itself already explains why. */
export function companionIssueNote(gameplay: ModRow, companion: ModRow): ModNote | null {
  // a companion in the game folder (kiln#317 follow-up) has no switch: what it does there is its note, said unless its
  // gameplay row (in the game folder too) already says the same
  if (companion.found) {
    const n = companion.note;
    if (!n || (gameplay.found && gameplay.note?.text === n.text)) return null;
    return { text: t("companions.pairedNote", { note: n.text }), tone: n.tone, title: n.title, link: n.link };
  }
  if (companion.changed) {
    return {
      text: t("companions.pairedNote", { note: t("shell.mods.changed") }),
      tone: "warn",
      title: companion.note?.title ?? t("shell.mods.changedTip"),
    };
  }
  if (!companion.on) return null;
  if (companion.note?.tone === "err") {
    return {
      text: t("companions.pairedNote", { note: companion.note.text }),
      tone: "err",
      title: companion.note.title,
      link: companion.note.link,
    };
  }
  const inactive = companion.settingsFor ? t("companions.inactive", { id: companion.settingsFor.replace("/", ":") }) : null;
  const skipInactive = !gameplay.on || !!gameplay.wontRun || !!gameplay.changed || gameplay.staysOff ? inactive : null;
  if (companion.wontRun && companion.wontRun !== skipInactive) {
    return {
      text: t("companions.pairedNote", { note: companion.note?.text ?? companion.wontRun }),
      tone: companion.note?.tone ?? "warn",
      title: companion.note?.title ?? companion.wontRun,
      link: companion.note?.link,
    };
  }
  if (companion.note && companion.note.tone === "warn" && companion.note.text !== skipInactive) {
    if (companion.note === companion.age && companion.age.text === gameplay.age?.text) return null;
    return {
      text: t("companions.pairedNote", { note: companion.note.text }),
      tone: "warn",
      title: companion.note.title,
      link: companion.note.link,
    };
  }
  if (companion.age && companion.age !== companion.note && companion.age.text !== gameplay.age?.text) {
    return {
      text: t("companions.pairedNote", { note: companion.age.text }),
      tone: companion.age.tone,
      title: companion.age.title,
    };
  }
  return null;
}

export function groupMods(rows: ModRow[]): ModRow[][] {
  const targeted = new Set(rows.map((r) => r.settingsFor).filter(Boolean));
  const games = new Set(rows.filter((r) => !r.settingsFor && !hasRawSettingsFor(r) && !r.found && r.lib && !!r.kind && !NOT_RUNNING_KINDS.includes(r.kind)).map((r) => r.key));
  const controls = new Map<string, ModRow | null>();
  for (const row of rows) if (row.settingsFor && !targeted.has(row.key) && games.has(row.settingsFor)) {
    controls.set(row.settingsFor, controls.has(row.settingsFor) ? null : row);
  }
  return rows.filter((r) => !r.settingsFor || controls.get(r.settingsFor) !== r).map((r) => {
    const child = controls.get(r.key);
    return child ? [r, child] : [r];
  });
}

function foundWord(state: FoundMod["state"]): { text: string; tone: NoteTone } {
  switch (state) {
    case "loads": return { text: t("shell.mods.foundLoads"), tone: "idle" };
    case "off": return { text: t("shell.mods.foundOff"), tone: "warn" };
    case "inProfile": return { text: t("shell.mods.foundInProfile"), tone: "idle" };
    case "cannotRun": return { text: t("shell.mods.foundCannotRun"), tone: "idle" };
  }
}
export function foundNote(f: FoundMod): ModNote {
  if (f.reason === "package-folder-conflict") return { text: t("shell.mods.folderWins"), tone: "warn", title: t("shell.mods.folderWins") };
  // a hand copy of a runtime part's mod (kiln/mods/kiln-admin without the admin part): updates and Repair leave it,
  // so it may be from an older Kiln; adding the part (Runtime, or Play for a mod that needs it) replaces it
  if (f.partCopy) return { text: t("shell.mods.partCopy", { part: f.partCopy }), tone: "warn", title: t("shell.mods.partCopyTip", { part: f.partCopy }), link: openRuntime() };
  return { ...foundWord(f.state), title: f.reason };
}

/** What the count counts: a game-folder mod counts on when it loads, off when it does not; a copy of a listed mod and
 *  what cannot run (not a mod) do not count. */
export function isOn(r: ModRow): boolean {
  return r.found ? r.found.state === "loads" : r.on;
}
export function isOff(r: ModRow): boolean {
  return r.found ? r.found.state === "off" : !r.on;
}

/** "Big Stacks", "Big Stacks and Night Sky", "Big Stacks, Night Sky and 2 more". */
export function names(list: string[]): string {
  if (list.length <= 1) return list.join("");
  if (list.length === 2) return t("shell.mods.namesTwo", { a: list[0], b: list[1] });
  return t("shell.mods.namesMore", { a: list[0], b: list[1], more: list.length - 2 });
}

/** The count over every kind, then only the exceptions a player must know: "12 mods on, 3 off. Big Stacks starts with
 *  your world. More Hotbars will not run: it needs ui-lib ^1.0." Paired settings companions count with their gameplay mod. */
export function countLine(rows: ModRow[]): { on: number; off: number; text: string } {
  const visible = displayRows(rows);
  const shared = crossEngineNames(visible);
  const label = (r: ModRow) => rowLabel(r, shared);
  const on = visible.filter(isOn).length;
  const off = visible.filter(isOff).length;
  const head = off ? t("shell.mods.countOnOff", { count: on, off }) : t("shell.mods.countOn", { count: on });
  const parts = [head];
  const world = visible.filter((r) => r.withWorld).map(label);
  if (world.length) parts.push(t("shell.mods.countWorld", { names: names(world), count: world.length }));
  const stays = visible.filter((r) => r.staysOff).map(label);
  if (stays.length) parts.push(t("shell.mods.countStays", { names: names(stays), count: stays.length }));
  const yet = visible.filter((r) => r.on && r.kind && NOT_RUNNING_KINDS.includes(r.kind));
  if (yet.length) parts.push(t("shell.mods.countYet", { names: names(yet.map(label)), count: yet.length, why: yet[0].wontRun }));
  const wont: { row: ModRow; why: string }[] = [];
  for (const r of visible) {
    if (r.wontRun && !(r.kind && NOT_RUNNING_KINDS.includes(r.kind))) {
      wont.push({ row: r, why: r.wontRun });
    } else if (r.on && r.pairedCompanion?.on && r.pairedCompanion.wontRun) {
      const inactive = r.pairedCompanion.settingsFor ? t("companions.inactive", { id: r.pairedCompanion.settingsFor.replace("/", ":") }) : null;
      const skipInactive = !!r.changed || r.staysOff ? inactive : null;
      if (r.pairedCompanion.wontRun !== skipInactive) {
        wont.push({ row: r.pairedCompanion, why: r.pairedCompanion.wontRun });
      }
    }
  }
  if (wont.length === 1) parts.push(t("shell.mods.countWontOne", { name: label(wont[0].row), why: wont[0].why }));
  else if (wont.length > 1) parts.push(t("shell.mods.countWontMany", { names: names(wont.map((w) => label(w.row))) }));
  return { on, off, text: parts.join(" ") };
}

/** The kinds present, in ModKind::ALL order (the kind filter is offered when there is more than one). */
export function kindsOf(rows: ModRow[]): ModKind[] {
  return MOD_KINDS.filter((k) => rows.some((r) => r.kind === k));
}

/** One entry "All on" or "All off" changes: as it was (null: the profile lacked it) and as it becomes. */
export interface BulkChange { kind: ModKind; before: ProfileMod | null; after: ProfileMod; companion?: boolean }
/** Companion opt-out list update applied alongside a bulk/toggle edit and reversed on Undo. */
export interface OptOutChange { key: string; before: boolean; after: boolean }
export interface BulkPlan {
  /** The rows whose switch changes, as profile changes. */
  change: BulkChange[];
  /** Rows a switch could not change either, by name, with why. */
  left: { name: string; why: string }[];
  /** Companion opt-out updates (e.g. preserving an explicit opt-out when switching a paired mod off). */
  optOuts?: OptOutChange[];
}

/** Updates `profile.companionOptOuts` for a single companion key without duplicates (normalized to lowercase). */
export function setCompanionOptOut(p: Profile, key: string, optedOut: boolean): void {
  const want = normOptOut(key);
  if (!want) return;
  const cur = p.companionOptOuts ?? [];
  const next: string[] = [];
  const seen = new Set<string>();
  for (const entry of cur) {
    const norm = normOptOut(entry);
    if (!norm || (!optedOut && norm === want) || seen.has(norm)) continue;
    seen.add(norm);
    next.push(norm);
  }
  if (optedOut && !seen.has(want)) next.push(want);
  if (next.length) p.companionOptOuts = next;
  else delete p.companionOptOuts;
}

/** Matches Rust `companions::usable`: an automatic first-add companion must be a clean, non-server, non-addon copy. */
function usableAutoCompanion(v: LibraryVersion | undefined): v is LibraryVersion {
  return !!v && !v.changed && !v.addonFor && v.side !== "server" && v.source?.packagedFor !== "server";
}

/** Matches Rust `companions::pick` + `companions::link`: newest non-kept usable version declaring `settingsFor` for
 *  `targetKey`, preferring a client-packaged copy and refusing ambiguous ties with different hashes. */
function pickAutoCompanion(lib: LibraryEntry | null | undefined, targetKey: string): LibraryVersion | undefined {
  const eligible = (lib?.versions ?? []).filter((v) => !v.kept && usableAutoCompanion(v));
  const newest = eligible[0];
  if (!newest) return undefined;
  const copies = eligible.filter((v) => v.version === newest.version);
  const isClient = (v: LibraryVersion) => v.source?.packagedFor === "client";
  const best = copies.find(isClient) ?? newest;
  if (copies.some((v) => isClient(v) === isClient(best) && v.hash !== best.hash)) return undefined;
  return best.settingsFor && `${best.settingsFor.engine}/${best.settingsFor.id}` === targetKey ? best : undefined;
}

/** "All on" / "All off" over the rows the list shows: exactly what each row's own switch would do (useMods.toggle),
 *  for the rows not in that state already. A game-folder mod has no switch; a mod the profile lacks needs a Library
 *  version to go in. Paired entries toggle their settings companion together (respecting explicit opt-outs). */
export function bulkPlan(rows: ModRow[], on: boolean, profile?: Pick<Profile, "companionOptOuts"> | null): BulkPlan {
  const plan: BulkPlan = { change: [], left: [] };
  const optOuts: OptOutChange[] = [];
  const optOutKeys = new Set<string>();
  const pushOptOut = (key: string, before: boolean, after: boolean) => {
    const norm = normOptOut(key);
    if (before === after || optOutKeys.has(norm)) return;
    optOutKeys.add(norm);
    optOuts.push({ key: norm, before, after });
  };
  for (const r of rows) {
    if (r.found || !r.kind) { plan.left.push({ name: r.name, why: t("shell.mods.bulkNoSwitch") }); continue; }
    if (r.on === on) continue;
    if (r.entry) {
      plan.change.push({ kind: r.kind, before: r.entry, after: { ...r.entry, enabled: on } });
      if (on && hasCompanionOptOut(profile?.companionOptOuts, r.key)) pushOptOut(r.key, true, false);
      continue;
    }
    const v = defaultVersion(r.lib);
    if (!v) { plan.left.push({ name: r.name, why: r.lib?.versions.length ? t("shell.mods.bulkOnlyKept") : t("shell.mods.bulkNoVersion") }); continue; }
    plan.change.push({ kind: r.kind, before: null, after: { id: r.id, version: v.version, hash: v.hash, enabled: true } });
    if (on && hasCompanionOptOut(profile?.companionOptOuts, r.key)) pushOptOut(r.key, true, false);
  }
  const keys = new Set(plan.change.map(changeKey));
  for (const r of rows) {
    const comp = r.pairedCompanion;
    // a companion in the game folder is not the profile's to switch (or to opt out of)
    if (!comp || !comp.kind || comp.found || !keys.has(r.key) || keys.has(comp.key)) continue;
    if (on) {
      if (comp.on || isCompanionOptedOut(profile, r, comp)) continue;
      if (comp.entry) {
        plan.change.push({ kind: comp.kind, before: comp.entry, after: { ...comp.entry, enabled: true }, companion: true });
        keys.add(comp.key);
      } else {
        const cv = pickAutoCompanion(comp.lib, r.key);
        if (cv) {
          plan.change.push({ kind: comp.kind, before: null, after: { id: comp.id, version: cv.version, hash: cv.hash, enabled: true }, companion: true });
          keys.add(comp.key);
        }
      }
    } else {
      if (comp.on && comp.entry) {
        plan.change.push({ kind: comp.kind, before: comp.entry, after: { ...comp.entry, enabled: false }, companion: true });
        keys.add(comp.key);
        if (hasCompanionOptOut(profile?.companionOptOuts, comp.key)) pushOptOut(comp.key, true, false);
      } else if (!comp.on && !hasCompanionOptOut(profile?.companionOptOuts, comp.key)) {
        pushOptOut(comp.key, false, true);
      }
    }
  }
  if (on) {
    for (const r of rows) {
      const other = r.firstAdd;
      if (!other) continue;
      const otherKey = `${other.kind}/${other.id}`;
      if (!keys.has(r.key) || keys.has(otherKey)) continue;
      if (hasCompanionOptOut(profile?.companionOptOuts, otherKey)) continue;
      if (r.pairedCompanion?.key === otherKey && isCompanionOptedOut(profile, r, r.pairedCompanion)) continue;
      const { kind, id, version, hash } = other;
      plan.change.push({ kind, before: null, after: { id, version, hash, enabled: true }, companion: true });
      keys.add(otherKey);
    }
  }
  if (optOuts.length) plan.optOuts = optOuts;
  return plan;
}

/** Applies the plan to the profile (the queue's newest copy): an entry keeps its version and settings and only
 *  switches; a new one goes in. */
export function applyBulk(p: Profile, changes: BulkChange[], optOuts: readonly OptOutChange[] = []): void {
  for (const c of changes) {
    const list = p.mods[c.kind] ?? [];
    const i = list.findIndex((m) => m.id === c.after.id);
    // A player choice that arrived while the save was queued wins over a proposed first add.
    if (i >= 0 && c.companion && c.before === null) continue;
    if (i >= 0) list[i] = { ...list[i], enabled: c.after.enabled };
    else list.push(c.after);
    p.mods[c.kind] = list;
  }
  for (const o of optOuts) setCompanionOptOut(p, o.key, o.after);
}

/** "<kind>/<id>": how an Undo names the mods the player touched since the action (ModRow.key's form). */
export const changeKey = (c: { kind: ModKind; after: { id: string } }) => `${c.kind}/${c.after.id}`;

/** Undo: every entry the plan changed goes back (out again when the profile lacked it), except the ones in `touched`
 *  (the player switched, re-versioned or removed them since: their final values cannot tell an edit back and forth)
 *  and any whose entry is not as the plan left it. Returns how many were kept. */
export function revertBulk(p: Profile, changes: BulkChange[], touched: ReadonlySet<string> = new Set(), optOuts: readonly OptOutChange[] = []): number {
  let kept = 0;
  for (const c of changes) {
    const list = p.mods[c.kind] ?? [];
    const i = list.findIndex((m) => m.id === c.after.id);
    const m = list[i];
    if (touched.has(changeKey(c)) || !m || m.enabled !== c.after.enabled || m.version !== c.after.version || m.hash !== c.after.hash) { kept++; continue; }
    if (c.before) list[i] = { ...m, enabled: c.before.enabled };
    else list.splice(i, 1);
    p.mods[c.kind] = list;
  }
  for (const o of optOuts) {
    const curOpt = hasCompanionOptOut(p.companionOptOuts, o.key);
    if (!touched.has(o.key) && !touched.has(normOptOut(o.key)) && curOpt === o.after) setCompanionOptOut(p, o.key, o.before);
  }
  return kept;
}

/** How many mod sets a profile keeps (kiln_manage::profile::MOD_SETS_KEPT). */
export const MOD_SETS_KEPT = 5;

/** What a bulk switch says about itself in the mod set kept from before it. */
export interface ModSetAction { action: "on" | "off" | "restore"; scope: "all" | "shown" | "selected"; count: number }

/** Keeps the profile's on/off set as it is now (before a bulk switch changes it) as its newest mod set, at `at`; the
 *  oldest go beyond MOD_SETS_KEPT. Run inside the switch's own edit, on the copy it changes: the set is exactly the
 *  one the switch started from, and both are saved together. */
export function keepModSet(p: Profile, what: ModSetAction, at: string): void {
  const on: string[] = [], off: string[] = [];
  for (const kind of MOD_KINDS) for (const m of p.mods[kind] ?? []) (m.enabled ? on : off).push(`${kind}/${m.id}`);
  const sets = [...(p.modSets ?? []), { at, action: what.action, scope: what.scope, count: what.count, on, off }];
  p.modSets = sets.slice(-MOD_SETS_KEPT);
}

/** The profile's mod sets, newest first, that can be read (a time and lists). */
export function modSetsOf(p: Profile | null | undefined): ModSet[] {
  return [...(p?.modSets ?? [])].filter((s) => s && typeof s.at === "string" && !Number.isNaN(Date.parse(s.at))).reverse();
}

/** "Restore the mod set from before …": every mod the profile lists goes back to how the set had it: on when it was
 *  on, off otherwise (a mod listed only since, All on's additions included, goes off and stays listed, with its
 *  version and settings). A mod that was on and that the profile no longer lists cannot come back: `gone` counts it. */
export function restorePlan(p: Profile, set: ModSet): BulkPlan & { gone: number } {
  const was = new Set(set.on ?? []);
  const plan: BulkPlan & { gone: number } = { change: [], left: [], gone: 0 };
  const listed = new Set<string>();
  for (const kind of MOD_KINDS) {
    for (const m of p.mods[kind] ?? []) {
      const key = `${kind}/${m.id}`;
      listed.add(key);
      const on = was.has(key);
      if (m.enabled !== on) plan.change.push({ kind, before: m, after: { ...m, enabled: on } });
    }
  }
  plan.gone = [...was].filter((k) => !listed.has(k)).length;
  return plan;
}

/** The settings-companion opt-outs a restore of `set` changes (restorePlan's own changes are the mods): a companion
 *  the set had on is opted in again; one it had off while its gameplay mod was on is opted out. A companion found in
 *  the game folder (kiln#317) is not the profile's: it never gets an opt-out key (`found:<path>`). */
export function restoreOptOuts(rows: readonly ModRow[], p: Pick<Profile, "companionOptOuts">, set: Pick<ModSet, "on">): OptOutChange[] {
  const wasOn = new Set(set.on ?? []);
  const out: OptOutChange[] = [];
  for (const r of rows) {
    const comp = r.pairedCompanion;
    if (!comp || comp.found) continue;
    const before = hasCompanionOptOut(p.companionOptOuts, comp.key);
    const compWillBeOn = wasOn.has(comp.key) && !!comp.entry;
    const gameWillBeOn = wasOn.has(r.key) && !!r.entry;
    const after = compWillBeOn ? false : (gameWillBeOn ? true : before);
    if (after !== before) out.push({ key: comp.key, before, after });
  }
  return out;
}

/** Where a row's mod runs, for the side filter: the manifest's `side` as the Library keeps it (server, client or both),
 *  or "unknown" when nothing says (a mod in the game folder that the launcher did not place, a profile entry whose
 *  files are gone, a Library copy with no side on record). */
export type RowSide = Side | "unknown";
/** The filter's choices in the order the chips show them. "unknown" is a chip only while a row has no known side. */
export const ROW_SIDES: readonly RowSide[] = ["server", "both", "client", "unknown"];
/** A side filter's choice: one side, or (the server page's Library pane) "hosted", what a dedicated server loads: the
 *  mods for the server only and the ones for both. "" is every side. */
export type SideChoice = RowSide | "hosted";

/** The Library version a row uses: the profile's own, else the one the launcher picks by itself (`defaultVersion`),
 *  else the first. Null: the Library has no version of it. */
export function activeVersionForRow(row: ModRow): LibraryVersion | null {
  const versions = row.lib?.versions;
  if (!versions?.length) return null;
  if (row.entry) {
    const exact = versions.find((v) => v.version === row.entry!.version && v.hash === row.entry!.hash);
    if (exact) return exact;
  }
  return defaultVersion(row.lib) ?? versions[0] ?? null;
}

/** A library declaration or recorded integration belongs to the pinned artifact.
 * The generic fallback used to browse other versions must never supply it. */
export function integrationCopy(row: ModRow): LibraryVersion | null {
  if (row.kind !== "kiln" || row.found || row.changed) return null;
  const v = activeVersionForRow(row);
  if (!v || v.changed || v.version !== row.version ||
      (row.entry && (row.entry.id !== row.id || row.entry.hash !== v.hash || row.entry.version !== v.version))) return null;
  return v;
}

const isSide = (x: unknown): x is Side => x === "server" || x === "client" || x === "both";
/** The side a manifest without `side` means (schema/kiln.mod.schema.json: server; schema/native.schema.json: client),
 *  as kiln_manage::manifest reads it. The other kinds' manifests give no such default. */
const MANIFEST_DEFAULT_SIDE: Partial<Record<ModKind, Side>> = { kiln: "server", native: "client" };

/** The side of one Library version of a mod of `kind`: the Library's record of the manifest's `side` (written at import,
 *  with the manifest's default applied), else the manifest's own `side`, else the default of that kind's manifest when
 *  there is a manifest, else "unknown". */
export function versionSide(kind: ModKind | null, v: LibraryVersion | null | undefined): RowSide {
  if (!v) return "unknown";
  if (isSide(v.side)) return v.side;
  const m = v.manifest && typeof v.manifest === "object" && !Array.isArray(v.manifest) ? (v.manifest as Record<string, unknown>) : null;
  if (!m) return "unknown";
  if (isSide(m.side)) return m.side;
  return (m.side === undefined || m.side === null) && kind ? MANIFEST_DEFAULT_SIDE[kind] ?? "unknown" : "unknown";
}

// rows are rebuilt (new objects) whenever what they show changes, so a row's side is read once per row
const sideCache = new WeakMap<ModRow, RowSide>();

/** The side of the version a row uses (what its mod's details page says as "Side"), as `versionSide` reads it. */
export function rowSide(row: ModRow): RowSide {
  let s = sideCache.get(row);
  if (s === undefined) { s = versionSide(row.kind, activeVersionForRow(row)); sideCache.set(row, s); }
  return s;
}

/** Whether a mod of side `s` is one a side filter's `choice` keeps ("" keeps every mod). */
export const sideMatches = (s: RowSide, choice: SideChoice | ""): boolean =>
  !choice || s === choice || (choice === "hosted" && (s === "server" || s === "both"));

/** The sides there are among `sides`, in the chips' order: a side filter shows only when more than one is there. */
export function presentSides(sides: Iterable<RowSide>): RowSide[] {
  const have = new Set(sides);
  return ROW_SIDES.filter((s) => have.has(s));
}

/** How many of `sides` each side has (the numbers on the chips). */
export function countSides(sides: Iterable<RowSide>): Record<RowSide, number> {
  const out: Record<RowSide, number> = { server: 0, both: 0, client: 0, unknown: 0 };
  for (const s of sides) out[s] += 1;
  return out;
}

/** The sides the rows have, in the chips' order. */
export const sidesOf = (rows: ModRow[]): RowSide[] => presentSides(rows.map(rowSide));

/** How many rows each side has. */
export const sideCounts = (rows: ModRow[]): Record<RowSide, number> => countSides(rows.map(rowSide));

/** A side filter's choice as it stands with these sides present: a choice no row has any more (its mods were removed,
 *  or another profile is loaded) is every side (""), as it could neither be seen nor cleared. */
export function sideNow<C extends SideChoice>(choice: C | "", present: readonly RowSide[]): C | "" {
  if (!choice || present.length < 2) return "";
  return present.some((s) => sideMatches(s, choice)) ? choice : "";
}

/** The filter: words in the name or id (including a paired settings companion's), one kind ("" every kind) and where it runs ("" every side). */
export function filterRows(rows: ModRow[], text: string, kind: ModKind | "", side: SideChoice | "" = ""): ModRow[] {
  const ids = stopIds(text);
  const q = lower(text.trim());
  return rows.filter((r) => (!kind || r.kind === kind) && sideMatches(rowSide(r), side) && (ids
    ? (ids.includes(r.id) || (!!r.pairedCompanion && ids.includes(r.pairedCompanion.id)))
    : (!q || lower(`${r.name} ${r.id}${r.pairedCompanion ? ` ${r.pairedCompanion.name} ${r.pairedCompanion.id}` : ""}`).includes(q))));
}
