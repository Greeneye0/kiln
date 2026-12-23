// (0.2.0-dev.32.37, Pawz: "put a Crucible pack on a server from its code") The server Mods page's "Use a Crucible code":
// a code or link (the only text field: the code itself), Paste from the clipboard as Got a code? does, then the pack's
// preview for this server (crucible_server_preview: the pack, its creator, its checks, what goes on and comes off the
// server, the settings files and game settings it writes) and "I trust this pack", then the same put-on flow as Pack
// Studio's "Put on a server" (serverPackPut.tsx): the server's mods become the pack's server part, the launcher's others
// into its backups with Undo, its settings into kiln/config, its game settings into enshrouded_server.json. The asks show
// in the Mods page's own AskHost.
import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useRef, useState } from "react";
import * as api from "../../api/commands";
import type { CrucibleServerPreview } from "../../api/commands";
import { useT } from "../../i18n";
import { Banner, Button, Modal, TextInput, runTask } from "../../ui";
import { checksLine, codeInput, crucibleTarget } from "../../crucible/code";
import { clipboardPrefill } from "../../crucible/prefill";
import { crucibleError, readClipboard, useCrucibleOn } from "../../crucible/state";
import { PackPlanPreview, putPack, serverKilnOld } from "./serverPackPut";

/** The header button: shown only while Crucible is on. */
export function CrucibleCodeButton({ disabled, onClick }: { disabled: boolean; onClick: () => void }) {
  const t = useT();
  if (!useCrucibleOn()) return null;
  return <Button size="s" disabled={disabled} onClick={onClick} data-testid="server-crucible-code">{t("servers.crucibleCode.button")}</Button>;
}

