// the warning before Play: what will not run this start, for the player to read before
// the game opens. One dialog at a time (shell/sfiWarnings.ts holds the queue); Cancel has the focus and is the default
// (Enter on it, Escape, a click beside the dialog, the Deck's B all cancel); only "Continue without these mods"
// confirms. The unverified-build question is the one exception: Continue (with mods) has the focus, so Enter or the
// Deck's A continues, as Yes does in the game's own question (owner 2026-12-01, 0.2.0-dev.32.9); Escape, a click beside
// it and B still cancel. Every warning is listed in full in a scrolling list the keyboard can reach; advisories (shown,
// never acknowledged) sit apart and claim no package is skipped. Nothing here saves, deletes or switches anything off.
// Kiln Doctor's quick check (0.2.0-dev.33, kind "doctor"): what it found, with Fix (opens the Doctor page at that
// finding's own confirm; the start is dropped), Play anyway and Cancel. On Deck, Fix opens the desktop Doctor for this session.
import { useNavigate } from "react-router-dom";
import { useGames } from "../api/hooks";
import type { DoctorQuick, Preflight } from "../api/commands";
import { doctorWords } from "../pages/doctor/words";
import { Banner, Button, Modal } from "../ui";
import { DeckButton, Dialog } from "../deck/ui";
import { useT } from "../i18n";
import { advisoryText, strongest, useStartWarningHost, warningText } from "../shell/sfiWarnings";
import type { StartAsk } from "../shell/sfiWarnings";
import { WithoutModsNote } from "./WithoutModsNote";

type StartWarningKind = StartAsk["kind"];

function Body({ p, round }: { p: Preflight; round: number }) {
  const t = useT();
  const games = useGames();
  const game = games.data?.find((g) => g.id === p.gameId);
  const lead = strongest(p.warnings);
  const items = p.warnings.map(warningText);
  const notes = (p.advisories ?? []).map(advisoryText);
  return (
    <div className="k-col sfi-warn" style={{ gap: 10 }} data-testid="sfi-warning" data-game={p.gameId} data-round={round} data-lead={lead}>
      <div className="k-hint" data-testid="sfi-warning-game">{t("sfBackend.startWarning.game", { path: game?.path ?? p.gameId })}</div>
      {round > 0 && <Banner tone="warn" title={t("sfBackend.startWarning.changedTitle")}>{t("sfBackend.startWarning.changed")}</Banner>}
      <Banner tone={lead === "plain" ? "warn" : "err"} title={t(`sfBackend.startWarning.lead.${lead}.title`)}>
        <span data-testid="sfi-warning-lead">{t(`sfBackend.startWarning.lead.${lead}.text`)}</span>
      </Banner>
      <ul className="sfi-warn-list" data-testid="sfi-warning-list" aria-label={t("sfBackend.startWarning.listAria", { count: items.length })} tabIndex={0}
        style={{ maxHeight: 300, overflowY: "auto", margin: 0, padding: "0 4px 0 0", listStyle: "none", display: "flex", flexDirection: "column", gap: 8 }}>
        {items.map((w) => (
          <li key={w.key} data-testid="sfi-warning-item" data-save={w.save ? "" : undefined}>
            <strong>{w.title}</strong>
            {w.lines.map((l, i) => <div key={i} className="k-hint" style={{ whiteSpace: "pre-wrap", overflowWrap: "anywhere" }}>{l}</div>)}
          </li>
        ))}
      </ul>
      {notes.length > 0 && (
        <section aria-label={t("sfBackend.startWarning.notesAria")} data-testid="sfi-warning-notes" style={{ borderTop: "1px solid var(--k-line, #3334)", paddingTop: 8 }}>
          {notes.map((n) => (
            <div key={n.key} data-testid="sfi-warning-note">
              <strong>{n.title}</strong>
              {n.lines.map((l, i) => <div key={i} className="k-hint" style={{ overflowWrap: "anywhere" }}>{l}</div>)}
            </div>
          ))}
        </section>
      )}
      <div className="k-hint">{t("sfBackend.startWarning.nothingChanged")}</div>
    </div>
  );
}

