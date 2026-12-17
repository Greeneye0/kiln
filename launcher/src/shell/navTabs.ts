// Which of the header's tabs show (Settings > General > Tabs; docs/kiln/launcher/app.md "Header tabs"). settings.json
// `navTabs` keeps only the player's own choices, tab id -> shown (true) or hidden (false); a tab without one follows
// NAV_DEFAULT_HIDDEN. So a later release can change a default for every player who never touched that tab, and never
// undoes a tab a player chose. Hidden is the header only: the page keeps its route and every link to it (toasts, Play's
// banners, the catalog's "Get"), and its tab shows while its page is open.
import type { NavItem } from "./nav";

/** settings.json `navTabs`: tab id -> shown by the player (true) or hidden (false). */
export type TabChoices = Readonly<Record<string, boolean>>;

/** Hidden until the player shows them (owner 2026-12-13, 0.2.0-dev.33.1: "to keep it clean"; Profiles added as an
 *  optional tab in 0.2.0-dev.33.10). Existing installs too: they have no choice for these yet. */
export const NAV_DEFAULT_HIDDEN: readonly string[] = ["profiles", "catalog", "runtime", "conflicts", "community"];

/** Always shown: Play is the home page, Settings is where hidden tabs come back, About has the version and help. */
export const NAV_FIXED: readonly string[] = ["play", "settings", "about"];

export const isFixedTab = (id: string) => NAV_FIXED.includes(id);

/** What the player set for a tab: their choice, else the default. A fixed tab is always shown. */
export function tabWanted(id: string, choices: TabChoices | null | undefined): boolean {
  if (isFixedTab(id)) return true;
  const c = choices?.[id];
  return typeof c === "boolean" ? c : !NAV_DEFAULT_HIDDEN.includes(id);
}

export interface TabState {
  choices?: TabChoices | null;
  /** The tabs this launcher has now (Catalog with Nexus, Pack Studio with Crucible, Community while its page is shown). */
  available: (id: string) => boolean;
  /** The tab of the page open now: shown while that page is open, hidden or not, so the player sees where they are. */
  active?: string | null;
  /** Tabs that show while they have something new for the player (Community with an unread reply from Kiln support). */
  calling?: readonly string[];
}

/** Whether a tab is in the header now. */
export function tabInHeader(id: string, s: TabState): boolean {
  if (!s.available(id)) return false;
  return tabWanted(id, s.choices) || id === s.active || !!s.calling?.includes(id);
}

/** The header's tabs, in their order. */
export function headerTabs<T extends Pick<NavItem, "id">>(items: readonly T[], s: TabState): T[] {
  return items.filter((n) => tabInHeader(n.id, s));
}

/** A tab shown or hidden by the player: kept as their choice, even where it matches the default, so a later default
 *  leaves it as they set it. A fixed tab has no choice. */
export function chooseTab(choices: TabChoices | null | undefined, id: string, shown: boolean): Record<string, boolean> {
  const next = { ...(choices ?? {}) };
  if (!isFixedTab(id)) next[id] = shown;
  return next;
}

/** "Show all": every tab the player can hide, shown by choice (a later default leaves them shown). Choices for tabs not
 *  in `ids` (one this build does not list) stay as they are. */
export function showAllTabs(choices: TabChoices | null | undefined, ids: readonly string[]): Record<string, boolean> {
  const next = { ...(choices ?? {}) };
  for (const id of ids) if (!isFixedTab(id)) next[id] = true;
  return next;
}

/** "Reset to default": no choices; every tab follows the default again, a later one too. */
export const resetTabs = (): Record<string, boolean> => ({});

/** The player has made a choice (Reset has something to undo). */
export const anyTabChoice = (choices: TabChoices | null | undefined) => !!choices && Object.keys(choices).length > 0;

/** Every tab in `ids` is shown (Show all has nothing to do). */
export const allTabsShown = (choices: TabChoices | null | undefined, ids: readonly string[]) => ids.every((id) => tabWanted(id, choices));
