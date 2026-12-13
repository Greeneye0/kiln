// "Restore the game's data" (eml_data_plan / _apply / _undo / _latest, dev.29): the way out when another loader left
// archive files and backups in the game folder that Kiln's EML writer cannot prove it wrote, and every EML mod fails.
// The player verifies the game files in Steam, the launcher moves the leftover files into a dated folder under
// kiln/eml/displaced/ (never deleting one) and can move them back. The list of files comes from what the writer read
// at the last start; when Steam's check changed the game's index since, the plan says to start once more first.
// docs/kiln/engines.md, "Restore the game's data". 0.2.0-dev.33: shown on the Doctor page only, once the player asks
// for the check (pages/doctor/RestoreDataSection.tsx); no longer on Logs > Engines.
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useState, type ReactNode } from "react";
import * as api from "../api/commands";
import { t, useT } from "../i18n";
import { Banner, Button, Modal, errorText } from "../ui";

// One explicit check per mount. A reconnect or focus change cannot trigger recovery or refresh consent.
const onDemand = {
  retry: false, refetchOnMount: "always", refetchOnWindowFocus: false, refetchOnReconnect: false, gcTime: 0,
} as const;

/** `nothing`: what to say when there is nothing to restore (`why`: the backend's reason), and a line while it checks;
 *  without it, nothing is said then (as before). */
export function RestoreDataOffer({ gameId, nothing, onMoving }: { gameId: api.GameId; onMoving: (moving: boolean) => void; nothing?: (why: string | null) => ReactNode }) {
  const t = useT();
  const qc = useQueryClient();
  const TITLE = t("restoreDataOffer.title");
  const plan = useQuery({ queryKey: ["eml_data_plan", gameId], queryFn: () => api.emlDataPlan(gameId), ...onDemand });
  // Shared with EngineStatus.tsx.
  const engines = useQuery({ queryKey: ["engine_status", gameId] as const, queryFn: () => api.engineStatus(gameId) });
  const latest = useQuery({ queryKey: ["eml_data_latest", gameId], queryFn: () => api.emlDataLatest(gameId), enabled: !plan.isFetching, ...onDemand });
  const [open, setOpen] = useState(false);
  const [verifiedFor, setVerifiedFor] = useState<string | null>(null);
  const verified = !!verifiedFor && verifiedFor === plan.data?.fingerprint;
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  const [result, setMoved] = useState<api.DataRestoreMoved | null | undefined>(undefined);
  const moved = result === null ? null : result ?? latest.data;
  const action = async (undo: boolean) => {
    setBusy(true); onMoving(true); setError("");
    try {
      if (undo && moved) { await api.emlDataUndo(gameId, moved.folder); setMoved(null); await plan.refetch(); }
      else if (plan.data && verified) { setMoved(await api.emlDataApply(gameId, plan.data.fingerprint, verified)); setOpen(false); }
    } catch (e) {
      setVerifiedFor(null);
      setError(errorText(e));
      await plan.refetch();
    } finally {
      void qc.invalidateQueries({ queryKey: ["doctor_scan", gameId] });
      onMoving(false);
      setBusy(false);
    }
  };
  if (!busy && (plan.isPending || plan.isFetching || latest.isPending || latest.isFetching)) return <p className="k-muted" role="status" style={{ margin: 0 }}>{t("doctor.restore.checking")}</p>;
  if (latest.error && result === undefined) return <Banner tone="warn" title={TITLE}>{errorText(latest.error)}</Banner>;
  if ((!plan.data || plan.error) && !moved) {
    if (error) return <Banner tone="warn" title={TITLE}>{error}</Banner>;
    // no plan: say why only when the last start reported unproven data (the index changed since, the game runs, …)
    const state = engines.data?.find((e) => e.kind === "eml")?.state;
    if (plan.error && hasUnprovenRecovery(state)) return <Banner tone="warn" title={TITLE}>{errorText(plan.error)}</Banner>;
    // in kiln mode, the BASE a restore goes back to
    return <>{nothing?.(plan.error ? errorText(plan.error) : null)}<SfiRestoreBase gameId={gameId} /></>;
  }
  return <>
    <Banner tone="warn" title={TITLE}>
      {moved ? <><p>{t("restoreDataOffer.moved", { folder: moved.folder })}</p><ul>{moved.files.map((f) => <li key={f.from}>{f.from}</li>)}</ul>
        <p>{t("restoreDataOffer.freshBackup")}</p>
        <Button disabled={busy} onClick={() => void action(true)}>{t("restoreDataOffer.undo")}</Button></>
        : <><p>{t("restoreDataOffer.offer")}</p>
          <Button onClick={() => { setVerifiedFor(null); setError(""); setOpen(true); }}>{TITLE}</Button></>}
      {error && <p role="alert">{error}</p>}
    </Banner>
    <Modal open={open} onClose={() => setOpen(false)} locked={busy} title={TITLE} footer={<>
      <Button variant="ghost" disabled={busy} onClick={() => setOpen(false)}>{t("common.cancel")}</Button>
      <Button disabled={!verified || busy} onClick={() => void action(false)}>{t("restoreDataOffer.moveAside")}</Button></>}>
      <p>{t("restoreDataOffer.explain")}</p>
      <p>{t("restoreDataOffer.repaired")}</p>
      <ul>{plan.data?.files.map((f) => <li key={f.from}>{f.from} ({size(f.size)})</li>)}</ul>
      <label><input type="checkbox" checked={verified} onChange={(e) => setVerifiedFor(e.target.checked ? plan.data?.fingerprint ?? null : null)} />{" "}{t("restoreDataOffer.verified")}</label>
      {error && <p role="alert">{error}</p>}
    </Modal>
  </>;
}

