// Mounted once beside the other hosts (main.tsx), in either look: the open window, the messages for what went in after
// a game closed, and the sentences the launcher's start had about an update a crash interrupted.
import { useQueryClient } from "@tanstack/react-query";
import { useEffect } from "react";
import { onKilnEvent } from "../api/commands";
import { useDistribution } from "../api/hooks";
import { useT } from "../i18n";
import { useModUpdates } from "../shell/modUpdates";
import { Button, Modal, toast } from "../ui";
import * as api from "./api";
import { APPLIED_EVENT, keyOf, type Blocked } from "./api";
import { BlockedActions } from "./BlockedActions";
import { closeWindow, sayApplied, useModInstallStore } from "./flows";
import { HistoryWindow } from "./HistoryWindow";
import { UndoWindow } from "./UndoWindow";
import { UpdateWindow } from "./UpdateWindow";
import { blockedSentence } from "./words";
import "./style.css";

export function ModUpdateHost() {
  return useDistribution() === "direct" ? <Direct /> : null;
}

function Direct() {
  const t = useT();
  const qc = useQueryClient();
  const win = useModInstallStore((s) => s.win);
  const seq = useModInstallStore((s) => s.seq);
  const updates = useModUpdates();

  useEffect(() => {
    let live = true;
    let off: (() => void) | undefined;
    onKilnEvent(APPLIED_EVENT, (outcomes) => sayApplied(qc, outcomes)).then((f) => (live ? (off = f) : f())).catch(() => {});
    void api.notes().then((lines) => { for (const line of lines) toast.info(t("modInstall.toast.atStart"), line, { ms: 0 }); }).catch(() => {});
    return () => { live = false; off?.(); };
    // once: the start's sentences are handed out once
  }, []);

  if (!win) return null;
  const sourceMoved = (b: Blocked) => !!updates.data?.mods.some((s) => keyOf({ kind: s.libraryRef.kind, id: s.libraryRef.id }) === keyOf(b) && s.reason === "source_conflict");
  if (win.kind === "update") return <UpdateWindow key={seq} win={win} sourceMoved={sourceMoved} />;
  if (win.kind === "undo") return <UndoWindow key={seq} win={win} />;
  if (win.kind === "history") return <HistoryWindow key={seq} win={win} />;
  const b = win.blocked;
  return (
    <Modal open onClose={closeWindow} title={t("modInstall.window.titleOne", { name: b.name })} footer={<Button onClick={closeWindow}>{t("common.close")}</Button>}>
      <div className="k-mi" data-testid="kiln-window">
        <p>{blockedSentence(t, b)}</p>
        {!b.kiln && <p className="k-mi-note warn">{t("modInstall.noKilnYet")}</p>}
        <BlockedActions at={win.at} blocked={b} />
      </div>
    </Modal>
  );
}
