import { AlertTriangle, CheckCircle2, ChevronDown, Download, ExternalLink, Info, OctagonAlert, RefreshCw, Sparkles, X } from "lucide-react";
import { useEffect, useLayoutEffect, useMemo, useRef, useState, type RefObject } from "react";
import * as api from "../api/commands";
import type { FeedAnnouncement, NoticeSeverity } from "../api/commands";
import { useAppInfo, useDistribution, useSettings, useWindowActive } from "../api/hooks";
import {
  currentBuildVersion,
  filterAnnouncements,
  isSafeHttpsUrl,
  partitionAnnouncements,
  resolveUpdateStrip,
  useStatusFeed,
  useStatusFeedSnapshot,
  useStatusFeedStore,
  type ResolvedUpdateStrip,
} from "../api/statusFeed";
import { useUpdate, useUpdateStore } from "../api/update";
import { useT } from "../i18n";
import { Button, Modal, toast, waitTask } from "../ui";
import { ABSORB_PULSE_MS, isMeasurableRect, isStripTargetShowing, useUpdateAbsorbStore } from "./updateAbsorb";
import "./liveNotice.css";

const useIsoLayoutEffect = typeof window !== "undefined" ? useLayoutEffect : useEffect;

export function syncNoticeHeight(
  root: { style: { setProperty: (name: string, val: string) => void } } | null | undefined,
  dock: { getBoundingClientRect: () => { height: number } } | null | undefined,
  hasContent: boolean,
): string {
  if (!root) return "0px";
  if (!hasContent || !dock) {
    root.style.setProperty("--k-notice-h", "0px");
    return "0px";
  }
  const h = Math.ceil(dock.getBoundingClientRect().height);
  const val = h > 0 ? `${h + 6}px` : "0px";
  root.style.setProperty("--k-notice-h", val);
  return val;
}

function openSafeExternal(url: string | null | undefined) {
  if (!isSafeHttpsUrl(url)) return;
  void api.appOpenUrl(url).catch(() => {});
}

function severityIcon(severity: NoticeSeverity) {
  if (severity === "critical") return <OctagonAlert size={15} aria-hidden />;
  if (severity === "warning") return <AlertTriangle size={15} aria-hidden />;
  return <Info size={15} aria-hidden />;
}

