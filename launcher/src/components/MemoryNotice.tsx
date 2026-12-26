// Pre-Play memory notice and per-mod memory breakdown (Kiln 1.0).
// - ProfileMemoryCard: always shown on Profiles (/profiles and Settings > Mods & profiles) with an expandable per-mod list.
// - PlayMemoryNote: passive inline note beside/below Play when RAM, Windows commit limit, or free graphics memory is short by >= 1 GB.
// - PlayMemoryStat: compact row on Play to open the per-mod breakdown any time.
// - MemoryCommitBody: confirm dialog body used ONLY when the Windows commit limit is short by >= 1 GB.
// Nothing here ever refuses a start or suggests turning off or removing a mod.
import { useMutation, useQueryClient } from "@tanstack/react-query";
import { AlertTriangle, ChevronDown, ChevronRight, ChevronUp, Cpu, Info } from "lucide-react";
import { useLayoutEffect, useRef, useState, type ReactNode } from "react";
import * as api from "../api/commands";
import type { GameId, MemoryNotice, ProfileMemoryEstimate } from "../api/commands";
import { useGame, useSettings } from "../api/hooks";
import { saveSettings } from "../deck/mode";
import { DeckButton, Dialog } from "../deck/ui";
import { rich, useT } from "../i18n";
import { fmtMemory, memoryNoticeLines, useMemoryNotice } from "../shell/memoryNotice";
import { Button, Card, Modal } from "../ui";
import "./memory-notice.css";

/** A Windows comparison is the only source of this link. The launcher never
 * opens or changes the system settings. The Deck UI has its own gamepad layer. */
function PageFileLink({ deck }: { deck?: boolean }) {
  const t = useT();
  const [open, setOpen] = useState(false);
  const close = () => setOpen(false);
  const title = t("memoryNotice.pageFile.title");
  const body = open && (
    <div className="k-mem-help" data-testid="memory-page-help">
      <p>{t("memoryNotice.pageFile.explain")}</p>
      <strong>{t("memoryNotice.pageFile.windows")}</strong>
      <ol>
        <li>{rich("memoryNotice.pageFile.open", { command: <code>sysdm.cpl</code> })}</li>
        <li>{t("memoryNotice.pageFile.performance")}</li>
        <li>{t("memoryNotice.pageFile.change")}</li>
        <li>{t("memoryNotice.pageFile.automatic")}</li>
      </ol>
    </div>
  );
  return <>
    <button type="button" className="k-link k-mem-link" aria-haspopup="dialog" data-testid="memory-page-link"
      data-deck-id="memory-page-file" data-deck-a={t("common.open")} onClick={() => setOpen(true)}>
      {t("memoryNotice.pageFile.link")}
    </button>
    {open && (deck
      ? <Dialog name="page-file" title={title} onClose={close} backLabel={t("common.close")}
          buttons={<DeckButton primary onClick={close}>{t("common.close")}</DeckButton>}>{body}</Dialog>
      : <Modal open title={title} width={500} onClose={close}
          footer={<Button onClick={close}>{t("common.close")}</Button>}>{body}</Modal>
    )}
  </>;
}

/** The command card can shrink as other notes arrive. Keep "Expand" out of the
 * scrolling area so it is visible even on systems with hidden scrollbars. The note
 * has no room to grow on Play, so it opens the whole list in the memory dialog. */
function NoteBody({ children, onExpand }: { children: ReactNode; onExpand: () => void }) {
  const viewport = useRef<HTMLDivElement>(null);
  const content = useRef<HTMLDivElement>(null);
  const [more, setMore] = useState(false);
  useLayoutEffect(() => {
    const box = viewport.current!;
    const update = () => setMore(box.scrollHeight > box.clientHeight + box.scrollTop + 1);
    const observer = new ResizeObserver(update);
    observer.observe(box);
    observer.observe(content.current!);
    box.addEventListener("scroll", update);
    update();
    return () => {
      observer.disconnect();
      box.removeEventListener("scroll", update);
    };
  }, []);
  const t = useT();
  return <>
    <div className="k-mem-note-body" ref={viewport} tabIndex={0}>
      <div className="k-mem-content" ref={content}>{children}</div>
    </div>
    {more && <button type="button" data-testid="memory-expand" className="k-mem-more" aria-haspopup="dialog" onClick={onExpand}>
      <ChevronRight size={14} aria-hidden /> {t("memoryNotice.expand")}
    </button>}
  </>;
}

