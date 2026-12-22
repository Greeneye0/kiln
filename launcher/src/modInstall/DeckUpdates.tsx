// Mod updates on the Deck: a mod's page, the list of what can be updated, the Mods screen's buttons and the two
// switches in Settings. The windows are the desktop's own, in the Deck's frame (./Frame.tsx).
import { useQueryClient } from "@tanstack/react-query";
import { useLayoutEffect, useRef, useState } from "react";
import { DeckButton, Dialog, Row, Word } from "../deck/ui";
import type { DeckAction } from "../deck/layers";
import { useT, type TFunction } from "../i18n";
import { checkModUpdates, statusOf, useModUpdates } from "../shell/modUpdates";
import { toast } from "../ui";
import { keyOf } from "./api";
import { BlockedActions } from "./BlockedActions";
import { cancelWaiting, manage, openWindow, goBack, setChoice, updateOne } from "./flows";
import { updateLabel, rowSays } from "./RowUpdate";
import { useAutomaticSettings } from "./Settings";
import type { ModInstall, RowMod } from "./useModInstall";
import { blockedSentence, shortWhy, waitingSentence } from "./words";
import "./deck.css";

const keyFor = (m: RowMod) => (m.kind ? keyOf({ kind: m.kind, id: m.id }) : "");
/** Nothing to say about these beside the three choices. */
const QUIET = ["not-newer", "stays", "undone"];
/** Buttons of a mod's page that take each other's place. */
const PAIRS = [["mi-update", "mi-cancel"], ["mi-manage", "mi-let-pack"]];

/** Y on a mod's page or in the list: What's new, while there is a newer version. */
export function deckPageActions(mi: ModInstall | null, mod: RowMod | null, t: TFunction): DeckAction[] {
  const state = mod && mi?.state(mod);
  if (!mi || !mod || !state || (state.is !== "offer" && state.is !== "busy")) return [];
  return [{ button: "y", label: t("modInstall.whatsNew"), disabled: state.is === "busy", run: () => openWindow({ kind: "update", at: mi.at, mods: [keyFor(mod)] }) }];
}

/** The mod has something for its page to say about updating (the Classic look's Y opens the page for it). */
export const deckHasPage = (mi: ModInstall | null, mod: RowMod): boolean =>
  !!mi && !!mod.kind && !!mod.entry && (rowSays(mi, mod) || !!mi.back(mod) || mi.choice(mod) !== "ask");

/** What a row of the list says under the mod's name. */
export function deckRowWords(mi: ModInstall | null, mod: RowMod, t: TFunction): string[] {
  if (!mi || !mod.entry) return [];
  const out: string[] = [];
  if (mi.choice(mod) === "stay") out.push(t("modInstall.staysOn", { version: mod.entry.version }));
  const state = mi.state(mod);
  if (state?.is === "queued") out.push(t("modInstall.waiting"));
  if (state?.is === "blocked" && !QUIET.includes(state.blocked.why)) {
    const pack = state.blocked.why === "pinned" ? mi.pack(mod) : undefined;
    out.push(pack ? t("modInstall.updatesWith", { pack: pack.pack }) : shortWhy(t, state.blocked.why));
  }
  return out;
}

/** The word at a row's end: the version it can take, or that it is at it. */
export function deckRowBadge(mi: ModInstall | null, mod: RowMod, t: TFunction) {
  const state = mi?.state(mod);
  if (state?.is !== "offer" && state?.is !== "busy") return null;
  const words = state.is === "offer" ? updateLabel(t, state.offer) : state.what === "checking" ? t("modInstall.checking") : t("modInstall.updating");
  return <span className="k-mi-badge" data-testid="deck-row-update">{words}</span>;
}

