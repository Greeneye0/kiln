// The list's own places for updates. Update all sits in the list's header (Hearth Dusk) or bar (Classic) and "What
// changed" in its More menu: neither takes a line, so no row moves when a check answers. Only what went in by itself
// gets a line of its own above the list.
import { ChevronsUp } from "lucide-react";
import { useT, type TFunction } from "../i18n";
import type { MenuItem } from "../ui";
import { openWindow } from "./flows";
import type { ModInstall } from "./useModInstall";

/** `in`: the header's tool buttons (Hearth Dusk), or a link in Classic's side-filter row or bar. Where there is little
 *  room it is an icon and the number. */
export function UpdateAll({ mi, in: place }: { mi: ModInstall | null; in: "header" | "sides" | "bar" }) {
  const t = useT();
  const count = mi?.data.offered.length ?? 0;
  if (!mi || !count) return null;
  const words = t("modInstall.updateAll", { count });
  const button = (
    <button type="button" className={(place === "header" ? "k-d6-tool-btn" : "k-link k-mi-all-link") + " k-mi-all"} data-testid="update-all"
      data-count={count} aria-label={words} title={words} onClick={() => openWindow({ kind: "update", at: mi.at, mods: null })}>
      <ChevronsUp size={16} aria-hidden />
      <span className="k-mi-all-words">{words}</span>
    </button>
  );
  return place === "bar" ? <span className="k-mods-act">{button}</span> : button;
}

export function UpdateNews({ mi }: { mi: ModInstall | null }) {
  const t = useT();
  const news = mi?.data.news.reduce((n, e) => n + e.changes.length + e.added.length, 0) ?? 0;
  if (!mi || !news) return null;
  return (
    <div className="k-mi-strip">
      <span role="status" data-testid="update-news">{t("modInstall.news", { count: news })}</span>
      <button type="button" className="k-link" data-testid="what-changed" onClick={() => openWindow({ kind: "history", at: mi.at })}>{t("modInstall.history.open")}</button>
    </div>
  );
}

/** "What changed" for the list's More menu, once anything was updated. */
export const historyItems = (mi: ModInstall | null, t: TFunction): MenuItem[] =>
  mi && mi.data.updates > 0 ? [{ label: t("modInstall.history.open"), sep: true, onSelect: () => openWindow({ kind: "history", at: mi.at }) }] : [];