/** Expandable list of Kiln's base memory plus each enabled mod, largest first. */
export function MemoryBreakdownList({ profile, hasRecord, testId = "memory-breakdown-list" }: {
  profile: ProfileMemoryEstimate;
  hasRecord?: boolean;
  testId?: string;
}) {
  const t = useT();
  return (
    <div className="k-stack" style={{ gap: 6 }} data-testid={testId}>
      <ul className="k-mem-list" aria-label={t("memoryNotice.breakdown.aria")}>
        <li className="k-mem-row" data-testid="memory-row-kiln">
          <span className="k-mem-row-name">{t("memoryNotice.breakdown.kilnBase")}</span>
          <span className="k-mem-row-meta">{fmtMemory(profile.kilnBaseBytes)}</span>
        </li>
        {profile.mods.map((m) => (
          <li key={`${m.kind}/${m.id}`} className="k-mem-row" data-testid="memory-row-mod">
            <span className="k-mem-row-name">
              {m.name}
              {m.uncookedEstimate && <span className="k-mem-row-tag"> · {t("memoryNotice.breakdown.beforeCook")}</span>}
            </span>
            <span className="k-mem-row-meta">
              <span>{fmtMemory(m.ramBytes)}</span>
              {m.videoBytes > 0 && (
                <span className="k-mem-row-tag">
                  +{t("memoryNotice.breakdown.videoTag", { amount: fmtMemory(m.videoBytes) })}
                </span>
              )}
            </span>
          </li>
        ))}
      </ul>
      {profile.diskContainer && (
        <p className="k-mem-sub">{t("memoryNotice.breakdown.diskContainerNote")}</p>
      )}
      {hasRecord === false && (
        <p className="k-mem-sub" data-testid="memory-no-record">{t("memoryNotice.noRecordYet")}</p>
      )}
    </div>
  );
}

/** Always shown on the Profiles page (/profiles and Settings > Mods & profiles): how much memory Kiln and the loaded
 *  profile's mods add on top of the game, with a per-mod list that opens. */
export function ProfileMemoryCard({ profileId, standalone = false }: { profileId: string | null; standalone?: boolean }) {
  const t = useT();
  const { game } = useGame();
  const q = useMemoryNotice(game?.id ?? null, profileId, !!(game?.id || profileId));
  const [open, setOpen] = useState(false);
  const data = q.data;
  if (!data) return null;

  const { profile } = data;
  const total = fmtMemory(profile.totalRamBytes);
  const modCount = profile.mods.length;
  const headline = modCount > 0
    ? t("memoryNotice.profile.headline", { amount: total })
    : t("memoryNotice.profile.headlineNoMods", { amount: total });

  const inner = (
    <div className="k-mem-card" data-testid="profile-memory-card">
      <div className="k-mem-head">
        <div className="k-stack" style={{ gap: 2, flex: 1, minWidth: 0 }}>
          <p className="k-mem-headline" data-testid="profile-memory-headline">{headline}</p>
          {profile.effectVideoAddedBytes > 0 && (
            <p className="k-mem-sub">
              {t("memoryNotice.profile.effectsAdded", { amount: fmtMemory(profile.effectVideoAddedBytes) })}
            </p>
          )}
          {!data.hasRecord && (
            <p className="k-mem-sub" data-testid="profile-memory-no-record">{t("memoryNotice.noRecordYet")}</p>
          )}
        </div>
        <Button
          size="s"
          variant="ghost"
          aria-expanded={open}
          data-testid="profile-memory-toggle"
          icon={open ? <ChevronUp size={15} aria-hidden /> : <ChevronDown size={15} aria-hidden />}
          onClick={() => setOpen((v) => !v)}
        >
          {open ? t("memoryNotice.hideDetails") : t("memoryNotice.whatUsesIt")}
        </Button>
      </div>
      {open && <MemoryBreakdownList profile={profile} />}
    </div>
  );

  if (standalone) {
    return (
      <Card aria-label={t("memoryNotice.profile.title")} title={t("memoryNotice.profile.title")}>
        {inner}
      </Card>
    );
  }
  return (
    <div style={{ marginTop: 12, paddingTop: 12, borderTop: "1px solid var(--k-line)" }}>
      {inner}
    </div>
  );
}

/** Passive inline note shown beside/below Play when free RAM, Windows commit limit, or free graphics memory is short
 *  by at least 1 GB. Never blocks Play; includes expandable "What uses it", "Don't show again" switch, and dismiss. */