export function LiveNoticeDock({ rootRef }: { rootRef: RefObject<HTMLDivElement> }) {
  useStatusFeed();
  const t = useT();
  const dockRef = useRef<HTMLDivElement>(null);
  const moreRef = useRef<HTMLSpanElement>(null);
  const updateActionRef = useRef<HTMLButtonElement>(null);

  const info = useAppInfo();
  const settings = useSettings();
  const distribution = useDistribution();
  const statusFeed = useStatusFeedSnapshot();
  const update = useUpdate();

  const dismissedIds = useStatusFeedStore((s) => s.dismissedIds);
  const dismissedNexusVersion = useStatusFeedStore((s) => s.dismissedNexusVersion);
  const dismissedDirectKey = useStatusFeedStore((s) => s.dismissedDirectKey);
  const manualUpdateChecked = useStatusFeedStore((s) => s.manualUpdateChecked);
  const dismissAnnouncement = useStatusFeedStore((s) => s.dismissAnnouncement);
  const dismissNexusUpdate = useStatusFeedStore((s) => s.dismissNexusUpdate);
  const dismissDirectStrip = useStatusFeedStore((s) => s.dismissDirectStrip);

  const [moreOpen, setMoreOpen] = useState(false);
  const [notesModal, setNotesModal] = useState<{ version: string; body: string; url: string | null } | null>(null);
  const [busyAction, setBusyAction] = useState<"install" | "restart" | "ack" | null>(null);
  const [nowMs, setNowMs] = useState(() => Date.now());

  const windowActive = useWindowActive((s) => s.active);
  const hasTimedAnnouncements = (statusFeed?.feed?.announcements?.length ?? 0) > 0;
  useEffect(() => {
    if (!windowActive || !hasTimedAnnouncements) return;
    setNowMs(Date.now());
    const id = setInterval(() => setNowMs(Date.now()), 30_000);
    return () => clearInterval(id);
  }, [windowActive, hasTimedAnnouncements]);

  const currentVersion = currentBuildVersion(info.data?.version, distribution === "direct" ? update?.beta : null);
  const channelFromSetting = distribution === "direct" ? settings.data?.updateChannel : null;
  const effectiveChannel =
    (channelFromSetting === "stable" || channelFromSetting === "dev" || channelFromSetting === "beta"
      ? channelFromSetting
      : null) ??
    statusFeed?.effectiveChannel ??
    (currentVersion.includes("-") ? "dev" : "stable");
  const updateCheckEnabled = settings.data?.updateCheck ?? true;
  const prevAutoRef = useRef(updateCheckEnabled);

  useEffect(() => {
    if (prevAutoRef.current && !updateCheckEnabled) {
      useStatusFeedStore.getState().clearManualUpdateCheck();
    }
    prevAutoRef.current = updateCheckEnabled;
  }, [updateCheckEnabled]);

  const updateStrip = useMemo<ResolvedUpdateStrip | null>(
    () =>
      resolveUpdateStrip({
        distribution,
        update,
        updateCheckEnabled,
        manualChecked: manualUpdateChecked,
        statusFeed,
        currentVersion,
        effectiveChannel,
        dismissedDirectKey,
        dismissedNexusVersion,
      }),
    [distribution, update, updateCheckEnabled, manualUpdateChecked, statusFeed, currentVersion, effectiveChannel, dismissedDirectKey, dismissedNexusVersion],
  );

  const activeAnnouncements = useMemo(
    () =>
      filterAnnouncements(statusFeed?.feed?.announcements ?? [], {
        nowMs,
        channel: effectiveChannel,
        distribution,
        version: currentVersion,
        dismissedIds,
      }),
    [statusFeed, nowMs, effectiveChannel, distribution, currentVersion, dismissedIds],
  );

  const { primary: primaryAnn, overflow: extraAnns } = useMemo(
    () => partitionAnnouncements(activeAnnouncements),
    [activeAnnouncements],
  );

  useEffect(() => {
    if (extraAnns.length === 0) setMoreOpen(false);
  }, [extraAnns.length]);

  useEffect(() => {
    if (!moreOpen) return;
    const onKey = (e: KeyboardEvent) => {
      if (e.key === "Escape") setMoreOpen(false);
    };
    const onDown = (e: MouseEvent) => {
      if (moreRef.current && !moreRef.current.contains(e.target as Node)) {
        setMoreOpen(false);
      }
    };
    window.addEventListener("keydown", onKey);
    window.addEventListener("mousedown", onDown);
    return () => {
      window.removeEventListener("keydown", onKey);
      window.removeEventListener("mousedown", onDown);
    };
  }, [moreOpen]);

  const hasContent = updateStrip !== null || primaryAnn !== null;
  const availableStripVersion =
    updateStrip?.kind === "direct" && updateStrip.phase === "available" ? updateStrip.version : null;
  const updateAbsorbed = useUpdateAbsorbStore((s) =>
    availableStripVersion !== null && s.absorbedVersions.has(availableStripVersion),
  );
  const updatePulsing = useUpdateAbsorbStore((s) =>
    availableStripVersion !== null && s.pulsingVersion === availableStripVersion,
  );
  const pulseSeq = useUpdateAbsorbStore((s) => s.pulseSeq);

  useIsoLayoutEffect(() => {
    if (!availableStripVersion || !updateActionRef.current) return;
    const el = updateActionRef.current;
    useUpdateAbsorbStore.getState().setStripTarget({ el, version: availableStripVersion });
    return () => {
      const cur = useUpdateAbsorbStore.getState().stripTarget;
      if (cur?.el === el) useUpdateAbsorbStore.getState().setStripTarget(null);
    };
  }, [availableStripVersion]);

  useEffect(() => {
    if (!availableStripVersion || !updatePulsing) return;
    // Restart the pulse animation cleanly if a repeat trigger arrives while a previous pulse is still active.
    const btn = updateActionRef.current;
    if (btn && pulseSeq > 1) {
      btn.classList.remove("is-absorb-pulse");
      void btn.offsetWidth;
      btn.classList.add("is-absorb-pulse");
    }
    const id = setTimeout(() => {
      useUpdateAbsorbStore.getState().clearPulse(availableStripVersion, pulseSeq);
    }, ABSORB_PULSE_MS);
    return () => clearTimeout(id);
  }, [availableStripVersion, updatePulsing, pulseSeq]);

  useIsoLayoutEffect(() => {
    const root = rootRef.current;
    const dock = dockRef.current;
    if (!root) return;
    if (!hasContent || !dock) {
      syncNoticeHeight(root, null, false);
      return;
    }
    const strip = dock.querySelector<HTMLElement>("[data-updated-version], [data-restart-version]");
    const ready = strip?.dataset.restartVersion;
    const updateHeight = () => {
      syncNoticeHeight(root, dock, true);
      if (!strip) return;
      const visible = isStripTargetShowing(strip) && isMeasurableRect(strip.getBoundingClientRect());
      if (visible && strip.dataset.updatedVersion) {
        useUpdateStore.getState().announceSuccess(strip.dataset.updatedVersion, "strip");
      }
      if (ready) {
        const readyStrip = visible ? ready : null;
        if (useUpdateStore.getState().readyStrip !== readyStrip) useUpdateStore.setState({ readyStrip });
      }
    };
    updateHeight();
    const ro = typeof ResizeObserver === "undefined" ? null : new ResizeObserver(updateHeight);
    ro?.observe(dock);
    if (strip) ro?.observe(strip);
    return () => {
      ro?.disconnect();
      if (ready && useUpdateStore.getState().readyStrip === ready) useUpdateStore.setState({ readyStrip: null });
      syncNoticeHeight(root, null, false);
    };
  }, [rootRef, hasContent, updateStrip, primaryAnn, extraAnns.length]);

  const handleDirectInstall = async (strip: Extract<ResolvedUpdateStrip, { kind: "direct" }>) => {
    useUpdateStore.getState().setOpen(false);
    if (!strip.inPlace) {
      openSafeExternal(strip.page);
      return;
    }
    setBusyAction("install");
    try {
      await waitTask(await api.updateInstall());
    } catch (e) {
      toast.error(e, t("liveNotice.installFailed"));
    } finally {
      setBusyAction(null);
    }
  };

  const handleDirectRestart = async () => {
    // A manual restart takes ownership from the countdown, including when the request fails.
    window.dispatchEvent(new CustomEvent("k-update-later"));
    setBusyAction("restart");
    try {
      await api.updateRestart();
    } catch (e) {
      toast.error(e, t("liveNotice.restartFailed"));
      setBusyAction(null);
    }
  };

  const handleDirectLater = (strip: Extract<ResolvedUpdateStrip, { kind: "direct" }>) => {
    if (typeof window !== "undefined") {
      window.dispatchEvent(new CustomEvent("k-update-later"));
    }
    useUpdateStore.getState().setOpen(false);
    dismissDirectStrip(strip.dismissKey);
  };

  const handleDirectAck = async () => {
    if (busyAction === "ack") return;
    // Close any open details card before updateAck emits the next status so a queued offer is not clobbered.
    useUpdateStore.getState().setOpen(false);
    setBusyAction("ack");
    try {
      const next = await api.updateAck();
      if (next && next.distribution !== "nexus" && useUpdateStore.getState().status?.justUpdated) {
        useUpdateStore.getState().setStatus(next);
      }
    } catch (e) {
      toast.error(e);
    } finally {
      setBusyAction(null);
    }
  };

  return (
    <LiveNoticeDockView
      dockRef={dockRef}
      moreRef={moreRef}
      updateActionRef={updateActionRef}
      updateAbsorbed={updateAbsorbed}
      updatePulsing={updatePulsing}
      updateStrip={updateStrip}
      primaryAnn={primaryAnn}
      extraAnns={extraAnns}
      moreOpen={moreOpen}
      notesModal={notesModal}
      busyAction={busyAction}
      onInstall={(strip) => void handleDirectInstall(strip)}
      onRestart={() => void handleDirectRestart()}
      onLater={handleDirectLater}
      onAck={() => void handleDirectAck()}
      onOpenNotes={setNotesModal}
      onDismissNexus={dismissNexusUpdate}
      onToggleMore={() => setMoreOpen((v) => !v)}
      onCloseMore={() => setMoreOpen(false)}
      onDismissAnnouncement={dismissAnnouncement}
    />
  );
}

