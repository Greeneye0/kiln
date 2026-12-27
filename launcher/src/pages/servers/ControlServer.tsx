// A control-port server's page (0.2.0-dev.33.2, docs/kiln/launcher/control-port.md section 10): everything goes through
// the server's control port, signed in as the linked login (owner, operator or viewer; the page shows what the role may
// do, and the port refuses the rest). The status (the host's state, held by whom, the game, Kiln, the image), Start,
// Stop and Restart (a countdown picked, the world saves first; a Stop holds the server stopped until someone starts it,
// also across a container restart), the admin pages through the hub while the game runs, the logs (game, Kiln, the
// manager's for the owner), updates of Kiln and the game the image's way, then the cards of ControlCards.tsx (mods with
// their origin, backups, settings with the host's locks, logins and tokens). A missing password is asked; a key that
// changed is shown with both pins before anything is signed in to it. Refused for this kind: installing Kiln from the
// launcher (the image updates it), creating or importing it, deleting its files. ControlAdminFrame wraps the admin pages
// (/servers/:id/admin/*) of a control-port server: the shared admin session reaches Kiln.Admin through the port's relay.
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { Copy } from "lucide-react";
import { useRef, useState } from "react";
import { Link, NavLink, Outlet, useLocation, useNavigate } from "react-router-dom";
import { AdminProvider } from "../../api/admin";
import { ConfirmHost } from "../../admin/ui";
import { Badge, Banner, Button, Card, Field, IconButton, KeyValue, Modal, Segmented, Skeleton, TextInput, Toggle, fmtAgo, toast } from "../../ui";
import { useT } from "../../i18n";
import { latest } from "../../ui/latest";
import { SERVER_SECTIONS } from "../../shell/serverNav";
import { copyText } from "./ServerFolder";
import { sk, useServer } from "./serverApi";
import { ControlLinkDialog, PinCard } from "./ControlLink";
import { AccessCard, BackupsCard, FullNote, ModsCard, PasswordDialog, SettingsCard, controlFailure, hostTask } from "./ControlCards";
import {
  COUNTDOWNS, LOG_LINES, can, ck, controlCall, controlGet, controlProblem, controlSecret, controlTrust, fullRetrying, hostStateWord, lastExitText, logFiles,
  needsSecret, pinChangeOf, taskSaid, whenFull, type HostLog, type HostLogFile, type HostStatus, type HostTask,
} from "./controlApi";

/** The admin pages a control-port server has (every server page under admin/, in the sections' order). */
export const CONTROL_ADMIN_PAGES = SERVER_SECTIONS.flatMap((s) => s.tabs).filter((x) => x.to.startsWith("admin/"));

/** Start/Stop/Restart's dialog: a countdown picked (none, 30 s ... 5 min), an optional notice for the players.
 *  `players`: online now; null: not known (the port does not count them yet), so a minute by default as with players. */
function CountdownDialog({ kind, name, players, onGo, onCancel }: { kind: "stop" | "restart"; name: string; players: number | null; onGo: (seconds: number, message: string) => void; onCancel: () => void }) {
  const t = useT();
  const [seconds, setSeconds] = useState<number>(players === 0 ? 0 : 60);
  const [message, setMessage] = useState("");
  const label = (s: number) => (s === 0 ? t("servers.control.countdown.now") : s < 60 ? t("servers.control.countdown.seconds", { s }) : t("servers.control.countdown.minutes", { m: s / 60 }));
  return (
    <Modal open onClose={onCancel} width={520} title={t(`servers.control.countdown.${kind}Title`, { name })}
      footer={<><Button variant="ghost" onClick={onCancel}>{t("common.cancel")}</Button>
        <Button variant={kind === "stop" ? "danger" : "primary"} onClick={() => onGo(seconds, message.trim())} data-testid="control-countdown-go">{t(`servers.control.panel.${kind}`)}</Button></>}>
      <div className="k-stack" data-testid="control-countdown">
        <p>{kind === "stop" ? t("servers.control.countdown.stopText") : t("servers.control.countdown.restartText")}</p>
        <Field label={t("servers.control.countdown.when")} hint={players != null && players > 0 ? t("servers.control.countdown.players", { count: players }) : undefined}>
          <Segmented<string> aria-label={t("servers.control.countdown.when")} value={String(seconds)} onChange={(v) => setSeconds(Number(v))}
            options={COUNTDOWNS.map((s) => ({ id: String(s), label: label(s) }))} />
        </Field>
        {seconds > 0 && (
          <Field label={t("servers.control.countdown.message")} hint={t("servers.control.countdown.messageHint")}>
            <TextInput value={message} onChange={(e) => setMessage(e.target.value)} maxLength={200} data-testid="control-countdown-message" />
          </Field>
        )}
      </div>
    </Modal>
  );
}

