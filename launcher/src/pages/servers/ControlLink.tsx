// "Link a remote Kiln server" (0.2.0-dev.33.2): a Kiln server whose host turned on the control port of Kiln's server
// image (docs/kiln/launcher/control-port.md section 10). Step 1, Connect: the address (host and port, 15637 by default;
// a pasted host:port splits itself) is reached, and the server's key is shown as its pin (`sha256//...`), to compare
// with the line the server wrote in its log; nothing is signed in yet. Step 2, Sign in and link: the login (owner by
// default) and its password prove themselves to that key only (the backend refuses another one before any login
// message), and only a sign-in that worked keeps the pin. The password goes to the system keyring when "Keep the
// password" is on, never into a file. The same dialog changes a linked server's connection (an empty password keeps the
// kept one); a key that changed since is shown with both pins, in red, before it is trusted again.
import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useRef, useState } from "react";
import { useNavigate } from "react-router-dom";
import { Banner, Button, Field, Modal, NumberInput, TextInput, Toggle, toast } from "../../ui";
import { useT } from "../../i18n";
import { latest } from "../../ui/latest";
import { sk } from "./serverApi";
import {
  blankControlForm, ck, controlAdd, controlFormProblems, controlProbe, controlProblem, controlSpecOf, controlUpdate, formOfControl, hostStateWord, pinChangeOf,
  pinGroups, splitAddress, type ControlForm, type ControlProbe, type ControlSpec,
} from "./controlApi";

export interface ControlEditing {
  id: string;
  name: string;
  spec: ControlSpec;
}

/** The server's key: its pin in groups of four, what to compare it with, and (a changed key) the one kept before. */
export function PinCard({ pin, was, onTrust, onCancel, trustLabel }: { pin: string; was?: string | null; onTrust?: () => void; onCancel?: () => void; trustLabel?: string }) {
  const t = useT();
  return (
    <Banner tone={was ? "err" : "info"} title={was ? t("servers.control.pin.changedTitle") : t("servers.control.pin.title")}
      actions={onTrust ? <>{onCancel && <Button size="s" variant="ghost" onClick={onCancel}>{t("common.cancel")}</Button>}
        <Button size="s" variant={was ? "danger" : "primary"} onClick={onTrust} data-testid="control-trust">{trustLabel ?? t("servers.control.pin.trust")}</Button></> : undefined}>
      <div className="k-stack" style={{ gap: 6 }} data-testid="control-pin-card">
        <span>{was ? t("servers.control.pin.changedText") : t("servers.control.pin.text")}</span>
        <code className="k-mono k-control-pin" data-testid="control-pin" data-menu-copy={pin} title={pin}>
          <span className="k-muted">sha256//</span>{pinGroups(pin).map((g, i) => <span key={i} className="k-control-pin-group">{g}</span>)}
        </code>
        {was && <span>{t("servers.control.pin.was")} <code className="k-mono" data-testid="control-pin-was">{was}</code></span>}
        <span className="k-hint">{t("servers.control.pin.where")}</span>
      </div>
    </Banner>
  );
}

/** A failure in plain words first (no answer, too slow, not a control port, the port's wait), then the backend's own
 *  sentence for whoever runs the server. */
function ProblemBanner({ e, title }: { e: unknown; title: string }) {
  const t = useT();
  const p = controlProblem(e);
  const said = (e as { message?: string } | null)?.message ?? String(e);
  return (
    <Banner tone="err" title={title}>
      {p ? <><p data-testid="control-problem-words">{t(p.key, p.vars)}</p><span className="k-hint">{said}</span></> : said}
    </Banner>
  );
}