export interface LiveNoticeDockViewProps {
  dockRef?: RefObject<HTMLDivElement>;
  moreRef?: RefObject<HTMLSpanElement>;
  updateActionRef?: RefObject<HTMLButtonElement>;
  updateAbsorbed?: boolean;
  updatePulsing?: boolean;
  updateStrip: ResolvedUpdateStrip | null;
  primaryAnn: FeedAnnouncement | null;
  extraAnns: FeedAnnouncement[];
  moreOpen: boolean;
  notesModal: { version: string; body: string; url: string | null } | null;
  busyAction: "install" | "restart" | "ack" | null;
  onInstall: (strip: Extract<ResolvedUpdateStrip, { kind: "direct" }>) => void;
  onRestart: () => void;
  onLater: (strip: Extract<ResolvedUpdateStrip, { kind: "direct" }>) => void;
  onAck: () => void;
  onOpenNotes: (notes: { version: string; body: string; url: string | null } | null) => void;
  onDismissNexus: (version: string) => void;
  onToggleMore: () => void;
  onCloseMore: () => void;
  onDismissAnnouncement: (id: string) => void;
}

export function LiveNoticeDockView({
  dockRef,
  moreRef,
  updateActionRef,
  updateAbsorbed = false,
  updatePulsing = false,
  updateStrip,
  primaryAnn,
  extraAnns,
  moreOpen,
  notesModal,
  busyAction,
  onInstall,
  onRestart,
  onLater,
  onAck,
  onOpenNotes,
  onDismissNexus,
  onToggleMore,
  onCloseMore,
  onDismissAnnouncement,
}: LiveNoticeDockViewProps) {
  const t = useT();
  const hasContent = updateStrip !== null || primaryAnn !== null;

  if (!hasContent) {
    return (
      <Modal
        open={notesModal !== null}
        onClose={() => onOpenNotes(null)}
        title={t("liveNotice.notesModalTitle", { version: notesModal?.version ?? "" })}
        footer={
          <>
            {notesModal?.url && (
              <Button data-menu-link={notesModal.url} onClick={() => openSafeExternal(notesModal.url)}>{t("liveNotice.openFullNotes")}</Button>
            )}
            <Button variant="primary" onClick={() => onOpenNotes(null)}>{t("liveNotice.close")}</Button>
          </>
        }
      >
        <p className="k-notes-body">{notesModal?.body || t("liveNotice.notesEmpty")}</p>
      </Modal>
    );
  }

  return (
    <>
      <div
        ref={dockRef}
        className="k-notice-dock"
        role="region"
        aria-label={t("liveNotice.regionLabel")}
        data-testid="live-notice-dock"
      >
        {updateStrip?.kind === "direct" && (
          <DirectUpdateStrip
            strip={updateStrip}
            actionRef={updateActionRef}
            absorbed={updateAbsorbed}
            pulsing={updatePulsing}
            busy={busyAction}
            onInstall={() => onInstall(updateStrip)}
            onRestart={onRestart}
            onLater={() => onLater(updateStrip)}
            onAck={onAck}
            onNotes={() =>
              onOpenNotes({
                version: updateStrip.version,
                body: updateStrip.notes || updateStrip.summary || "",
                url: updateStrip.notesUrl,
              })
            }
          />
        )}

        {updateStrip?.kind === "nexus" && (
          <div className="k-strip sev-update-nexus" data-testid="live-update-strip">
            <span className="k-strip-lead">
              <span className="k-strip-ico"><Sparkles size={15} aria-hidden /></span>
              <span className="k-strip-pill">{t("liveNotice.pillNexusUpdate")}</span>
            </span>
            <span className="k-strip-ver">v{updateStrip.version}</span>
            <span className="k-strip-msg" title={updateStrip.summary ? `${t("liveNotice.nexusAvailable", { version: updateStrip.version })} - ${updateStrip.summary}` : undefined}>
              <strong>{t("liveNotice.nexusAvailable", { version: updateStrip.version })}</strong>
              {updateStrip.summary && <span className="k-strip-body">{updateStrip.summary}</span>}
            </span>
            <span className="k-strip-acts">
              <button
                type="button"
                className="k-strip-btn primary"
                data-menu-link={updateStrip.nexusUrl} onClick={() => openSafeExternal(updateStrip.nexusUrl)}
              >
                {t("liveNotice.openNexus")}
                <ExternalLink size={12} aria-hidden />
              </button>
              <button
                type="button"
                className="k-strip-close"
                aria-label={t("liveNotice.dismiss")}
                onClick={() => onDismissNexus(updateStrip.version)}
              >
                <X size={14} aria-hidden />
              </button>
            </span>
          </div>
        )}

        {primaryAnn && (
          <AnnouncementStrip
            announcement={primaryAnn}
            extraCount={extraAnns.length}
            extras={extraAnns}
            moreOpen={moreOpen}
            moreRef={moreRef}
            onToggleMore={onToggleMore}
            onCloseMore={onCloseMore}
            onDismiss={onDismissAnnouncement}
          />
        )}
      </div>

      <Modal
        open={notesModal !== null}
        onClose={() => onOpenNotes(null)}
        title={t("liveNotice.notesModalTitle", { version: notesModal?.version ?? "" })}
        footer={
          <>
            {notesModal?.url && (
              <Button data-menu-link={notesModal.url} onClick={() => openSafeExternal(notesModal.url)}>{t("liveNotice.openFullNotes")}</Button>
            )}
            <Button variant="primary" onClick={() => onOpenNotes(null)}>{t("liveNotice.close")}</Button>
          </>
        }
      >
        <p className="k-notes-body">{notesModal?.body || t("liveNotice.notesEmpty")}</p>
      </Modal>
    </>
  );
}