const size = (bytes: number) => bytes >= 1024 * 1024 ? t("restoreDataOffer.mb", { size: (bytes / (1024 * 1024)).toFixed(1) }) : t("restoreDataOffer.kb", { size: Math.max(1, Math.round(bytes / 1024)) });

/** The last start's EML state says the writer found game data it cannot prove it wrote (`recovery.unproven`). */
export function hasUnprovenRecovery(state: unknown): boolean {
  if (!state || typeof state !== "object" || !("recovery" in state)) return false;
  const r = state.recovery;
  return !!r && typeof r === "object" && "unproven" in r && r.unproven === true;
}

// kiln_manage::restore_data::base_origin
/** In kiln mode, where "Restore the game's data" takes the game: the BASE kiln-eml's receipt records, by its exact label
 *  (never "vanilla"), and how to get there (no mod that changes the game's data, one start through Kiln: kiln-eml's
 *  ownership-checked restore). An offer, not a restore that happened. Asked once: it hashes the backups. */
export function SfiRestoreBase({ gameId }: { gameId: api.GameId }) {
  const t = useT();
  const q = useQuery({ queryKey: ["eml_data_base", gameId], queryFn: () => api.emlDataBase(gameId), ...onDemand });
  const b = q.isFetching || q.error ? null : q.data;
  if (!b) return null;
  const title = t("sfBackend.restoreBase.title");
  if (b.state === "unknown" || !b.label) {
    return <Banner tone="warn" title={title}><div data-base-origin="unknown">
      <p>{t("sfBackend.restoreBase.unknown", { reason: b.reason ?? "?" })}</p>
      <p>{t("sfBackend.restoreBase.vanilla")}</p>
    </div></Banner>;
  }
  return <Banner tone="info" title={title}><div data-base-origin={b.token ?? ""} data-baseline={b.baselineSha256 ?? ""}>
    <p>{t("sfBackend.restoreBase.base", { label: b.label })}</p>
    {b.reason && <p className="k-hint">{b.reason}</p>}
    <p>{t("sfBackend.restoreBase.how")}</p>
    <p>{t("sfBackend.restoreBase.save")}</p>
    <p>{t("sfBackend.restoreBase.vanilla")}</p>
  </div></Banner>;
}