export function ControlLinkDialog({ open, onClose, editing }: { open: boolean; onClose: () => void; editing?: ControlEditing }) {
  const t = useT();
  const qc = useQueryClient();
  const nav = useNavigate();
  const [f, setF] = useState<ControlForm>(blankControlForm);
  const [remember, setRemember] = useState(true);
  const [probe, setProbe] = useState<ControlProbe | null>(null);
  const [busy, setBusy] = useState<"probe" | "link" | null>(null);
  const [problem, setProblem] = useState<unknown>(null);
  const [tried, setTried] = useState(false);
  // the key read for one address: a later Connect or an edited address makes an answer still out stale
  const asked = useRef(latest()).current;
  useEffect(() => {
    if (!open) return;
    asked.drop();
    setF(editing ? formOfControl(editing.name, editing.spec) : blankControlForm());
    setProbe(null); setProblem(null); setTried(false); setRemember(true);
  }, [open, editing]);
  // a changed address is another server: its key is read again
  const addressChanged = () => { asked.drop(); setProbe(null); setBusy((b) => (b === "probe" ? null : b)); };
  const set = <K extends keyof ControlForm>(k: K, v: ControlForm[K], again = false) => {
    setF((x) => ({ ...x, [k]: v }));
    if (again) addressChanged();
  };
  const problems = controlFormProblems(f, !!editing);
  const bad = (p: (typeof problems)[number]) => tried && problems.includes(p);
  const addressBad = problems.includes("host") || problems.includes("port");

  const connect = async () => {
    setTried(true);
    if (addressBad) return;
    const mine = asked.take();
    setBusy("probe"); setProblem(null);
    try {
      const answer = await controlProbe(f.host.trim(), f.port, editing?.id ?? null);
      if (asked.is(mine)) setProbe(answer);  // else the address changed meanwhile: that key is another server's
    } catch (e) {
      if (asked.is(mine)) { setProbe(null); setProblem(e); }
    } finally { if (asked.is(mine)) setBusy(null); }
  };
  const link = async () => {
    setTried(true);
    if (problems.length || !probe) return;
    setBusy("link"); setProblem(null);
    try {
      const spec = controlSpecOf(f, probe.pin, editing?.spec);
      const name = f.name.trim() || null;
      if (editing) {
        const res = await controlUpdate(editing.id, name, spec, f.secret || null, remember);
        toast.ok(t("servers.control.link.saved", { name: name ?? editing.name }), remember && res.secret === "memory" ? t("servers.rented.link.memoryNote") : undefined);
        qc.invalidateQueries({ queryKey: ck.info(editing.id) });
        qc.invalidateQueries({ queryKey: ck.status(editing.id) });
      } else {
        const res = await controlAdd(name, spec, f.secret, remember);
        toast.ok(t("servers.control.link.linked", { name: res.server.name }), remember && res.secret === "memory" ? t("servers.rented.link.memoryNote") : undefined);
        nav(`/servers/${encodeURIComponent(res.server.id)}/overview`);
      }
      qc.invalidateQueries({ queryKey: sk.list });
      onClose();
    } catch (e) {
      // the key changed between Connect and the sign-in: show the new one, nothing was sent to it
      const ch = pinChangeOf(e);
      if (ch) setProbe((p) => ({ address: p?.address ?? `${f.host}:${f.port}`, state: p?.state ?? null, pin: ch.pin, changed: ch.was }));
      else setProblem(e);
    } finally { setBusy(null); }
  };
  const st = probe?.state ? hostStateWord({ state: probe.state, held: probe.state === "held" }) : null;
  return (
    <Modal open={open} onClose={onClose} width={640} title={editing ? t("servers.control.link.editTitle", { name: editing.name }) : t("servers.control.link.title")}
      footer={<>
        <Button variant="ghost" onClick={onClose}>{t("common.cancel")}</Button>
        <Button variant={probe ? "secondary" : "primary"} onClick={() => void connect()} loading={busy === "probe"} disabled={!!busy} data-testid="control-connect">
          {probe ? t("servers.control.link.connectAgain") : t("servers.control.link.connect")}
        </Button>
        {probe && (
          <Button variant={probe.changed ? "danger" : "primary"} onClick={() => void link()} loading={busy === "link"} disabled={!!busy} data-testid="control-link">
            {editing ? t("servers.control.link.signInSave") : t("servers.control.link.signInLink")}
          </Button>
        )}
      </>}>
      <div className="k-stack" data-testid="control-link-dialog">
        <p className="k-hint">{t("servers.control.link.intro")}</p>
        {!!problem && <div data-testid="control-problem"><ProblemBanner e={problem} title={t("servers.control.link.failed")} /></div>}
        <div className="k-row" style={{ gap: 12, alignItems: "flex-start" }}>
          <div style={{ flex: 3 }}>
            <Field label={t("servers.control.link.host")} hint={t("servers.control.link.hostHint")} error={bad("host") ? t("servers.rented.link.hostBad") : undefined}>
              <TextInput value={f.host} mono spellCheck={false} data-testid="control-host"
                onChange={(e) => {
                  const v = e.target.value;
                  const split = splitAddress(v);
                  if (split) { setF((x) => ({ ...x, host: split.host, port: split.port })); addressChanged(); } else set("host", v, true);
                }} />
            </Field>
          </div>
          <div style={{ flex: 1 }}>
            <Field label={t("servers.rented.link.port")} error={bad("port") ? t("servers.rented.link.portBad") : undefined}>
              <NumberInput value={f.port} integer min={1} max={65535} onCommit={(v) => set("port", v, true)} data-testid="control-port" />
            </Field>
          </div>
        </div>
        {probe && (
          <>
            <PinCard pin={probe.pin} was={probe.changed} />
            {st && <p className="k-hint" data-testid="control-probe-state">{t("servers.control.link.answered", { address: probe.address, state: t(`servers.control.state.${st.word}`) })}</p>}
          </>
        )}
        <Field label={t("servers.control.link.user")} hint={t("servers.control.link.userHint")} error={bad("user") ? t("servers.rented.link.userBad") : undefined}>
          <TextInput value={f.user} onChange={(e) => set("user", e.target.value)} mono spellCheck={false} autoComplete="off" data-testid="control-user" />
        </Field>
        <Field label={t("servers.rented.link.password")} hint={editing ? t("servers.rented.link.passwordKeep") : t("servers.control.link.passwordHint")}
          error={bad("secret") ? t("servers.rented.link.passwordBad") : undefined}>
          <TextInput type="password" value={f.secret} onChange={(e) => set("secret", e.target.value)} autoComplete="current-password" data-testid="control-password" />
        </Field>
        <Toggle checked={remember} onChange={setRemember} label={t("servers.rented.link.remember")} hint={t("servers.rented.link.rememberHint")} />
        <Field label={t("servers.rented.link.name")} hint={editing ? undefined : t("servers.control.link.nameHint")} error={bad("name") ? t("servers.rented.link.nameBad") : undefined}>
          <TextInput value={f.name} onChange={(e) => set("name", e.target.value)} placeholder={editing ? editing.name : t("servers.control.link.namePlaceholder")} data-testid="control-name" />
        </Field>
      </div>
    </Modal>
  );
}
