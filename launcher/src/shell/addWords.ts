// (29.18, inbox 90) What an add's toast calls each mod it switched on: "Added" for a mod new in the profile, "Updated"
// for another version of a mod the profile already had (a newer file of it dropped on the window, or added on the
// Deck), with both versions where the toast has room ("Updated Night Owl: 1.2.0 → 1.3.0"). The same version again (a
// re-add, or a mod switched back on) says what it said before. The report's `changes` hold what the profile had
// (kiln_manage::quick::merge: `before`), so this needs nothing new from the backend.
// (0.2.0-dev.33.12, HTR O2) A gameplay mod added with its settingsFor companion ("The Worst Map Mod" and "The Worst Map
// Mod - Optional Kiln Settings") is one entry in the list since 33.9 (#317), so its toast names it once ("Updated The
// Worst Map Mod") and says "And its Kiln settings." under it (`companionPairs`, `pairLine`; the titles take the pairs).
import type { AddedMod, AddReport, LibraryEntry, ProfileChange } from "../api/commands";
import { t } from "../i18n";
import { names } from "./importResult";

export interface UpdatedMod {
  mod: AddedMod;
  /** The version the profile had. */
  from: string;
}

export interface AddSplit {
  /** New in the profile, or the same version switched on. */
  added: AddedMod[];
  /** Another version of a mod the profile had. */
  updated: UpdatedMod[];
}

const keyOf = (m: { kind: string; id: string }) => `${m.kind}/${m.id}`;

/** (33.12, HTR O2) The settingsFor companions among `mods` whose gameplay mod is among them too: the companion's key
 *  ("kiln/<id>") -> its gameplay mod's ("<engine>/<id>"), as shell/mods.ts pairs them in the list. Read from the
 *  companion's own Library version (settingsFor is per version), else from any version of it that declares one (the
 *  version just added may not be in a Library list read before the add). */
export function companionPairs(mods: readonly AddedMod[], library: readonly LibraryEntry[] | null | undefined): Map<string, string> {
  const out = new Map<string, string>();
  if (!library?.length || mods.length < 2) return out;
  const here = new Set(mods.map(keyOf));
  for (const m of mods) {
    if (m.kind !== "kiln") continue;
    const e = library.find((l) => l.kind === m.kind && l.id === m.id);
    const v = e?.versions.find((x) => x.version === m.version && x.hash === m.hash) ?? e?.versions.find((x) => !!x.settingsFor);
    const target = v?.settingsFor;
    const game = target ? `${target.engine}/${target.id}` : "";
    if (game && game !== keyOf(m) && here.has(game)) out.set(keyOf(m), game);
  }
  // a companion of a companion stays named (two settings packages naming each other must not both vanish)
  for (const [c, g] of [...out]) if (out.has(g)) out.delete(c);
  return out;
}

/** The pairs of an add's mods, reading the Library with `load` only when two or more mods came and one is a Kiln mod
 *  (only those can be someone's settings); no pairs when it cannot be read. */
export async function loadPairs(mods: readonly AddedMod[], load: () => Promise<readonly LibraryEntry[] | undefined>): Promise<Map<string, string>> {
  if (mods.length < 2 || !mods.some((m) => m.kind === "kiln")) return new Map();
  try { return companionPairs(mods, await load()); } catch { return new Map(); }
}

/** `mods` without the companions `pairs` names: their gameplay mod speaks for them. */
export function withoutCompanions<T extends { kind: string; id: string }>(mods: readonly T[], pairs?: ReadonlyMap<string, string>): T[] {
  return pairs?.size ? mods.filter((m) => !pairs.has(keyOf(m))) : [...mods];
}

/** The detail's first sentence for the companions a title left out: "And its Kiln settings." ("" when none). */
export function pairLine(mods: readonly AddedMod[], pairs?: ReadonlyMap<string, string>): string {
  if (!pairs?.size) return "";
  const shown = withoutCompanions(mods, pairs);
  const games = new Set(pairs.values());
  const paired = shown.filter((m) => games.has(keyOf(m)));
  if (!paired.length) return "";
  if (paired.length === shown.length) return t("shell.drop.pairSettings", { count: paired.length });
  return t("shell.drop.pairSettingsOf", { names: names(paired.map((m) => m.name)) });
}

