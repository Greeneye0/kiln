// Mod updates on a server's Mods page. A server stands where a profile does, so its rows use the profile's button,
// window, "What changed" and words (RowUpdate.tsx, UpdateWindow.tsx, HistoryWindow.tsx). Here is what only a server
// has: the strip above the list (Update all, what waits for a restart, what the last start loaded, the server's own
// automatic switch), a row's "Live at the next restart", and the question about settings when going back.
import { useQuery, useQueryClient, type QueryClient } from "@tanstack/react-query";
import { useMemo, useState, type ReactNode } from "react";
import type { ServerId } from "../api/commands";
import { useDistribution, useGame } from "../api/hooks";
import { useT } from "../i18n";
import { useModUpdates } from "../shell/modUpdates";
import { Button, Toggle, toast } from "../ui";
import * as api from "./api";
import { keyOf, type Problem, type Rows, type ServerEntry } from "./api";
import { closeWindow, goBack, openWindow, refresh, ROWS_KEY, setChoice, useModInstallStore, type Win } from "./flows";
import { Frame } from "./Frame";
import { handTaken, namesOf, serverGoBackNow, takeBack, useServerHandOver } from "./onServer";
import { RowUpdate, rowSays } from "./RowUpdate";
import { modInstallOf, type ModInstall, type RowMod } from "./useModInstall";
import { serverError, serverSays } from "./words";
import "./style.css";

const NONE: Rows = { offered: [], blocked: [], packs: [], goBack: [], queued: [], waiting: [], choices: { automatic: false, sharedToo: false, servers: [], mods: {} },
  trouble: null, updates: 0, news: [] };

/** What the server's Mods page knows about updates: `rows` as it lists them, `state`: the server's run state, so the
 *  answer is read again after a start. Null: this build installs none, or no check has answered. */
export function useServerModInstall(server: ServerId, rows: readonly RowMod[], state?: string | null): ModInstall | null {
  const t = useT();
  const qc = useQueryClient();
  const dist = useDistribution();
  const updates = useModUpdates();
  const gameId = useGame().game?.id ?? "";
  const profile = api.serverProfile(server);
  const versions = useMemo(() => rows.map((r) => (r.entry ? `${r.kind}/${r.id}@${r.entry.version}` : "")).join(" "), [rows]);
  const on = dist === "direct" && !!updates.data;
  const q = useQuery({
    queryKey: [ROWS_KEY, gameId, profile, updates.dataUpdatedAt, versions, state ?? ""],
    queryFn: () => api.rows(gameId, profile),
    enabled: on,
    placeholderData: (previous, query) => (query?.queryKey[2] === profile ? previous : undefined),
    // a server also starts without the launcher (its own host, its console): what waits, or a server that did not
    // answer, is looked at again. (One on another computer is asked over the network: not without a reason.)
    refetchInterval: (query) => (query.state.data?.server?.pending.length || query.state.data?.server?.problem ? 60_000 : false),
    retry: false,
  });
  const busy = useModInstallStore((s) => s.busy);
  const report = updates.data;
  const answered = q.data;
  return useMemo(() => {
    if (!on) return null;
    const got = answered ?? NONE;
    const has = new Set(rows.map((r) => `${r.kind}/${r.id}@${r.entry?.version}`));
    // ("Go back" only while the version that update brought is still there; and the page's own switch stands where
    // a profile's main switch does)
    const data: Rows = { ...got, goBack: got.goBack.filter((g) => has.has(`${keyOf(g)}@${g.to}`)),
      choices: { ...got.choices, automatic: got.server?.canAuto ? got.server.auto : true } };
    return modInstallOf({ gameId, profile, flush: async () => true }, data, report, busy, rows, qc, t, (o, e) => o.from.version === e.version);
  }, [on, answered, report, busy, rows, gameId, profile, qc, t]);
}

/** After a start: what did not load, of `of` mods, and under it what the server says about each (its own text, in
 *  English). */
export function NotLoaded({ problems, of }: { problems: Problem[]; of: number }) {
  const t = useT();
  return (
    <div className="k-mi-said">
      <p className="k-mi-note warn" role="status">{t(problems.length < of ? "modInstall.server.half" : "modInstall.server.noneLoaded", { names: problems.map((p) => p.name).join(", ") })}</p>
      {problems.filter((p) => p.why).map((p) => <p key={p.name} className="k-hint" data-testid="server-why">{t("modInstall.server.says", { name: p.name, why: p.why })}</p>)}
    </div>
  );
}

/** After a start: what loaded, what went, and what the server says nothing about. */
function Loaded({ e }: { e: ServerEntry }) {
  const t = useT();
  const loaded = e.mods.filter((m) => !m.removed && !e.quiet.includes(m.name));
  const quiet = e.mods.filter((m) => !m.removed && e.quiet.includes(m.name));
  const gone = e.mods.filter((m) => m.removed);
  return (
    <div className="k-mi-said" role="status">
      {loaded.length > 0 && <p>{t("modInstall.server.loaded", { names: namesOf(loaded) })}</p>}
      {quiet.length > 0 && <p>{t("modInstall.server.quiet", { names: namesOf(quiet) })}</p>}
      {gone.length > 0 && <p>{t("modInstall.undo.leaves", { names: namesOf(gone) })}</p>}
    </div>
  );
}

