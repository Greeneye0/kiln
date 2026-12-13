// Kiln Doctor's "Servers on this PC" (0.2.0-dev.33; doctor_servers / doctor_server_repair; docs/kiln/launcher/doctor.md):
// each dedicated server this launcher runs here with SteamCMD's files is compared with SteamCMD's record (sizes only).
// When files differ, Fix runs SteamCMD's check of the files (app_update 2278520 validate: what the server's Update runs)
// as a server flow, with its progress here and in the server's activity, then checks again. A running server is never
// touched: the row offers the server's own Stop first, with its own confirm. The confirm names the server and its folder
// and says what Kiln copies first (its own files next to the server program) or that nothing needs a copy. Kiln is not
// installed again here; when SteamCMD's check took or replaced Kiln's files, the row says so and opens the server's
// page, where "Install Kiln" is.
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useState } from "react";
import { useNavigate } from "react-router-dom";
import * as api from "../../api/commands";
import type { DoctorServerCheck, DoctorServerRepair } from "../../api/commands";
import { hasKey, useT } from "../../i18n";
import { Button, Card, Modal, ProgressBar, Spinner, StatusPill, errorText, fmtAgo, fmtBytes, type Tone } from "../../ui";
import { runFlow, useServerFlow, type FlowSpec } from "../servers/serverActions";
import { stopServer } from "../servers/serverFlows";

export const doctorServersKey = ["doctor_servers"] as const;

const STATE_TONE: Record<DoctorServerCheck["state"], Tone> = { ok: "ok", differs: "err", unknown: "warn" };
const REPAIR_STEP = "doctor-validate";

export function ServersSection() {
  const t = useT();
  const q = useQuery({ queryKey: doctorServersKey, queryFn: api.doctorServers, retry: false, refetchOnWindowFocus: false });
  const list = q.data ?? [];
  if (q.isLoading || (!q.error && list.length === 0)) return null;
  return (
    <Card data-doctor-section="servers" title={t("doctor.servers.title")} sub={t("doctor.servers.sub")}
      actions={<Button onClick={() => void q.refetch()} disabled={q.isFetching}>{q.isFetching ? <Spinner /> : null} {t("doctor.servers.again")}</Button>}>
      {q.error ? <p className="k-muted" style={{ margin: 0 }}>{errorText(q.error)}</p> : (
        <ul style={{ listStyle: "none", margin: 0, padding: 0, display: "grid", gap: 14 }} aria-label={t("doctor.servers.title")}>
          {list.map((s) => <ServerRow key={JSON.stringify([s.serverId, s.token, s.running])} s={s} />)}
        </ul>
      )}
    </Card>
  );
}