/** `r.added` split by what each one was in the profile before. */
export function splitAdded(r: Pick<AddReport, "added" | "changes">): AddSplit {
  const out: AddSplit = { added: [], updated: [] };
  for (const m of r.added) {
    const c = r.changes.find((x) => x.kind === m.kind && x.after.id === m.id && x.after.version === m.version && x.after.hash === m.hash);
    if (c?.before && c.before.id === m.id && c.before.version !== m.version) out.updated.push({ mod: m, from: c.before.version });
    else out.added.push(m);
  }
  return out;
}

/** Versions short enough for a toast's title ("1.2.0", "2.0.0-beta.3"), not a build id. */
const fits = (v: string) => v.length <= 20;

/** `splitAdded` without the companions `pairs` names (O2). */
function splitShown(r: Pick<AddReport, "added" | "changes">, pairs?: ReadonlyMap<string, string>): AddSplit {
  const s = splitAdded(r);
  return pairs?.size ? { added: withoutCompanions(s.added, pairs), updated: s.updated.filter((u) => !pairs.has(keyOf(u.mod))) } : s;
}

/** The desktop toast's title: "Added Night Owl", "Updated Night Owl: 1.2.0 → 1.3.0", "Updated Night Owl and Dawn
 *  Lamp", "Added Night Owl, updated Dawn Lamp". A companion `pairs` names is left out (O2: `pairLine` says it). */
export function addTitle(r: Pick<AddReport, "added" | "changes">, pairs?: ReadonlyMap<string, string>): string {
  const s = splitShown(r, pairs);
  if (!s.updated.length) return t("shell.catalogInstall.added", { name: names(withoutCompanions(r.added, pairs).map((m) => m.name)) });
  const up = s.updated.map((u) => u.mod.name);
  if (s.added.length) return t("shell.drop.addedAndUpdated", { added: names(s.added.map((m) => m.name)), updated: names(up) });
  const [one] = s.updated;
  if (s.updated.length === 1 && fits(one.from) && fits(one.mod.version))
    return t("shell.drop.updatedFromTo", { name: one.mod.name, from: one.from, to: one.mod.version });
  return t("shell.catalogInstall.updated", { name: names(up) });
}

/** The Deck toast's title, in the Deck's words ("Added 3 mods" stays a count; a paired companion is not counted). */
export function deckAddTitle(r: Pick<AddReport, "added" | "changes">, pairs?: ReadonlyMap<string, string>): string {
  const s = splitShown(r, pairs);
  const total = s.added.length + s.updated.length;
  if (total === 1) {
    const [one] = s.updated;
    if (!one) return t("deck.addMods.addedOne", { name: s.added[0].name });
    return fits(one.from) && fits(one.mod.version)
      ? t("deck.addMods.updatedOne", { name: one.mod.name, from: one.from, to: one.mod.version })
      : t("deck.addMods.updatedName", { name: one.mod.name });
  }
  if (!s.updated.length) return t("deck.addMods.addedMany", { count: total });
  if (!s.added.length) return t("deck.addMods.updatedMany", { count: s.updated.length });
  return t("deck.addMods.addedAndUpdated", { added: s.added.length, updated: s.updated.length });
}

/** (0.2.0-dev.32.17) The changes whose earlier version "Remove replaced versions" took out of the Library
 *  (`removedFromLibrary`; kiln_manage::replaced): their Undo leaves the new version, since a profile never names a
 *  version the Library lacks (kiln_manage::quick::revert). */
export function goneBefore(r: Pick<AddReport, "changes" | "removedFromLibrary">): ProfileChange[] {
  const gone = r.removedFromLibrary ?? [];
  return r.changes.filter((c) => c.before && gone.some((m) => m.kind === c.kind && m.id === c.before!.id && m.version === c.before!.version && m.hash === c.before!.hash));
}

/** (0.2.0-dev.32.17) The toast's line for the earlier versions an add removed from the Library ("" when none). */
export function removedLine(r: Pick<AddReport, "removedFromLibrary">): string {
  const n = r.removedFromLibrary?.length ?? 0;
  return n ? t("shell.drop.oldRemoved", { count: n }) : "";
}
