// /doctor: Kiln Doctor (kiln_manage::doctor; docs/kiln/launcher/doctor.md). It checks the game for the problems past
// support cases had and offers the fix for each: never without the player's yes. A finding says what is wrong in plain
// words; its button runs the fix after a confirm that lists what changes. Kiln Doctor's own repairs (Steam's file check,
// setting another loader aside, switching off a chain-load line to a missing file) run through doctor_repair and can be
// undone for loader changes. A verified EML repair retains the replaced file. Open other repairs on their existing pages. While Steam checks
// the files, the page looks again every 15 seconds.
// 0.2.0-dev.33: `?fix=<finding>` (the quick check before Play's Fix) opens that finding's confirm. Below the findings:
// "Restore the game's data" (checked only on the player's button), the servers on this PC (SteamCMD's check of their
// files) and the Windows settings an administrator changes (pages/doctor/).
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { lazy, Suspense, useEffect, useState } from "react";
import { useNavigate, useSearchParams } from "react-router-dom";
import * as api from "../api/commands";
import type { DoctorChange, DoctorFinding, DoctorRecord, DoctorScan, GameInstall } from "../api/commands";
import { useGame, usePoll } from "../api/hooks";
import { useT, hasKey, type TFunction } from "../i18n";
import { RestoreDataSection } from "./doctor/RestoreDataSection";
import { doctorAdminKey, WindowsSection } from "./doctor/WindowsSection";
import { doctorSteps, doctorWords as words } from "./doctor/words";

// the servers part loads with the server flows it runs (as the server pages do): a failure there stays there
const ServersSection = lazy(() => import("./doctor/ServersSection").then((m) => ({ default: m.ServersSection })));
import { Banner, Button, Card, EmptyState, Modal, Page, PageHeader, Skeleton, Spinner, StatusPill, errorText, fmtAgo, toast, type Tone } from "../ui";

export const doctorKey = (gameId: string) => ["doctor_scan", gameId] as const;

export default function DoctorPage() {
  const t = useT();
  const { game, loading, error } = useGame();
  if (loading) return <Page><Skeleton lines={4} /></Page>;
  if (error) return <Page><EmptyState title={t("doctor.unreadable")} hint={errorText(error)} /></Page>;
  if (!game) return <Page><PageHeader title={t("doctor.title")} sub={t("doctor.noGame")} /><Suspense fallback={<Spinner />}><ServersSection /></Suspense></Page>;
  return <DoctorFor key={game.id} game={game} />;
}

const TONE: Record<DoctorFinding["level"], Tone> = { problem: "err", warning: "warn", info: "info" };
const STATE_TONE: Record<DoctorRecord["state"], Tone> = { done: "ok", waiting: "warn", failed: "err", undone: "idle" };

const HKCU_LAYERS_KEY = "HKCU\\Software\\Microsoft\\Windows NT\\CurrentVersion\\AppCompatFlags\\Layers";

/** One change of a fix, for its confirm. */
function changeLine(t: TFunction, c: DoctorChange): string {
  switch (c.op) {
    case "restore-eml": return t("mcpConfirm.line.doctorRestoreEml", { file: c.path, backupFile: c.to ?? "" });
    case "move": return t("doctor.change.move", { file: c.path });
    case "switch-off": return t("doctor.change.switchOff", { line: c.line ?? "" });
    case "steam-verify": return t("doctor.change.steamVerify");
    case "install": return t("doctor.change.install", { version: c.to ?? "" });
    case "registry-value":
      return c.to
        ? t("doctor.admin.changeValue", { name: c.path, key: HKCU_LAYERS_KEY, from: c.line ?? "", to: c.to })
        : t("doctor.admin.removeValue", { name: c.path, key: HKCU_LAYERS_KEY, value: c.line ?? "" });
  }
}