/** Above the server's list. Nothing to say: nothing is drawn. */
export function ServerUpdates({ mi }: { mi: ModInstall | null }) {
  const t = useT();
  const qc = useQueryClient();
  const [busy, setBusy] = useState<number | null>(null);
  const server = mi?.data.server;
  if (!mi || !server) return null;
  const problem = server.problem && serverSays(t, server.problem);
  if (!mi.count && !mi.data.updates && !server.canAuto && !problem && !server.pending.length && !server.report.length) return null;
  const run = (id: number, f: () => Promise<unknown>) => {
    setBusy(id);
    void f().finally(() => setBusy(null));
  };
  const read = async (e: ServerEntry) => {
    try {
      await api.serverTold(server.id, [e.id]);
    } catch (error) {
      toast.error(serverError(t, error));
    }
    await refresh(qc, mi.at.profile).catch(() => {});
  };
  return (
    <div className="k-mi k-mi-server" data-testid="server-updates">
      {(mi.count > 0 || mi.data.updates > 0 || server.canAuto) && (
        <div className="k-mi-server-line">
          {mi.count > 0 && (
            <Button size="s" variant="primary" data-testid="update-all" onClick={() => openWindow({ kind: "update", at: mi.at, mods: null })}>
              {t("modInstall.updateAll", { count: mi.count })}
            </Button>
          )}
          {mi.data.updates > 0 && (
            <button type="button" className="k-link" data-testid="what-changed" onClick={() => openWindow({ kind: "history", at: mi.at })}>{t("modInstall.history.open")}</button>
          )}
          {server.canAuto && (
            <span className="k-mi-server-auto" data-testid="server-auto">
              <Toggle checked={server.auto} label={t("modInstall.server.auto")} hint={server.auto ? t("modInstall.server.autoHint") : undefined}
                onChange={(on) => void setChoice(qc, { what: "server", id: server.id, on })} />
            </span>
          )}
        </div>
      )}
      {problem && (
        <div className="k-mi-said" data-testid="server-problem">
          <p className="k-mi-note warn">{problem.text}</p>
          {problem.detail && <p className="k-hint">{problem.detail}</p>}
        </div>
      )}
      {server.pending.map((e) => (
        <div key={e.id} className="k-mi-server-line" data-testid="server-pending">
          <p role="status" className={e.part ? "k-mi-note warn" : undefined}><bdi>{namesOf(e.mods)}</bdi> · {t(e.part ? "modInstall.server.partWaiting" : "modInstall.server.live")}</p>
          <Button size="s" loading={busy === e.id} disabled={busy !== null} onClick={() => run(e.id, () => takeBack(qc, mi.at, e.id))}>{t("modInstall.server.takeBack")}</Button>
        </div>
      ))}
      {server.report.map((e) => (
        <div key={e.id} className="k-mi-server-line" data-testid="server-report" data-state={e.state}>
          {e.state === "half" ? (
            <>
              <NotLoaded problems={e.problems} of={e.mods.length} />
              {/* (a way back that came up half: forward again is What changed's to offer) */}
              {e.backOf === null && (
                <Button size="s" data-testid="server-take-all" loading={busy === e.id} disabled={busy !== null}
                  onClick={() => run(e.id, () => goBack(qc, mi.at, e.id))}>{t("modInstall.server.takeAll")}</Button>
              )}
            </>
          ) : <Loaded e={e} />}
          <Button size="s" variant="ghost" onClick={() => void read(e)}>{t("common.ok")}</Button>
        </div>
      ))}
    </div>
  );
}

/** A server row's update: what waits for a restart, else P4's button or reason. `fallback`: the page's own mark, for a
 *  mod this has nothing to say about (no update source, or one put there by hand). `players`: they need the mod too. */
