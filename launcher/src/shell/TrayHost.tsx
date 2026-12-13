// (0.2.0-dev.32.9) The page's side of the tray icon and the desktop notifications (src-tauri/src/tray.rs, notify.rs),
// mounted once by the shell:
// - the tray menu's words in the launcher's language, and whether Play can start now (its item is greyed out otherwise);
// - what the tray and a notification's click ask (`kiln://tray`; the backend brought the window forward first): open
//   the page an event is said on (the update's notice open for a Kiln update), Play as the Play button does it (its
//   checks and dialogs), Check for updates (the launcher's and the mods');
// - the notifications: what needs the player (shell/trayNotify.ts) goes to the backend once per event, which shows it
//   only while the launcher is out of sight.
import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useRef, useState } from "react";
import { useNavigate } from "react-router-dom";
import * as api from "../api/commands";
import { useAppInfo, useDistribution, useGame, useGameStatus, useLaunchState, useSettings } from "../api/hooks";
import { currentBuildVersion, filterAnnouncements, useStatusFeedSnapshot, useStatusFeedStore } from "../api/statusFeed";
import { useUpdate } from "../api/update";
import { checkToast } from "../components/UpdateSettings";
import { t as tr, useT } from "../i18n";
import { toast } from "../ui";
import { checkNow, useModUpdates } from "./modUpdates";
import { usePageHidden } from "./pageHidden";
import type { PlayControl } from "./play";
import { noticeFailures, startKey, useDismissedStart } from "./startFailures";
import { useMcpAsks } from "./mcpConfirm";
import { NotifyMemory, announcementEvents, buildEvent, kilnUpdateEvent, mcpAskEvent, modUpdateItems, modUpdatesEvent, routeOf, startEvent, toNote } from "./trayNotify";
import { revealUpdateOffer } from "./updateAbsorb";

/** Play from the tray: only where the Play button would start the game (Kiln installed, nothing under way). */
export const trayCanPlay = (ctl: Pick<PlayControl, "canPlay" | "installed">) => ctl.canPlay && ctl.installed;

/** Check for updates from the tray: the launcher's own (direct builds; an update found opens its notice, the rest is a
 *  toast) and the mods' (a toast says what came back). */
async function checkEverything(qc: ReturnType<typeof useQueryClient>, direct: boolean) {
  if (direct) {
    try {
      const s = await api.updateCheck();
      if (s.phase === "available") revealUpdateOffer(s);
      else checkToast(s);
    } catch (e) {
      toast.error(e, tr("updateSettings.failed"));
    }
  }
  await checkNow(qc);
}

export function TrayHost({ ctl }: { ctl: PlayControl }) {
  const t = useT();
  const nav = useNavigate();
  const qc = useQueryClient();
  const dist = useDistribution();
  const direct = dist === "direct";
  const info = useAppInfo();
  const settings = useSettings();
  const statusFeed = useStatusFeedSnapshot();
  const dismissedNoticeIds = useStatusFeedStore((s) => s.dismissedIds);
  const canPlay = trayCanPlay(ctl);
  const [noticeTick, setNoticeTick] = useState(0);

  useEffect(() => {
    const list = statusFeed?.feed?.announcements ?? [];
    const nowMs = Date.now();
    let nextAt = Infinity;
    for (const ann of list) {
      if (!ann.startsAt) continue;
      const ms = Date.parse(ann.startsAt);
      if (Number.isFinite(ms) && ms > nowMs && ms < nextAt) nextAt = ms;
    }
    if (!Number.isFinite(nextAt)) return;
    const delay = Math.min(Math.max(100, nextAt - nowMs + 50), 2_147_483_647);
    const id = setTimeout(() => setNoticeTick((n) => n + 1), delay);
    return () => clearTimeout(id);
  }, [statusFeed, noticeTick]);

  // the menu's words follow the language; Play's item follows the game
  useEffect(() => {
    void api.trayMenu({ open: t("shell.tray.menu.open"), play: t("shell.tray.menu.play"), check: t("shell.tray.menu.check"), quit: t("shell.tray.menu.quit") }, canPlay).catch(() => {});
  }, [t, canPlay]);

  // what the tray and a notification's click ask
  const now = useRef({ ctl, direct });
  now.current = { ctl, direct };
  useEffect(() => {
    let live = true;
    let off: (() => void) | undefined;
    api.onKilnEvent("kiln://tray", (e) => {
      if (e.kind === "open") {
        if (!e.target) return;
        const route = routeOf(e.target);
        if (route) nav(route);
        if (e.target === "update") revealUpdateOffer();
      } else if (e.kind === "play") {
        nav("/");
        const c = now.current.ctl;
        if (trayCanPlay(c)) c.play("profile");
      } else if (e.kind === "check") {
        void checkEverything(qc, now.current.direct);
      }
    }).then((f) => (live ? (off = f) : f())).catch(() => {});
    return () => { live = false; off?.(); };
  }, [nav, qc]);

  // the notifications: each event once from this page (the backend decides each key once per run, and only shows it
  // while the launcher is out of sight)
  const update = useUpdate();
  const report = useModUpdates().data;
  const { game } = useGame();
  const status = useGameStatus(game?.id).data;
  const launch = useLaunchState(game?.id).data;
  const dismissed = useDismissedStart(game?.id ?? "");
  const hidden = usePageHidden();
  const memory = useRef(new NotifyMemory());
  const { starting, running } = ctl;
  useEffect(() => {
    const key = game ? startKey(game.id, launch) : null;
    const failed = game ? noticeFailures(launch, { starting, running, dismissed, key }) : [];
    const items = modUpdateItems(report);
    const channelSetting = direct ? settings.data?.updateChannel : null;
    const channel =
      (channelSetting === "stable" || channelSetting === "dev" || channelSetting === "beta" ? channelSetting : null) ??
      statusFeed?.effectiveChannel ??
      (info.data?.version?.includes("-") ? "dev" : "stable");
    const activeNotices = filterAnnouncements(statusFeed?.feed?.announcements ?? [], {
      nowMs: Date.now(),
      channel,
      distribution: dist,
      version: currentBuildVersion(info.data?.version, direct ? update?.beta : null),
      dismissedIds: dismissedNoticeIds,
    });
    const send = memory.current.take([
      kilnUpdateEvent(direct ? update : null),
      modUpdatesEvent(items, memory.current.modItems),
      startEvent(key, failed, { gameRunning: running }),
      buildEvent(game?.id, status, memory.current.firstBuild(game?.id, status?.build?.sha256)),
      ...announcementEvents(activeNotices),
    ], items);
    for (const e of send) void api.trayNotify(toNote(e, { pageVisible: !hidden, gameRunning: running })).catch(() => {});
    // the words are the language's at the moment the event comes; `t` is not a reason to send again
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [direct, dist, update, report, game, status, launch, dismissed, starting, running, statusFeed, info.data?.version, settings.data?.updateChannel, dismissedNoticeIds, noticeTick]);
  // an AI assistant's questions: each one once (the backend shows it only while the launcher is out of sight)
  const asks = useMcpAsks((s) => s.asks);
  useEffect(() => {
    for (const e of memory.current.take(asks.map(mcpAskEvent))) void api.trayNotify(toNote(e, { pageVisible: !hidden, gameRunning: running })).catch(() => {});
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [asks]);
  return null;
}