export function PlayMemoryNote({ gameId, profileId, disabled = false }: {
  gameId: GameId;
  profileId: string | null;
  disabled?: boolean;
}) {
  const t = useT();
  const qc = useQueryClient();
  const s = useSettings();
  const q = useMemoryNotice(gameId, profileId, !disabled);
  const [expanded, setExpanded] = useState(false);
  const [full, setFull] = useState(false);
  const [dismissedHash, setDismissedHash] = useState<string | null>(null);

  const ack = useMutation({
    mutationFn: (n: MemoryNotice) => api.memoryNoticeAck(gameId, n.profile.modSetHash, n.maxShortBytes),
    onSuccess: (_res, n) => {
      setDismissedHash(`${n.profile.modSetHash}:${n.maxShortBytes}`);
      void qc.invalidateQueries({ queryKey: ["memory_notice_get", gameId] });
    },
  });

  const data = q.data;
  if (disabled || !data || !data.showNote || s.data?.memoryNotice === false) return null;
  const key = `${data.profile.modSetHash}:${data.maxShortBytes}`;
  if (dismissedHash === key) return null;
  const lines = memoryNoticeLines(data, t, <PageFileLink />);
  if (!lines.length) return null;

  const isWarn = lines.some((l) => l.severity === "warn");

  return (
    <aside
      className={`k-mem-note ${isWarn ? "is-warn" : "is-info"}`}
      role="status"
      aria-label={t("memoryNotice.note.aria")}
      data-testid="play-memory-note"
      data-tone={isWarn ? "warn" : "info"}
    >
      <div className="k-mem-note-head">
        {isWarn
          ? <AlertTriangle size={16} className="k-mem-note-icon" aria-hidden />
          : <Info size={16} className="k-mem-note-icon" aria-hidden />}
        <span>{isWarn ? t("memoryNotice.note.commitTitle") : t("memoryNotice.note.title")}</span>
      </div>
      <NoteBody onExpand={() => setFull(true)}>
        <div className="k-mem-note-lines">
          {lines.map((l) => (
            <p key={l.kind} className={`k-mem-note-line ${l.severity === "warn" ? "is-warn" : ""}`} data-testid={`memory-note-${l.kind}`}>
              {l.text}
            </p>
          ))}
        </div>
        {expanded && <MemoryBreakdownList profile={data.profile} />}
      </NoteBody>
      {full && <MemoryDialog data={data} onClose={() => setFull(false)} />}
      <div className="k-mem-actions">
        <div className="k-mem-actions-left">
          <Button
            size="s"
            variant="ghost"
            aria-expanded={expanded}
            data-testid="memory-note-details"
            onClick={() => setExpanded((v) => !v)}
          >
            {expanded ? t("memoryNotice.hideDetails") : t("memoryNotice.whatUsesIt")}
          </Button>
          <Button
            size="s"
            variant="ghost"
            data-testid="memory-note-dismiss"
            disabled={ack.isPending}
            onClick={() => ack.mutate(data)}
          >
            {t("memoryNotice.dismiss")}
          </Button>
        </div>
        <div className="k-mem-actions-right">
          <label className="k-mem-mute" data-testid="memory-note-dont-show">
            <input
              type="checkbox"
              onChange={(e) => {
                const off = e.target.checked;
                void saveSettings(qc, () => ({ memoryNotice: !off })).then(() => {
                  void qc.invalidateQueries({ queryKey: ["memory_notice_get", gameId] });
                });
              }}
            />
            <span>{t("memoryNotice.dontShowAgain")}</span>
          </label>
        </div>
      </div>
    </aside>
  );
}

/** Everything that uses memory, with room for a long mod list. */
function MemoryDialog({ data, onClose }: { data: MemoryNotice; onClose: () => void }) {
  const t = useT();
  const amount = fmtMemory(data.profile.totalRamBytes);
  return (
    <Modal
      open
      onClose={onClose}
      title={t("memoryNotice.profile.title")}
      width={520}
      footer={<Button onClick={onClose}>{t("common.close")}</Button>}
    >
      <div className="k-stack k-mem-full" style={{ gap: 10 }} data-testid="memory-dialog">
        <p className="k-mem-headline">
          {data.profile.mods.length > 0
            ? t("memoryNotice.profile.headline", { amount })
            : t("memoryNotice.profile.headlineNoMods", { amount })}
        </p>
        {data.profile.effectVideoAddedBytes > 0 && (
          <p className="k-mem-sub">
            {t("memoryNotice.profile.effectsAdded", { amount: fmtMemory(data.profile.effectVideoAddedBytes) })}
          </p>
        )}
        <MemoryBreakdownList profile={data.profile} hasRecord={data.hasRecord} />
      </div>
    </Modal>
  );
}