export function ServerRowUpdate({ mi, mod, players, disabled, fallback }: {
  mi: ModInstall | null; mod: RowMod; players?: boolean; disabled?: boolean; fallback: ReactNode;
}) {
  const t = useT();
  const qc = useQueryClient();
  const [taking, setTaking] = useState(false);
  if (!mi || !mod.kind) return <>{fallback}</>;
  const key = keyOf({ kind: mod.kind, id: mod.id });
  const pending = mi.data.server?.pending.find((e) => e.mods.some((m) => keyOf(m) === key));
  if (pending) {
    const goes = pending.mods.find((m) => keyOf(m) === key && m.removed);
    return (
      <span className="k-mi-note k-mi-server-row" data-testid="row-pending" onClick={(e) => e.stopPropagation()}>
        <span>{pending.part ? t("modInstall.server.partWaiting") : goes ? t("modInstall.undo.leaves", { names: goes.name }) : t("modInstall.server.live")}</span>
        <button type="button" className="k-link" disabled={taking} onClick={() => { setTaking(true); void takeBack(qc, mi.at, pending.id).finally(() => setTaking(false)); }}>{t("modInstall.server.takeBack")}</button>
      </span>
    );
  }
  const state = mi.state(mod);
  const why = state?.is === "blocked" ? state.blocked.why : null;
  if (why === "by-hand") return <>{fallback}</>;
  // (a version the player chose not to take, or went back from, is not offered by the old mark either)
  if (why === "stays" || why === "undone") return null;
  if (!rowSays(mi, mod)) return <>{fallback}</>;
  return (
    // (one change at a time on a server: while another runs, its buttons wait)
    <fieldset className="k-mi-server-row" disabled={disabled} onClick={(e) => e.stopPropagation()}>
      <RowUpdate mi={mi} mod={mod} />
      {players && state?.is === "offer" && <span className="k-mi-note" data-testid="row-players">{t("modInstall.server.playersToo")}</span>}
    </fieldset>
  );
}

/** Going back when the settings from before the update say something else than today's, or when more mods go back than
 *  the one it was asked for. The settings of a running server are not touched: that answer needs it stopped. */
export function ServerBackWindow({ win }: { win: Extract<Win, { kind: "server-back" }> }) {
  const t = useT();
  const qc = useQueryClient();
  const { at, history, preview } = win;
  const [before, setBefore] = useState(false);
  const [working, setWorking] = useState(false);
  const go = async () => {
    setWorking(true);
    const done = await serverGoBackNow(qc, at, history, before ? "before" : "keep");
    setWorking(false);
    if (done) closeWindow();
  };
  const needsStop = preview.settingsBack === "stop";
  const option = (on: boolean, words: string, hint?: string) => (
    <button type="button" role="radio" aria-checked={before === on} className={"k-mi-option" + (before === on ? " on" : "")} onClick={() => setBefore(on)}>
      <span>{words}</span>
      {hint && <span className="k-hint">{hint}</span>}
    </button>
  );
  return (
    <Frame onClose={closeWindow} title={t("modInstall.undo.title")} width={560} backLabel={t("common.cancel")}
      footer={<>
        <Button variant="ghost" onClick={closeWindow}>{t("common.cancel")}</Button>
        <Button variant="primary" data-testid="undo-go" loading={working} disabled={before && needsStop} onClick={() => void go()}>{t("modInstall.undo.action")}</Button>
      </>}>
      <div className="k-mi" data-testid="server-back-window">
        <ul className="k-mi-list">
          {preview.entry.mods.map((m) => (
            <li key={keyOf(m)} className="k-mi-item">
              <p>{m.from ? t("modInstall.undo.backTo", { name: m.name, version: m.from.version }) : t("modInstall.undo.leaves", { names: m.name })}</p>
            </li>
          ))}
        </ul>
        {preview.how === "staged" && <p className="k-mi-note">{t("modInstall.server.backStaged")}</p>}
        {preview.settingsDiffer && (preview.settingsBack === "by-hand" ? (
          <>
            <p>{t("modInstall.server.settingsByHand")}</p>
            <p><code className="k-mono k-mi-path" data-testid="settings-kept">{preview.settingsKept}</code></p>
          </>
        ) : (
          <>
            <p>{t("modInstall.server.settingsAsk")}</p>
            <div className="k-mi-pick" role="radiogroup" aria-label={t("modInstall.server.settingsAsk")}>
              {option(false, t("modInstall.server.settingsKeep"))}
              {option(true, t("modInstall.server.settingsBefore"), needsStop ? t("modInstall.server.short.needsStop") : undefined)}
            </div>
            {before && needsStop && <p className="k-mi-note warn" role="status" data-testid="settings-stop">{t("modInstall.server.trouble.needsStop")}</p>}
            <p className="k-hint">{t("modInstall.server.settingsKept")}</p>
          </>
        ))}
      </div>
    </Frame>
  );
}

/** What waits for a rented server's own page: downloads to plan and write, or a backup to put back. Nothing while a
 *  window of an update is still open. */
export function useRentedHandOver(server: ServerId) {
  const ready = useServerHandOver((s) => s.ready[server]);
  const back = useServerHandOver((s) => s.back[server]);
  const open = useModInstallStore((s) => !!s.win);
  return { ready: open ? undefined : ready, back: open ? undefined : back };
}
export const rentedTaken = handTaken;

/** The rented page wrote what was handed over, or put the backup back: the server's list of updates says so. */
export async function rentedWrote(qc: QueryClient, server: ServerId, done: { ready: api.Ready[]; backup: string | null } | { history: number }) {
  try {
    if ("ready" in done) await api.serverWritten(server, done.ready, done.backup);
    else await api.serverWentBack(server, done.history);
  } catch (e) {
    toast.error(e);
  }
  await refresh(qc, api.serverProfile(server)).catch(() => {});
}
