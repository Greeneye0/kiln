// Above the mod list: Update all, what went in by itself, and "What changed".
import { useT } from "../i18n";
import { Button } from "../ui";
import { openWindow } from "./flows";
import type { ModInstall } from "./useModInstall";

export function ListStrip({ mi }: { mi: ModInstall | null }) {
  const t = useT();
  if (!mi) return null;
  const count = mi.data.offered.length;
  const news = mi.data.news.reduce((n, e) => n + e.changes.length + e.added.length, 0);
  if (!count && !news && !mi.data.updates) return null;
  return (
    <div className="k-mi-strip" data-testid="update-strip">
      {news > 0 && <span className="k-mi-news" role="status" data-testid="update-news">{t("modInstall.news", { count: news })}</span>}
      {mi.data.updates > 0 && (
        <button type="button" className="k-link" data-testid="what-changed" onClick={() => openWindow({ kind: "history", at: mi.at })}>{t("modInstall.history.open")}</button>
      )}
      <span className="k-spacer" />
      {count > 0 && (
        <Button size="s" data-testid="update-all" onClick={() => openWindow({ kind: "update", at: mi.at, mods: null })}>{t("modInstall.updateAll", { count })}</Button>
      )}
    </div>
  );
}
