// Removing a mod from the main list (desktop and Deck): out of the loaded profile, then its files out of the Library
// (every version, or the one the row's menu named). One plain confirmation; "Type a mod's name to remove it" (Settings)
// adds the typed word. library_remove goes past exactly the users the confirmation named (library_users), so another
// profile that lists the mod is named there and shows it as missing afterwards. "Remove its settings too" (unchecked by
// default, owner 2026-11-20) takes its settings out with the last version (library_remove's `settings`;
// kiln_manage::mod_settings: a copy goes into the launcher's backups folder first); unchecked, they stay and come
// back when the mod is added again.
import { useQueries, useQuery, type QueryClient } from "@tanstack/react-query";
import * as api from "../api/commands";
import type { LibraryRef, ModKind, Profile, ProfileSummary, SettingsRemoval } from "../api/commands";
import { useProfiles } from "../api/hooks";
import { NOT_RUNNING_KINDS } from "../api/kinds";
import { hasCompanionOptOut, names, rowLabel, sameNameCounterparts, setCompanionOptOut, type CompanionPair, type ModRow } from "./mods";
import { forgetSelected } from "./selection";
import { t } from "../i18n";

export interface RemoveTarget {
  row: ModRow;
  /** One Library version; null: the whole mod. */
  version: string | null;
  /** Paired Kiln settings companion eligible to be removed cleanly alongside the gameplay mod. */
  companion?: ModRow | null;
  /** (kiln#352) "Remove Library copy" of a mod also in the game folder: the game-folder copy stays and keeps using the
   *  mod's settings, so they never go with it ([`keepsSettings`]). */
  copyOnly?: boolean;
}

/** The removal leaves the mod's settings alone whatever the dialog's switch says: only one copy of the mod goes. */
export const keepsSettings = (target: RemoveTarget | null) => !!target?.copyOnly;

/** The Library versions a removal takes out (primary row only). */
export function refsOf(target: RemoveTarget | null): LibraryRef[] {
  const lib = target?.row.lib;
  if (!target || !lib) return [];
  return lib.versions.filter((v) => target.version === null || v.version === target.version).map((v) => ({ kind: lib.kind, id: lib.id, version: v.version, hash: v.hash }));
}

/** True when `target` carries a removable paired companion and is not merely deleting an unused version. */
export function hasPairedRemoval(target: RemoveTarget | null): boolean {
  return !!target?.companion && removable(target.companion) && !isUnusedVersionRemoval(target);
}

/** The rows actually removed by `target` given `includeCompanion`. */
export function effectiveRemoveRows(target: RemoveTarget | null, includeCompanion = true): ModRow[] {
  if (!target) return [];
  if (includeCompanion && hasPairedRemoval(target) && target.companion) return [target.row, target.companion];
  return [target.row];
}

/** All Library versions removed by `target` (including its paired companion when `includeCompanion` is true). */
export function refsOfTarget(target: RemoveTarget | null, includeCompanion = true): LibraryRef[] {
  const primary = refsOf(target);
  if (!target || !includeCompanion || !hasPairedRemoval(target) || !target.companion) return primary;
  return [...primary, ...refsOf({ row: target.companion, version: null })];
}

/** Expands selected rows so paired entries remove both gameplay and their removable Kiln settings companion cleanly. */
export function expandPairedRemovals(rows: readonly ModRow[]): ModRow[] {
  const seen = new Set<string>();
  const out: ModRow[] = [];
  const push = (r: ModRow) => {
    if (!seen.has(r.key) && removable(r)) {
      seen.add(r.key);
      out.push(r);
    }
  };
  for (const r of rows) {
    push(r);
    if (r.pairedCompanion) push(r.pairedCompanion);
  }
  return out;
}

/** Library versions left after removing `target` (empty when removing the whole mod or every copy of its version). */
function remainingVersions(target: RemoveTarget | null) {
  if (!target || target.version === null || !target.row.lib) return [];
  return target.row.lib.versions.filter((v) => v.version !== target.version);
}

