// The strip of mods that did not start at the last start (shell/startFailures.ts says when and with which words):
// a warn Banner like the Play page's others, with Logs and OK (HadToRegister 2026-12-01: "Dismiss" read unclear here; OK
// hides it for that start, as Dismiss did). Logs opens on Mod Health's issues (kiln#344): these mods and their log lines.
import { useNavigate } from "react-router-dom";
import type { StartFailure } from "../api/commands";
import { useT } from "../i18n";
import { Banner, Button } from "../ui";
import { dismissStart, noticeRows } from "./startFailures";

export function ModStartNotice({ gameId, startKey, failed, nameOf }: {
  gameId: string;
  startKey: string;
  failed: StartFailure[];
  nameOf: (f: StartFailure) => string | null | undefined;
}) {
  const t = useT();
  const nav = useNavigate();
  const rows = noticeRows(failed, nameOf);
  const more = failed.length - rows.length;
  return (
    <Banner tone="warn" title={t("play.modStart.title", { count: failed.length })} actions={<>
      <Button size="s" onClick={() => nav("/logs?show=health")}>{t("play.modStart.logs")}</Button>
      <button type="button" className="k-link" data-testid="mod-start-dismiss" onClick={() => dismissStart(gameId, startKey)}>{t("common.ok")}</button>
    </>}>
      <ul className="k-modstart" aria-label={t("play.modStart.label")} data-testid="mod-start-notice">
        {rows.map((r) => (
          <li key={r.key} title={r.title}>
            <span className="k-modstart-name">{r.name}</span>
            <span className="k-modstart-why">{r.line}</span>
          </li>
        ))}
        {more > 0 && <li className="k-modstart-more">{t("play.modStart.more", { count: more })}</li>}
      </ul>
    </Banner>
  );
}
