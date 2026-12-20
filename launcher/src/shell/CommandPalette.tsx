// Global Command Palette (⌘K / Ctrl+K / /), shared by the header and keyboard shortcuts.
// Indexes every page (including hidden/Tools views), core actions, profiles, installed mods, servers, and Settings groups.
// HTR O4/O5 (plan §2.6): localized badges, accent-insensitive matching with marked hits, the player's everyday
// actions, Recent (ids only), a live result count, and global shortcuts that never fire while typing.
import { useEffect, useLayoutEffect, useMemo, useRef, useState, type ReactNode, type RefObject } from "react";
import { createPortal } from "react-dom";
import { useLocation, useNavigate } from "react-router-dom";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { create } from "zustand";
import {
  Activity, Anvil, BellOff, BookOpen, Boxes, Cog, Compass, CopyPlus, DatabaseBackup, Eraser, FilePlus, FileText, Flame, FolderOpen,
  Gamepad2, Gem, Hammer, HardDrive, History, Layers, Play, RefreshCw, ScanSearch, Search, Send, Server, ShieldAlert, Sparkles,
  Stethoscope, ToggleLeft, ToggleRight, Users, UsersRound, Wrench,
} from "lucide-react";
import * as api from "../api/commands";
import type { ProfileSummary } from "../api/commands";
import { invalidateGame, qk, showActive, useActiveProfile, useGame, useLibrary, useNexusEnabled, useProfiles, useSettings } from "../api/hooks";
import { useT } from "../i18n";
import { GROUPS, sectionTitle } from "../pages/settings/model";
import { openSendReport, useShown as useCommunityShown } from "../community/state";
import { useCrucibleOn } from "../crucible/state";
import { Button, toast } from "../ui";
import { closableIds, closeAllToasts, noticeCount, useToasts } from "../ui/Toast";
import { useCoverPage } from "../ui/Modal";
import { useExitGhost } from "../ui/motion";
import { usePlayControl } from "./play";
import { iconRef, ModIcon } from "./modIcons";
import { setNewLook, useNewLook } from "./newLook";
import { checkNow } from "./modUpdates";
import { notifyActivation } from "./notices";
import { savesSwap, swapQuestion, swapResult, type SavesSwap } from "./profileSwap";
import { matchTitle, queryTokens, splitHits, type HitRange } from "./paletteMatch";
import { useMods } from "./useMods";
import { paletteShortcut } from "./hotkeys";
import { clearRecent, pushRecent, readRecent } from "./paletteRecent";
import { FORGE_COMMANDS, matchForgeCommand, nextPaletteTip, runForgeCommand, type ForgeCommand } from "./forgeEggs";

/** (33.12 Round 4 E2) The forge's secret commands: their icons (titles and keywords are newLook.egg.*). */
const FORGE_ICONS: Record<ForgeCommand, ReactNode> = {
  stoke: <Flame />, quench: <Gem />, bellows: <Sparkles />, smith: <Anvil />, temper: <Hammer />,
};

export const useCommandPalette = create<{
  open: boolean;
  setOpen: (v: boolean) => void;
  toggle: () => void;
}>((set) => ({
  open: false,
  setOpen: (open) => set({ open }),
  toggle: () => set((s) => ({ open: !s.open })),
}));

interface CmdItem {
  id: string;
  group: string;
  title: string;
  sub: string;
  desc: string;
  badge?: string;
  badgeOn?: boolean;
  keywords?: string;
  icon: ReactNode;
  /** Shows the sub line under the title. */
  showSub?: boolean;
  /** Listed but not runnable now; the reason shows as its sub line. */
  disabled?: string;
  /** false: never kept in Recent (Clear recent itself). */
  recent?: boolean;
  run: () => void;
}

const isMac = typeof navigator !== "undefined" && /Mac|iPhone|iPad/i.test(navigator.platform || navigator.userAgent);
export const PALETTE_MOD = isMac ? "⌘" : "Ctrl";

