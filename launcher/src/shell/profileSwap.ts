// A one-click profile switch (Hearth Dusk's Play page and the Deck's Home) that moves worlds and characters asks once
// first (HadToRegister 12-16, "profiles feel risky": one place, an automatic backup, a clear "what happened and why";
// 33.12 O4). Loading a profile with its own saves, or leaving one for the shared saves, swaps the game's save files;
// the backend backs the outgoing ones up before it swaps (kiln_manage saves::profile_saves, BackupReason::ProfileSwap).
import type { TFunction } from "../i18n";

/** What a load does to the saves: "own" (the profile's own worlds come in), "shared" (the shared ones come back) or
 *  null (both share the same saves: nothing moves, nothing to ask). */
export type SavesSwap = "own" | "shared" | null;

type Owner = { isolatedSaves?: boolean | null } | null | undefined;

export function savesSwap(target: Owner, current: Owner): SavesSwap {
  if (target?.isolatedSaves) return "own";
  if (current?.isolatedSaves) return "shared";
  return null;
}

/** The question asked before the load. */
export function swapQuestion(t: TFunction, swap: Exclude<SavesSwap, null>, current: string | null): string {
  return swap === "own" ? t("newLook.profiles.askOwn")
    : current ? t("newLook.profiles.askShared", { current }) : t("newLook.profiles.askSharedNone");
}

/** What the result notice says happened to the saves (and that a backup was made first). */
export function swapResult(t: TFunction, swap: Exclude<SavesSwap, null>, name: string, previous: string | null): string {
  return swap === "own" ? t("newLook.profiles.swappedOwn", { name })
    : previous ? t("newLook.profiles.swappedShared", { previous }) : t("newLook.profiles.swappedSharedNone");
}