/** A key that changed, waiting for the player's yes; `secret`: the password the prompt took (nothing kept yet). */
interface PendingTrust {
  pin: string;
  was: string | null;
  secret: string | null;
  remember: boolean;
}

/** Asks the login's password and signs in with it. A server whose key changed meanwhile is handed on (`onChanged`) with
 *  the typed password, so its yes signs in with that: nothing was sent to the new key, nothing kept. */
function SecretPrompt({ id, keyring, onDone, onCancel, onChanged }: {
  id: string; keyring: boolean; onDone: () => void; onCancel: () => void; onChanged: (p: PendingTrust) => void;
}) {
  const t = useT();
  const [s, setS] = useState("");
  const [remember, setRemember] = useState(keyring);
  const [busy, setBusy] = useState(false);
  const save = async () => {
    setBusy(true);
    try {
      // a keyring that refused keeps it in memory for this run: said, as the link dialog does
      if ((await controlSecret(id, s, remember)) === "memory" && remember) toast.info(t("servers.control.secret.title"), t("servers.rented.link.memoryNote"));
      onDone();
    } catch (e) {
      const ch = pinChangeOf(e);
      if (ch) onChanged({ pin: ch.pin, was: ch.was, secret: s, remember });
      else toast.error(controlFailure(e), t("servers.control.secret.failed"));
    } finally { setBusy(false); }
  };
  return (
    <Modal open onClose={onCancel} title={t("servers.control.secret.title")}
      footer={<><Button variant="ghost" onClick={onCancel}>{t("common.cancel")}</Button>
        <Button variant="primary" onClick={() => void save()} disabled={!s} loading={busy} data-testid="control-secret-save">{t("servers.control.secret.signIn")}</Button></>}>
      <div className="k-stack">
        <p>{t("servers.control.secret.text")}</p>
        <Field label={t("servers.rented.link.password")}>
          <TextInput type="password" value={s} onChange={(e) => setS(e.target.value)} autoComplete="current-password" data-testid="control-secret"
            onKeyDown={(e) => { if (e.key === "Enter" && s) void save(); }} />
        </Field>
        <Toggle checked={remember} onChange={setRemember} disabled={!keyring} label={t("servers.rented.link.remember")} hint={keyring ? t("servers.rented.link.rememberHint") : t("servers.rented.secret.noKeyring")} />
      </div>
    </Modal>
  );
}