/** The removal takes the whole mod out of the Library (not one version of several): only then can its settings go. */
export function wholeMod(target: RemoveTarget | null): boolean {
  if (!target || target.row.found || !target.row.kind) return false;
  return target.version === null || remainingVersions(target).length === 0;
}

/** Declared settings companions left behind if `removing` are removed from `allRows`.
 *  Includes already-installed pairs (whether enabled or off); skips when removing both together or removing only settings. */
export function leftBehindSettings(removing: readonly ModRow[], allRows: readonly ModRow[]): CompanionPair[] {
  const allRemovingKeys = new Set(removing.map((r) => r.key));
  const seen = new Set<string>();
  const out: CompanionPair[] = [];
  for (const gameplay of removing) {
    if (gameplay.found || !gameplay.kind || gameplay.settingsFor || NOT_RUNNING_KINDS.includes(gameplay.kind) || seen.has(gameplay.key)) continue;
    seen.add(gameplay.key);
    const settings = allRows.filter(
      (s) => s.kind === "kiln" && !s.found && s.settingsFor === gameplay.key && !allRemovingKeys.has(s.key),
    );
    if (settings.length) out.push({ gameplay, settings });
  }
  return out;
}

/** True when removing `target` leaves the pinned version (if in the profile) or at least one live (non-kept)
 *  Library version behind, so the gameplay mod remains usable without interruption. */
export function isUnusedVersionRemoval(target: RemoveTarget | null): boolean {
  if (!target || target.version === null || wholeMod(target)) return false;
  const left = remainingVersions(target);
  if (target.row.entry) {
    return left.some((v) => v.version === target.row.entry!.version && v.hash === target.row.entry!.hash);
  }
  return left.some((v) => !v.kept);
}

/** Declared settings companions left behind by a single-mod removal target. */
export function removalCompanionsForTarget(target: RemoveTarget | null, allRows: readonly ModRow[], includeCompanion = false): CompanionPair[] {
  if (!target || isUnusedVersionRemoval(target)) return [];
  return leftBehindSettings(effectiveRemoveRows(target, includeCompanion), allRows);
}

/** Plain explanation lines shown before confirming removal when declared settings companions remain behind. */
export function removalCompanionNotes(pairs: readonly CompanionPair[], shared: ReadonlySet<string>): string[] {
  const notes: string[] = [];
  for (const { gameplay, settings } of pairs) {
    const gameplayLabel = rowLabel(gameplay, shared);
    const enabled = settings.filter((s) => s.on);
    const other = settings.filter((s) => !s.on);
    if (enabled.length) {
      notes.push(t("companions.removeLeavesOn", {
        count: enabled.length,
        settings: names(enabled.map((s) => rowLabel(s, shared))),
        gameplay: gameplayLabel,
      }));
    }
    if (other.length) {
      notes.push(t("companions.removeLeavesOff", {
        count: other.length,
        settings: names(other.map((s) => rowLabel(s, shared))),
        gameplay: gameplayLabel,
      }));
    }
  }
  return notes;
}

/** Factual note shown before confirming removal when another package with the same display name uses a different engine
 *  and stays behind (excluding declared companions already covered by `coveredPairs`). Never infers dependency or role. */
export function removalSameNameNote(
  removing: readonly ModRow[],
  allRows: readonly ModRow[],
  coveredPairs: readonly CompanionPair[],
  shared: ReadonlySet<string>,
  partialUnusedVersion = false,
): string | null {
  if (partialUnusedVersion || !removing.length) return null;
  const coveredKeys = new Set(coveredPairs.flatMap((p) => p.settings.map((s) => s.key)));
  const others = sameNameCounterparts(removing, allRows, coveredKeys);
  if (!others.length) return null;
  const otherLabels = names(others.map((o) => rowLabel(o, shared)));
  return removing.length === 1
    ? t("companions.removeSameName", { count: others.length, others: otherLabels, target: rowLabel(removing[0], shared) })
    : t("companions.removeSameNameMany", { count: others.length, others: otherLabels });
}