/** A mod's page: what stands where Update goes, then the three choices, the modpack and the way back. */
export function DeckModUpdate({ mi, mod }: { mi: ModInstall | null; mod: RowMod }) {
  const t = useT();
  const qc = useQueryClient();
  const box = useRef<HTMLElement>(null);
  const last = useRef<HTMLElement | null>(null);
  const choice = mi?.choice(mod) ?? "ask";
  const report = useModUpdates();
  const accepting = useRef(false);
  // a button that goes with what it was for hands the focus on: Update and Cancel stand in one place and hand it to each
  // other, as do "Manage it myself" and the way back to the pack; any other hands it to the chosen one of the choices,
  // where A changes nothing
  useLayoutEffect(() => {
    const was = last.current;
    if (!was || was.isConnected) return;
    last.current = null;
    if (document.activeElement && document.activeElement !== document.body) return;
    const chosen = `mi-choice-${choice}`;
    const pair = PAIRS.find((p) => p.includes(was.dataset.deckId ?? ""));
    for (const id of pair ? [...pair, chosen] : [chosen, "mi-update", "mi-cancel"]) {
      const to = box.current?.querySelector<HTMLElement>(`[data-deck-id="${id}"]`);
      if (to) { to.focus({ preventScroll: true }); return; }
    }
  });
  if (!mi || !mod.kind || !mod.entry) return null;
  const kind = mod.kind;
  const key = keyFor(mod);
  const state = mi.state(mod);
  const pack = mi.pack(mod);
  const back = mi.back(mod);
  const source = mi.hasSource(mod);
  if (!source && !pack && !back && !rowSays(mi, mod)) return null;
  const waits = mi.waiting(mod);
  const never = mi.neverAutomatic(mod);
  const why = choice !== "automatic" ? "" : never ? waitingSentence(t, { rules: [never] }) : waits && mi.data.choices.automatic ? waitingSentence(t, waits) : "";
  const blocked = state?.is === "blocked" && !QUIET.includes(state.blocked.why) && !(state.blocked.why === "pinned" && pack) ? state.blocked : null;
  // the update source moved: the desktop asks about it in the mod's menu, which the Deck does not have
  const moved = blocked?.why === "not-checked" && mi.sourceMoved(mod) ? statusOf(report.data, kind, mod.id)?.source : undefined;
  const accept = () => {
    if (accepting.current) return;
    accepting.current = true;
    void checkModUpdates(qc, { source: { action: "confirm", kind, id: mod.id } })
      .then(() => toast.ok(t("shell.modUpdates.sourceAccepted")), (e) => toast.error(e))
      .finally(() => { accepting.current = false; });
  };
  const choices = [
    { id: "automatic", label: t("modInstall.choice.automatic") },
    { id: "ask", label: t("modInstall.choice.ask") },
    { id: "stay", label: t("modInstall.choice.stay", { version: mod.entry.version }) },
  ] as const;
  return (
    <section ref={box} className="k-mi-page" data-mi-under={key} data-testid="deck-mod-update"
      onFocus={(e) => { last.current = e.target as HTMLElement; }}>
      {(state?.is === "offer" || state?.is === "busy") && (
        <button type="button" className="deck-btn primary k-mi-update" data-deck-id="mi-update" data-deck-autofocus="" data-deck-a={t("modInstall.updateButton")}
          aria-disabled={state.is === "busy" || undefined} aria-busy={state.is === "busy" || undefined}
          onClick={() => { if (state.is === "offer") void updateOne(qc, mi.at, key); }}>
          {state.is === "offer" ? updateLabel(t, state.offer) : state.what === "checking" ? t("modInstall.checking") : t("modInstall.updating")}
        </button>
      )}
      {state?.is === "queued" && (
        <div className="k-mi-page-line" data-testid="deck-waiting">
          <p className="deck-note">{t("modInstall.waiting")}</p>
          <DeckButton id="mi-cancel" onClick={() => void cancelWaiting(qc, mi.at.profile, state.ready.group)}>{t("common.cancel")}</DeckButton>
        </div>
      )}
      {blocked && (
        <div className="k-mi-page-line" data-testid="deck-blocked">
          {moved ? (
            <>
              <p className="deck-note">{t("shell.modUpdates.sourceChangedBody", { destination: moved.destination })}</p>
              <DeckButton id="mi-new-source" onClick={accept}>{t("shell.modUpdates.useNewSource")}</DeckButton>
            </>
          ) : (
            <>
              <p className="deck-note">{blockedSentence(t, blocked, mi.sourceMoved(mod))}</p>
              {blocked.why === "needs-newer-kiln" && !blocked.kiln && <p className="deck-note">{t("modInstall.noKilnYet")}</p>}
              {blocked.why === "unavailable" && blocked.message && <p className="deck-note">{blocked.message}</p>}
              <BlockedActions at={mi.at} blocked={blocked} first />
            </>
          )}
        </div>
      )}
      {why && <p className="deck-note" data-testid="deck-waits">{t("modInstall.wait.prefix", { why })}</p>}
      {source && (
        <>
          <h3 className="deck-sec-head">{t("modInstall.choice.label")}</h3>
          <div className="k-mi-page-choices" role="group" aria-label={t("modInstall.choice.label")}>
            {choices.map((c) => (
              <DeckButton key={c.id} id={`mi-choice-${c.id}`} pressed={choice === c.id} autoFocus={!!moved && choice === c.id}
                onClick={() => { if (choice !== c.id) void setChoice(qc, { what: "mod", kind, id: mod.id, choice: c.id }); }}>{c.label}</DeckButton>
            ))}
          </div>
          {choice === "automatic" && !never && !mi.data.choices.automatic && (
            <div className="k-mi-page-line">
              <p className="deck-note">{t("modInstall.choice.mainOff")}</p>
              <DeckButton id="mi-turn-on" onClick={() => void setChoice(qc, { what: "automatic", on: true })}>{t("modInstall.choice.turnOn")}</DeckButton>
            </div>
          )}
        </>
      )}
      {pack && !pack.managed && (
        <div className="k-mi-page-line">
          <p className="deck-note">{t("modInstall.updatesWith", { pack: pack.pack })}</p>
          <DeckButton id="mi-manage" onClick={() => void manage(qc, mi.at.profile, { kind, id: mod.id }, true)}>{t("modInstall.manageMyself")}</DeckButton>
        </div>
      )}
      {pack?.managed && (
        <div className="k-mi-page-line">
          <DeckButton id="mi-let-pack" onClick={() => void manage(qc, mi.at.profile, { kind, id: mod.id }, false)}>{t("modInstall.letPack", { pack: pack.pack })}</DeckButton>
        </div>
      )}
      {back && (
        <div className="k-mi-page-line">
          <DeckButton id="mi-go-back" onClick={() => void goBack(qc, mi.at, back.history, true)}>{t("modInstall.goBack", { version: back.version })}</DeckButton>
        </div>
      )}
    </section>
  );
}

