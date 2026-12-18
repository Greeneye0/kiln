// Two other mods on the same game code (0.2.0-dev.32.12): the Mods page's warning about any two non-Kiln mods whose
// patches met at the last game start (kiln_manage::foreign_overlap, foreign_clashes). Warns only; "Switch <mod> off" is
// the Mods list's own switch, for a side the profile has on; "Works for me, don't show again" marks the pair OK for
// those exact versions (re-shows automatically when either mod's version changes). Pairs left to their engine (kiln#343:
// both mods' own manifests opted in, nothing shared but a game function) are never warned about; the hidden-warnings
// dialog lists them read only.
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import * as api from "../api/commands";
import { GAME_POLL_MS, usePoll } from "../api/hooks";
import { useT } from "../i18n";
import type { useMods } from "../shell/useMods";
import { acknowledgedLabel, engineManagedLines, hiddenClashesEmpty, legacyHotKeys, partitionClashes } from "../shell/foreignClash";
import { Banner, Button, Modal, fmtAgo, toast } from "../ui";
import { DeckButton, Dialog, Row } from "../deck/ui";

export function useForeignClashes(game: api.GameInstall | null, mods: ReturnType<typeof useMods>, enabled = true) {
  const pid = mods.profileId;
  return useQuery({
    queryKey: ["foreign_clashes", game?.id, pid, mods.profile?.generation],
    queryFn: () => api.foreignClashes(pid!, game!.id),
    enabled: enabled && !!game && !!pid && mods.installed,
    refetchInterval: usePoll(GAME_POLL_MS),
  });
}

function updateAckedCache(
  qc: ReturnType<typeof useQueryClient>,
  gameId: string | undefined,
  pid: string | null,
  acknowledged: api.AcknowledgedClash[],
) {
  if (!gameId || !pid) return;
  qc.setQueriesData<api.ForeignClashes>(
    { queryKey: ["foreign_clashes", gameId, pid] },
    (old) => (old ? { ...old, acknowledged } : old),
  );
  void qc.invalidateQueries({ queryKey: ["foreign_clashes", gameId, pid] });
}

async function restorePairs({ pid, keys }: { pid: string; gameId?: string; keys: string[] }) {
  let latest: api.AcknowledgedClash[] = [];
  for (const key of keys) latest = await api.foreignClashUnack(pid, key);
  return latest;
}

export function ForeignClashNotice({ game, mods, deck = false }: { game: api.GameInstall | null; mods: ReturnType<typeof useMods>; deck?: boolean }) {
  const t = useT();
  const qc = useQueryClient();
  const pid = mods.profileId;
  const query = useForeignClashes(game, mods);
  const ack = useMutation({
    mutationFn: ({ pid: targetPid, pair }: { pid: string; gameId?: string; pair: api.AcknowledgedClash }) =>
      api.foreignClashAck(targetPid, pair.aId, pair.aVersion, pair.bId, pair.bVersion),
    onSuccess: (acknowledged, vars) => updateAckedCache(qc, vars.gameId, vars.pid, acknowledged),
    onError: (e) => toast.error(e),
  });
  const restore = useMutation({
    mutationFn: restorePairs,
    onSuccess: (acknowledged, vars) => updateAckedCache(qc, vars.gameId, vars.pid, acknowledged),
    onError: (e, vars) => {
      toast.error(e);
      if (vars.gameId && vars.pid) void qc.invalidateQueries({ queryKey: ["foreign_clashes", vars.gameId, vars.pid] });
    },
  });
  const { lines, suppressed } = partitionClashes(query.data, mods.rows);
  if (!lines.length) return null;
  const off = (kind: api.ModKind, id: string) => {
    const row = mods.rows.find((r) => r.kind === kind && r.id === id);
    if (row) mods.toggle(row, false);
  };
  return (
    <div style={{ flexShrink: 0, overflowWrap: "anywhere" }} data-foreign-clash>
      <Banner tone="warn" title={t("foreignClashNotice.title", { count: lines.length })} fold={`foreign-clash:${lines.map((l) => l.key).join(",")}`}>
        <div className="k-stack" style={{ gap: 6 }}>
          {lines.map((l) => (
            <div key={l.key} className="k-stack" style={{ gap: 4 }}>
              <span>{l.text}</span>
              <div className="k-row" style={{ gap: 6, flexWrap: "wrap" }}>
                {l.off.map((m) => {
                  const label = t("foreignClashNotice.switchOff", { name: m.name });
                  return deck
                    ? <DeckButton key={`${m.kind}/${m.id}`} id={`foreign-clash-off-${m.kind}-${m.id}`} onClick={() => off(m.kind, m.id)}>{label}</DeckButton>
                    : <Button key={`${m.kind}/${m.id}`} size="s" onClick={() => off(m.kind, m.id)}>{label}</Button>;
                })}
                {pid && (deck
                  ? <DeckButton id={`foreign-clash-ok-${l.key}`} disabled={ack.isPending} onClick={() => ack.mutate({ pid, gameId: game?.id, pair: l.pair })}>{t("foreignClashNotice.markOk")}</DeckButton>
                  : <Button size="s" variant="ghost" data-testid="foreign-clash-ok" disabled={ack.isPending} onClick={() => ack.mutate({ pid, gameId: game?.id, pair: l.pair })}>{t("foreignClashNotice.markOk")}</Button>
                )}
              </div>
            </div>
          ))}
          <span className="k-hint">
            {t("foreignClashNotice.fix")}{query.data?.session ? ` ${t("foreignClashNotice.lastStart", { when: fmtAgo(query.data.session) })}` : ""}
            {suppressed.length > 0 && pid && (
              <>
                {" "}{t("foreignClashNotice.hiddenCount", { count: suppressed.length })}{" "}
                {deck
                  ? <DeckButton id="foreign-clash-show-hidden" disabled={restore.isPending} onClick={() => restore.mutate({ pid, gameId: game?.id, keys: suppressed.map((s) => s.pair.key) })}>{t("foreignClashNotice.showAgain")}</DeckButton>
                  : <button type="button" className="k-link" data-testid="foreign-clash-show-suppressed" disabled={restore.isPending} onClick={() => restore.mutate({ pid, gameId: game?.id, keys: suppressed.map((s) => s.pair.key) })}>{t("foreignClashNotice.showAgain")}</button>
                }
              </>
            )}
          </span>
        </div>
      </Banner>
    </div>
  );
}

