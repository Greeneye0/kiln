// "What changed": the profile's updates, newest first, each with its own Undo.
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useEffect, useState } from "react";
import { useLibrary } from "../api/hooks";
import { useT } from "../i18n";
import { Button, Spinner, errorText, fmtTime } from "../ui";
import * as api from "./api";
import { closeWindow, goBack, ROWS_KEY, type Win } from "./flows";
import { Frame } from "./Frame";
import { takeBack } from "./onServer";
import { NotLoaded } from "./Server";

export function HistoryWindow({ win }: { win: Extract<Win, { kind: "history" }> }) {
  const t = useT();
  const qc = useQueryClient();
  const { at } = win;
  const q = useQuery({ queryKey: ["mod_updates_history", at.profile], queryFn: () => api.history(at.profile) });
  // a mod an update added has no name in the entry: the Library's
  const library = useLibrary();
  // the news line "3 mods were updated" is said once the player has looked
  const [told, setTold] = useState(false);
  const [busy, setBusy] = useState<number | null>(null);
  const undo = (id: number) => {
    setBusy(id);
    void goBack(qc, at, id).finally(() => setBusy(null));
  };
  useEffect(() => {
    if (told || !q.data?.length) return;
    setTold(true);
    const server = api.serverOf(at.profile);
    // (a server's half-loaded update stays above its list until it is answered there, with its offer to take it all back;
    // of one that waits for a restart there is nothing to tell yet)
    const ids = q.data.filter((e) => e.server?.state !== "half" && e.server?.state !== "waiting").map((e) => e.id);
    void (server ? api.serverTold(server, ids) : api.told(ids)).then(() => qc.invalidateQueries({ queryKey: [ROWS_KEY] })).catch(() => {});
  }, [q.data, told, qc, at.profile]);

  const nameOf = (r: { kind: string; id: string }) => library.data?.find((l) => l.kind === r.kind && l.id === r.id)?.name ?? r.id;
  /** The mods of an entry, for its button's name. */
  const about = (e: api.HistoryEntry) => [...e.names, ...e.added.map(nameOf), ...(e.server?.removed ?? [])].join(", ");

  return (
    <Frame onClose={closeWindow} title={t("modInstall.history.title")} width={600}
      // (the Deck starts here: its first press must not take an update back)
      footer={<Button data-deck-autofocus="" onClick={closeWindow}>{t("common.done")}</Button>}>
      <div className="k-mi" data-testid="history-window">
        {q.isPending && <p className="k-mi-wait"><Spinner /></p>}
        {q.error && <p className="k-mi-bad" role="alert">{errorText(q.error)}</p>}
        {q.data?.length === 0 && <p>{t("modInstall.history.empty")}</p>}
        <ul className="k-mi-list">
          {q.data?.map((e) => (
            <li key={e.id} className="k-mi-item row" data-testid="history-entry">
              <div>
                {e.changes.map((c, i) => (
                  <p key={`${c.kind}/${c.id}`}>{e.names[i] ?? c.id} <code className="k-mono">{c.from.version === c.to.version ? c.to.version : `${c.from.version} → ${c.to.version}`}</code></p>
                ))}
                {e.added.map((a) => <p key={`${a.kind}/${a.id}`}>{t("modInstall.history.added", { name: nameOf(a) })} <code className="k-mono">{a.version}</code></p>)}
                {!e.undone && e.notes.map((n) => <p key={n} className="k-mi-note" data-testid="history-note">{n}</p>)}
                {!!e.server?.removed.length && <p>{t("modInstall.undo.leaves", { names: e.server.removed.join(", ") })}</p>}
                {e.server?.state === "waiting" && <p className={e.server.part ? "k-mi-note warn" : "k-mi-note"}>{t(e.server.part ? "modInstall.server.partWaiting" : "modInstall.server.live")}</p>}
                {e.server?.state === "half" && <NotLoaded problems={e.server.problems} of={e.changes.length + e.added.length + e.server.removed.length} />}
                <p className="k-hint">{fmtTime(e.at)}</p>
              </div>
              {e.undone ? <span className="k-muted">{t("modInstall.history.undone")}</span>
                : e.server?.state === "waiting" ? (
                  <Button size="s" loading={busy === e.id} disabled={busy !== null} aria-label={`${t("modInstall.server.takeBack")}: ${about(e)}`}
                    onClick={() => { setBusy(e.id); void takeBack(qc, at, e.id).finally(() => setBusy(null)); }}>{t("modInstall.server.takeBack")}</Button>
                ) : <Button size="s" loading={busy === e.id} disabled={busy !== null} aria-label={`${t("common.undo")}: ${about(e)}`} onClick={() => undo(e.id)}>{t("common.undo")}</Button>}
            </li>
          ))}
        </ul>
      </div>
    </Frame>
  );
}