export function ServerCrucibleCode({ id, name, onClose }: { id: string; name: string; onClose: () => void }) {
  const t = useT();
  const qc = useQueryClient();
  const [value, setValue] = useState("");
  const [err, setErr] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [preview, setPreview] = useState<CrucibleServerPreview | null>(null);
  const [trust, setTrust] = useState(false);
  const typed = useRef(false);
  // the clipboard's code (or link) is filled in when it holds one, as Got a code? does
  useEffect(() => {
    let live = true;
    void clipboardPrefill(readClipboard).then((v) => { if (live && v && !typed.current) setValue(v); });
    return () => { live = false; };
  }, []);
  const paste = async () => {
    const v = await clipboardPrefill(readClipboard);
    if (!v) { setErr(t("crucible.code.pasteNone")); return; }
    typed.current = true;
    setValue(v);
    setErr(null);
  };
  const open = async () => {
    const target = crucibleTarget(value);
    if (!target) { setErr(t("crucible.err.notFound")); return; }
    setBusy(true);
    setErr(null);
    try {
      setPreview(await runTask<CrucibleServerPreview>(() => api.crucibleServerPreview(id, target), { quiet: true }));
      setTrust(false);
    } catch (e) { setErr(crucibleError(e)); }
    finally { setBusy(false); }
  };
  const go = async () => {
    if (!preview) return;
    setBusy(true);
    try {
      await putPack({
        qc, server: { id, name }, plan: preview.plan,
        install: (answers) => api.crucibleServerPut(id, preview.preview.version.id, answers),
        done: t("servers.crucibleCode.done", { pack: preview.preview.pack.title, server: name }), failed: t("servers.crucibleCode.failed"),
        flowTitle: t("servers.crucibleCode.flowTitle", { pack: preview.preview.pack.title, server: name }), stepLabel: t("studio.serverPack.stepPack"), close: onClose,
      });
    } finally { setBusy(false); }
  };
  const pv = preview?.preview;
  const line = checksLine(pv?.version.checks);
  const problems = line?.kind === "problems";
  const checksText = !line ? null : line.kind === "passed" ? t("crucible.checks.passed") : line.kind === "warnings" ? t("crucible.checks.lineWarnings", { count: line.count })
    : line.kind === "problems" ? t("crucible.checks.lineProblems", { count: line.count }) : line.kind === "pending" ? t("crucible.checks.pending") : t("crucible.checks.lineFailed");
  const owner = pv?.pack.owner?.name || null;
  // the server's own Kiln decides; where it is not known, a pack that needs a newer Kiln than this launcher's waits, as Got
  // a code?'s Install does (crucible/Preview.tsx installBlock)
  const waits = !!preview && preview.plan.kiln.ok === null && !preview.preview.kiln.ok;
  return (
    <Modal open onClose={onClose} title={pv ? t("servers.crucibleCode.titlePack", { pack: pv.pack.title, server: name }) : t("servers.crucibleCode.title", { server: name })}
      footer={<>
        <Button variant="ghost" onClick={onClose}>{t("common.cancel")}</Button>
        {pv ? <Button variant="primary" loading={busy} disabled={!trust || problems || waits || serverKilnOld(preview?.plan)} onClick={() => void go()} data-testid="server-crucible-put">{t("studio.serverPack.go")}</Button>
          : <Button variant="primary" loading={busy} disabled={!value.trim()} onClick={() => void open()} data-testid="server-crucible-open">{t("common.open")}</Button>}
      </>}>
      {!pv && (
        <>
          <p className="kst-p">{t("servers.crucibleCode.lead")}</p>
          <form className="kcr-code-form" onSubmit={(e) => { e.preventDefault(); void open(); }}>
            <TextInput mono autoFocus value={value} placeholder="H7QK-3MZP" aria-label={t("crucible.code.title")} data-testid="server-crucible-code-input"
              onChange={(e) => { typed.current = true; const v = e.target.value; setValue(/[:/]/.test(v) ? v.trim() : codeInput(v)); setErr(null); }} />
            <Button type="button" size="s" onClick={() => void paste()} data-testid="server-crucible-paste">{t("crucible.code.paste")}</Button>
          </form>
          {busy && <p className="k-hint" role="status">{t("servers.crucibleCode.reading")}</p>}
        </>
      )}
      {err && <p className="k-hint k-tone-err" role="alert" data-testid="server-crucible-error">{err}</p>}
      {pv && preview && (
        <div className="k-stack" style={{ gap: 8 }} data-testid="server-crucible-pack">
          <p className="kst-p">
            <b>{pv.pack.title}</b> {owner && <span className="kst-dim">{t("crucible.preview.by", { name: owner })}</span>}{" "}
            <span className="kst-dim">{t("crucible.preview.versionN", { version: pv.version.version, number: pv.version.number })}</span>
          </p>
          {checksText && <p className={"k-hint" + (problems ? " k-tone-err" : "")} data-testid="server-crucible-checks">{checksText}</p>}
          <p className="kst-p">{t("servers.crucibleCode.what")}</p>
          <PackPlanPreview plan={preview.plan} kilnBlocked={waits} server={id} onLeave={onClose} testid="server-crucible" />
          {(preview.settings.length > 0 || preview.gameSettings) && (
            <div data-testid="server-crucible-settings">
              <h4 className="kst-h3">{t("servers.crucibleCode.settingsTitle")}</h4>
              <ul>
                {preview.settings.map((f) => <li key={f} className="k-mono">{f}</li>)}
                {preview.gameSettings && <li>{t("servers.crucibleCode.gameSettings")}</li>}
              </ul>
            </div>
          )}
          {preview.plan.leftOut.length > 0 && <p className="k-hint">{t("servers.crucibleCode.leftOut", { names: preview.plan.leftOut.join(", ") })}</p>}
          <Banner tone="warn" title={t("crucible.preview.warning")}>
            <label className="kcr-tick">
              <input type="checkbox" className="k-check" checked={trust} onChange={(e) => setTrust(e.target.checked)} data-testid="server-crucible-trust" />
              <span>{owner ? t("crucible.preview.trust", { name: owner }) : t("crucible.preview.trustFile")}</span>
            </label>
          </Banner>
          <Button size="s" variant="ghost" onClick={() => { setPreview(null); setErr(null); }} data-testid="server-crucible-other">{t("servers.crucibleCode.anotherCode")}</Button>
        </div>
      )}
    </Modal>
  );
}