function DirectUpdateStrip({
  strip,
  actionRef,
  absorbed,
  pulsing,
  busy,
  onInstall,
  onRestart,
  onLater,
  onAck,
  onNotes,
}: {
  strip: Extract<ResolvedUpdateStrip, { kind: "direct" }>;
  actionRef?: RefObject<HTMLButtonElement>;
  absorbed?: boolean;
  pulsing?: boolean;
  busy: "install" | "restart" | "ack" | null;
  onInstall: () => void;
  onRestart: () => void;
  onLater: () => void;
  onAck: () => void;
  onNotes: () => void;
}) {
  const t = useT();
  const isOk = strip.phase === "justUpdated";
  const ready = strip.phase === "ready" ? strip.version : null;
  const restart = useUpdateStore((state) => ready && state.restart?.version === ready ? state.restart : null);
  const pill =
    strip.phase === "ready"
      ? t("liveNotice.pillUpdateReady")
      : strip.phase === "downloading"
        ? t("liveNotice.pillDownloading")
        : strip.phase === "justUpdated"
          ? t("liveNotice.pillUpdated")
          : t("liveNotice.pillUpdateAvailable");
  const icon =
    strip.phase === "ready" ? (
      <RefreshCw size={15} aria-hidden />
    ) : strip.phase === "downloading" ? (
      <Download size={15} aria-hidden />
    ) : strip.phase === "justUpdated" ? (
      <CheckCircle2 size={15} aria-hidden />
    ) : (
      <Sparkles size={15} aria-hidden />
    );

  return (
    <div className={`k-strip ${isOk ? "sev-ok" : "sev-update-direct"}`} data-testid="live-update-strip"
      data-updated-version={isOk ? strip.version : undefined} data-restart-version={ready ?? undefined}>
      <span className="k-strip-lead">
        <span className="k-strip-ico">{icon}</span>
        <span className="k-strip-pill">{pill}</span>
      </span>
      {strip.version && <span className="k-strip-ver">v{strip.version}</span>}
      <span className="k-strip-msg" title={strip.phase === "available" && strip.summary ? `${t("liveNotice.updateAvailable", { version: strip.version })} - ${strip.summary}` : undefined}>
        {strip.phase === "available" && (
          <>
            <strong>{t("liveNotice.updateAvailable", { version: strip.version })}</strong>
            {strip.summary && <span className="k-strip-body">{strip.summary}</span>}
          </>
        )}
        {strip.phase === "downloading" && (
          <strong>
            {strip.progressText
              ? t("liveNotice.downloadingProgress", { version: strip.version, progress: strip.progressText })
              : t("liveNotice.downloading", { version: strip.version })}
          </strong>
        )}
        {ready && <strong>{t("liveNotice.updateReady", { version: ready })}</strong>}
        {restart && restart.left !== null && <span role="timer" data-testid="update-restart-in">{t("shell.updateNotice.restartingIn", { seconds: restart.left })}</span>}
        {restart?.why && <span role="status" data-testid="update-restart-why">{restart.why}</span>}
        {strip.phase === "justUpdated" && <strong>{t("liveNotice.justUpdated", { version: strip.version })}</strong>}
      </span>

      {strip.phase === "downloading" && (
        <span
          className={`k-strip-prog${strip.progressFraction === null ? " indeterminate" : ""}`}
          role="progressbar"
          aria-valuemin={0}
          aria-valuemax={100}
          aria-valuenow={strip.progressFraction !== null ? Math.round(strip.progressFraction * 100) : undefined}
        >
          <i style={strip.progressFraction !== null ? { width: `${Math.round(strip.progressFraction * 100)}%` } : undefined} />
        </span>
      )}

      <span className="k-strip-acts">
        {strip.phase === "available" && (
          <>
            {(strip.notes || strip.summary || strip.notesUrl) && (
              <button type="button" className="k-strip-btn" onClick={onNotes}>
                {t("liveNotice.releaseNotes")}
              </button>
            )}
            <button
              ref={actionRef}
              type="button"
              className={`k-strip-btn primary${absorbed ? " is-absorbed" : ""}${pulsing ? " is-absorb-pulse" : ""}`}
              data-testid="live-update-action"
              data-update-absorbed={absorbed ? "true" : undefined}
              data-absorb-pulse={pulsing ? "true" : undefined}
              disabled={busy === "install" || (!strip.inPlace && !strip.page)}
              onClick={onInstall}
            >
              {strip.inPlace ? t("liveNotice.updateNow") : t("liveNotice.downloadNow")}
            </button>
            <button type="button" className="k-strip-close" aria-label={t("liveNotice.dismiss")} onClick={onLater}>
              <X size={14} aria-hidden />
            </button>
          </>
        )}

        {strip.phase === "ready" && (
          <>
            <button type="button" className="k-strip-btn" onClick={onLater}>
              {t("liveNotice.later")}
            </button>
            <button type="button" className="k-strip-btn primary" disabled={busy === "restart" || !!restart?.blocked} title={restart?.blocked ?? undefined} onClick={onRestart}>
              {t("liveNotice.restartNow")}
            </button>
          </>
        )}

        {strip.phase === "justUpdated" && (
          <button type="button" className="k-strip-btn" disabled={busy === "ack"} onClick={onAck}>
            {t("liveNotice.ackOk")}
          </button>
        )}
      </span>
    </div>
  );
}