/** The settings removal's notes (what stayed, why), or null when it took everything it found. */
export function settingsNotes(s: SettingsRemoval | null | undefined): string | null {
  return s?.notes.length ? s.notes.join(" ") : null;
}

/** "work" or "work (active in Enshrouded)" from library_users, with the profile's name. */
export function userLabel(u: string, profiles: ProfileSummary[] | undefined): string {
  const name = (id: string) => profiles?.find((p) => p.id === id)?.name ?? id;
  const m = /^(.*) \((active|play-once) in (.*)\)$/.exec(u);
  return m ? (m[2] === "active" ? t("shell.removeMod.userLoaded", { name: name(m[1]), game: m[3] }) : t("shell.removeMod.userPlayOnce", { name: name(m[1]), game: m[3] })) : name(u);
}

/** The other profiles (and games) that list `users`, named: the loaded profile is left out, the removal takes the mod
 *  out of it first. */
export function othersOf(users: string[], loadedId: string | null, profiles: ProfileSummary[] | undefined): string[] {
  return [...new Set(users)].filter((u) => u !== loadedId && !(loadedId && u.startsWith(`${loadedId} (`))).map((u) => userLabel(u, profiles));
}

/** What uses the versions (library_users of each), and the sentence for the confirmation. The loaded profile is not
 *  named: the removal takes the mod out of it first. */
export function useRemoveCheck(target: RemoveTarget | null, loadedId: string | null, includeCompanion = true) {
  const profiles = useProfiles();
  const refs = refsOfTarget(target, includeCompanion);
  const hasAnyLib = !!target?.row.lib || (includeCompanion && hasPairedRemoval(target) && !!target?.companion?.lib);
  const users = useQuery({
    queryKey: ["library_users", refs], enabled: refs.length > 0, staleTime: 0, gcTime: 0, retry: 1,
    queryFn: async () => Promise.all(refs.map(async (r) => ({ ref: r, users: await api.libraryUsers(r) }))),
  });
  const others = othersOf((users.data ?? []).flatMap((u) => u.users), loadedId, profiles.data);
  const message = !target ? "" : !hasAnyLib ? t("shell.removeMod.goneAlready")
    : users.isError ? t("shell.removeMod.checkFailed", { error: api.toKilnError(users.error).message })
    : !users.data ? t("shell.removeMod.checking")
    : others.length ? t("shell.removeMod.leavesListed", { others: others.join(", "), count: others.length })
    : t("shell.removeMod.leaves");
  return { users, message, ready: !hasAnyLib || !!users.data || users.isError };
}

function mergeSettingsRemoval(a: SettingsRemoval | null, b: SettingsRemoval | null): SettingsRemoval | null {
  if (!a) return b;
  if (!b) return a;
  return {
    removed: [...a.removed, ...b.removed],
    backup: b.backup ?? a.backup,
    notes: [...a.notes, ...b.notes],
  };
}

/** Takes the mod (and its paired settings companion when `includeCompanion` is true) out of the loaded profile
 *  (`dropFromProfile` resolves once that is saved), then removes the versions, each past the users the confirmation saw;
 *  with `settings` (and the whole mod going, [`wholeMod`]) its settings go with the last one. Throws the first failure
 *  (the caller toasts it). -> what the settings removal did, null without. */
