// Mod icons (docs/kiln/modding/mod-icons.md): the picture next to a mod in the main list. A Library entry's own icon
// (library_icon: launcher-icon.png, then its manifest's, else mod-icon.png) when it has one, else a game-folder mod's own
// art (found_icons, read in the same order), else the default emblem of its engine: Kiln's own art in ../assets/mod-icons/
// (Kiln.Ui embeds the same files for the in-game menus). The families follow kiln_manage::mod_icons::Emblem::of_kind and
// Kiln.Ui's ModIcons.EmblemOf.
import { useQuery } from "@tanstack/react-query";
import * as api from "../api/commands";
import type { LibraryEntry, LibraryRef, ModKind, ProfileMod } from "../api/commands";
import { useT, type TFunction } from "../i18n";
import { switchFx } from "../ui/motion";
import kilnEmblem from "../assets/mod-icons/default-kiln.png";
import shroudforgeEmblem from "../assets/mod-icons/default-shroudforge.png";
import emlEmblem from "../assets/mod-icons/default-eml.png";
import xhlEmblem from "../assets/mod-icons/default-xhl.png";
import otherEmblem from "../assets/mod-icons/default-other.png";

export type Emblem = "kiln" | "shroudforge" | "eml" | "xhl" | "other";

/** The emblem family of an engine kind: Kiln's own kinds the Kiln flame, ShroudForge, EML and XHL their own, every other
 *  engine (and none) the compass rose. */
export function emblemOf(kind: ModKind | string | null | undefined): Emblem {
  switch (kind) {
    case "kiln": case "native": case "plugin": return "kiln";
    case "shroudforge": return "shroudforge";
    case "eml": return "eml";
    case "xhl": return "xhl";
    default: return "other";
  }
}

/** The default emblem's picture (a bundled 256 x 256 PNG) of each family. */
export const EMBLEMS: Record<Emblem, string> = {
  kiln: kilnEmblem, shroudforge: shroudforgeEmblem, eml: emlEmblem, xhl: xhlEmblem, other: otherEmblem,
};

/** The Library version a row shows: the profile's, else the Library's newest; null when the Library lacks the mod. */
export function iconRef(kind: ModKind | null, lib: LibraryEntry | null, entry: Pick<ProfileMod, "version" | "hash"> | null): LibraryRef | null {
  if (!kind || !lib) return null;
  const v = (entry && lib.versions.find((x) => x.version === entry.version && x.hash === entry.hash)) ?? lib.versions[0];
  return v ? { kind, id: lib.id, version: v.version, hash: v.hash } : null;
}

/** The picture of a mod row: its Library entry's own icon once read, else `folderIcon` (the art found_icons read in its
 *  game-folder mod's folder), else its engine's emblem (also while it is read, and for a profile entry whose files are gone). */
export function ModIcon({ kind, entry, folderIcon }: { kind: ModKind | null; entry: LibraryRef | null; folderIcon?: string }) {
  const own = useQuery({
    queryKey: ["library_icon", entry?.kind, entry?.id, entry?.version, entry?.hash],
    queryFn: () => api.libraryIcon(entry!),
    enabled: !!entry && entry.kind !== "plugin",
    staleTime: Infinity,
    retry: false,
  });
  const icon = own.data ?? folderIcon;
  const src = icon ?? EMBLEMS[emblemOf(kind)];
  return <img className="k-mod-icon" src={src} alt="" aria-hidden draggable={false} data-default={icon ? undefined : emblemOf(kind)} />;
}

/** The attributes of a mod's icon as its on/off switch (IconSwitch): a switch named by the mod, "Turn off {name}" or "Turn
 *  on {name}" on hover and focus (or `title`, e.g. why it cannot be switched now), a click or Space / Enter (a button's
 *  own keys) asking for the other state. */
export function iconSwitchProps({ on, name, disabled, title, onChange, t }:
  { on: boolean; name: string; disabled?: boolean; title?: string; onChange: (on: boolean) => void; t: TFunction }) {
  return {
    type: "button" as const,
    role: "switch",
    "aria-checked": on,
    "aria-label": name,
    className: "k-mod-switch" + (on ? " on" : " off"),
    title: title ?? (on ? t("mods.list.iconTurnOff", { name }) : t("mods.list.iconTurnOn", { name })),
    disabled,
    onClick: () => onChange(!on),
  };
}

/** A mod's icon as its on/off switch (the main list and the load order, owner 12-01 on HadToRegister's ask: the icon is the
 *  switch, the flame column is gone). On: the icon in full colour, backlit by a soft ember glow, with a small lit dot. Off:
 *  no glow, the icon greyed and dimmed, with a small struck-through ring: the state never rests on colour alone. */
export function IconSwitch({ kind, entry, ...rest }: { kind: ModKind | null; entry: LibraryRef | null; on: boolean; name: string; disabled?: boolean;
  title?: string; onChange: (on: boolean) => void }) {
  const t = useT();
  const { on, onChange } = rest;
  // (33.12 R3) the medallion ignites or quenches as it flips (Hearth Dusk, where motion is allowed; Space/Enter click too)
  return (
    <button {...iconSwitchProps({ ...rest, t })} onClick={(e) => { switchFx(e.currentTarget, !on); onChange(!on); }}>
      <ModIcon kind={kind} entry={entry} />
      <span className="k-mod-switch-mark" aria-hidden />
    </button>
  );
}