/** Modal (or Steam Deck dialog) to inspect and un-mark clash pairs that the player marked OK for this profile, and to see
 *  (read only) the pairs left to their engine (kiln#343). Closes by itself only once both lists are empty. */
export function AcknowledgedClashesModal({
  open,
  onClose,
  game,
  mods,
  deck = false,
}: {
  open: boolean;
  onClose: () => void;
  game: api.GameInstall | null;
  mods: ReturnType<typeof useMods>;
  deck?: boolean;
}) {
  const t = useT();
  const qc = useQueryClient();
  const pid = mods.profileId;
  const query = useForeignClashes(game, mods, open);
  const acknowledged = query.data?.acknowledged ?? [];
  const clashes = query.data?.clashes ?? [];
  const engine = engineManagedLines(query.data, mods.rows);
  // the last pair shown again: the dialog has nothing left to show, unless pairs left to their engine remain
  const closeIfEmpty = (next: api.AcknowledgedClash[], vars: { pid: string; gameId?: string }) => {
    if (hiddenClashesEmpty(next, engine) && vars.pid === pid && vars.gameId === game?.id) onClose();
  };
  // optional (#346): only pairs this dialog lists as left to their engine, so it stays open after the cleanup
  const legacy = legacyHotKeys(query.data, mods.rows);
  const unack = useMutation({
    mutationFn: restorePairs,
    onSuccess: (next, vars) => {
      updateAckedCache(qc, vars.gameId, vars.pid, next);
      closeIfEmpty(next, vars);
    },
    onError: (e, vars) => {
      toast.error(e);
      // A batch can fail after some individual removals have succeeded.
      if (vars.gameId) void qc.invalidateQueries({ queryKey: ["foreign_clashes", vars.gameId, vars.pid] });
    },
  });
  const clearAll = useMutation({
    mutationFn: ({ pid: targetPid }: { pid: string; gameId?: string }) => api.foreignClashAckClear(targetPid),
    onSuccess: (_, vars) => {
      updateAckedCache(qc, vars.gameId, vars.pid, []);
      closeIfEmpty([], vars);
    },
    onError: (e) => toast.error(e),
  });
  const busy = unack.isPending || clearAll.isPending;
  // shown when nothing is hidden at all; with only pairs left to their engine, just their section
  const showAcked = acknowledged.length > 0 || engine.length === 0;
  if (deck) {
    if (!open) return null;
    return (
      <Dialog
        name="acknowledged-clashes"
        title={t("foreignClashNotice.manageTitle")}
        wide
        onClose={onClose}
        backLabel={t("common.done")}
        buttons={
          <>
            {legacy.length > 0 && pid && (
              <DeckButton id="foreign-clash-clean-hot" disabled={busy} onClick={() => unack.mutate({ pid, gameId: game?.id, keys: legacy })}>
                {t("foreignClashNotice.cleanHot", { count: legacy.length })}
              </DeckButton>
            )}
            {acknowledged.length > 0 && pid && (
              <DeckButton id="foreign-clash-clear-all" disabled={busy} onClick={() => clearAll.mutate({ pid, gameId: game?.id })}>
                {t("foreignClashNotice.clearAll")}
              </DeckButton>
            )}
            <DeckButton primary onClick={onClose}>{t("common.done")}</DeckButton>
          </>
        }
      >
        {showAcked && <p className="deck-note">{t("foreignClashNotice.manageHint")}</p>}
        {/* one scroll area for both lists: the right stick scrolls it from a marked pair's row or from Done, so the
            read-only pairs left to their engine (no D-pad stops) can be read however many there are */}
        <div className="deck-list deck-scroll" style={{ overflowWrap: "anywhere" }}>
          {!showAcked ? null : acknowledged.length === 0 ? (
            <p className="deck-note">{t("foreignClashNotice.manageEmpty")}</p>
          ) : (
            <div className="deck-list" style={{ flex: "none" }} role="list" aria-label={t("foreignClashNotice.manageTitle")}>
              {acknowledged.map((a) => {
                const label = acknowledgedLabel(a, mods.rows, clashes);
                const left = label.aVersion ? `${label.aName} ${label.aVersion}` : label.aName;
                const right = label.bVersion ? `${label.bName} ${label.bVersion}` : label.bName;
                return (
                  <Row
                    key={a.key}
                    id={`foreign-clash-unack-${a.key}`}
                    title={t("foreignClashNotice.pairItem", { a: left, b: right })}
                    a={t("foreignClashNotice.showAgain")}
                    disabled={!pid || busy}
                    onClick={() => pid && unack.mutate({ pid, gameId: game?.id, keys: [a.key] })}
                  />
                );
              })}
            </div>
          )}
          {engine.length > 0 && (
            <section className="deck-list" style={{ flex: "none" }} data-foreign-clash-engine>
              <h3 className="deck-sec-head">{t("foreignClashNotice.engineTitle")}</h3>
              <p className="deck-note">{t("foreignClashNotice.engineHint")}</p>
              <ul className="deck-list" style={{ listStyle: "none", margin: 0, padding: 0 }} aria-label={t("foreignClashNotice.engineTitle")}>
                {engine.map((l) => <li key={l.key} className="deck-note" data-foreign-clash-engine-pair={l.key}>{l.text}</li>)}
              </ul>
            </section>
          )}
        </div>
      </Dialog>
    );
  }
  return (
    <Modal
      open={open}
      onClose={onClose}
      title={t("foreignClashNotice.manageTitle")}
      width={600}
      footer={
        <>
          {legacy.length > 0 && pid && (
            <Button variant="ghost" data-testid="foreign-clash-clean-hot" disabled={busy} onClick={() => unack.mutate({ pid, gameId: game?.id, keys: legacy })}>
              {t("foreignClashNotice.cleanHot", { count: legacy.length })}
            </Button>
          )}
          {acknowledged.length > 0 && pid && (
            <Button variant="ghost" data-testid="foreign-clash-clear-all" disabled={busy} onClick={() => clearAll.mutate({ pid, gameId: game?.id })}>
              {t("foreignClashNotice.clearAll")}
            </Button>
          )}
          <Button onClick={onClose}>{t("common.done")}</Button>
        </>
      }
    >
      {showAcked && <p className="k-hint">{t("foreignClashNotice.manageHint")}</p>}
      {!showAcked ? null : acknowledged.length === 0 ? (
        <p className="k-hint">{t("foreignClashNotice.manageEmpty")}</p>
      ) : (
        <ul className="k-stack" style={{ listStyle: "none", margin: "10px 0 0", padding: 0, gap: 8 }}>
          {acknowledged.map((a) => {
            const label = acknowledgedLabel(a, mods.rows, clashes);
            const left = label.aVersion ? `${label.aName} ${label.aVersion}` : label.aName;
            const right = label.bVersion ? `${label.bName} ${label.bVersion}` : label.bName;
            return (
              <li key={a.key} className="k-list-item" style={{ justifyContent: "space-between", gap: 10 }}>
                <span style={{ overflowWrap: "anywhere" }}>{t("foreignClashNotice.pairItem", { a: left, b: right })}</span>
                {pid && (
                  <Button size="s" variant="ghost" data-testid={`foreign-clash-unack-${a.key}`} disabled={busy} onClick={() => unack.mutate({ pid, gameId: game?.id, keys: [a.key] })}>
                    {t("foreignClashNotice.showAgain")}
                  </Button>
                )}
              </li>
            );
          })}
        </ul>
      )}
      {engine.length > 0 && (
        <section className="k-stack" style={{ gap: 6, marginTop: showAcked ? 16 : 0 }} data-testid="foreign-clash-engine">
          <h3 className="k-label">{t("foreignClashNotice.engineTitle")}</h3>
          <p className="k-hint">{t("foreignClashNotice.engineHint")}</p>
          <ul className="k-stack" style={{ listStyle: "none", margin: 0, padding: 0, gap: 8 }}>
            {engine.map((l) => (
              <li key={l.key} className="k-list-item" style={{ overflowWrap: "anywhere" }} data-testid={`foreign-clash-engine-${l.key}`}>{l.text}</li>
            ))}
          </ul>
        </section>
      )}
    </Modal>
  );
}
