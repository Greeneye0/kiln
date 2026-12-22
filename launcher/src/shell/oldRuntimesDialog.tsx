// Runtime's "Remove old runtimes (426 MB)" and its dialog: one row per runtime zip the launcher keeps, with a tick where
// the player can remove it and the reason where it stays. Nothing goes without the dialog's button. The same in every
// build; only the direct launchers download a runtime, so only they say that one can be downloaded again.
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { useEffect, useRef, useState, type ReactNode } from "react";
import * as api from "../api/commands";
import type { OldRuntime, RuntimesRemoved } from "../api/commands";
import { qk, useDistribution } from "../api/hooks";
import { formatLocale, useT } from "../i18n";
import { Banner, Button, Modal, fmtBytes, toast } from "../ui";
import { isTicked, keptWords, oldRuntimesButton, oldRuntimesView, rowId, sizeOf, stayedWords, tickedRows, userNames, type Ticks } from "./oldRuntimes";

/** The button for Runtime's bundle list, or null where there is nothing to remove. */
export function useOldRuntimes(): ReactNode {
  const t = useT();
  const old = useQuery({ queryKey: qk.runtimeOld, queryFn: api.runtimeOld });
  const [open, setOpen] = useState(false);
  const list = old.data ?? [];
  const button = oldRuntimesButton(list);
  if (!button && !open) return null;
  return (
    <>
      <Button size="s" data-testid="old-runtimes" onClick={() => { void old.refetch(); setOpen(true); }}>
        {button?.size ? t("runtime.old.buttonSize", { size: fmtBytes(button.size) }) : t("runtime.old.button")}
      </Button>
      {open && <OldRuntimesDialog list={list} onClose={() => setOpen(false)} />}
    </>
  );
}

function OldRuntimesDialog({ list, onClose }: { list: OldRuntime[]; onClose: () => void }) {
  const t = useT();
  const qc = useQueryClient();
  const nexus = useDistribution() === "nexus";
  const [ticks, setTicks] = useState<Ticks>({});
  const [result, setResult] = useState<RuntimesRemoved | null>(null);
  const view = oldRuntimesView(list);
  const rows = tickedRows(view, ticks);
  const size = fmtBytes(sizeOf(rows));
  const remove = useMutation({
    mutationFn: () => api.runtimeRemoveOld(rows.map(({ file, stamp }) => ({ file, stamp }))),
    onSuccess: (out) => {
      // what a game can be updated to comes from the same list
      for (const queryKey of [qk.runtimeList, ["game_status"], ["runtime_status"]]) void qc.invalidateQueries({ queryKey });
      if (out.stayed.length) return setResult(out);
      toast.ok(t("runtime.old.removed", { count: out.removed.length, size: fmtBytes(out.freed) }));
      onClose();
    },
    onError: (e) => toast.error(e),
  });
  // while files go the dialog stays (Escape, a click beside it, Close), so what could not be removed is said in it. Not
  // `locked`: that moves the focus out of the dialog and back
  const busy = remove.isPending;
  const close = () => { if (!busy) onClose(); };
  // nothing in it can be pressed then, so Tab stays put (it would reach the page behind). If it is still open after, the
  // focus goes to Close: the pressed button was disabled, which left the focus on the page
  const closeButton = useRef<HTMLButtonElement>(null);
  useEffect(() => {
    if (!busy) return;
    const tab = (e: KeyboardEvent) => { if (e.key === "Tab") e.preventDefault(); };
    window.addEventListener("keydown", tab, true);
    return () => {
      window.removeEventListener("keydown", tab, true);
      const b = closeButton.current;
      if (b?.isConnected && !b.closest("[role=dialog]")?.contains(document.activeElement)) b.focus();
    };
  }, [busy]);
  return (
    <Modal open onClose={close} title={t("runtime.old.button")} width={720} footer={(
      <>
        <Button ref={closeButton} variant="ghost" disabled={busy} onClick={close}>{t("common.close")}</Button>
        <Button variant="primary" data-testid="old-runtimes-remove" disabled={!rows.length} loading={busy} onClick={() => { setResult(null); remove.mutate(); }}>
          {rows.length ? t("runtime.old.remove", { count: rows.length, size }) : t("runtime.old.removeNone")}
        </Button>
      </>
    )}>
      <p style={{ margin: 0 }} data-testid="old-runtimes-about">{t("runtime.old.about")} {t(nexus ? "runtime.old.againNexus" : "runtime.old.again")}</p>
      {result && (
        <Banner tone="warn" title={t("runtime.old.notAll")}>
          <div data-testid="old-runtimes-result">
            {result.stayed.map((s) => <div key={s.file} title={s.stayed === "failed" ? s.message : undefined}>{stayedWords(t, s)}</div>)}
            {result.removed.length > 0 && <div>{t("runtime.old.freed", { size: fmtBytes(result.freed) })}</div>}
          </div>
        </Banner>
      )}
      {view.unread.length > 0 && (
        <Banner tone="warn"><span data-testid="old-runtimes-unread" title={view.unread.map((u) => u.path).join("\n")}>{t("runtime.old.unread", { names: userNames(view.unread) })}</span></Banner>
      )}
      {view.offered.length > 0 ? (
        <div role="group" aria-label={t("runtime.old.list")} data-testid="old-runtimes-offered">
          {view.offered.map((r) => (
            <label key={rowId(r)} className="k-list-item clickable" title={r.file}>
              <input type="checkbox" className="k-check" checked={isTicked(r, ticks)} disabled={busy} onChange={(e) => { const on = e.target.checked; setTicks((x) => ({ ...x, [rowId(r)]: on })); }} />
              <Row r={r} note={r.setAside ? t("runtime.old.setAside") : !r.ticked ? t("runtime.old.recent") : undefined} />
            </label>
          ))}
        </div>
      ) : <p className="k-hint" style={{ margin: 0 }}>{t("runtime.old.none")}</p>}
      {view.kept.length > 0 && (
        <div data-testid="old-runtimes-kept">
          <h3 className="k-card-title" data-testid="old-runtimes-stay" style={{ fontSize: 17, margin: "4px 0 10px" }}>{t("runtime.old.stay")}</h3>
          {/* in line with the rows above, where the tick is */}
          {view.kept.map((r) => <div key={rowId(r)} className="k-list-item" title={r.file}><span className="k-check-gap" /><Row r={r} note={keptWords(t, r.kept!)} /></div>)}
        </div>
      )}
    </Modal>
  );
}

function Row({ r, note }: { r: OldRuntime; note?: string }) {
  const built = r.created ? new Date(r.created) : null;
  return (
    <>
      <span className="k-stack" style={{ gap: 1, flex: 1, minWidth: 0 }}>
        <span className="k-mono k-ellipsis">{r.version}</span>
        {/* two even lines where a long language needs them, never one word alone */}
        {note && <span className="k-hint" style={{ textWrap: "balance" }}>{note}</span>}
      </span>
      <span className="k-muted" style={{ flex: "none" }}>{built && !Number.isNaN(built.getTime()) ? built.toLocaleDateString(formatLocale(), { dateStyle: "medium" }) : "-"}</span>
      <span style={{ flex: "none", minWidth: 68, textAlign: "right" }}>{fmtBytes(r.size)}</span>
    </>
  );
}
