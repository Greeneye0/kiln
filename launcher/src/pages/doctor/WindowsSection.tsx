// Kiln Doctor's "Windows settings" (0.2.0-dev.33; doctor_admin_*; docs/kiln/launcher/doctor.md): settings outside the
// game folder that stop Windows from loading Kiln into enshrouded.exe, which only an administrator can change. The check
// reads them without asking; a fix or an Undo asks Windows' administrator prompt (UAC) once, and a No there changes
// nothing and says so (no error). Two fixes lower a Windows protection (KnownDLLs, "Prefer System32 images"): each has
// its own confirm that says plainly what is lowered, needs the player's tick, and offers "Keep the protection", which is
// remembered (the finding then shows quietly, with "Show the fix again"). There is no "fix all". Windows only: elsewhere
// the check answers `supported: false` and nothing shows.
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useState } from "react";
import * as api from "../../api/commands";
import type { DoctorAdminFinding, DoctorAdminUndo, DoctorRegData, GameId } from "../../api/commands";
import { hasKey, useT, type TFunction } from "../../i18n";
import { Badge, Button, Card, Modal, Spinner, StatusPill, errorText, fmtAgo, toast, type Tone } from "../../ui";

export const doctorAdminKey = (gameId: GameId) => ["doctor_admin_scan", gameId] as const;

const TONE: Record<DoctorAdminFinding["level"], Tone> = { problem: "err", warning: "warn", info: "info" };

/** A value as the confirm lists it. */
function dataText(d: DoctorRegData | undefined): string {
  if (!d) return "";
  switch (d.type) {
    case "sz": case "expand-sz": return d.data;
    case "multi-sz": return d.data.join(", ");
    case "dword": return `0x${d.data.toString(16)}`;
    case "qword": return d.data;
    case "binary": return d.data.map((b) => b.toString(16).padStart(2, "0")).join(" ");
    case "other": {
      if ((d.data.kind === 1 || d.data.kind === 2) && d.data.bytes.length % 2 === 0) {
        let s = "";
        for (let i = 0; i < d.data.bytes.length; i += 2) {
          s += String.fromCharCode(d.data.bytes[i]! | (d.data.bytes[i + 1]! << 8));
        }
        return s.replace(/\0+$/, "");
      }
      return `${d.data.bytes.length} bytes`;
    }
  }
}

function adminWords(t: TFunction, f: { id: string; title: string; text: string; args?: Record<string, string> }) {
  const base = `doctor.admin.${f.id}`;
  if (!hasKey(`${base}.title`)) return { title: f.title, text: f.text };
  if (f.id === "appcompat-layer" && f.args?.programs && f.args.programs.toLowerCase() !== "enshrouded.exe" && hasKey(`${base}.titlePrograms`)) {
    return { title: t(`${base}.titlePrograms`, f.args), text: t(`${base}.textPrograms`, f.args) };
  }
  return { title: t(`${base}.title`, f.args ?? {}), text: t(`${base}.text`, f.args ?? {}) };
}