/** Global keyboard listener (⌘K / Ctrl+K, and `/` outside text inputs) + modal portal. */
export function CommandPalette() {
  const open = useCommandPalette((s) => s.open);
  const setOpen = useCommandPalette((s) => s.setOpen);
  const newLook = useNewLook();

  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      const which = paletteShortcut(e, newLook);
      if (!which) return;
      const isOpen = useCommandPalette.getState().open;
      if (!isOpen && document.querySelector('[role="dialog"][aria-modal="true"]')) return;
      if (which === "slash" && isOpen) return;
      e.preventDefault();
      // one safe line: which shortcut, never the keys or anything typed
      console.info(`[kiln] shortcut ${which}: palette ${isOpen ? "close" : "open"}`);
      if (which === "mod-k") useCommandPalette.getState().toggle();
      else useCommandPalette.getState().setOpen(true);
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [newLook]);

  // closing: the palette goes at once (focus and the page come back), its picture fades out over 100 ms (Hearth Dusk)
  const backdrop = useRef<HTMLDivElement>(null);
  useExitGhost(backdrop, open, 100);

  if (!open) return null;
  return createPortal(<PaletteModal onClose={() => setOpen(false)} backdropRef={backdrop} />, document.body);
}

/** The title with its matched parts marked. */
function Marked({ text, ranges }: { text: string; ranges: HitRange[] | undefined }) {
  if (!ranges?.length) return <>{text}</>;
  return <>{splitHits(text, ranges).map((p, i) => (p.hit ? <mark key={i} className="k-cmd-hit">{p.text}</mark> : <span key={i}>{p.text}</span>))}</>;
}

interface SwapAsk { profile: ProfileSummary; swap: SavesSwap; title: string; question: string }