function LogsCard({ id, status }: { id: string; status: HostStatus }) {
  const t = useT();
  const files = logFiles(status.kind, status.control.role);
  const [file, setFile] = useState<HostLogFile>("game");
  const [lines, setLines] = useState<number>(200);
  const [log, setLog] = useState<HostLog | null>(null);
  const [busy, setBusy] = useState(false);
  // a file or line count picked while a read is out: only the newest read's answer is shown (or said to have failed)
  const asked = useRef(latest()).current;
  const read = async (f = file, n = lines) => {
    const mine = asked.take();
    setFile(f); setLines(n); setBusy(true);
    try {
      const answer = await controlCall<HostLog>(id, "host.logs", { file: f, lines: n });
      if (asked.is(mine)) setLog(answer);
    } catch (e) {
      if (asked.is(mine)) toast.error(controlFailure(e), t("servers.control.logs.failed"));
    } finally { if (asked.is(mine)) setBusy(false); }
  };
  return (
    <Card title={t("servers.control.logs.title")} data-testid="control-logs"
      actions={<div className="k-row" style={{ gap: 8, flexWrap: "wrap" }}>
        <Segmented<HostLogFile> aria-label={t("servers.control.logs.which")} value={file} onChange={(v) => void read(v, lines)}
          options={files.map((f) => ({ id: f, label: t(`servers.control.logs.file.${f}`) }))} />
        <Segmented<string> aria-label={t("servers.control.logs.lines")} value={String(lines)} onChange={(v) => void read(file, Number(v))}
          options={LOG_LINES.map((n) => ({ id: String(n), label: t("servers.control.logs.lastN", { n }) }))} />
        <Button size="s" onClick={() => void read()} loading={busy} data-testid="control-logs-read">{log == null ? t("servers.control.logs.read") : t("servers.rented.refresh")}</Button>
      </div>}>
      {log == null ? <p className="k-hint">{t("servers.control.logs.hint")}</p>
        : <pre className="k-mono k-control-log" data-testid="control-log-text">{log.lines.length ? log.lines.join("\n") : t("servers.control.logs.empty")}</pre>}
    </Card>
  );
}

function UpdatesCard({ id, name, status }: { id: string; name: string; status: HostStatus }) {
  const t = useT();
  const qc = useQueryClient();
  const [busy, setBusy] = useState<"check" | "update" | null>(null);
  const [said, setSaid] = useState<HostTask | null>(null);
  const go = async (dryRun: boolean) => {
    setBusy(dryRun ? "check" : "update");
    const r = await hostTask(id, "host.update", { dryRun }, dryRun ? t("servers.control.update.checking", { name }) : t("servers.control.update.updating", { name }),
      dryRun ? t("servers.control.update.checked") : t("servers.control.update.done", { name }), t("servers.control.update.failed"));
    setSaid(r); setBusy(null);
    qc.invalidateQueries({ queryKey: ck.status(id) });
  };
  return (
    <Card title={t("servers.control.update.title")} data-testid="control-update"
      sub={status.kind === "docker" ? t("servers.control.update.docker") : t("servers.control.update.kilnctl")}
      actions={<div className="k-row" style={{ gap: 8 }}>
        <Button onClick={() => void go(true)} loading={busy === "check"} disabled={!!busy} data-testid="control-update-check">{t("servers.control.update.check")}</Button>
        <Button variant="primary" onClick={() => void go(false)} loading={busy === "update"} disabled={!!busy} data-testid="control-update-run">{t("servers.control.update.run")}</Button>
      </div>}>
      <p className="k-hint">{t("servers.control.update.how")}</p>
      {said && <Banner tone={said.state === "held" ? "warn" : said.state === "failed" ? "err" : "ok"} title={t(`servers.control.update.result.${said.state}`)}>
        <span data-testid="control-update-said">{taskSaid(said) ?? ""}</span>
      </Banner>}
    </Card>
  );
}