export async function removeMod(qc: QueryClient, target: RemoveTarget, shown: { ref: LibraryRef; users: string[] }[] | undefined,
  dropFromProfile: () => Promise<boolean>, settings = false, includeCompanion = true, profileOptOuts?: readonly string[]): Promise<SettingsRemoval | null> {
  const withCompanion = includeCompanion && hasPairedRemoval(target) && !!target.companion;
  const companion = withCompanion ? target.companion! : null;
  const withPrimarySettings = settings && wholeMod(target) && !keepsSettings(target);
  const withCompanionSettings = settings && !!companion && wholeMod({ row: companion, version: null });
  let removed: SettingsRemoval | null = null;
  const wholePrimary = target.version === null || (target.row.entry?.version === target.version);
  const hasOptOut = (r: ModRow | null | undefined) => !!r && hasCompanionOptOut(profileOptOuts, r.key);
  const needsProfileDrop = (!!target.row.entry && wholePrimary)
    || !!companion?.entry
    || (wholePrimary && hasOptOut(target.row))
    || hasOptOut(companion);
  if (needsProfileDrop) {
    if (!(await dropFromProfile())) throw { code: "conflict", message: t("shell.removeMod.notSaved") } satisfies api.KilnError;
  }
  const usersFor = (r: LibraryRef) => shown?.find((s) =>
    s.ref.kind === r.kind && s.ref.id === r.id && s.ref.version === r.version && s.ref.hash === r.hash,
  )?.users ?? [];
  try {
    const primaryRefs = refsOf(target);
    for (const r of primaryRefs) {
      removed = mergeSettingsRemoval(removed, await api.libraryRemove(r, false, usersFor(r), withPrimarySettings));
    }
    // its files were gone from the Library already: only its settings are left to take
    if (withPrimarySettings && !primaryRefs.length && target.row.kind) {
      removed = mergeSettingsRemoval(removed, await api.libraryRemoveSettings(target.row.kind, target.row.id)
        .catch((e) => ({ removed: [], backup: null, notes: [api.toKilnError(e).message] })));
    }
    if (companion) {
      const compRefs = refsOf({ row: companion, version: null });
      for (const r of compRefs) {
        removed = mergeSettingsRemoval(removed, await api.libraryRemove(r, false, usersFor(r), withCompanionSettings));
      }
      if (withCompanionSettings && !compRefs.length && companion.kind) {
        removed = mergeSettingsRemoval(removed, await api.libraryRemoveSettings(companion.kind, companion.id)
          .catch((e) => ({ removed: [], backup: null, notes: [api.toKilnError(e).message] })));
      }
    }
    const forget: string[] = [];
    if (wholeMod(target)) forget.push(target.row.key);
    if (companion) forget.push(companion.key);
    if (forget.length) forgetSelected(forget); // the whole mod is gone: so is its place in a selection
  } finally {
    void qc.invalidateQueries({ queryKey: ["library_list"] });
    void qc.invalidateQueries({ queryKey: ["found_scan"] });
    void qc.invalidateQueries({ queryKey: ["mod_folders"] });
  }
  return removed;
}

// ---- several at once (the list's selection) ----

/** A selected row's part in a removal: its Library versions go (each past the users the confirmation showed), or only
 *  its entry leaves the profile (its files are gone already). A mod found in the game folder is not Kiln's to remove. */
export function removable(r: ModRow): boolean {
  return !r.found && (!!r.lib || !!r.entry);
}
/** Why a game-folder mod is not removed, in the current language. */
export const notRemovableText = () => t("shell.removeMod.notRemovable");

/** The loaded profile without the rows' entries (and any companion opt-out entries for them): one edit, one save. */
export function withoutRows(p: Profile, rows: ModRow[]): void {
  for (const r of rows) {
    if (!r.kind) continue;
    const kind: ModKind = r.kind;
    const list = p.mods[kind];
    if (list?.some((m) => m.id === r.id)) {
      p.mods[kind] = list.filter((m) => m.id !== r.id);
    }
    setCompanionOptOut(p, r.key, false);
  }
}