/** What Kiln Doctor's quick check found before this start, in the Doctor page's words. */
export function DoctorQuickBody({ quick, deck }: { quick: DoctorQuick; deck?: boolean }) {
  const t = useT();
  const games = useGames();
  const game = games.data?.find((g) => g.id === quick.gameId);
  return (
    <div className="k-col" style={{ gap: 10 }} data-testid="doctor-quick" data-game={quick.gameId}>
      {game?.path && <div className="k-hint" data-testid="doctor-quick-game" style={{ overflowWrap: "anywhere" }}>{t("doctor.confirm.lead", { path: game.path })}</div>}
      <p style={{ margin: 0 }}>{t("doctor.quick.lead", { count: quick.findings.length })}</p>
      <ul data-testid="doctor-quick-list" tabIndex={0} aria-label={t("doctor.quick.listAria")}
        style={{ maxHeight: 300, overflowY: "auto", margin: 0, padding: "0 4px 0 0", listStyle: "none", display: "flex", flexDirection: "column", gap: 8 }}>
        {quick.findings.map((f) => {
          const w = doctorWords(t, f);
          return (
            <li key={f.id} data-testid="doctor-quick-item" data-quick-finding={f.id}>
              <strong>{w.title}</strong>
              <div className="k-hint" style={{ overflowWrap: "anywhere" }}>{w.text}</div>
            </li>
          );
        })}
      </ul>
      <div className="k-hint">{deck ? t("doctor.quick.deck") : t("doctor.quick.note")}</div>
    </div>
  );
}

/** Fix opens the desktop Doctor at the first finding with a fix. No change to the preferred UI. */
function DoctorQuickDialog({ ask, deck }: { ask: Extract<StartAsk, { kind: "doctor" }>; deck?: boolean }) {
  const t = useT();
  const navigate = useNavigate();
  const fixable = ask.quick.findings.find((f) => f.fix && f.fix.kind !== "advice");
  const fix = () => {
    ask.answer(false);
    navigate(fixable ? `/doctor?fix=${encodeURIComponent(fixable.id)}&game=${encodeURIComponent(ask.quick.gameId)}` : "/doctor");
  };
  if (deck) {
    return (
      <Dialog key={ask.id} name="doctor-quick" title={t("doctor.quick.title")} onClose={() => ask.answer(false)} backLabel={t("common.cancel")} wide
        buttons={<>
          <DeckButton autoFocus onClick={() => ask.answer(false)}>{t("common.cancel")}</DeckButton>
          <DeckButton onClick={fix}>{fixable ? t("doctor.quick.fix") : t("doctor.quick.open")}</DeckButton>
          <DeckButton primary onClick={() => ask.answer(true)}>{t("doctor.quick.playAnyway")}</DeckButton>
        </>}>
        <DoctorQuickBody quick={ask.quick} deck />
      </Dialog>
    );
  }
  return (
    <Modal key={ask.id} open title={t("doctor.quick.title")} onClose={() => ask.answer(false)} width={600}
      footer={<>
        <Button onClick={() => ask.answer(false)} data-testid="doctor-quick-cancel">{t("common.cancel")}</Button>
        <Button onClick={() => ask.answer(true)} data-testid="doctor-quick-play">{t("doctor.quick.playAnyway")}</Button>
        <Button variant="primary" data-autofocus="" onClick={fix} data-testid="doctor-quick-fix">{fixable ? t("doctor.quick.fix") : t("doctor.quick.open")}</Button>
      </>}>
      <DoctorQuickBody quick={ask.quick} />
    </Modal>
  );
}

/** The unverified-build question (Cancel starts nothing; Continue starts with mods), with what a start without mods does
 *  to a modded world (0.2.0-dev.32.8). */
export function BuildWarning({ build }: { build: string }) {
  const t = useT();
  return (
    <>
      <p data-testid="unverified-build-warning">{t("gameStart.unknownBuild", { hash: build })} {t("gameStart.continueUnverified")}</p>
      <WithoutModsNote className="k-hint" />
    </>
  );
}

