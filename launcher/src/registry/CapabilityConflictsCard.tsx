// The Conflicts page's list of abilities another module's hook keeps off (reason "conflict", Kiln 0.2.0-dev.32.38).
import { useLanguage, useT } from "../i18n";
import { Card } from "../ui";
import { featureDisplayName } from "../shell/partialMode";
import type { CapabilityConflict } from "./capabilityConflicts";
import "./registry.css";

/** Nothing when no ability is held by another module: the page shows no empty section for a clean start. `written` is the
 * capabilities file's own time, so a player sees which start the list is from. */
export function CapabilityConflictsCard({ rows, written }: { rows: CapabilityConflict[]; written?: string }) {
  const t = useT();
  const language = useLanguage();
  if (!rows.length) return null;
  const when = written && Number.isFinite(Date.parse(written)) ? new Date(written).toLocaleString(language) : "";
  return <Card title={t("capabilityConflicts.title")} sub={t("capabilityConflicts.sub")} data-testid="capability-conflicts">
    {when && <p className="registry-hint">{t("capabilityConflicts.asOf", { time: when })}</p>}
    {rows.map((x) => <article key={x.name} className="registry-line" data-testid="capability-conflict">
      <div className="registry-line-head"><strong>{featureDisplayName(x.name)}</strong><code>{x.name}</code></div>
      <p data-testid="capability-conflict-module">{x.module ? t("capabilityConflicts.changedBy", { module: x.module }) : x.text}</p>
      {x.symbol && <p className="k-mono registry-hint">{t("capabilityConflicts.symbol", { symbol: x.symbol })}</p>}
      {x.path && <p className="k-mono registry-hint">{t("capabilityConflicts.path", { path: x.path })}</p>}
    </article>)}
  </Card>;
}