/** "1.0.0 → 1.1.0", or the words for the same number uploaded again. */
const fromTo = (t: TFunction, from: string | undefined, to: string) =>
  !from ? to : from === to ? t("modInstall.newUploadOf", { version: to }) : `${from} → ${to}`;

/** The mods with a newer version (and those waiting for the game): A updates one, X all, Y says what's new. */
export function DeckUpdateList<R extends RowMod & { key: string; name: string }>({ mi, rows, onClose }: { mi: ModInstall; rows: readonly R[]; onClose: () => void }) {
  const t = useT();
  const qc = useQueryClient();
  const [focus, setFocus] = useState<string | null>(null);
  const listed = rows.map((row) => ({ row, state: mi.state(row) })).filter(({ state }) => state && state.is !== "blocked");
  const focused = listed.find((x) => x.row.key === focus)?.row ?? null;
  const all = () => openWindow({ kind: "update", at: mi.at, mods: null });
  const actions: DeckAction[] = [
    ...(mi.count ? [{ button: "x" as const, label: t("modInstall.window.titleAll"), run: all }] : []),
    ...deckPageActions(mi, focused, t),
  ];
  return (
    <Dialog name="updates" title={t("modInstall.window.titleResult")} wide onClose={onClose} backLabel={t("common.close")} actions={actions}
      buttons={<>
        {mi.data.updates > 0 && <DeckButton id="updates-history" onClick={() => openWindow({ kind: "history", at: mi.at })}>{t("modInstall.history.open")}</DeckButton>}
        {mi.count > 0
          ? <DeckButton id="updates-all" primary onClick={all}>{t("modInstall.updateAll", { count: mi.count })}</DeckButton>
          : <DeckButton id="updates-close" onClick={onClose}>{t("common.close")}</DeckButton>}
      </>}>
      <div className="deck-list deck-scroll" data-mi-under="" data-testid="deck-updates">
        {!listed.length && <p className="deck-say">{t("modInstall.window.nothing")}</p>}
        {listed.map(({ row, state }) => {
          const version = state!.is === "queued"
            ? state!.ready.mods.find((m) => keyOf(m) === keyFor(row))?.to.version
            : state!.is === "offer" ? state!.offer.version : undefined;
          return (
            <Row key={row.key} id={`up-${row.key}`} title={row.name}
              sub={state!.is === "queued" ? t("modInstall.waiting") : version ? fromTo(t, row.entry?.version, version) : row.entry?.version}
              end={state!.is === "queued" ? <Word tone="info">{t("common.cancel")}</Word> : deckRowBadge(mi, row, t)}
              a={state!.is === "queued" ? t("common.cancel") : t("modInstall.updateButton")}
              onFocus={() => setFocus(row.key)}
              onClick={() => {
                if (state!.is === "queued") void cancelWaiting(qc, mi.at.profile, state!.ready.group);
                else if (state!.is === "offer") void updateOne(qc, mi.at, keyFor(row));
              }} />
          );
        })}
      </div>
    </Dialog>
  );
}

