// "Link a rented server" (AlphaNovaLight, 0.2.0-dev.31.33): a server at a game host, reached through the access the host
// gives (SFTP, FTPS explicit or implicit, plain FTP with a warning), its login and the game folder there. Link tries the
// connection first (rented_test); a host key or certificate nobody vouches for is shown with its fingerprint and trusted
// once on the player's yes (the pin goes with the spec); a folder without enshrouded_server.exe is said before it is
// linked anyway. The password goes to the system keyring when "Keep the password" is on (else memory until the
// launcher closes). The same dialog edits a linked server's connection (an empty password keeps the kept one).
import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useState } from "react";
import { useNavigate } from "react-router-dom";
import { Banner, Button, Field, Modal, NumberInput, PathPicker, Select, TextInput, Toggle, toast } from "../../ui";
import { useT } from "../../i18n";
import { sk } from "./serverApi";
import {
  PROTOCOLS, defaultPort, formOf, formProblems, portAfter, rentedAdd, rentedTest, rentedUpdate, specOf, trustOf,
  type LinkForm, type Pin, type Protocol, type RentedSpec, type RentedTest, type TrustRequest,
} from "./rentedApi";

const blank = (): LinkForm => ({
  name: "", protocol: "sftp", host: "", port: 22, user: "", useKey: false, keyPath: "", secret: "", dir: "/", plainOk: false, limitKib: 0, panelUrl: "",
});

/** The fingerprint to check, with what it is and why the system does not vouch for it. */
export function TrustCard({ trust, onTrust, onCancel }: { trust: TrustRequest; onTrust: () => void; onCancel: () => void }) {
  const t = useT();
  const kind = trust.kind === "ssh-host-key" ? t("servers.rented.trust.sshKey") : t("servers.rented.trust.tlsCert");
  return (
    <Banner tone={trust.was ? "err" : "warn"} title={trust.was ? t("servers.rented.trust.changedTitle", { kind }) : t("servers.rented.trust.newTitle", { kind })}
      actions={<><Button size="s" variant="ghost" onClick={onCancel}>{t("common.cancel")}</Button>
        <Button size="s" variant={trust.was ? "danger" : "primary"} onClick={onTrust} data-testid="rented-trust">{t("servers.rented.trust.trust")}</Button></>}>
      <div className="k-stack" style={{ gap: 6 }}>
        <span>{trust.was ? t("servers.rented.trust.changedText") : t("servers.rented.trust.newText")}</span>
        <code className="k-mono" data-testid="rented-fingerprint">{trust.fingerprint}</code>
        {trust.what && <span>{trust.what}</span>}
        {trust.reason && <span>{t("servers.rented.trust.reason", { reason: trust.reason })}</span>}
        {trust.was && <span>{t("servers.rented.trust.was", { fingerprint: trust.was })}</span>}
      </div>
    </Banner>
  );
}

export interface RentedEditing {
  id: string;
  name: string;
  spec: RentedSpec;
}

