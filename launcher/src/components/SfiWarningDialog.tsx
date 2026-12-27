// the warning before Play: what will not run this start, for the player to read before
// the game opens. One dialog at a time (shell/sfiWarnings.ts holds the queue); Cancel has the focus and is the default
// (Enter on it, Escape, a click beside the dialog, the Deck's B all cancel); only "Continue without these mods"
// confirms. The unverified-build question is the one exception: Continue (with mods) has the focus, so Enter or the
// Deck's A continues, as Yes does in the game's own question (owner 2026-12-01, 0.2.0-dev.32.9); Escape, a click beside
// it and B still cancel. Every warning is listed in full in a scrolling list the keyboard can reach; advisories (shown,
// never acknowledged) sit apart and claim no package is skipped. Nothing here saves, deletes or switches anything off.
// Kiln Doctor's quick check (0.2.0-dev.33, kind "doctor"): what it found, with Fix (opens the Doctor page at that
// finding's own confirm; the start is dropped), Play anyway and Cancel. On Deck, Fix opens the desktop Doctor for this session.
// Findings with steps only (Advice, such as the repeated Steam check, 0.2.0-dev.33.13) offer Open Kiln Doctor at that
// finding instead: never a repair from here. Play anyway is remembered for what it showed until that changes.
import { useEffect, useRef, useState } from "react";
import { useQueryClient } from "@tanstack/react-query";
import { useNavigate } from "react-router-dom";
import * as api from "../api/commands";
import { qk, useGames } from "../api/hooks";
import type { DoctorQuick, Preflight } from "../api/commands";
import { doctorWords } from "../pages/doctor/words";
import { Banner, Button, Modal, errorText, toast } from "../ui";
import { DeckButton, Dialog } from "../deck/ui";
import { useT } from "../i18n";
import { advisoryText, playAnyway, strongest, useStartWarningHost, warningText } from "../shell/sfiWarnings";
import type { StartAsk } from "../shell/sfiWarnings";
import { formatOvergrownWorld, MIN_SAFE_KILN_VERSION } from "../shell/voxelGuard";
import { saveSettings } from "../deck/mode";
import { MemoryCommitBody } from "./MemoryNotice";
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
  const fixable = quick.findings.some((f) => f.fix && f.fix.kind !== "advice");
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
      <div className="k-hint" data-testid="doctor-quick-note">{deck ? (fixable ? t("doctor.quick.deck") : t("doctor.quick.deckOpen")) : fixable ? t("doctor.quick.note") : t("doctor.quick.noteOpen")}</div>
      {quick.findings.some((f) => f.fingerprint) && <div className="k-hint" data-testid="doctor-quick-remember">{t("doctor.quick.remember")}</div>}
    </div>
  );
}

/** Fix opens the desktop Doctor at the first finding with a fix; with steps only, Open Kiln Doctor shows the first
 *  finding there (its steps, no confirm). No change to the preferred UI. */