/** Compact one-row memory button for Play's status rows, opening a modal with the full per-mod breakdown. */
export function PlayMemoryStat({ gameId, profileId, variant = "d6" }: {
  gameId: GameId;
  profileId: string | null;
  variant?: "d6" | "classic";
}) {
  const t = useT();
  const q = useMemoryNotice(gameId, profileId, !!gameId);
  const [open, setOpen] = useState(false);
  const data = q.data;
  if (!data) return null;

  const amount = fmtMemory(data.profile.totalRamBytes);
  const tone = data.confirmCommit ? "warn" : data.showNote ? "warn" : "ok";

  const modal = open && <MemoryDialog data={data} onClose={() => setOpen(false)} />;

  if (variant === "classic") {
    return (
      <>
        <div className="k-mem-classic-line">
          <button type="button" className="k-link" data-testid="play-memory-stat" onClick={() => setOpen(true)}>
            {t("memoryNotice.statLabel")}: {t("memoryNotice.statValue", { amount })}
          </button>
        </div>
        {modal}
      </>
    );
  }

  return (
    <>
      <button type="button" className="k-d6-stat-btn" data-testid="play-memory-stat" onClick={() => setOpen(true)}>
        <i className={`k-d6-dot ${tone}`} aria-hidden />
        <span className="k-d6-stat-label">
          <Cpu size={13} style={{ verticalAlign: "-2px", marginRight: 5 }} aria-hidden />
          {t("memoryNotice.statLabel")}
        </span>
        <span className={`k-d6-stat-val ${tone === "warn" ? "k-tone-warn" : ""}`}>
          {t("memoryNotice.statValue", { amount })}
        </span>
      </button>
      {modal}
    </>
  );
}

/** Dialog body for the Windows commit-limit confirm warning before Play (only shown when commit limit is >= 1 GB short). */
export function MemoryCommitBody({ notice, dontShow, onDontShow, deck }: {
  deck?: boolean;
  notice: MemoryNotice;
  dontShow: boolean;
  onDontShow: (off: boolean) => void;
}) {
  const t = useT();
  const [expanded, setExpanded] = useState(false);
  const commit = notice.commit;
  return (
    <div className="k-stack k-mem-commit" style={{ gap: 12 }} data-testid="memory-commit-dialog">
      {commit && (
        <p style={{ margin: 0, lineHeight: 1.48 }} data-testid="memory-commit-text">
          {rich("memoryNotice.dialog.commitBody", {
            pageFile: <PageFileLink deck={deck} />,
            free: fmtMemory(commit.freeBytes),
            need: fmtMemory(commit.needBytes),
          })}
        </p>
      )}
      <div className="k-row" style={{ justifyContent: "space-between", flexWrap: "wrap", gap: 8 }}>
        <Button
          size="s"
          variant="ghost"
          aria-expanded={expanded}
          data-testid="memory-commit-details"
          onClick={() => setExpanded((v) => !v)}
        >
          {expanded ? t("memoryNotice.hideDetails") : t("memoryNotice.whatUsesIt")}
        </Button>
        <label className="k-mem-mute" data-testid="memory-commit-dont-show">
          <input type="checkbox" checked={dontShow} onChange={(e) => onDontShow(e.target.checked)} />
          <span>{t("memoryNotice.dontShowAgain")}</span>
        </label>
      </div>
      {expanded && <MemoryBreakdownList profile={notice.profile} />}
    </div>
  );
}

/** Steam Deck Home inline note when unified RAM + video memory is short by >= 1 GB. */
export function DeckMemoryNote({ gameId, profileId }: { gameId: GameId; profileId: string | null }) {
  const t = useT();
  const q = useMemoryNotice(gameId, profileId, !!gameId);
  const data = q.data;
  if (!data || !data.showNote) return null;
  const lines = memoryNoticeLines(data, t, <PageFileLink deck />);
  if (!lines.length) return null;
  return (
    <div className="k-mem-deck-note" role="status" data-testid="deck-memory-note">
      <strong style={{ fontSize: 15 }}>{t("memoryNotice.note.title")}</strong>
      {lines.map((l) => (
        <p key={l.kind} className="k-mem-note-line">{l.text}</p>
      ))}
    </div>
  );
}