export function WindowsSection({ gameId }: { gameId: GameId }) {
  const t = useT();
  const qc = useQueryClient();
  const q = useQuery({ queryKey: doctorAdminKey(gameId), queryFn: () => api.doctorAdminScan(gameId), retry: false, refetchOnWindowFocus: false });
  const [asking, setAsking] = useState<DoctorAdminFinding | null>(null);
  const [undoing, setUndoing] = useState<DoctorAdminUndo | null>(null);
  const [busy, setBusy] = useState<string | null>(null);
  const recheck = async () => {
    await qc.invalidateQueries({ queryKey: doctorAdminKey(gameId) });
    // the Doctor page's own check (DoctorPage.tsx doctorKey; not imported: that page imports this one)
    await qc.invalidateQueries({ queryKey: ["doctor_scan", gameId] });
  };
  if (q.error) {
    return <Card data-doctor-section="windows" title={t("doctor.admin.title")}><p className="k-muted" style={{ margin: 0 }}>{errorText(q.error)}</p></Card>;
  }
  const scan = q.data;
  if (!scan?.supported) return null;

  const outcome = (o: api.DoctorAdminOutcome, undo: boolean) => {
    if (o.state === "declined") toast.info(t("doctor.admin.declined"));
    else if (undo) toast.ok(o.action === "knowndlls-dinput8" ? t("doctor.admin.undoneRestart") : t("doctor.admin.undone"));
    else toast.ok(o.action === "knowndlls-dinput8" ? t("doctor.admin.doneRestart") : t("doctor.admin.done"));
  };
  const fix = async (f: DoctorAdminFinding, choice: string) => {
    setBusy(f.id);
    try { outcome(await api.doctorAdminRepair(gameId, f.id, f.token, choice), false); }
    catch (e) { toast.error(api.toKilnError(e)); }
    finally { setBusy(null); setAsking(null); await recheck(); }
  };
  const undo = async (r: DoctorAdminUndo) => {
    setBusy(r.id);
    try { outcome(await api.doctorAdminUndo(r.id, r.token), true); }
    catch (e) { toast.error(api.toKilnError(e)); }
    finally { setBusy(null); setUndoing(null); await recheck(); }
  };
  const choose = async (f: DoctorAdminFinding, keep: boolean) => {
    setBusy(f.id);
    try {
      await api.doctorAdminChoice(f.action, keep);
      toast.ok(keep ? t("doctor.admin.kept") : t("doctor.admin.shownAgain"));
    } catch (e) { toast.error(api.toKilnError(e)); }
    finally { setBusy(null); setAsking(null); await recheck(); }
  };

  return (
    <>
      <Card data-doctor-section="windows" title={t("doctor.admin.title")} sub={t("doctor.admin.sub")}>
        {scan.findings.length === 0
          ? <p className="k-muted" style={{ margin: 0 }} data-admin-clean>{t("doctor.admin.clean")}</p>
          : <ul style={{ listStyle: "none", margin: 0, padding: 0, display: "grid", gap: 14 }} aria-label={t("doctor.admin.title")}>
              {scan.findings.map((f) => {
                const w = adminWords(t, f);
                return (
                  <li key={f.id} data-admin-finding={f.id} data-kept={f.kept ? "" : undefined} className="k-stack" style={{ gap: 6 }}>
                    <div style={{ display: "flex", gap: 10, alignItems: "center", flexWrap: "wrap" }}>
                      <StatusPill tone={f.kept ? "idle" : TONE[f.level]}>{f.kept ? t("doctor.admin.keptPill") : t(`doctor.level.${f.level}`)}</StatusPill>
                      <strong style={{ flex: 1 }}>{w.title}</strong>
                      {f.lowersProtection && <Badge tone="warn">{t("doctor.admin.protectionBadge")}</Badge>}
                      {f.kept
                        ? <Button disabled={busy !== null} onClick={() => void choose(f, false)}>{busy === f.id ? <Spinner /> : t("doctor.admin.showAgain")}</Button>
                        : <Button variant="primary" disabled={busy !== null} onClick={() => setAsking(f)} aria-label={t("doctor.fixAria", { title: w.title })}>
                            {busy === f.id ? <Spinner /> : t("doctor.admin.fix")}
                          </Button>}
                    </div>
                    {f.kept
                      ? <p className="k-muted" style={{ margin: 0 }}>{t("doctor.admin.keptText", { ago: fmtAgo(f.kept) })}</p>
                      : <p style={{ margin: 0 }}>{w.text}</p>}
                  </li>
                );
              })}
            </ul>}
        {scan.undo.length > 0 && (
          <div style={{ marginTop: 14 }}>
            <strong>{t("doctor.admin.undoTitle")}</strong>
            <ul style={{ listStyle: "none", margin: "8px 0 0", padding: 0, display: "grid", gap: 8 }} aria-label={t("doctor.admin.undoTitle")}>
              {scan.undo.map((r) => (
                <li key={r.id} data-admin-undo={r.id} style={{ display: "flex", gap: 10, alignItems: "center" }}>
                  <span style={{ flex: 1 }}>
                    {hasKey(`doctor.admin.${r.action}.done`) ? t(`doctor.admin.${r.action}.done`) : r.action}
                    <span className="k-muted"> · {fmtAgo(r.at)}</span>
                  </span>
                  <Button size="s" disabled={busy !== null} onClick={() => setUndoing(r)} aria-label={t("doctor.admin.undoAria", { when: fmtAgo(r.at) })}>
                    {busy === r.id ? <Spinner /> : t("doctor.history.undo")}
                  </Button>
                </li>
              ))}
            </ul>
          </div>
        )}
      </Card>
      {asking && (asking.lowersProtection
        ? <ProtectionConfirm key={asking.token} f={asking} busy={busy !== null} onClose={() => setAsking(null)} onFix={() => void fix(asking, asking.action)} onKeep={() => void choose(asking, true)} />
        : <Modal open onClose={() => busy === null && setAsking(null)} locked={busy !== null} title={adminWords(t, asking).title}
            footer={<>
              <Button onClick={() => setAsking(null)} disabled={busy !== null}>{t("doctor.confirm.cancel")}</Button>
              <Button variant="primary" data-autofocus disabled={busy !== null} onClick={() => void fix(asking, "fix")}>
                {busy !== null ? <><Spinner /> {t("doctor.admin.waitingUac")}</> : t("doctor.admin.yes")}
              </Button>
            </>}>
            <div className="k-stack" style={{ gap: 10 }}>
              <Changes t={t} f={asking} />
              <p className="k-muted" style={{ margin: 0 }}>{t("doctor.admin.uac")}</p>
              <p className="k-muted" style={{ margin: 0 }}>{t("doctor.admin.undoNote")}</p>
            </div>
          </Modal>)}
      <Modal open={!!undoing} onClose={() => busy === null && setUndoing(null)} locked={busy !== null} title={t("doctor.undo.title")}
        footer={<>
          <Button onClick={() => setUndoing(null)} disabled={busy !== null}>{t("doctor.confirm.cancel")}</Button>
          <Button variant="primary" data-autofocus disabled={busy !== null} onClick={() => undoing && void undo(undoing)}>
            {busy !== null ? <><Spinner /> {t("doctor.admin.waitingUac")}</> : t("doctor.undo.yes")}
          </Button>
        </>}>
        {undoing && (
          <div className="k-stack" style={{ gap: 10 }}>
            <ul style={{ margin: 0, paddingLeft: 20 }} aria-label={t("doctor.confirm.listLabel")}>
              {undoing.changes.map((c, i) => <li key={i} style={{ overflowWrap: "anywhere" }}>{t("doctor.admin.putBack", { name: c.name || t("doctor.admin.defaultValue"), key: `HKLM\\${c.key}`, value: dataText(c.before) })}</li>)}
            </ul>
            {api.doctorAdminLowers(undoing.action) && <p className="k-muted" style={{ margin: 0 }}>{t("doctor.admin.undoProtection")}</p>}
            <p className="k-muted" style={{ margin: 0 }}>{t("doctor.admin.uac")}</p>
          </div>
        )}
      </Modal>
    </>
  );
}