export function RentedLinkDialog({ open, onClose, editing }: { open: boolean; onClose: () => void; editing?: RentedEditing }) {
  const t = useT();
  const qc = useQueryClient();
  const nav = useNavigate();
  const [f, setF] = useState<LinkForm>(blank);
  const [pin, setPin] = useState<Pin | null>(null);
  const [remember, setRemember] = useState(true);
  const [trust, setTrust] = useState<TrustRequest | null>(null);
  const [noGame, setNoGame] = useState<RentedTest | null>(null);
  const [busy, setBusy] = useState<"test" | "link" | null>(null);
  const [tried, setTried] = useState(false);
  useEffect(() => {
    if (!open) return;
    setF(editing ? formOf(editing.name, editing.spec) : blank());
    setPin(editing?.spec.pin ?? null);
    setTrust(null); setNoGame(null); setTried(false); setRemember(true);
  }, [open, editing]);
  const set = <K extends keyof LinkForm>(k: K, v: LinkForm[K]) => setF((x) => ({ ...x, [k]: v }));
  const problems = formProblems(f, !!editing);
  const bad = (p: (typeof problems)[number]) => tried && problems.includes(p);

  const go = async (link: boolean, anyway = false) => {
    setTried(true);
    if (problems.length) return;
    setBusy(link ? "link" : "test");
    setTrust(null);
    try {
      const spec = specOf(f, pin);
      const r = await rentedTest(spec, f.secret || null, editing?.id ?? null);
      if (!link) {
        toast.ok(t("servers.rented.link.testOk"), r.gameFolder ? r.connection : t("servers.rented.link.noGameShort"));
        return;
      }
      if (!r.gameFolder && !anyway) {
        setNoGame(r);
        return;
      }
      if (editing) {
        await rentedUpdate(editing.id, f.name.trim(), spec, f.secret || null, remember);
        toast.ok(t("servers.rented.link.saved", { name: f.name.trim() }));
        qc.invalidateQueries({ queryKey: ["rented_get", editing.id] });
      } else {
        const res = await rentedAdd(f.name.trim(), spec, f.secret, remember);
        toast.ok(t("servers.rented.link.linked", { name: res.server.name }), res.secret === "memory" ? t("servers.rented.link.memoryNote") : undefined);
        nav(`/servers/${encodeURIComponent(res.server.id)}/overview`);
      }
      qc.invalidateQueries({ queryKey: sk.list });
      onClose();
    } catch (e) {
      const tr = trustOf(e);
      if (tr) setTrust(tr);
      else toast.error(e, t("servers.rented.link.failed"));
    } finally {
      setBusy(null);
    }
  };
  const accept = () => {
    if (!trust) return;
    setPin({ kind: trust.kind, fingerprint: trust.fingerprint, what: trust.what ?? null, accepted: new Date().toISOString() });
    setTrust(null);
    toast.ok(t("servers.rented.trust.trusted"), t("servers.rented.trust.again"));
  };
  const protoLabel = (p: Protocol) => t(`servers.rented.protocol.${p === "ftps-explicit" ? "ftpsExplicit" : p === "ftps-implicit" ? "ftpsImplicit" : p}`);
  return (
    <Modal open={open} onClose={onClose} width={640} title={editing ? t("servers.rented.link.editTitle", { name: editing.name }) : t("servers.rented.link.title")}
      footer={<>
        <Button variant="ghost" onClick={onClose}>{t("common.cancel")}</Button>
        <Button onClick={() => void go(false)} loading={busy === "test"} disabled={!!busy} data-testid="rented-test">{t("servers.rented.link.test")}</Button>
        <Button variant="primary" onClick={() => void go(true)} loading={busy === "link"} disabled={!!busy} data-testid="rented-link">
          {editing ? t("common.save") : t("servers.rented.link.link")}
        </Button>
      </>}>
      <div className="k-stack" data-testid="rented-link-dialog">
        <p className="k-hint">{t("servers.rented.link.intro")}</p>
        {trust && <TrustCard trust={trust} onTrust={accept} onCancel={() => setTrust(null)} />}
        {noGame && (
          <Banner tone="warn" title={t("servers.rented.link.noGameTitle")}
            actions={<Button size="s" onClick={() => { setNoGame(null); void go(true, true); }} data-testid="rented-link-anyway">{t("servers.rented.link.linkAnyway")}</Button>}>
            {t("servers.rented.link.noGameText", { connection: noGame.connection })}
          </Banner>
        )}
        <Field label={t("servers.rented.link.name")} error={bad("name") ? t("servers.rented.link.nameBad") : undefined}>
          <TextInput value={f.name} onChange={(e) => set("name", e.target.value)} placeholder={t("servers.list.namePlaceholder")} data-testid="rented-name" />
        </Field>
        <Field label={t("servers.rented.link.protocol")} hint={t("servers.rented.link.protocolHint")}>
          <Select value={f.protocol} data-testid="rented-protocol" options={PROTOCOLS.map((p) => ({ value: p, label: protoLabel(p) }))}
            onChange={(v) => { const p = v as Protocol; setF((x) => ({ ...x, protocol: p, port: portAfter(x.protocol, p, x.port), useKey: p === "sftp" && x.useKey })); setPin(null); }} />
        </Field>
        {f.protocol === "ftp" && (
          <Banner tone="err" title={t("servers.rented.link.plainTitle")}>
            <div className="k-stack" style={{ gap: 6 }}>
              <span>{t("servers.rented.link.plainText")}</span>
              <Toggle checked={f.plainOk} onChange={(v) => set("plainOk", v)} label={t("servers.rented.link.plainOk")} />
            </div>
          </Banner>
        )}
        <div className="k-row" style={{ gap: 12, alignItems: "flex-start" }}>
          <div style={{ flex: 3 }}>
            <Field label={t("servers.rented.link.host")} hint={t("servers.rented.link.hostHint")} error={bad("host") ? t("servers.rented.link.hostBad") : undefined}>
              <TextInput value={f.host} onChange={(e) => { set("host", e.target.value); setPin(null); }} mono spellCheck={false} data-testid="rented-host" />
            </Field>
          </div>
          <div style={{ flex: 1 }}>
            <Field label={t("servers.rented.link.port")} error={bad("port") ? t("servers.rented.link.portBad") : undefined}>
              <NumberInput value={f.port} integer min={1} max={65535} onCommit={(v) => { set("port", v); setPin(null); }} data-testid="rented-port" />
            </Field>
          </div>
        </div>
        <Field label={t("servers.rented.link.user")} error={bad("user") ? t("servers.rented.link.userBad") : undefined}>
          <TextInput value={f.user} onChange={(e) => set("user", e.target.value)} mono spellCheck={false} autoComplete="off" data-testid="rented-user" />
        </Field>
        {f.protocol === "sftp" && (
          <Toggle checked={f.useKey} onChange={(v) => set("useKey", v)} label={t("servers.rented.link.useKey")} hint={t("servers.rented.link.useKeyHint")} />
        )}
        {f.useKey && f.protocol === "sftp" && (
          <Field label={t("servers.rented.link.keyFile")} error={bad("key") ? t("servers.rented.link.keyBad") : undefined}>
            <PathPicker value={f.keyPath} onChange={(v) => set("keyPath", v)} />
          </Field>
        )}
        <Field label={f.useKey && f.protocol === "sftp" ? t("servers.rented.link.passphrase") : t("servers.rented.link.password")}
          hint={editing ? t("servers.rented.link.passwordKeep") : undefined} error={bad("secret") ? t("servers.rented.link.passwordBad") : undefined}>
          <TextInput type="password" value={f.secret} onChange={(e) => set("secret", e.target.value)} autoComplete="new-password" data-testid="rented-password" />
        </Field>
        <Toggle checked={remember} onChange={setRemember} label={t("servers.rented.link.remember")} hint={t("servers.rented.link.rememberHint")} />
        <Field label={t("servers.rented.link.dir")} hint={t("servers.rented.link.dirHint")} error={bad("dir") ? t("servers.rented.link.dirBad") : undefined}>
          <TextInput value={f.dir} onChange={(e) => set("dir", e.target.value)} mono spellCheck={false} data-testid="rented-dir" />
        </Field>
        <Field label={t("servers.rented.link.panel")} hint={t("servers.rented.link.panelHint")} error={bad("panel") ? t("servers.rented.link.panelBad") : undefined}>
          <TextInput value={f.panelUrl} onChange={(e) => set("panelUrl", e.target.value)} mono spellCheck={false} placeholder="https://" data-testid="rented-panel-url" />
        </Field>
        <Field label={t("servers.rented.link.limit")} hint={t("servers.rented.link.limitHint")}>
          <NumberInput value={f.limitKib} integer min={0} max={1_000_000} onCommit={(v) => set("limitKib", v)} />
        </Field>
        {pin && <p className="k-hint" data-testid="rented-pinned" data-menu-copy={pin.fingerprint}>{t("servers.rented.link.pinned", { fingerprint: pin.fingerprint })}</p>}
        {f.protocol !== "sftp" && f.port === defaultPort("sftp") && <p className="k-hint">{t("servers.rented.link.port22Hint")}</p>}
      </div>
    </Modal>
  );
}