function ServerRow({ s }: { s: DoctorServerCheck }) {
  const t = useT();
  const qc = useQueryClient();
  const navigate = useNavigate();
  const flow = useServerFlow(s.serverId);
  const busy = flow?.state === "running";
  const mine = flow?.steps[0]?.key === REPAIR_STEP ? flow : undefined;
  const [ask, setAsk] = useState<"fix" | "stop" | null>(null);
  const recheck = () => qc.invalidateQueries({ queryKey: doctorServersKey });

  const stop = async () => {
    setAsk(null);
    await stopServer(qc, s.serverId, s.name);
    await recheck();
  };
  const fix = async () => {
    setAsk(null);
    const spec: FlowSpec<DoctorServerRepair> = {
      kind: "update",
      title: t("doctor.servers.flowTitle", { name: s.name }),
      steps: [{ key: REPAIR_STEP, label: t("doctor.servers.step"), run: () => api.doctorServerRepair(s.serverId, s.token), phase: "updating" }],
      done: t("doctor.servers.flowDone", { name: s.name }),
      detail: (r) => {
        const message = r.record.state === "failed"
          ? r.after.count ? t("doctor.servers.stillDiffers", { count: r.after.count }) : t("doctor.servers.unfinished")
          : r.record.state === "waiting" ? t("doctor.servers.waiting") : t("doctor.servers.fixedOk");
        const detail = r.kilnFilesMissing ? message + " " + t("doctor.servers.kilnMissing") : message;
        if (r.record.state === "failed") throw { code: "conflict", message: detail };
        return detail;
      },
    };
    await runFlow(qc, s.serverId, spec);
    await recheck();
  };

  const state = t(`doctor.servers.state.${s.state}`, { count: s.count });
  const step = mine?.steps[0];
  const lastLine = step?.lines[step.lines.length - 1]?.text;
  const result = step?.result as DoctorServerRepair | undefined;
  const kilnMissing = result?.kilnFilesMissing;
  // A later scan can resolve Waiting or find a newer repair. Prefer its state to an old flow message.
  const superseded = !!s.last && !!result && (s.last.id !== result.record.id || s.last.state !== result.record.state);
  return (
    <li data-server={s.serverId} data-server-state={s.state} data-running={s.running ? "" : undefined} className="k-stack" style={{ gap: 6 }}>
      <div style={{ display: "flex", gap: 10, alignItems: "center", flexWrap: "wrap" }}>
        <StatusPill tone={STATE_TONE[s.state]}>{state}</StatusPill>
        <strong style={{ flex: 1 }}>{s.name}</strong>
        {s.state !== "ok" && !!s.token && (s.running
          ? <Button disabled={busy} onClick={() => setAsk("stop")} aria-label={t("doctor.servers.stopAria", { name: s.name })}>{t("doctor.servers.stop")}</Button>
          : <Button variant="primary" disabled={busy} onClick={() => setAsk("fix")} aria-label={t("doctor.servers.fixAria", { name: s.name })}>
              {busy && mine ? <Spinner /> : t("doctor.fix")}
            </Button>)}
      </div>
      {!s.token && <p className="k-tone-err" style={{ margin: 0 }}>{t("doctor.servers.unsafeBackup")}</p>}
      {s.state === "differs" && <p style={{ margin: 0 }}>{s.count ? t("doctor.servers.differs", { count: s.count }) : t("doctor.servers.unfinished")}</p>}
      {s.state === "unknown" && <p style={{ margin: 0 }}>{t("doctor.servers.unknown")}</p>}
      {s.files.length > 0 && (
        <ul className="k-muted" style={{ margin: 0, paddingLeft: 20 }} aria-label={t("doctor.servers.filesLabel", { name: s.name })}>
          {s.files.map((f) => <li key={f.path}>{f.size == null
            ? t("doctor.servers.fileMissing", { file: f.path })
            : t("doctor.servers.fileSize", { file: f.path, size: fmtBytes(f.size), steam: fmtBytes(f.steamSize) })}</li>)}
          {s.count > s.files.length && <li>{t("doctor.servers.more", { count: s.count - s.files.length })}</li>}
        </ul>
      )}
      {s.running && !!s.token && s.state !== "ok" && <p className="k-muted" style={{ margin: 0 }}>{t("doctor.servers.runningHint")}</p>}
      {mine && mine.state === "running" && (
        <div data-server-progress style={{ display: "grid", gap: 4 }}>
          <ProgressBar value={step?.progress} />
          {lastLine && <span className="k-muted">{lastLine}</span>}
        </div>
      )}
      {mine && mine.state !== "running" && !superseded && (
        <p data-server-result={mine.state} className={mine.state === "done" ? "" : "k-tone-err"} style={{ margin: 0 }}>
          {mine.state === "done" ? [mine.doneText, mine.detail].filter(Boolean).join(" ") : mine.error?.message ?? t("doctor.servers.canceled")}
        </p>
      )}
      {kilnMissing && <div><Button onClick={() => navigate(`/servers/${encodeURIComponent(s.serverId)}`)}>{t("doctor.servers.openServer")}</Button></div>}
      {s.last && (!mine || superseded) && (
        <p className="k-muted" style={{ margin: 0 }} data-server-last={s.last.state}>
          {t("doctor.servers.last", { state: hasKey(`doctor.state.${s.last.state}`) ? t(`doctor.state.${s.last.state}`) : s.last.state, ago: fmtAgo(s.last.at) })}
        </p>
      )}
      <Modal open={ask === "fix"} onClose={() => setAsk(null)} title={t("doctor.servers.fixTitle", { name: s.name })}
        footer={<>
          <Button onClick={() => setAsk(null)}>{t("doctor.confirm.cancel")}</Button>
          <Button variant="primary" data-autofocus onClick={() => void fix()}>{t("doctor.confirm.yes")}</Button>
        </>}>
        <div className="k-stack" style={{ gap: 10 }} data-server-confirm={s.serverId}>
          <ul style={{ margin: 0, paddingLeft: 20 }} aria-label={t("doctor.confirm.listLabel")}>
            <li>{t("doctor.servers.change", { name: s.name })}</li>
          </ul>
          <p className="k-muted" style={{ margin: 0, overflowWrap: "anywhere" }} data-server-dir>{t("doctor.servers.folder", { dir: s.dir })}</p>
          {s.kept.length > 0 ? (
            <div data-server-backup>
              <p style={{ margin: 0 }}>{t("doctor.servers.backup")}</p>
              <ul className="k-muted" style={{ margin: 0, paddingLeft: 20 }} aria-label={t("doctor.servers.backupLabel")}>
                {s.kept.map((f) => <li key={f}><code>{f}</code></li>)}
              </ul>
            </div>
          ) : <p className="k-muted" style={{ margin: 0 }} data-server-backup="none">{t("doctor.servers.noBackup")}</p>}
          {(s.dataMods || s.state === "unknown") && <p className="k-muted" style={{ margin: 0 }} data-server-data-mods>{t("doctor.servers.dataMods")}</p>}
          <p className="k-muted" style={{ margin: 0 }}>{t("doctor.servers.keeps")}</p>
          <p className="k-muted" style={{ margin: 0 }}>{t("doctor.servers.kilnNote")}</p>
        </div>
      </Modal>
      <Modal open={ask === "stop"} onClose={() => setAsk(null)} title={t("doctor.servers.stopTitle", { name: s.name })}
        footer={<>
          <Button data-autofocus onClick={() => setAsk(null)}>{t("doctor.confirm.cancel")}</Button>
          <Button variant="danger" onClick={() => void stop()}>{t("doctor.servers.stopYes")}</Button>
        </>}>
        <p style={{ margin: 0 }}>{t("doctor.servers.stopText", { name: s.name })}</p>
      </Modal>
    </li>
  );
}