export interface ManyCheck {
  /** Per row: what uses its versions (library_users), once read. */
  users: Map<string, { ref: LibraryRef; users: string[] }[]>;
  /** Per row: the other profiles that list it, named (the single Remove's wording). */
  others: Map<string, string[]>;
  ready: boolean;
  error: string | null;
}

/** useRemoveCheck for many rows, read in parallel. */
export function useRemoveMany(rows: ModRow[], loadedId: string | null, enabled: boolean): ManyCheck {
  const profiles = useProfiles();
  const targets = rows.map((row) => ({ row, refs: refsOf({ row, version: null }) }));
  const qs = useQueries({
    queries: targets.map((x) => ({
      queryKey: ["library_users", x.refs], enabled: enabled && x.refs.length > 0, staleTime: 0, gcTime: 0, retry: 1,
      queryFn: async () => Promise.all(x.refs.map(async (r) => ({ ref: r, users: await api.libraryUsers(r) }))),
    })),
  });
  const users = new Map<string, { ref: LibraryRef; users: string[] }[]>();
  const others = new Map<string, string[]>();
  let error: string | null = null;
  targets.forEach((x, i) => {
    const q = qs[i];
    if (q.data) { users.set(x.row.key, q.data); others.set(x.row.key, othersOf(q.data.flatMap((u) => u.users), loadedId, profiles.data)); }
    if (q.isError && !error) error = api.toKilnError(q.error).message;
  });
  const ready = targets.every((x, i) => !x.refs.length || !!qs[i].data || qs[i].isError) && !qs.some((q) => q.isFetching);
  return { users, others, ready, error };
}

export interface ManyResult {
  removed: string[];
  left: { name: string; why: string }[];
  /** With "Remove their settings too": what the settings removals left, one line per mod. */
  settingsNotes: string[];
}

/** Takes every row out of the loaded profile in one save (`dropAll` resolves once it is saved; nothing is removed when
 *  it fails), then removes each row's versions past exactly the users the confirmation showed (library_remove per
 *  version: library_remove_many takes only a force flag). A row whose removal fails stays, with why; the rest go on.
 *  `settings`: each mod's settings go with its last version (or alone, when its files were gone already). */
export async function removeMany(qc: QueryClient, rows: ModRow[], shown: ManyCheck["users"], dropAll: () => Promise<boolean>,
  settings = false, labelOf: (r: ModRow) => string = (r) => r.name, profileOptOuts?: readonly string[]): Promise<ManyResult> {
  const out: ManyResult = { removed: [], left: [], settingsNotes: [] };
  const needsDrop = rows.some((r) => !!r.entry || hasCompanionOptOut(profileOptOuts, r.key));
  if (needsDrop && !(await dropAll())) {
    throw { code: "conflict", message: t("shell.removeMod.notSaved") } satisfies api.KilnError;
  }
  try {
    for (const r of rows) {
      const label = labelOf(r);
      try {
        const refs = refsOf({ row: r, version: null });
        let s: SettingsRemoval | null = null;
        for (const ref of refs) {
          s = mergeSettingsRemoval(s, await api.libraryRemove(ref, false, shown.get(r.key)?.find((x) =>
            x.ref.kind === ref.kind && x.ref.id === ref.id && x.ref.version === ref.version && x.ref.hash === ref.hash,
          )?.users ?? [], settings));
        }
        if (settings && !refs.length && r.kind) {
          s = await api.libraryRemoveSettings(r.kind, r.id).catch((e) => ({ removed: [], backup: null, notes: [api.toKilnError(e).message] }));
        }
        const notes = settingsNotes(s);
        if (notes) out.settingsNotes.push(`${label}: ${notes}`);
        out.removed.push(label);
        forgetSelected([r.key]);
      } catch (e) {
        out.left.push({ name: label, why: api.toKilnError(e).message });
      }
    }
  } finally {
    void qc.invalidateQueries({ queryKey: ["library_list"] });
    void qc.invalidateQueries({ queryKey: ["found_scan"] });
  }
  return out;
}