export default function ControlServer({ id }: { id: string }) {
  const t = useT();
  const qc = useQueryClient();
  const nav = useNavigate();
  const srv = useServer(id);
  const info = useQuery({ queryKey: ck.info(id), queryFn: () => controlGet(id) });
  const statusQ = useQuery({
    // a full server (503 `full`) is asked again with longer waits, said in plain words, never an error (whenFull)
    queryKey: ck.status(id), queryFn: () => controlCall<HostStatus>(id, "host.status"), ...whenFull,
    // every 5 s while it answers; a failure waits for the player (a password, a key to trust, Try again)
    refetchInterval: (q) => (q.state.error ? false : 5000),
  });
  const [busy, setBusy] = useState<"start" | "stop" | "restart" | null>(null);
  const [countdown, setCountdown] = useState<"stop" | "restart" | null>(null);
  const [editing, setEditing] = useState(false);
  const [password, setPassword] = useState(false);
  const [asked, setAsked] = useState(false);
  const [pending, setPending] = useState<PendingTrust | null>(null);
  const name = srv.data?.name ?? id;
  const spec = info.data?.spec;
  const err = statusQ.error;
  // a key that changed: from the status read, or from the password prompt (with the password it took)
  const seen = err ? pinChangeOf(err) : null;
  const changed: PendingTrust | null = pending ?? (seen ? { ...seen, secret: null, remember: false } : null);
  const secret = !!err && needsSecret(err) && !changed;
  // a password to ask or a key to trust: nothing is shown (or read) until then; another failure keeps the last status
  const status = secret || changed ? null : statusQ.data ?? null;
  const may = can(status?.control.role);
  const st = hostStateWord(status);
  const refresh = () => {
    for (const k of [ck.status(id), ck.mods(id), ck.removed(id), ck.backups(id), ck.settings(id), ck.users(id), ck.tokens(id), ck.audit(id), ck.info(id)]) qc.invalidateQueries({ queryKey: k });
    qc.invalidateQueries({ queryKey: sk.list });
    qc.invalidateQueries({ queryKey: sk.status(id) });
  };
  const act = async (kind: "start" | "stop" | "restart", seconds = 0, message = "") => {
    setCountdown(null); setBusy(kind);
    const args = kind === "start" ? {} : { seconds, ...(message ? { message } : {}) };
    await hostTask(id, `host.${kind}`, args, t(`servers.control.panel.doing.${kind}`, { name }), t(`servers.control.panel.done.${kind}`, { name }), t(`servers.control.panel.failed.${kind}`));
    setBusy(null);
    refresh();
  };
  const trust = async () => {
    if (!changed) return;
    try {
      const r = await controlTrust(id, changed.pin, changed.secret, changed.remember);
      setPending(null);
      toast.ok(t("servers.control.pin.trusted"));
      if (r.secret === "memory" && changed.remember) toast.info(t("servers.control.secret.title"), t("servers.rented.link.memoryNote"));
      refresh();
    } catch (e) {
      // the kept password is gone or refused: ask for it, and the prompt brings the change back here
      if (needsSecret(e)) { setPending(null); setAsked(true); }
      toast.error(controlFailure(e), t("servers.control.pin.trustFailed"));
    }
  };
  const problem = err && !secret && !changed ? controlProblem(err) : null;
  const base = `/servers/${encodeURIComponent(id)}`;
  const running = status?.state === "running";
  // nobody is online while the game is down; up, the port may not know how many are (null)
  const players = status?.game.up ? status.game.players ?? null : 0;
  const exit = lastExitText(status?.lastExit);
  return (
    <div className="k-page k-page-fill k-server" data-testid="control-server">
      <div className="k-stop"><a className="k-link k-scrumb" href="#/servers" onClick={(e) => { e.preventDefault(); nav("/servers"); }}>{t("servers.frame.allServers")}</a></div>
      <div className="k-shead">
        <div>
          <h1>{name} <Badge tone="info">{t("servers.runner.control")}</Badge></h1>
          <p className="k-hint k-row" style={{ gap: 4 }}>
            <span data-testid="control-address" data-menu-copy={spec && `${spec.host}:${spec.port}`}>{spec ? `${spec.user}@${spec.host}:${spec.port}` : ""}</span>
            {spec && <IconButton size="s" label={t("servers.control.copyAddress")} icon={<Copy />} onClick={() => void copyText(`${spec.host}:${spec.port}`, t("servers.folder.copied"))} />}
            {status && <Badge tone="idle">{t(`servers.control.role.${status.control.role}`)}</Badge>}
          </p>
        </div>
        <div className="k-row" style={{ gap: 8 }}>
          <Button onClick={() => setPassword(true)} disabled={!status} data-testid="control-my-password">{t("servers.control.access.myPassword")}</Button>
          <Button onClick={() => setEditing(true)} disabled={!spec} data-testid="control-edit">{t("servers.control.link.edit")}</Button>
        </div>
      </div>
      {/* (0.2.0-dev.33.18) the body scrolls under the head (base.css .k-server-body), as on a rented server's page */}
      <div className="k-server-page k-stack k-server-body">
        {statusQ.isLoading && !fullRetrying(statusQ) && <Skeleton lines={4} />}
        <FullNote q={statusQ} />
        {changed && <PinCard pin={changed.pin} was={changed.was} onTrust={() => void trust()} trustLabel={t("servers.control.pin.trustSignIn")}
          onCancel={pending ? () => setPending(null) : undefined} />}
        {err && !secret && !changed && (
          <div data-testid="control-failed">
            <Banner tone="err" title={t("servers.control.panel.readFailed")} actions={<Button size="s" onClick={() => void statusQ.refetch()}>{t("servers.activity.tryAgain")}</Button>}>
              {problem && <p data-testid="control-problem-words">{t(problem.key, problem.vars)}</p>}
              <span className={problem ? "k-hint" : undefined}>{(err as { message?: string }).message ?? String(err)}</span>
            </Banner>
          </div>
        )}
        {secret && !asked && <Banner tone="warn" title={t("servers.control.secret.title")} actions={<Button size="s" variant="primary" onClick={() => setAsked(true)} data-testid="control-secret-ask">{t("servers.control.secret.signIn")}</Button>}>{t("servers.control.secret.text")}</Banner>}
        {status && (
          <Card title={t("servers.control.panel.title")} data-testid="control-status"
            sub={[t(`servers.control.state.${st.word}`), status.since && t("servers.control.panel.since", { when: fmtAgo(status.since) })].filter(Boolean).join(" · ")}
            actions={<div className="k-row" style={{ gap: 8 }}>
              <Button onClick={() => void statusQ.refetch()} loading={statusQ.isFetching && !busy} disabled={!!busy} data-testid="control-refresh">{t("servers.rented.refresh")}</Button>
              {may.operate && (status.state === "stopped" || status.state === "held") && (
                <Button variant="primary" onClick={() => void act("start")} loading={busy === "start"} disabled={!!busy} data-testid="control-start">{t("servers.control.panel.start")}</Button>
              )}
              {may.operate && running && <Button onClick={() => setCountdown("restart")} loading={busy === "restart"} disabled={!!busy} data-testid="control-restart">{t("servers.control.panel.restart")}</Button>}
              {may.operate && running && <Button variant="danger" onClick={() => setCountdown("stop")} loading={busy === "stop"} disabled={!!busy} data-testid="control-stop">{t("servers.control.panel.stop")}</Button>}
            </div>}>
            <div className="k-stack" style={{ gap: 6 }}>
              <p className="k-row" style={{ gap: 8 }}><Badge tone={st.tone}>{t(`servers.control.state.${st.word}`)}</Badge>
                {status.held && <span data-testid="control-held">{t("servers.control.panel.heldBy", { by: status.heldBy ?? "?" })}</span>}</p>
              {status.held && <p className="k-hint">{t("servers.control.panel.heldText")}</p>}
              <KeyValue rows={[
                [t("servers.control.panel.game"), status.game.up ? (status.game.players == null ? t("servers.control.panel.gameUpNoCount", { build: status.game.build ?? "?" })
                  : t("servers.control.panel.gameUp", { build: status.game.build ?? "?", players: status.game.players })) : t("servers.control.panel.gameDown")],
                [t("servers.control.panel.kiln"), <span key="k" className="k-mono">{status.game.kiln ?? status.image?.kiln ?? "-"}</span>],
                status.kind === "docker" && [t("servers.control.panel.image"), <span key="i" className="k-mono">{status.image?.tag ?? "-"}</span>],
                [t("servers.control.panel.host"), t(`servers.control.panel.kind.${status.kind}`)],
                [t("servers.control.panel.signedIn"), t("servers.control.panel.signedInAs", { user: status.control.user, role: t(`servers.control.role.${status.control.role}`) })],
                !!exit && [t("servers.control.panel.lastExit"), <span key="e" className="k-mono">{exit}</span>],
              ]} />
              {!may.operate && <p className="k-hint" data-testid="control-viewer-note">{t("servers.control.panel.viewerNote")}</p>}
            </div>
          </Card>
        )}
        {status && (
          <Card title={t("servers.control.admin.title")} sub={status.game.up ? t("servers.control.admin.ready") : t("servers.control.admin.down")}>
            {status.game.up ? (
              <div className="k-row" style={{ gap: 8, flexWrap: "wrap" }} data-testid="control-admin">
                {CONTROL_ADMIN_PAGES.map((p) => <Button key={p.to} size="s" onClick={() => nav(`${base}/${p.to}`)}>{p.label}</Button>)}
              </div>
            ) : <p className="k-hint">{t("servers.control.admin.how")}</p>}
          </Card>
        )}
        {status && may.operate && <UpdatesCard id={id} name={name} status={status} />}
        {status && <ModsCard id={id} name={name} status={status} onRestart={() => setCountdown("restart")} />}
        {status && <BackupsCard id={id} name={name} status={status} />}
        {status && <SettingsCard id={id} status={status} />}
        {status && <LogsCard id={id} status={status} />}
        {status && may.own && <AccessCard id={id} status={status} pin={spec?.pin ?? null} address={spec ? `${spec.host.includes(":") ? `[${spec.host}]` : spec.host}:${spec.port}` : null} />}
        {status && (
          <Card title={t("servers.control.connection.title")} data-testid="control-connection">
            <KeyValue rows={[
              [t("servers.control.connection.address"), <span key="a" className="k-mono">{spec ? `${spec.host}:${spec.port}` : ""}</span>],
              [t("servers.control.connection.login"), <span key="l" className="k-mono">{spec?.user}</span>],
              [t("servers.control.connection.pin"), <span key="p" className="k-mono" data-testid="control-kept-pin">{spec?.pin ?? "-"}</span>],
              [t("servers.control.connection.password"), info.data?.hasSecret ? t("servers.control.connection.kept") : t("servers.control.connection.notKept")],
              [t("servers.control.connection.port"), <span key="v" className="k-mono">kiln-control/1 · {status.control.version}</span>],
            ]} />
            <p className="k-hint">{t("servers.control.connection.refused")}</p>
          </Card>
        )}
      </div>
      {countdown && status && <CountdownDialog kind={countdown} name={name} players={players} onCancel={() => setCountdown(null)} onGo={(s, m) => void act(countdown, s, m)} />}
      {asked && <SecretPrompt id={id} keyring={info.data?.keyring ?? false} onCancel={() => setAsked(false)} onDone={() => { setAsked(false); refresh(); }}
        onChanged={(p) => { setAsked(false); setPending(p); }} />}
      {editing && spec && <ControlLinkDialog open={editing} onClose={() => { setEditing(false); refresh(); }} editing={{ id, name, spec }} />}
      {password && status && <PasswordDialog id={id} user={status.control.user} own onClose={() => { setPassword(false); qc.invalidateQueries({ queryKey: ck.info(id) }); }} />}
    </div>
  );
}