function DoctorFor({ game }: { game: GameInstall }) {
  const t = useT();
  const qc = useQueryClient();
  const navigate = useNavigate();
  const poll = usePoll(15000);
  // while Steam checks the game's files (a "waiting" repair), look again every 15 seconds
  const scan = useQuery({ queryKey: doctorKey(game.id), queryFn: () => api.doctorScan(game.id), retry: false,
    refetchInterval: (q) => (q.state.data?.history.some((r) => r.state === "waiting") ? poll : false) });
  const data: DoctorScan | undefined = scan.data;
  const [asking, setAsking] = useState<DoctorFinding | null>(null);
  const [busy, setBusy] = useState<string | null>(null);
  const [undoing, setUndoing] = useState<DoctorRecord | null>(null);
  const recheck = () => qc.invalidateQueries({ queryKey: doctorKey(game.id) });
  // `?fix=<finding>`: the quick check before Play sent the player here for this fix; its confirm opens once
  const [params, setParams] = useSearchParams();
  const wanted = params.get("fix");
  const requestedGame = params.get("game");
  const { refetch } = scan;
  useEffect(() => {
    if (!wanted) return;
    let current = true;
    // Only a successful scan for this request can supply a confirm. Cached data may predate Play.
    void refetch().then(({ isSuccess, data: fresh }) => {
      if (!current) return;
      setParams((p) => { p.delete("fix"); p.delete("game"); return p; }, { replace: true });
      if (!isSuccess || !fresh || fresh.gameId !== game.id || (requestedGame && requestedGame !== game.id)) return;
      const f = fresh.findings.find((x) => x.id === wanted);
      if (!f) { toast.info(t("doctor.quick.gone")); return; }
      if (f.fix?.kind === "doctor" && f.fix.token && !f.fix.blocked) setAsking(f);
      else document.querySelector(`[data-finding="${CSS.escape(f.id)}"]`)?.scrollIntoView({ block: "center" });
    });
    return () => { current = false; };
  }, [wanted, requestedGame, game.id, refetch, setParams, t]);

  // Only Doctor-owned fixes reach this dialog.
  const run = async (f: DoctorFinding) => {
    const fix = f.fix!;
    setBusy(f.id);
    try {
      if (fix.kind === "doctor") {
        const rec = await api.doctorRepair(game.id, f.id, fix.token);
        if (rec.state === "waiting") toast.info(t("doctor.toast.waiting"));
        else toast.ok(t("doctor.toast.done"));
      }
    } catch (e) {
      toast.error(api.toKilnError(e));
    } finally {
      setBusy(null);
      setAsking(null);
      await recheck();
    }
  };

  const undo = async (r: DoctorRecord) => {
    setBusy(r.id);
    try {
      await api.doctorUndo(game.id, r.id);
      toast.ok(t("doctor.toast.undone"));
    } catch (e) {
      toast.error(api.toKilnError(e));
    } finally {
      setBusy(null);
      setUndoing(null);
      await recheck();
    }
  };

  const hasAllUsersCompat = (data?.findings ?? []).some((f) => f.id === "compat-layers-all-users");
  const adminScan = useQuery({
    queryKey: doctorAdminKey(game.id),
    queryFn: () => api.doctorAdminScan(game.id),
    enabled: hasAllUsersCompat,
    retry: false,
    refetchOnWindowFocus: false,
  });
  const canOpenWindowsSettings = !!adminScan.data?.supported;

  const fixButton = (f: DoctorFinding) => {
    const fix = f.fix;
    if (!fix) return null;
    if (fix.kind === "advice") {
      if (f.id === "compat-layers-all-users" && canOpenWindowsSettings) {
        return (
          <Button onClick={() => {
            const target = document.querySelector<HTMLElement>('[data-admin-finding="appcompat-layer"]')
              ?? document.querySelector<HTMLElement>('[data-doctor-section="windows"]');
            target?.scrollIntoView({ behavior: "smooth", block: "center" });
            target?.querySelector<HTMLButtonElement>("button")?.focus();
          }}>{t("doctor.openWindowsSettings")}</Button>
        );
      }
      return null;
    }
    if (fix.kind !== "doctor") {
      if (fix.kind === "page") return <Button data-menu-action="" onClick={() => navigate(fix.page ?? "/")}>{t("doctor.openPlay")}</Button>;
      const to = fix.kind === "runtime-update" ? "/runtime" : `/runtime?repair=1&game=${encodeURIComponent(game.id)}`;
      return <Button data-menu-action="" onClick={() => navigate(to)}>{t("doctor.openRuntime")}</Button>;
    }
    return (
      <Button variant="primary" data-menu-action={t("doctor.fix")} title={fix.blocked ?? undefined} disabled={!!fix.blocked || busy !== null} onClick={() => setAsking(f)} aria-label={t("doctor.fixAria", { title: words(t, f).title })}>
        {busy === f.id ? <Spinner /> : t("doctor.fix")}
      </Button>
    );
  };

  const findings = data?.findings ?? [];
  const problems = findings.filter((f) => f.level === "problem").length;
  const partial = !!data?.skipped.length;
  const blocked = !!data?.gameRunning || !!data?.steamUpdating;
  const sub = scan.isLoading ? t("doctor.checking") : data
    ? (findings.length ? t("doctor.sub.found", { count: findings.length }) : partial ? t("doctor.partial") : t("doctor.sub.clean")) + " " + t("doctor.sub.checked", { ago: fmtAgo(data.at) })
    : "";
  const actions = (
    <Button onClick={recheck} disabled={scan.isFetching} aria-label={t("doctor.checkAgain")}>
      {scan.isFetching ? <Spinner /> : null} {t("doctor.checkAgain")}
    </Button>
  );
  const asked = asking?.fix;
  return (
    <Page>
      <PageHeader title={t("doctor.title")} sub={sub} actions={actions} />
      {data?.gameRunning && <Banner tone="warn" title={t("doctor.running.title")}>{t("doctor.running.text")}</Banner>}
      {data?.steamUpdating && <Banner tone="warn" title={t("doctor.steamBusy.title")}>{t("doctor.steamBusy.text")}</Banner>}
      {scan.error ? <EmptyState title={t("doctor.unreadable")} hint={errorText(scan.error)} /> : scan.isLoading ? <Skeleton lines={4} /> : (
        <div className="k-stack" style={{ gap: 14 }} data-testid="doctor-findings" data-problems={problems}>
          {findings.length === 0 && !partial ? (
            <EmptyState title={t("doctor.clean.title")} hint={t("doctor.clean.hint")} />
          ) : findings.map((f) => {
            const w = words(t, f);
            return (
              <Card key={f.id} data-finding={f.id} data-menu-row="" title={<span style={{ display: "inline-flex", gap: 10, alignItems: "center" }}>
                <StatusPill tone={TONE[f.level]}>{t(`doctor.level.${f.level}`)}</StatusPill>{w.title}</span>} actions={fixButton(f)}>
                <p style={{ margin: 0, overflowWrap: "anywhere" }}>{w.text}</p>
                {f.fix?.kind === "advice" && f.fix.steps.length > 0 && (
                  <ol className="k-doctor-steps" style={{ margin: "10px 0 0", paddingLeft: 22 }}>
                    {doctorSteps(t, f).map((s, i) => <li key={i}>{s}</li>)}
                  </ol>
                )}
                {f.fix?.blocked && <p className="k-muted" style={{ margin: "8px 0 0" }}>{t("doctor.blocked", { why: f.fix.blocked })}</p>}
              </Card>
            );
          })}
          {data && data.skipped.length > 0 && (
            <ul className="k-muted" style={{ margin: 0, paddingLeft: 18 }} aria-label={t("doctor.skippedLabel")}>
              {data.skipped.map((s, i) => <li key={i}>{s}</li>)}
            </ul>
          )}
          {data && data.history.length > 0 && <History t={t} history={data.history} blocked={blocked} busy={busy} onUndo={setUndoing} />}
        </div>
      )}
      <div className="k-stack" style={{ gap: 14, marginTop: 14 }}>
        <RestoreDataSection key={game.id} gameId={game.id} />
        <WindowsSection gameId={game.id} />
        <Suspense fallback={null}><ServersSection /></Suspense>
      </div>
      <Modal open={!!asking} onClose={() => busy === null && setAsking(null)} locked={busy !== null} title={asking ? words(t, asking).title : ""}
        footer={<>
          <Button data-autofocus onClick={() => setAsking(null)} disabled={busy !== null}>{t("doctor.confirm.cancel")}</Button>
          <Button variant="primary" disabled={blocked || busy !== null} onClick={() => asking && run(asking)}>
            {busy !== null ? <><Spinner /> {t("doctor.confirm.working")}</> : t("doctor.confirm.yes")}
          </Button>
        </>}>
        {asking && asked && (
          <div className="k-stack" style={{ gap: 10 }}>
            <p style={{ margin: 0, overflowWrap: "anywhere" }}>{t("doctor.confirm.lead", { path: game.path })}</p>
            <ul style={{ margin: 0, paddingLeft: 20, overflowWrap: "anywhere" }} aria-label={t("doctor.confirm.listLabel")}>
              {asked.changes.map((c, i) => <li key={i}>{changeLine(t, c)}</li>)}
              {asking.args.onlyThere && <li>{t("doctor.change.onlyThere", { names: asking.args.onlyThere })}</li>}
            </ul>
            <p className="k-muted" style={{ margin: 0 }}>
              {asked.action === "repair-eml" ? t("doctor.confirm.repairEml") : asked.undo ? t("doctor.confirm.undo") : t("doctor.confirm.noFiles")}
            </p>
            {asked.gameClosed && <p className="k-muted" style={{ margin: 0 }}>{t("doctor.confirm.gameClosed")}</p>}
          </div>
        )}
      </Modal>
      <Modal open={!!undoing} onClose={() => busy === null && setUndoing(null)} locked={busy !== null} title={t("doctor.undo.title")}
        footer={<>
          <Button data-autofocus onClick={() => setUndoing(null)} disabled={busy !== null}>{t("doctor.confirm.cancel")}</Button>
          <Button variant="primary" disabled={blocked || busy !== null} onClick={() => undoing && undo(undoing)}>
            {busy !== null ? <><Spinner /> {t("doctor.confirm.working")}</> : t("doctor.undo.yes")}
          </Button>
        </>}>
        {undoing && (
          <ul style={{ margin: 0, paddingLeft: 20, overflowWrap: "anywhere" }}>
            <li>{t("doctor.confirm.lead", { path: game.path })}</li>
            {(undoing.files ?? []).map((m) => <li key={m.from}>{t("doctor.undo.file", { file: m.from })}</li>)}
            {undoing.changes.filter((c) => c.op === "switch-off").map((c) =>
              <li key={c.line}>{t("doctor.undo.chain", { line: c.line ?? "" })}</li>)}
            {undoing.changes.filter((c) => c.op === "registry-value").map((c) =>
              <li key={c.path}>{t("doctor.admin.putBack", { name: c.path, key: HKCU_LAYERS_KEY, value: c.line ?? "" })}</li>)}
          </ul>
        )}
      </Modal>
    </Page>
  );
}