function PaletteModal({ onClose, backdropRef }: { onClose: () => void; backdropRef?: RefObject<HTMLDivElement> }) {
  const t = useT();
  const nav = useNavigate();
  const loc = useLocation();
  const qc = useQueryClient();
  const ctl = usePlayControl();
  const { game } = useGame();
  const profiles = useProfiles();
  const activeProfile = useActiveProfile(game?.id);
  const lib = useLibrary(null);
  const mods = useMods(game ?? null);
  const settings = useSettings();
  const nexus = useNexusEnabled();
  const community = useCommunityShown();
  const crucible = useCrucibleOn();
  const newLook = useNewLook();
  // the command closes what the Close all tray closes (every card shown now); the hint counts each notice in a fold
  const closable = useToasts((s) => closableIds(s.items).length);
  const notices = useToasts((s) => noticeCount(s.items));
  const servers = useQuery({ queryKey: ["server_list"], queryFn: api.serverList, staleTime: 30_000, retry: false });

  const [query, setQuery] = useState("");
  const [idx, setIdx] = useState(0);
  const [recent, setRecent] = useState<string[]>(readRecent);
  const [ask, setAsk] = useState<SwapAsk | null>(null);
  // (33.12 Round 4 E2) the empty state's dim tip for this opening: an everyday one in turn, the forge's one time in eight
  // (Hearth Dusk only; in memory)
  const [tip] = useState(() => nextPaletteTip(newLook));
  const inputRef = useRef<HTMLInputElement>(null);
  const listRef = useRef<HTMLDivElement>(null);
  const askRef = useRef<HTMLButtonElement>(null);
  useCoverPage(true);

  useLayoutEffect(() => {
    // The palette is a body portal. Keep deferred focus from the previous
    // view (e.g. a closing inspector) from stealing its first keystrokes.
    const prev = document.activeElement;
    const root = document.getElementById("root");
    const wasInert = root?.inert ?? false;
    if (root) root.inert = true;
    inputRef.current?.focus();
    return () => {
      if (root) root.inert = wasInert;
      if (prev instanceof HTMLElement && prev.isConnected) prev.focus({ preventScroll: true });
    };
  }, []);

  useEffect(() => { if (ask) askRef.current?.focus(); }, [ask]);

  const go = (to: string) => { onClose(); nav(to); };
  const running = ctl.running || ctl.starting;
  const closeFirst = t("mods.list.closeGameFirst");

  const loadProfile = (p: ProfileSummary, swap: SavesSwap) => {
    onClose();
    if (!game) return;
    const previous = (profiles.data ?? []).find((x) => x.id === activeProfile.data?.profileId)?.name ?? null;
    void (async () => {
      const revert = await showActive(qc, game.id, p.id);
      try {
        const r = await api.profileActivate(p.id, game.id);
        qc.setQueryData(qk.active(game.id), r);
        invalidateGame(qc, game.id);
        if (swap) {
          void qc.invalidateQueries({ queryKey: qk.backups(game.id) });
          void qc.invalidateQueries({ queryKey: qk.profileSaves(game.id) });
        }
        toast.ok(t("profilesSettings.loadedToast", { name: p.name }), swap ? swapResult(t, swap, p.name, previous) : undefined);
        notifyActivation(r);
      } catch (e) {
        revert();
        toast.error(e);
      }
    })();
  };

  const allItems = useMemo<CmdItem[]>(() => {
    const pagesGroup = t("newLook.palette.groupPages");
    const actionsGroup = t("newLook.palette.groupActions");
    const profilesGroup = t("newLook.palette.groupProfiles");
    const modsGroup = t("newLook.palette.groupMods");
    const serversGroup = t("newLook.palette.groupServers");
    const settingsGroup = t("newLook.palette.groupSettings");
    const badge = {
      play: t("newLook.palette.badges.play"),
      action: t("newLook.palette.badges.action"),
      folder: t("newLook.palette.badges.folder"),
      theme: t("newLook.palette.badges.theme"),
      page: t("newLook.palette.badges.page"),
      profile: t("newLook.palette.badges.profile"),
      server: t("newLook.palette.badges.server"),
      setting: t("newLook.palette.badges.setting"),
      mod: t("newLook.palette.badges.mod"),
    };
    const items: CmdItem[] = [];

    // Actions first when Play is available
    if (ctl.canPlay && ctl.installed) {
      items.push({
        id: "act:play",
        group: actionsGroup,
        title: t("newLook.palette.playAction"),
        sub: ctl.profileName ? t("newLook.profileLabel", { name: ctl.profileName }) : "Enshrouded",
        showSub: true,
        desc: t("play.label"),
        badge: badge.play,
        keywords: "launch start game",
        icon: <Play />,
        run: () => { onClose(); ctl.play("profile"); },
      });
      items.push(
        {
          id: "act:no-mods",
          group: actionsGroup,
          title: t("newLook.palette.playNoModsAction"),
          sub: t("play.justOnce"),
          desc: t("play.withoutMods"),
          badge: badge.action,
          keywords: "safe launch no mods",
          icon: <Play />,
          run: () => { onClose(); ctl.play("no-mods"); },
        },
        {
          id: "act:vanilla",
          group: actionsGroup,
          title: t("newLook.palette.playVanillaAction"),
          sub: t("play.justOnce"),
          desc: t("play.vanilla"),
          badge: badge.action,
          keywords: "unmodded vanilla launch",
          icon: <Play />,
          run: () => { onClose(); ctl.play("vanilla"); },
        },
      );
    }
    items.push({
      id: "act:check-updates",
      group: actionsGroup,
      title: t("mods.list.checkUpdates"),
      sub: t("mods.list.checkUpdatesHint"),
      desc: t("mods.list.checkUpdatesHint"),
      badge: badge.action,
      keywords: "mods updates newer versions nexus",
      icon: <RefreshCw />,
      run: () => { onClose(); void checkNow(qc); },
    });
    if (game) {
      items.push({
        id: "act:backup-saves",
        group: actionsGroup,
        title: t("newLook.palette.backupAction"),
        sub: t("nav.saves"),
        desc: t("newLook.palette.backupHint"),
        badge: badge.action,
        keywords: "saves worlds characters backup copy",
        icon: <DatabaseBackup />,
        run: () => {
          onClose();
          void api.savesBackup(game.id, null).then(
            () => {
              toast.ok(t("saveBackups.backedUp"));
              void qc.invalidateQueries({ queryKey: qk.backups(game.id) });
            },
            (e) => toast.error(e),
          );
        },
      });
    }
    if (community) {
      items.push({
        id: "act:send-support",
        group: actionsGroup,
        title: t("community.send.title"),
        sub: t("community.nav"),
        desc: t("newLook.palette.sendHint"),
        badge: badge.action,
        keywords: "support report help logs discord bug problem",
        icon: <Send />,
        run: () => { onClose(); openSendReport("community", game ? { game: game.id } : null); },
      });
    }
    if (game) {
      items.push(
        {
          id: "act:open-folder",
          group: actionsGroup,
          title: t("newLook.palette.openFolderAction"),
          sub: game.path,
          showSub: true,
          desc: game.path,
          badge: badge.folder,
          keywords: "explorer finder directory game",
          icon: <FolderOpen />,
          run: () => { onClose(); void api.appOpenPath(game.path).catch((e) => toast.error(e)); },
        },
        {
          id: "act:open-logs",
          group: actionsGroup,
          title: t("newLook.palette.openLogsAction"),
          sub: t("nav.logs"),
          desc: t("newLook.palette.openLogsHint"),
          badge: badge.folder,
          keywords: "logs folder kiln.log crash explorer finder",
          icon: <FileText />,
          run: () => { onClose(); void api.appOpenPath(`${game.path}/kiln/logs`).catch((e) => toast.error(e)); },
        },
        {
          id: "act:doctor-scan",
          group: actionsGroup,
          title: t("newLook.palette.doctorScanAction"),
          sub: t("nav.doctor"),
          desc: t("newLook.toolsDesc.health"),
          badge: badge.action,
          keywords: "doctor scan check fix health diagnose repair",
          icon: <ScanSearch />,
          run: () => { go("/doctor"); void qc.invalidateQueries({ queryKey: ["doctor_scan", game.id] }); },
        },
      );
    }
    if (closable > 0) {
      items.push({
        id: "act:close-notices",
        group: actionsGroup,
        title: t("newLook.palette.closeNoticesAction"),
        sub: t("newLook.palette.closeNoticesHint", { count: notices }),
        desc: t("newLook.palette.closeNoticesHint", { count: notices }),
        badge: badge.action,
        keywords: "notices toasts notifications dismiss clear",
        icon: <BellOff />,
        recent: false,
        run: () => {
          onClose();
          // the toaster's own Close all: cards leave top first, every notice's onClosed runs, "Closed N notices"
          closeAllToasts();
        },
      });
    }
    items.push({
      id: "act:toggle-look",
      group: actionsGroup,
      title: newLook ? t("newLook.palette.toggleLookAction") : t("newLook.palette.tryLookAction"),
      sub: t("settings.groups.look"),
      desc: t("newLook.settingHint"),
      badge: badge.theme,
      keywords: "design theme ui classic modern frostdev look",
      icon: <Sparkles />,
      run: () => { onClose(); void setNewLook(qc, !newLook); },
    });

    // Pages (every desktop route, including hidden/Tools routes)
    const addPage = (id: string, title: string, desc: string, to: string, icon: ReactNode, keywords = "") =>
      items.push({ id: `page:${id}`, group: pagesGroup, title, sub: to, desc, badge: badge.page, keywords, icon, run: () => go(to) });

    addPage("play", t("nav.play"), t("play.label"), "/", <Gamepad2 />, "home mods list");
    addPage("profiles", t("nav.profiles"), t("newLook.toolsDesc.profiles"), "/profiles", <UsersRound />, "profiles loadouts manage worlds");
    addPage("saves", t("nav.saves"), t("saves.title"), "/saves", <HardDrive />, "worlds characters backups archive");
    addPage("editor", t("nav.editor"), t("nav.editor"), "/editor", <Wrench />, "save editor inventory gear skills");
    addPage("servers", t("nav.servers"), t("nav.servers"), "/servers", <Server />, "dedicated admin console map");
    if (crucible) addPage("studio", t("studio.nav"), t("studio.nav"), "/studio", <Boxes />, "pack studio crucible modpack");
    addPage("doctor", t("nav.doctor"), t("newLook.toolsDesc.health"), "/doctor", <Stethoscope />, "diagnostics repair fix health");
    addPage("logs", t("nav.logs"), t("newLook.toolsDesc.logs"), "/logs", <FileText />, "crash report kiln.log ticks");
    addPage("runtime", t("nav.runtime"), t("newLook.toolsDesc.runtime"), "/runtime", <Layers />, "install update proxy shroudforge");
    addPage("conflicts", t("nav.conflicts"), t("newLook.toolsDesc.conflicts"), "/conflicts", <ShieldAlert />, "registry gates hooks");
    addPage("order", t("mods.tabs.order"), t("newLook.toolsDesc.order"), "/mods/order", <Activity />, "load order boot phase");
    addPage("engines", t("mods.tabs.engines"), t("newLook.toolsDesc.engines"), "/mods/engines", <Compass />, "emf eml shroudforge xhl greeneye");
    if (nexus) addPage("catalog", t("nav.catalog"), t("newLook.toolsDesc.catalog"), "/catalog", <BookOpen />, "nexus browse download");
    if (community) addPage("community", t("community.nav"), t("newLook.toolsDesc.community"), "/community", <Users />, "discord support news");
    addPage("settings", t("nav.settings"), t("nav.settings"), "/settings", <Cog />, "preferences options config");
    addPage("about", t("nav.about"), t("about.tagline"), "/about", <Sparkles />, "version credits licenses");

    // Profiles: listed whenever the game has Kiln; while it runs they stay, switched off, saying why
    if (game && ctl.installed) {
      const list = profiles.data ?? [];
      const current = list.find((p) => p.id === activeProfile.data?.profileId) ?? null;
      for (const p of list) {
        const isActive = current?.id === p.id;
        items.push({
          id: `profile:${p.id}`,
          group: profilesGroup,
          title: p.name,
          sub: running ? closeFirst : t("newLook.palette.switchProfile"),
          showSub: running,
          desc: isActive ? t("newLook.palette.active") : t("newLook.palette.switchProfile"),
          badge: isActive ? t("newLook.palette.active") : badge.profile,
          badgeOn: isActive,
          keywords: `profile switch load ${p.id}`,
          icon: <Layers />,
          disabled: running ? closeFirst : undefined,
          run: () => {
            if (isActive) { go("/profiles"); return; }
            const swap = savesSwap(p, current);
            if (!swap) { loadProfile(p, null); return; }
            setAsk({ profile: p, swap, title: t("newLook.profiles.askTitle", { name: p.name }), question: swapQuestion(t, swap, current?.name ?? null) });
          },
        });
      }
      items.push(
        {
          id: "act:copy-profile",
          group: profilesGroup,
          title: t("profilesSettings.saveAs"),
          sub: t("nav.profiles"),
          desc: t("newLook.palette.copyProfileHint"),
          badge: badge.profile,
          keywords: "profile copy duplicate save as",
          icon: <CopyPlus />,
          run: () => go("/profiles"),
        },
        {
          id: "act:new-profile",
          group: profilesGroup,
          title: t("profilesSettings.createEmpty"),
          sub: t("nav.profiles"),
          desc: t("newLook.palette.newProfileHint"),
          badge: badge.profile,
          keywords: "profile new empty create",
          icon: <FilePlus />,
          run: () => go("/profiles"),
        },
      );
    }

    // Servers
    for (const srv of servers.data ?? []) {
      items.push({
        id: `server:${srv.id}`,
        group: serversGroup,
        title: srv.name || srv.id,
        sub: `/servers/${srv.id}/overview`,
        desc: `${srv.kind ?? badge.server} · ${srv.id}`,
        badge: badge.server,
        keywords: `server dedicated ${srv.id}`,
        icon: <Server />,
        run: () => go(`/servers/${encodeURIComponent(srv.id)}/overview`),
      });
    }

    // Installed library mods: open the mod on Play, its row picked and its inspector open
    for (const m of lib.data ?? []) {
      const name = m.name || m.id;
      items.push({
        id: `mod:${m.kind}:${m.id}`,
        group: modsGroup,
        title: name,
        sub: `${m.kind} · ${m.id}`,
        showSub: true,
        desc: m.versions[0]?.version ? `v${m.versions[0].version}` : m.id,
        badge: badge.mod,
        keywords: `mod ${m.id} ${m.kind}`,
        icon: <ModIcon kind={m.kind} entry={iconRef(m.kind, m, null)} />,
        run: () => go(`/?filter=${encodeURIComponent(name)}&inspect=${encodeURIComponent(`${m.kind}/${m.id}`)}`),
      });
    }
    // Turn a mod in the loaded profile on or off (paired settings companions follow their mod)
    if (mods.profile && mods.installed) {
      for (const r of mods.rows) {
        if (!r.kind || r.found || r.pairedInto) continue;
        const verb = r.on ? t("newLook.palette.toggleOff") : t("newLook.palette.toggleOn");
        items.push({
          id: `toggle:${r.key}`,
          group: modsGroup,
          title: r.name,
          sub: running ? closeFirst : verb,
          showSub: true,
          desc: verb,
          badge: verb,
          keywords: `${verb} toggle switch enable disable ${r.id}`,
          icon: r.on ? <ToggleRight /> : <ToggleLeft />,
          disabled: running ? closeFirst : undefined,
          run: () => { onClose(); mods.toggle(r, !r.on); },
        });
      }
    }

    // Settings groups
    for (const g of GROUPS) {
      if (g.id === "nexus" && !nexus) continue;
      if ((g.id === "crucible" || g.id === "sends") && !crucible) continue;
      const sec = sectionTitle(g.section);
      const title = g.title();
      items.push({
        id: `set:${g.id}`,
        group: settingsGroup,
        title,
        sub: `${t("nav.settings")} · ${sec}`,
        desc: `${sec} → ${title}`,
        badge: badge.setting,
        keywords: `settings ${g.id} ${sec}`,
        icon: <Cog />,
        run: () => go(`/settings#${g.id}`),
      });
    }

    return items;
  }, [t, ctl, game, profiles.data, activeProfile.data?.profileId, servers.data, lib.data, nexus, community, crucible, newLook, settings.data, qc, closable, notices, running, mods.rows, mods.profile, mods.installed]); // eslint-disable-line react-hooks/exhaustive-deps

  const recentGroup = t("newLook.palette.groupRecent");
  // (33.12 Round 4 E2) a forge secret, typed exactly (in English or the player's language): never in the empty list, never
  // for a partial word; never kept in Recent
  const secret = useMemo<CmdItem | null>(() => {
    if (!newLook) return null;
    const words = Object.fromEntries(FORGE_COMMANDS.map((c) => [c, t(`newLook.egg.cmd.${c}`)])) as Record<ForgeCommand, string>;
    const cmd = matchForgeCommand(query, words);
    if (!cmd) return null;
    return {
      id: `egg:${cmd}`,
      group: t("newLook.palette.groupActions"),
      title: t(`newLook.egg.title.${cmd}`),
      sub: t("newLook.egg.secret"),
      showSub: true,
      desc: t("newLook.egg.secret"),
      icon: FORGE_ICONS[cmd],
      recent: false,
      run: () => { onClose(); runForgeCommand(cmd, loc.pathname, (to) => nav(to)); },
    };
  }, [newLook, query, t, loc.pathname]); // eslint-disable-line react-hooks/exhaustive-deps
  const { hits, ranges } = useMemo(() => {
    const tokens = queryTokens(query);
    const ranges = new Map<string, HitRange[]>();
    if (!tokens.length) {
      // Recent first, then a concise curated set: Actions + Pages + Profiles + Servers
      const byId = new Map(allItems.map((it) => [it.id, it]));
      const recentItems = recent.map((id) => byId.get(id)).filter((it): it is CmdItem => !!it).map((it) => ({ ...it, group: recentGroup }));
      if (recentItems.length) {
        recentItems.push({
          id: "act:clear-recent",
          group: recentGroup,
          title: t("newLook.palette.clearRecent"),
          sub: "",
          desc: t("newLook.palette.clearRecent"),
          icon: <Eraser />,
          recent: false,
          run: () => { clearRecent(); setRecent([]); inputRef.current?.focus(); },
        });
      }
      const seen = new Set(recentItems.map((it) => it.id));
      const defaultGroups = new Set([
        t("newLook.palette.groupActions"),
        t("newLook.palette.groupPages"),
        t("newLook.palette.groupProfiles"),
        t("newLook.palette.groupServers"),
      ]);
      const rest = allItems.filter((it) => defaultGroups.has(it.group) && !seen.has(it.id)).slice(0, 44);
      return { hits: [...recentItems, ...rest], ranges };
    }
    const scored: { item: CmdItem; score: number }[] = [];
    for (const item of allItems) {
      const m = matchTitle(item.title, `${item.sub} ${item.desc} ${item.keywords ?? ""} ${item.badge ?? ""}`, tokens);
      if (!m) continue;
      scored.push({ item, score: m.score - (item.disabled ? 5 : 0) });
      if (m.ranges.length) ranges.set(item.id, m.ranges);
    }
    scored.sort((a, b) => b.score - a.score);
    return { hits: [...(secret ? [secret] : []), ...scored.slice(0, 32).map((x) => x.item)], ranges };
  }, [allItems, query, t, recent, recentGroup, secret]);

  useEffect(() => { setIdx(0); }, [query]);

  // Arrow keys and Enter follow the same order as the grouped results.
  const { grouped, filtered } = useMemo(() => {
    const byGroup = new Map<string, CmdItem[]>();
    for (const item of hits) {
      if (!byGroup.has(item.group)) byGroup.set(item.group, []);
      byGroup.get(item.group)!.push(item);
    }
    const filtered: CmdItem[] = [];
    const grouped = Array.from(byGroup, ([group, items]) => ({
      group, rows: items.map((item) => ({ item, flatIndex: filtered.push(item) - 1 })),
    }));
    return { grouped, filtered };
  }, [hits]);
  const safeIdx = Math.min(idx, Math.max(0, filtered.length - 1));
  const hitsKey = useMemo(() => filtered.map((i) => i.id).join("\n"), [filtered]);
  const selected = filtered[safeIdx];

  const exec = (item: CmdItem) => {
    if (item.disabled) return;
    if (item.recent !== false) setRecent(pushRecent(item.id));
    item.run();
  };

  const backToList = () => { setAsk(null); requestAnimationFrame(() => inputRef.current?.focus()); };

  const onKeyDown = (e: React.KeyboardEvent) => {
    if (ask) {
      if (e.key === "Escape") { e.preventDefault(); backToList(); }
      return;
    }
    if (e.key === "Escape") { e.preventDefault(); onClose(); return; }
    if (e.key === "Tab") e.preventDefault();
    if (!filtered.length || e.nativeEvent.isComposing) return;
    if (e.key === "ArrowDown") {
      e.preventDefault();
      setIdx((i) => (i + 1) % filtered.length);
    } else if (e.key === "ArrowUp") {
      e.preventDefault();
      setIdx((i) => (i <= 0 ? filtered.length - 1 : i - 1));
    } else if (e.key === "Tab") {
      const group = grouped.findIndex((g) => g.group === selected.group);
      const next = (group + (e.shiftKey ? -1 : 1) + grouped.length) % grouped.length;
      setIdx(grouped[next].rows[0].flatIndex);
    } else if (e.key === "Enter" && selected) {
      e.preventDefault();
      exec(selected);
    }
  };

  useEffect(() => {
    const el = listRef.current?.querySelector<HTMLElement>(".k-cmd-item.active");
    el?.scrollIntoView({ block: "nearest" });
  }, [safeIdx, selected?.id]);

  // (33.12 R3) the active row's ember bar: one element that slides between rows (120 ms) as the arrows or the pointer
  // move; placed without travel the first time and when the results change under it
  const barPlaced = useRef<string | null>(null);
  useLayoutEffect(() => {
    const list = listRef.current;
    const el = list?.querySelector<HTMLElement>(".k-cmd-item.active");
    if (!list) return;
    if (!el) { list.removeAttribute("data-bar"); barPlaced.current = null; return; }
    const still = barPlaced.current !== hitsKey;
    if (still) list.setAttribute("data-still", "");
    list.setAttribute("data-bar", "");
    list.style.setProperty("--by", `${el.offsetTop + 8}px`);
    list.style.setProperty("--bh", `${Math.max(0, el.offsetHeight - 16)}px`);
    if (still) {
      void list.offsetWidth;
      list.removeAttribute("data-still");
    }
    barPlaced.current = hitsKey;
  });

  const modsGroup = t("newLook.palette.groupMods");
  return (
    <div ref={backdropRef} className="k-cmd-backdrop" role="presentation" onMouseDown={(e) => { if (e.button === 0 && e.target === e.currentTarget) onClose(); }}>
      <div className="k-palette-dialog" role="dialog" aria-modal="true" aria-label={t("newLook.palette.title")} data-testid="command-palette" onKeyDown={onKeyDown}>
        <div className="k-cmd-head">
          <div className="k-cmd-input-wrap">
            <Search aria-hidden />
            <input
              ref={inputRef}
              type="text"
              role="combobox"
              aria-expanded="true"
              aria-autocomplete="list"
              aria-controls="kiln-command-list"
              aria-activedescendant={selected && !ask ? `kiln-command-${safeIdx}` : undefined}
              className="k-cmd-input"
              value={query}
              disabled={!!ask}
              onChange={(e) => setQuery(e.target.value)}
              placeholder={t("newLook.palette.placeholder")}
              aria-label={t("newLook.palette.title")}
            />
            <button type="button" tabIndex={-1} className="k-cmd-esc" aria-label={t("common.close")} onClick={onClose}>{t("newLook.palette.esc")}</button>
          </div>
        </div>
        <div className="k-sr-only" role="status" aria-live="polite" data-testid="command-palette-count">
          {t("newLook.palette.results", { count: filtered.length })}
        </div>
        <div className="k-cmd-body">
          {ask ? (
            <div className="k-cmd-ask" role="alertdialog" aria-modal="false" aria-labelledby="kiln-command-ask-title" aria-describedby="kiln-command-ask-text" data-testid="command-palette-ask">
              <div id="kiln-command-ask-title" className="k-cmd-ask-title">{ask.title}</div>
              <p id="kiln-command-ask-text" className="k-cmd-ask-text">{ask.question}</p>
              <div className="k-cmd-ask-acts">
                <Button ref={askRef} variant="primary" data-ask-load onClick={() => { const a = ask; setAsk(null); loadProfile(a.profile, a.swap); }}>
                  {t("profilesSettings.load")}
                </Button>
                <Button variant="ghost" onClick={backToList}>{t("common.cancel")}</Button>
              </div>
            </div>
          ) : (
            <div ref={listRef} id="kiln-command-list" className="k-cmd-list" role="listbox" aria-label={t("newLook.palette.title")}>
              <span className="k-cmd-bar" aria-hidden />
              {grouped.length === 0 ? (
                <div className="k-cmd-empty">{t("newLook.palette.empty")}</div>
              ) : (
                grouped.map(({ group, rows }) => (
                  <div key={group} role="group" aria-label={group}>
                    <div className="k-cmd-group-label" aria-hidden>{group === recentGroup ? <><History size={12} aria-hidden /> {group}</> : group}</div>
                    <div className="k-cmd-items">
                      {rows.map(({ item, flatIndex }) => {
                        const active = flatIndex === safeIdx;
                        const subShown = item.sub && (item.showSub || item.disabled);
                        return (
                          <button
                            key={item.id}
                            id={`kiln-command-${flatIndex}`}
                            tabIndex={-1}
                            title={item.disabled ?? item.desc}
                            type="button"
                            role="option"
                            aria-selected={active}
                            aria-disabled={item.disabled ? true : undefined}
                            data-command-id={item.id}
                            className={"k-cmd-item" + (active ? " active" : "") + (item.disabled ? " disabled" : "")}
                            onMouseMove={() => { if (!active) setIdx(flatIndex); }}
                            onClick={() => exec(item)}
                          >
                            <span className="k-cmd-item-icon" aria-hidden>{item.icon}</span>
                            <span className="k-cmd-item-main">
                              <span className="k-cmd-item-title"><Marked text={item.title} ranges={ranges.get(item.id)} /></span>
                              {subShown && <span className="k-cmd-item-sub">{item.sub}</span>}
                            </span>
                            {item.badgeOn && <span className="k-cmd-badge on">{item.badge}</span>}
                            {item.group === modsGroup && item.id.startsWith("mod:") && <span className="k-cmd-badge">{item.desc}</span>}
                            {active && !item.disabled && <span className="k-cmd-enter" aria-hidden>↵</span>}
                          </button>
                        );
                      })}
                    </div>
                  </div>
                ))
              )}
            </div>
          )}
        </div>
        <div className="k-cmd-foot">
          <span><kbd>↑</kbd><kbd>↓</kbd>{t("newLook.palette.move")}</span>
          <span><kbd>↵</kbd>{t("newLook.palette.open")}</span>
          <span><kbd>Tab</kbd>{t("newLook.palette.nextGroup")}</span>
          {!query.trim() && !ask && <span className="k-cmd-tip" data-testid="command-palette-tip" data-tip={tip}>{t(tip)}</span>}
          <span className="k-cmd-foot-right">{PALETTE_MOD}K</span>
        </div>
      </div>
    </div>
  );
}