/** Whether Continue is the dialog's default answer (focused first: Enter, the Deck's A): only on the unverified-build
 *  question, whose Continue starts with mods (owner 2026-12-01). Every other warning defaults to Cancel. */
export function continueIsDefault(kind: StartWarningKind): boolean {
  return kind === "unverified-build";
}

/** The desktop dialog's two buttons, the default one focused first and styled as the main action. */
export function WarningButtons({ kind, continueLabel, answer }: { kind: StartWarningKind; continueLabel: string; answer: (yes: boolean) => void }) {
  const t = useT();
  const yesFirst = continueIsDefault(kind);
  return (
    <>
      <Button data-autofocus={yesFirst ? undefined : ""} onClick={() => answer(false)} data-testid="sfi-warning-cancel">{t("common.cancel")}</Button>
      <Button variant={yesFirst ? "primary" : "danger"} data-autofocus={yesFirst ? "" : undefined} onClick={() => answer(true)}
        data-testid="sfi-warning-continue">{continueLabel}</Button>
    </>
  );
}

/** The Deck dialog's two buttons: the default one has the first focus (A presses it) and the primary style. */
export function DeckWarningButtons({ kind, continueLabel, answer }: { kind: StartWarningKind; continueLabel: string; answer: (yes: boolean) => void }) {
  const t = useT();
  const yesFirst = continueIsDefault(kind);
  return (
    <>
      <DeckButton autoFocus={!yesFirst} onClick={() => answer(false)}>{t("common.cancel")}</DeckButton>
      <DeckButton primary={yesFirst} danger={!yesFirst} autoFocus={yesFirst} onClick={() => answer(true)}>{continueLabel}</DeckButton>
    </>
  );
}

/** The desktop dialog (mounted once in the shell). */
export function SfiWarningHost() {
  const t = useT();
  const ask = useStartWarningHost();
  if (!ask) return null;
  if (ask.kind === "doctor") return <DoctorQuickDialog ask={ask} />;
  const no = () => ask.answer(false);
  const unverified = ask.kind === "unverified-build";
  const title = t(ask.kind === "no-profile" ? "play.noProfileLoaded" : unverified ? "gameStart.unknownBuildTitle" : "sfBackend.startWarning.title");
  const continueLabel = t(ask.kind === "sfi" ? "sfBackend.startWarning.continue" : "gameStart.continue");
  return (
    <Modal key={ask.id} open title={title} onClose={no} width={600}
      footer={<WarningButtons kind={ask.kind} continueLabel={continueLabel} answer={ask.answer} />}>
      {ask.kind === "no-profile" ? <p>{t("play.say.noProfile")}</p> : unverified ? <BuildWarning build={ask.build} /> : <Body p={ask.preflight} round={ask.round} />}
    </Modal>
  );
}

/** The Deck's dialog (mounted once in DeckApp): B cancels, A presses the focused button, Cancel focused first (Continue
 *  on the unverified-build question, continueIsDefault). */
export function DeckSfiWarningHost() {
  const t = useT();
  const ask = useStartWarningHost();
  if (!ask) return null;
  if (ask.kind === "doctor") return <DoctorQuickDialog ask={ask} deck />;
  const no = () => ask.answer(false);
  const unverified = ask.kind === "unverified-build";
  const title = t(ask.kind === "no-profile" ? "play.noProfileLoaded" : unverified ? "gameStart.unknownBuildTitle" : "sfBackend.startWarning.title");
  const continueLabel = t(ask.kind === "sfi" ? "sfBackend.startWarning.continue" : "gameStart.continue");
  return (
    <Dialog key={ask.id} name="sfi-warning" title={title} onClose={no} backLabel={t("common.cancel")} wide
      buttons={<DeckWarningButtons kind={ask.kind} continueLabel={continueLabel} answer={ask.answer} />}>
      {ask.kind === "no-profile" ? <p>{t("play.say.noProfile")}</p> : unverified ? <BuildWarning build={ask.build} /> : <Body p={ask.preflight} round={ask.round} />}
    </Dialog>
  );
}