/** The admin pages of a control-port server: the way back to its page, its admin pages as tabs, the page. */
export function ControlAdminFrame({ id }: { id: string }) {
  const t = useT();
  const srv = useServer(id);
  const loc = useLocation();
  const base = `/servers/${encodeURIComponent(id)}`;
  const rest = loc.pathname.replace(/^\/servers\/[^/]+\/?/, "");
  return (
    <AdminProvider serverId={id}>
      <div className="k-page k-page-fill k-server" data-testid="control-admin-frame">
        <div className="k-stop">
          <NavLink className="k-link k-scrumb" to="/servers">{t("servers.frame.allServers")}</NavLink>
        </div>
        <div className="k-shead">
          <div>
            <h1>{srv.data?.name ?? id} <Badge tone="info">{t("servers.runner.control")}</Badge></h1>
            <p className="k-hint"><Link className="k-link" to={`${base}/overview`}>{t("servers.control.admin.back")}</Link></p>
          </div>
        </div>
        <nav className="k-stabs" aria-label={t("servers.control.admin.title")}>
          {CONTROL_ADMIN_PAGES.map((p) => {
            const on = rest === p.to || rest.startsWith(p.to + "/");
            return <Link key={p.to} to={`${base}/${p.to}`} className={"k-stab" + (on ? " on" : "")} aria-current={on ? "page" : undefined}>{p.label}</Link>;
          })}
        </nav>
        <div className="k-server-page">
          <Outlet />
        </div>
        <ConfirmHost />
      </div>
    </AdminProvider>
  );
}