function History({ t, history, blocked, busy, onUndo }: { t: TFunction; blocked: boolean; history: DoctorRecord[]; busy: string | null; onUndo: (r: DoctorRecord) => void }) {
  return (
    <Card title={t("doctor.history.title")} sub={t("doctor.history.sub")}>
      <ul className="k-doctor-history" style={{ listStyle: "none", margin: 0, padding: 0, display: "grid", gap: 10 }} aria-label={t("doctor.history.title")}>
        {history.map((r) => (
          <li key={r.id} data-record={r.id} style={{ display: "flex", gap: 10, alignItems: "center" }}>
            <StatusPill tone={STATE_TONE[r.state]}>{t(`doctor.state.${r.state}`)}</StatusPill>
            <span style={{ flex: 1 }}>
              {hasKey(`doctor.action.${r.action}`) ? t(`doctor.action.${r.action}`) : r.action}
              <span className="k-muted"> · {fmtAgo(r.at)}{r.by === "mcp" ? ` · ${t("doctor.history.byAssistant")}` : ""}</span>
              {r.action === "repair-eml" && r.files?.[0] && <span style={{ overflowWrap: "anywhere" }}> · {r.files[0].backup}</span>}
              {r.error && <span className="k-muted"> · {r.error}</span>}
            </span>
            {api.doctorCanUndo(r) && (
              <Button size="s" disabled={blocked || busy !== null} onClick={() => onUndo(r)} aria-label={t("doctor.history.undoAria", { when: fmtAgo(r.at) })}>
                {busy === r.id ? <Spinner /> : t("doctor.history.undo")}
              </Button>
            )}
          </li>
        ))}
      </ul>
    </Card>
  );
}
