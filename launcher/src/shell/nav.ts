// Header navigation: words only, no icons. Settings and About sit at the right of the header. Server and admin pages
// are reached through Servers (one grouped list per server: shell/serverNav.ts). Mods are seen and switched on Play;
// profiles live in Settings and also have an optional header tab (hidden by default); the mods' advanced views
// (/mods/*) are reached from Play's list. Which of the main words show is the player's (Settings > General > Tabs:
// shell/navTabs.ts); a hidden page keeps its route and its links.
import { t } from "../i18n";

export interface NavItem {
  /** The word in the current language (a getter: read it at render). */
  readonly label: string;
  to: string;
  /** The tab's id in settings.json `navTabs` (shell/navTabs.ts). */
  id: string;
}

// each label is read when it is shown, so a language change shows at the next render
export const NAV_MAIN: NavItem[] = [
  { get label() { return t("nav.play"); }, to: "/", id: "play" },
  { get label() { return t("nav.profiles"); }, to: "/profiles", id: "profiles" },
  { get label() { return t("nav.catalog"); }, to: "/catalog", id: "catalog" },
  { get label() { return t("nav.runtime"); }, to: "/runtime", id: "runtime" },
  { get label() { return t("nav.logs"); }, to: "/logs", id: "logs" },
  // Kiln Doctor (pages/DoctorPage.tsx): checks the game and offers fixes
  { get label() { return t("nav.doctor"); }, to: "/doctor", id: "doctor" },
  { get label() { return t("nav.conflicts"); }, to: "/conflicts", id: "conflicts" },
  { get label() { return t("nav.saves"); }, to: "/saves", id: "saves" },
  { get label() { return t("nav.editor"); }, to: "/editor", id: "editor" },
  // Pack Studio (src/studio/): shown while Crucible is on (shell/AppShell.tsx)
  { get label() { return t("studio.nav"); }, to: "/studio", id: "studio" },
  { get label() { return t("nav.servers"); }, to: "/servers", id: "servers" },
  // Kiln's Discord (src/community/): not there with Settings' "Show the Community page" off (shell/AppShell.tsx)
  { get label() { return t("community.nav"); }, to: "/community", id: "community" },
];

export const NAV_SIDE: NavItem[] = [
  { get label() { return t("nav.settings"); }, to: "/settings", id: "settings" },
  { get label() { return t("nav.about"); }, to: "/about", id: "about" },
];

/** Pages reached from a page, not from the header (the window title still names them). */
const NAV_INNER: NavItem[] = [{ get label() { return t("nav.mods"); }, to: "/mods", id: "mods" }];

/** The nav entry a path belongs to ("/" only for Play itself). */
export function navFor(path: string): NavItem | null {
  if (path === "/" || path === "") return NAV_MAIN[0];
  return [...NAV_MAIN, ...NAV_SIDE, ...NAV_INNER].filter((n) => n.to !== "/" && (path === n.to || path.startsWith(n.to + "/")))
    .sort((a, b) => b.to.length - a.to.length)[0] ?? null;
}

/** Window title part for a path. */
export function titleFor(path: string): string {
  return navFor(path)?.label ?? "Kiln";
}