function AnnouncementStrip({
  announcement,
  extraCount,
  extras,
  moreOpen,
  moreRef,
  onToggleMore,
  onCloseMore,
  onDismiss,
}: {
  announcement: FeedAnnouncement;
  extraCount: number;
  extras: FeedAnnouncement[];
  moreOpen: boolean;
  moreRef?: RefObject<HTMLSpanElement>;
  onToggleMore: () => void;
  onCloseMore: () => void;
  onDismiss: (id: string) => void;
}) {
  const t = useT();
  const pill =
    announcement.severity === "critical"
      ? t("liveNotice.pillCritical")
      : announcement.severity === "warning"
        ? t("liveNotice.pillWarning")
        : t("liveNotice.pillInfo");
  const safeActionUrl = isSafeHttpsUrl(announcement.actionUrl) ? announcement.actionUrl : null;

  return (
    <div
      className={`k-strip sev-${announcement.severity}`}
      role={announcement.severity === "critical" ? "alert" : "status"}
      data-testid="live-announcement-strip"
    >
      <span className="k-strip-lead">
        <span className="k-strip-ico">{severityIcon(announcement.severity)}</span>
        <span className="k-strip-pill">{pill}</span>
      </span>
      <span className="k-strip-msg" title={announcement.body ? `${announcement.title}: ${announcement.body}` : announcement.title}>
        <strong>{announcement.title}</strong>
        {announcement.body && <span className="k-strip-body">{announcement.body}</span>}
      </span>
      <span className="k-strip-acts" ref={moreRef}>
        {safeActionUrl && announcement.actionLabel && (
          <button type="button" className="k-strip-btn" data-menu-link={safeActionUrl} onClick={() => openSafeExternal(safeActionUrl)}>
            {announcement.actionLabel}
            <ExternalLink size={12} aria-hidden />
          </button>
        )}

        {extraCount > 0 && (
          <button
            type="button"
            className="k-more-pill"
            aria-expanded={moreOpen}
            aria-haspopup="dialog"
            data-testid="live-notice-more"
            onClick={onToggleMore}
          >
            {t("liveNotice.moreCount", { count: extraCount })}
            <ChevronDown size={13} aria-hidden />
          </button>
        )}

        {announcement.dismissible !== false && (
          <button
            type="button"
            className="k-strip-close"
            aria-label={t("liveNotice.dismiss")}
            onClick={() => onDismiss(announcement.id)}
          >
            <X size={14} aria-hidden />
          </button>
        )}

        {moreOpen && extras.length > 0 && (
          <div className="k-more-pop" role="dialog" aria-label={t("liveNotice.moreHeading")} data-testid="live-notice-popover">
            <div className="k-more-head">
              <span>{t("liveNotice.moreHeading")}</span>
              <button type="button" className="k-strip-close" aria-label={t("liveNotice.close")} onClick={onCloseMore}>
                <X size={14} aria-hidden />
              </button>
            </div>
            <ul className="k-more-list">
              {extras.map((item) => {
                const itemUrl = isSafeHttpsUrl(item.actionUrl) ? item.actionUrl : null;
                const itemPill =
                  item.severity === "critical"
                    ? t("liveNotice.pillCritical")
                    : item.severity === "warning"
                      ? t("liveNotice.pillWarning")
                      : t("liveNotice.pillInfo");
                return (
                  <li key={item.id} className="k-more-item">
                    <div className="k-more-item-top">
                      <span className={`k-strip-pill`}>{itemPill}</span>
                      <span className="k-more-item-title">{item.title}</span>
                      {item.dismissible !== false && (
                        <button
                          type="button"
                          className="k-strip-close"
                          aria-label={t("liveNotice.dismiss")}
                          onClick={() => onDismiss(item.id)}
                        >
                          <X size={13} aria-hidden />
                        </button>
                      )}
                    </div>
                    {item.body && <p className="k-more-item-body">{item.body}</p>}
                    {itemUrl && item.actionLabel && (
                      <div className="k-more-item-acts">
                        <button type="button" className="k-strip-btn" data-menu-link={itemUrl} onClick={() => openSafeExternal(itemUrl)}>
                          {item.actionLabel}
                          <ExternalLink size={12} aria-hidden />
                        </button>
                      </div>
                    )}
                  </li>
                );
              })}
            </ul>
          </div>
        )}
      </span>
    </div>
  );
}
