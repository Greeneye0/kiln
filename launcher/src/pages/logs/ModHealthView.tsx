// Logs > Kiln, Mod Health (kiln#344): what Play's Mod Health "N issues" counted, one item per issue (shell/modHealth.ts,
// the same list Play counts, from the same launch_state answer), each with the kiln.log lines behind it
// (`launch_health_log`: the error line and the lines under it, a stack trace dimmed). An issue no kiln.log line says
// shows what the start's record or the mod list says, and a failed or blocked mod links to its row in Mods. Opened by
// Play (`/logs?show=health`); Show full log or the chip's ✕ go back to the whole kiln.log.
import { useQuery } from "@tanstack/react-query";
import { X } from "lucide-react";
import { Fragment, useMemo } from "react";
import { Link, useNavigate } from "react-router-dom";
import * as api from "../../api/commands";
import type { GameInstall, HealthLogEntry } from "../../api/commands";
import { useLaunchState } from "../../api/hooks";
import { useT } from "../../i18n";
import { Button, EmptyState } from "../../ui";
import { useDoctorAttention } from "../../shell/doctorAttention";
import { healthIssues, type HealthIssue } from "../../shell/modHealth";
import { useMods } from "../../shell/useMods";
import "./health.css";

/** launch_health_log's entries per kind of line (launch.rs HEALTH_ENTRIES). */
const PER_KIND = 20;

export function ModHealthView({ game, onExit }: { game: GameInstall; onExit: () => void }) {
  const t = useT();
  const nav = useNavigate();
  const state = useLaunchState(game.id);
  const mods = useMods(game);
  const doctor = useDoctorAttention(game.id);
  const st = state.data;
  const log = st?.log ?? null;
  // exactly Play's list: the same launch_state answer and mod rows, whatever launch_health_log says or while it loads
  const issues = useMemo(() => healthIssues(st, mods.rows), [st, mods.rows]);
  const groups = useMemo(() => log?.groups ?? [], [log]);
  // each kind's lines that launch_state counted (its first ones in the file, PER_KIND at most)
  const shown = groups.reduce((n, g) => n + Math.min(g.count, PER_KIND), 0);
  const bootAt = st?.boot?.written ?? null;
  // the lines behind the count, read again when what this view shows changes (a new kind, or a kind's count while under
  // PER_KIND; not each repeat past it: kiln.log is read whole), the lines read before kept until then
  const detail = useQuery({
    queryKey: ["launch_health_log", game.id, bootAt, shown] as const,
    queryFn: () => api.launchHealthLog(game.id),
    enabled: !!st?.boot && groups.length > 0,
    placeholderData: (previous, query) => (query?.queryKey[1] === game.id && query?.queryKey[2] === bootAt ? previous : undefined),
  });
  const entries = useMemo(() => {
    const keep = new Map(groups.map((g) => [g.key, Math.min(g.count, PER_KIND)]));
    const by = new Map<string, HealthLogEntry[]>();
    for (const e of detail.data?.entries ?? []) {
      const list = by.get(e.key) ?? [];
      // a line logged since launch_state's count waits for it, as Play's number does
      if (list.length < (keep.get(e.key) ?? 0)) by.set(e.key, [...list, e]);
    }
    return by;
  }, [detail.data, groups]);
  const blockedOnly = issues.length > 0 && issues.every((i) => i.kind === "blocked");
  const otherStart = !!st?.boot && !log;
  return (
    <div className="k-health" data-testid="mod-health">
      <div className="k-console-bar k-health-bar" role="status">
        <span className="k-chip k-health-chip" data-testid="mod-health-chip">
          {blockedOnly ? t("logs.health.chipBlocked", { count: issues.length }) : t("logs.health.chip", { count: issues.length })}
          <button type="button" aria-label={t("logs.health.exit")} title={t("logs.health.exit")} onClick={onExit}><X size={12} aria-hidden /></button>
        </span>
        <Button size="s" onClick={onExit}>{t("logs.health.showFull")}</Button>
        {doctor > 0 && <Button size="s" onClick={() => nav("/doctor")}>{t("logs.health.doctor")}</Button>}
      </div>
      {otherStart && issues.length > 0 && <p className="k-health-note">{t("logs.health.otherStart")}</p>}
      {groups.length > 0 && detail.data?.truncated && <p className="k-health-note">{t("logs.health.truncated")}</p>}
      {state.isLoading ? null : issues.length === 0 ? (
        <EmptyState title={t("logs.health.emptyTitle")} hint={otherStart ? t("logs.health.otherStart") : t("logs.health.emptyHint")} />
      ) : (
        <ol className="k-health-list k-scroll" aria-label={t("logs.health.label")}>
          {issues.map((i) => <Issue key={i.key} issue={i} lines={i.logKeys.flatMap((k) => entries.get(k) ?? []).sort((a, b) => a.line - b.line)} />)}
        </ol>
      )}
    </div>
  );
}

function Issue({ issue: i, lines }: { issue: HealthIssue; lines: HealthLogEntry[] }) {
  const t = useT();
  const f = i.failure;
  return (
    <li className="k-health-issue" data-kind={i.kind} data-testid="mod-health-issue">
      <div className="k-health-head">
        <i className={`k-health-dot ${i.tone}`} aria-hidden />
        <span className="k-health-title" title={i.title}>{i.title}</span>
        {i.times > 1 && <span className="k-health-times">{t("logs.health.times", { count: i.times })}</span>}
      </div>
      {/* a failed mod's plain cause, why a mod will not run; an error line says itself in its lines below */}
      {i.kind !== "log" && i.detail !== i.title && <div className="k-health-detail">{i.detail}</div>}
      {lines.length > 0 ? (
        <div className="k-health-log" role="group" aria-label={t("logs.health.lines")}>
          {lines.map((e) => (
            <Fragment key={e.line}>
              <div className="k-log-line l-err" data-testid="mod-health-line" title={t("logs.health.lineTip", { line: e.line })}>
                <span className="ln">{e.line}</span>{e.text}
              </div>
              {e.more.map((m, n) => <div key={n} className="k-log-line k-health-more">{m}</div>)}
            </Fragment>
          ))}
        </div>
      ) : (
        <div className="k-health-summary" data-testid="mod-health-summary">
          {f && <span className="k-mono">{f.sourceName} · {f.id}{f.reason ? ` · ${f.reason}` : ""}</span>}
          {i.kind === "log" && <span className="k-mono">{i.detail}</span>}
          <span className="k-muted">{i.source === "list" ? t("logs.health.fromList") : i.source === "log" ? t("logs.health.fromLog") : t("logs.health.fromStart")}</span>
        </div>
      )}
      {i.modKey && <Link className="k-link k-health-mods" to={`/?inspect=${encodeURIComponent(i.modKey)}`}>{t("logs.health.showInMods")}</Link>}
    </li>
  );
}