function DoctorQuickDialog({ ask, deck }: { ask: Extract<StartAsk, { kind: "doctor" }>; deck?: boolean }) {
  const t = useT();
  const navigate = useNavigate();
  const fixable = ask.quick.findings.find((f) => f.fix && f.fix.kind !== "advice");
  const target = fixable ?? ask.quick.findings[0];
  const fix = () => {
    ask.answer(false);
    navigate(target ? `/doctor?fix=${encodeURIComponent(target.id)}&game=${encodeURIComponent(ask.quick.gameId)}` : "/doctor");
  };
  if (deck) {
    return (
      <Dialog key={ask.id} name="doctor-quick" title={t("doctor.quick.title")} onClose={() => ask.answer(false)} backLabel={t("common.cancel")} wide
        buttons={<>
          <DeckButton autoFocus onClick={() => ask.answer(false)}>{t("common.cancel")}</DeckButton>
          <DeckButton onClick={fix}>{fixable ? t("doctor.quick.fix") : t("doctor.quick.open")}</DeckButton>
          <DeckButton primary onClick={() => playAnyway(ask)}>{t("doctor.quick.playAnyway")}</DeckButton>
        </>}>
        <DoctorQuickBody quick={ask.quick} deck />
      </Dialog>
    );
  }
  return (
    <Modal key={ask.id} open title={t("doctor.quick.title")} onClose={() => ask.answer(false)} width={600}
      footer={<>
        <Button onClick={() => ask.answer(false)} data-testid="doctor-quick-cancel">{t("common.cancel")}</Button>
        <Button onClick={() => playAnyway(ask)} data-testid="doctor-quick-play">{t("doctor.quick.playAnyway")}</Button>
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

/** Pre-vanilla / pre-rollback save-safety confirmation when local worlds exceed vanilla Enshrouded's building-memory limit. */
function VoxelGuardDialog({
  ask,
  deck,
}: {
  ask: Extract<StartAsk, { kind: "vanilla-voxel-guard" | "rollback-voxel-guard" }>;
  deck?: boolean;
}) {
  const t = useT();
  const qc = useQueryClient();
  const [backingUp, setBackingUp] = useState(false);
  const [backedUp, setBackedUp] = useState(false);
  const [backupError, setBackupError] = useState<string | null>(null);
  const [backupAttempts, setBackupAttempts] = useState(0);
  const bodyRef = useRef<HTMLDivElement>(null);
  const backupBusyRef = useRef(false);
  const answeredRef = useRef(false);
  const mountedRef = useRef(true);

  useEffect(() => {
    mountedRef.current = true;
    return () => {
      mountedRef.current = false;
    };
  }, []);

  useEffect(() => {
    if (backingUp) {
      bodyRef.current?.focus({ preventScroll: true });
      return;
    }
    if (backupAttempts === 0) return;
    const dlg = bodyRef.current?.closest<HTMLElement>('[role="dialog"]');
    if (!dlg) return;
    const active = document.activeElement as HTMLElement | null;
    const onActionButton = active?.matches?.(
      '[data-testid="voxel-guard-cancel"], [data-deck-id="voxel-guard-cancel"], [data-testid="voxel-guard-continue"], [data-deck-id="voxel-guard-continue"]',
    );
    if (!onActionButton) {
      const cancel = dlg.querySelector<HTMLElement>(
        '[data-testid="voxel-guard-cancel"], [data-deck-id="voxel-guard-cancel"]',
      );
      cancel?.focus({ preventScroll: true });
    }
  }, [backingUp, backupAttempts]);

  const isRollback = ask.kind === "rollback-voxel-guard";
  const minVersion = ask.report.minSafeKilnVersion || MIN_SAFE_KILN_VERSION;
  const hasWorlds = ask.report.worlds.length > 0;
  const title = !hasWorlds ? t("voxelGuard.incompleteTitle") : isRollback ? t("voxelGuard.rollback.title") : t("voxelGuard.vanilla.title");
  const lead = isRollback
    ? t("voxelGuard.rollback.lead", { version: ask.targetVersion, minVersion })
    : t("voxelGuard.vanilla.lead", { minVersion });
  const continueLabel = isRollback ? t("voxelGuard.rollback.continue") : t("voxelGuard.vanilla.continue");
  const advice = isRollback ? t("voxelGuard.rollback.advice") : t("voxelGuard.vanilla.advice");
  const heading = t("voxelGuard.affectedHeading", { count: ask.report.worlds.length });

  const answer = (go: boolean) => {
    if (backupBusyRef.current || answeredRef.current) return;
    answeredRef.current = true;
    ask.answer(go);
  };

  const runBackup = async () => {
    if (backupBusyRef.current || backedUp || answeredRef.current) return;
    backupBusyRef.current = true;
    setBackupError(null);
    setBackingUp(true);
    try {
      const note = isRollback
        ? t("voxelGuard.rollback.backupNote", { version: ask.targetVersion })
        : t("voxelGuard.vanilla.backupNote");
      const expected = ask.report.worlds.map((w) => w.path).concat(ask.report.uncheckedWorlds ?? []);
      const result = await api.savesBackup(ask.gameId, note, expected);
      if (!result.files || !result.bytes) throw new Error(t("voxelGuard.backupFailed"));
      if (!mountedRef.current) return;
      setBackedUp(true);
      void qc.invalidateQueries({ queryKey: qk.backups(ask.gameId) });
      toast.ok(t("voxelGuard.backupDoneTitle"), t("voxelGuard.backupDoneHint"));
    } catch (e) {
      if (mountedRef.current) setBackupError(errorText(e));
    } finally {
      backupBusyRef.current = false;
      if (mountedRef.current) {
        setBackingUp(false);
        setBackupAttempts((n) => n + 1);
      }
    }
  };

  const body = (
    <div
      ref={bodyRef}
      className={deck ? "k-stack deck-scroll" : "k-stack"}
      tabIndex={backingUp ? 0 : -1}
      aria-busy={backingUp}
      style={{ gap: 10, overflowWrap: "anywhere" }}
      data-testid={isRollback ? "rollback-voxel-guard" : "vanilla-voxel-guard"}
      data-game={ask.gameId}
    >
      <Banner tone="err" title={t("voxelGuard.dangerTitle")}>
        {hasWorlds && lead}
        {ask.report.incomplete && (
          <div data-testid="voxel-guard-incomplete">
            {!hasWorlds && isRollback && <strong>Kiln {ask.targetVersion} · </strong>}
            {t("voxelGuard.incomplete", { minVersion })}
          </div>
        )}
      </Banner>
      {backupError !== null && <div role="alert" data-testid="voxel-guard-backup-error">
        <Banner tone="err" title={t("voxelGuard.backupFailed")}>{backupError !== t("voxelGuard.backupFailed") && backupError}</Banner>
      </div>}
      {hasWorlds && <>
        <div className="k-hint">{heading}</div>
        <ul
          data-testid="voxel-guard-worlds"
          aria-label={heading}
          tabIndex={deck || backingUp ? undefined : 0}
          style={{
            maxHeight: deck ? undefined : 220,
            overflowY: deck ? undefined : "auto",
            flexShrink: 0,
            margin: 0,
            padding: "0 4px 0 18px",
            display: "flex",
            flexDirection: "column",
            gap: 6,
          }}
        >
          {ask.report.worlds.map((w) => (
            <li key={w.path || w.file} data-testid="voxel-guard-world">
              <strong>{formatOvergrownWorld(w, t)}</strong>
            </li>
          ))}
        </ul>
      </>}
      {backedUp ? (
        <Banner tone="ok" title={t("voxelGuard.backupDoneTitle")}>
          <span role="status" data-testid="voxel-guard-backup-done">{t("voxelGuard.backupDoneHint")}</span>
        </Banner>
      ) : (
        <div className="k-hint">{advice}</div>
      )}
    </div>
  );

  if (deck) {
    return (
      <Dialog
        key={ask.id}
        name={isRollback ? "rollback-voxel-guard" : "vanilla-voxel-guard"}
        title={title}
        onClose={() => answer(false)}
        backLabel={t("common.cancel")}
        locked={backingUp}
        wide
        buttons={<>
          <DeckButton id="voxel-guard-cancel" autoFocus disabled={backingUp} onClick={() => answer(false)}>{t("common.cancel")}</DeckButton>
          <DeckButton id="voxel-guard-backup" disabled={backingUp || backedUp} onClick={() => void runBackup()}>
            {backingUp ? t("voxelGuard.backingUp") : backedUp ? t("voxelGuard.backedUp") : t("voxelGuard.backupFirst")}
          </DeckButton>
          <DeckButton id="voxel-guard-continue" danger disabled={backingUp} onClick={() => answer(true)}>{continueLabel}</DeckButton>
        </>}
      >
        {body}
      </Dialog>
    );
  }

  return (
    <Modal
      key={ask.id}
      open
      title={title}
      onClose={() => answer(false)}
      width={600}
      footer={<>
        <Button
          onClick={() => void runBackup()}
          loading={backingUp}
          disabled={backedUp}
          className="voxel-guard-backup"
          data-testid="voxel-guard-backup"
        >
          {backingUp ? t("voxelGuard.backingUp") : backedUp ? t("voxelGuard.backedUp") : t("voxelGuard.backupFirst")}
        </Button>
        <Button
          variant="primary"
          data-autofocus=""
          disabled={backingUp}
          onClick={() => answer(false)}
          data-testid="voxel-guard-cancel"
        >
          {t("common.cancel")}
        </Button>
        <Button
          variant="danger"
          disabled={backingUp}
          onClick={() => answer(true)}
          data-testid="voxel-guard-continue"
        >
          {continueLabel}
        </Button>
      </>}
    >
      {body}
    </Modal>
  );
}

/** Windows commit limit warning dialog before Play: Cancel or Start anyway (never refuses the start). */
function MemoryCommitDialog({ ask, deck }: { ask: Extract<StartAsk, { kind: "memory-commit" }>; deck?: boolean }) {
  const t = useT();
  const qc = useQueryClient();
  const [dontShow, setDontShow] = useState(false);
  const proceed = () => {
    if (dontShow) {
      void saveSettings(qc, () => ({ memoryNotice: false })).then(() => {
        void qc.invalidateQueries({ queryKey: ["memory_notice_get", ask.gameId] });
      });
    }
    ask.answer(true);
  };
  const cancel = () => ask.answer(false);
  if (deck) {
    return (
      <Dialog key={ask.id} name="memory-commit" title={t("memoryNotice.dialog.commitTitle")} onClose={cancel} backLabel={t("common.cancel")} wide
        buttons={<>
          <DeckButton autoFocus onClick={cancel}>{t("common.cancel")}</DeckButton>
          <DeckButton primary onClick={proceed}>{t("memoryNotice.dialog.startAnyway")}</DeckButton>
        </>}>
        <MemoryCommitBody deck notice={ask.notice} dontShow={dontShow} onDontShow={setDontShow} />
      </Dialog>
    );
  }
  return (
    <Modal key={ask.id} open title={t("memoryNotice.dialog.commitTitle")} onClose={cancel} width={560}
      footer={<>
        <Button data-autofocus="" onClick={cancel} data-testid="memory-commit-cancel">{t("common.cancel")}</Button>
        <Button variant="primary" onClick={proceed} data-testid="memory-commit-continue">{t("memoryNotice.dialog.startAnyway")}</Button>
      </>}>
      <MemoryCommitBody notice={ask.notice} dontShow={dontShow} onDontShow={setDontShow} />
    </Modal>
  );
}

/** The desktop dialog (mounted once in the shell). */
export function SfiWarningHost() {
  const t = useT();
  const ask = useStartWarningHost();
  if (!ask) return null;
  if (ask.kind === "doctor") return <DoctorQuickDialog key={ask.id} ask={ask} />;
  if (ask.kind === "memory-commit") return <MemoryCommitDialog key={ask.id} ask={ask} />;
  if (ask.kind === "vanilla-voxel-guard" || ask.kind === "rollback-voxel-guard") return <VoxelGuardDialog key={ask.id} ask={ask} />;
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
  if (ask.kind === "doctor") return <DoctorQuickDialog key={ask.id} ask={ask} deck />;
  if (ask.kind === "memory-commit") return <MemoryCommitDialog key={ask.id} ask={ask} deck />;
  if (ask.kind === "vanilla-voxel-guard" || ask.kind === "rollback-voxel-guard") return <VoxelGuardDialog key={ask.id} ask={ask} deck />;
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