/** The registry values a fix changes: where, what it is, what it becomes. */
function Changes({ t, f }: { t: TFunction; f: DoctorAdminFinding }) {
  return (
    <ul style={{ margin: 0, paddingLeft: 20 }} aria-label={t("doctor.confirm.listLabel")}>
      {f.entries.map((e, i) => (
        <li key={i} style={{ overflowWrap: "anywhere" }}>
          {e.after
            ? t("doctor.admin.changeValue", { name: e.name || t("doctor.admin.defaultValue"), key: `HKLM\\${e.key}`, from: dataText(e.data), to: dataText(e.after) })
            : t("doctor.admin.removeValue", { name: e.name || t("doctor.admin.defaultValue"), key: `HKLM\\${e.key}`, value: dataText(e.data) })}
        </li>
      ))}
    </ul>
  );
}

/** The confirm of a fix that lowers a Windows protection: what is lowered, in plain words, and the player's own tick. */
function ProtectionConfirm({ f, busy, onClose, onFix, onKeep }: { f: DoctorAdminFinding; busy: boolean; onClose: () => void; onFix: () => void; onKeep: () => void }) {
  const t = useT();
  const [sure, setSure] = useState(false);
  const base = `doctor.admin.${f.id}`;
  return (
    <Modal open onClose={() => !busy && onClose()} locked={busy} title={t("doctor.admin.protectionTitle")} width={620}
      footer={<>
        <Button onClick={onClose} disabled={busy}>{t("doctor.confirm.cancel")}</Button>
        <Button data-autofocus onClick={onKeep} disabled={busy}>{t("doctor.admin.keep")}</Button>
        <Button variant="danger" disabled={!sure || busy} onClick={onFix}>
          {busy ? <><Spinner /> {t("doctor.admin.waitingUac")}</> : t("doctor.admin.lowerYes")}
        </Button>
      </>}>
      <div className="k-stack" style={{ gap: 10 }} data-protection-confirm={f.id}>
        <p style={{ margin: 0 }}><strong>{t(`${base}.title`)}</strong></p>
        <p style={{ margin: 0 }}>{t(`${base}.lowers`)}</p>
        <p style={{ margin: 0 }}>{t(`${base}.why`)}</p>
        <p className="k-muted" style={{ margin: 0 }}>{t(`${base}.scope`)}</p>
        <Changes t={t} f={f} />
        <p className="k-muted" style={{ margin: 0 }}>{t("doctor.admin.keepNote")}</p>
        <label style={{ display: "flex", gap: 8, alignItems: "flex-start" }}>
          <input type="checkbox" checked={sure} onChange={(e) => setSure(e.target.checked)} />
          <span>{t(`${base}.tick`)}</span>
        </label>
        <p className="k-muted" style={{ margin: 0 }}>{t("doctor.admin.uac")} {t("doctor.admin.undoNote")}</p>
      </div>
    </Modal>
  );
}
