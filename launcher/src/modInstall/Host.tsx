// Mounted once beside the other hosts (main.tsx), in either look: the open window, the messages for what went in after
// a game closed, and the sentences the launcher's start had about an update a crash interrupted.
import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useRef } from "react";
import { onKilnEvent } from "../api/commands";
import { useDistribution } from "../api/hooks";
import { useT } from "../i18n";
import { useModUpdates } from "../shell/modUpdates";
import { Button } from "../ui";
import { keyOf, NEWS_EVENT, type Blocked } from "./api";
import { BlockedActions } from "./BlockedActions";
import { closeWindow, sayNews, useModInstallStore, type Win } from "./flows";
import { Frame } from "./Frame";
import { HistoryWindow } from "./HistoryWindow";
import { ServerBackWindow } from "./Server";
import { UndoWindow } from "./UndoWindow";
import { UpdateWindow } from "./UpdateWindow";
import { blockedSentence } from "./words";
import "./style.css";

/** The mod a window was about. */
const modOf = (win: Win): string | null =>
  win.kind === "update" ? (win.mods?.[0] ?? null) : win.kind === "kiln" ? keyOf(win.blocked) : win.kind === "undo" && win.preview.mods.length === 1 ? keyOf(win.preview.mods[0])
    : win.kind === "server-back" && win.preview.entry.mods.length === 1 ? keyOf(win.preview.entry.mods[0]) : null;

/** The button that opened a window often goes with it (the mod is updated now): the keyboard goes on at that mod's row,
 *  else at the list's own buttons, not at the top of the page. */
function returnFocus(win: Win) {
  requestAnimationFrame(() => {
    if (document.activeElement && document.activeElement !== document.body) return;
    const key = modOf(win);
    const row = key && document.querySelector<HTMLElement>(`button[data-mod-key="${CSS.escape(key)}"]`);
    const to = row || document.querySelector<HTMLElement>('[data-testid="update-all"]') || document.querySelector<HTMLElement>("button.k-mods-more");
    to?.focus({ preventScroll: true });
  });
}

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
    const say = () => void sayNews(qc).catch(() => {});
    // the listener first: what happens while this window loads is asked for below, what happens later is announced
    onKilnEvent(NEWS_EVENT, say).then((f) => (live ? (off = f) : f())).catch(() => {}).then(say);
    return () => { live = false; off?.(); };
  }, [qc]);

  const last = useRef<Win | null>(null);
  useEffect(() => {
    if (!win && last.current) returnFocus(last.current);
    last.current = win;
  }, [win]);

  if (!win) return null;
  const sourceMoved = (b: Blocked) => !!updates.data?.mods.some((s) => keyOf({ kind: s.libraryRef.kind, id: s.libraryRef.id }) === keyOf(b) && s.reason === "source_conflict");
  if (win.kind === "update") return <UpdateWindow key={seq} seq={seq} win={win} sourceMoved={sourceMoved} />;
  if (win.kind === "undo") return <UndoWindow key={seq} win={win} />;
  if (win.kind === "history") return <HistoryWindow key={seq} win={win} />;
  if (win.kind === "server-back") return <ServerBackWindow key={seq} win={win} />;
  const b = win.blocked;
  return (
    <Frame onClose={closeWindow} title={t("modInstall.window.titleOne", { name: b.name })} footer={<Button onClick={closeWindow}>{t("common.close")}</Button>}>
      <div className="k-mi" data-testid="kiln-window">
        <p>{blockedSentence(t, b)}</p>
        {!b.kiln && <p className="k-mi-note warn">{t("modInstall.noKilnYet")}</p>}
        <BlockedActions at={win.at} blocked={b} />
      </div>
    </Frame>
  );
}