/** The Mods screen's buttons: Update all, What changed, and what went in by itself. */
export function DeckUpdateButtons({ mi, onFocus }: { mi: ModInstall | null; onFocus?: () => void }) {
  const t = useT();
  if (!mi || (!mi.count && !mi.data.updates)) return null;
  const news = mi.data.news.reduce((n, e) => n + e.changes.length + e.added.length, 0);
  return (
    <div className="deck-places k-mi-buttons" onFocus={onFocus}>
      {mi.count > 0 && (
        <DeckButton id="mods-update-all" a={t("common.open")} onClick={() => openWindow({ kind: "update", at: mi.at, mods: null })}>{t("modInstall.updateAll", { count: mi.count })}</DeckButton>
      )}
      {mi.data.updates > 0 && (
        <DeckButton id="mods-what-changed" a={t("common.open")} onClick={() => openWindow({ kind: "history", at: mi.at })}>{t("modInstall.history.open")}</DeckButton>
      )}
      {news > 0 && <p className="deck-note" role="status" data-testid="update-news">{t("modInstall.news", { count: news })}</p>}
    </div>
  );
}

/** Settings: updating mods by themselves (off), and the second switch for mods a server and its players share. */
export function DeckAutoUpdateRows() {
  const t = useT();
  const qc = useQueryClient();
  const q = useAutomaticSettings();
  if (!q.data) return null;
  const { choices, trouble } = q.data;
  const why = trouble === "newer" ? t("modInstall.settings.newer") : trouble === "unreadable" ? t("modInstall.settings.unreadable") : null;
  const row = (id: string, title: string, hint: string, on: boolean, flip: () => void) => (
    <Row id={id} title={<span className="k-mi-wrap">{title}</span>} sub={<span className="deck-wrap">{hint}</span>} a={t("deck.shared.change")} disabled={trouble === "newer"}
      end={<Word tone={on ? "ember" : "idle"}>{on ? t("deck.shared.on") : t("deck.shared.off")}</Word>} onClick={flip} />
  );
  return (
    <>
      {row("set-auto-updates", t("modInstall.settings.automatic"), why ?? t("modInstall.settings.automaticHint"), choices.automatic,
        () => void setChoice(qc, { what: "automatic", on: !choices.automatic }))}
      {choices.automatic && row("set-auto-shared", t("modInstall.settings.shared"), t("modInstall.settings.sharedHint"), choices.sharedToo,
        () => void setChoice(qc, { what: "sharedToo", on: !choices.sharedToo }))}
    </>
  );
}
