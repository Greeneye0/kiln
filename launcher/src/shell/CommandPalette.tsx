// Global Command Palette (⌘K / Ctrl+K / /), shared by the header and keyboard shortcuts.
// Indexes every page (including hidden/Tools views), core actions, profiles, installed mods, servers, and Settings groups.
import { useEffect, useLayoutEffect, useMemo, useRef, useState, type ReactNode } from "react";
import { createPortal } from "react-dom";
import { useNavigate } from "react-router-dom";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { create } from "zustand";
import {
  Activity, BookOpen, Boxes, Cog, Compass, FileText, FolderOpen, Gamepad2,
  HardDrive, Layers, Play, Search, Server, ShieldAlert, Sparkles, Stethoscope,
  Users, Wrench,
} from "lucide-react";
import * as api from "../api/commands";
import { invalidateGame, showActive, useActiveProfile, useGame, useLibrary, useNexusEnabled, useProfiles, useSettings } from "../api/hooks";
import { useT } from "../i18n";
import { GROUPS, sectionTitle } from "../pages/settings/model";
import { useShown as useCommunityShown } from "../community/state";
import { useCrucibleOn } from "../crucible/state";
import { toast } from "../ui";
import { useCoverPage } from "../ui/Modal";
import { usePlayControl } from "./play";
import { iconRef, ModIcon } from "./modIcons";
import { setNewLook, useNewLook } from "./newLook";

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
  run: () => void;
}

const isMac = typeof navigator !== "undefined" && /Mac|iPhone|iPad/i.test(navigator.platform || navigator.userAgent);
export const PALETTE_MOD = isMac ? "⌘" : "Ctrl";

function matches(item: CmdItem, tokens: string[]): number {
  if (!tokens.length) return 1;
  const title = item.title.toLowerCase();
  const hay = `${title} ${item.sub} ${item.desc} ${item.keywords ?? ""} ${item.badge ?? ""}`.toLowerCase();
  let score = 0;
  for (const tok of tokens) {
    if (title === tok) score += 120;
    else if (title.startsWith(tok)) score += 80;
    else if (title.includes(tok)) score += 50;
    else if (hay.includes(tok)) score += 20;
    else return 0;
  }
  return score;
}

function isEditableTarget(el: EventTarget | null): boolean {
  if (!(el instanceof HTMLElement)) return false;
  return el.isContentEditable || /^(INPUT|TEXTAREA|SELECT)$/.test(el.tagName);
}

/** Global keyboard listener (⌘K / Ctrl+K, and `/` outside text inputs) + modal portal. */
export function CommandPalette() {
  const open = useCommandPalette((s) => s.open);
  const setOpen = useCommandPalette((s) => s.setOpen);
  const newLook = useNewLook();

  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if (e.defaultPrevented || e.isComposing || e.repeat) return;
      const shortcut = (e.key === "k" || e.key === "K") && (e.metaKey || e.ctrlKey) && !e.altKey && !e.shiftKey;
      if (!shortcut && e.key !== "/") return;
      if (!useCommandPalette.getState().open && document.querySelector('[role="dialog"][aria-modal="true"]')) return;
      if (shortcut) {
        e.preventDefault();
        useCommandPalette.getState().toggle();
        return;
      }
      if (newLook && e.key === "/" && !e.metaKey && !e.ctrlKey && !e.altKey && !isEditableTarget(e.target) && !useCommandPalette.getState().open) {
        e.preventDefault();
        useCommandPalette.getState().setOpen(true);
      }
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [newLook]);

  if (!open) return null;
  return createPortal(<PaletteModal onClose={() => setOpen(false)} />, document.body);
}

function PaletteModal({ onClose }: { onClose: () => void }) {
  const t = useT();
  const nav = useNavigate();
  const qc = useQueryClient();
  const ctl = usePlayControl();
  const { game } = useGame();
  const profiles = useProfiles();
  const activeProfile = useActiveProfile(game?.id);
  const lib = useLibrary(null);
  const settings = useSettings();
  const nexus = useNexusEnabled();
  const community = useCommunityShown();
  const crucible = useCrucibleOn();
  const newLook = useNewLook();
  const servers = useQuery({ queryKey: ["server_list"], queryFn: api.serverList, staleTime: 30_000, retry: false });

  const [query, setQuery] = useState("");
  const [idx, setIdx] = useState(0);
  const inputRef = useRef<HTMLInputElement>(null);
  const listRef = useRef<HTMLDivElement>(null);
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

  const go = (to: string) => { onClose(); nav(to); };

  const allItems = useMemo<CmdItem[]>(() => {
    const pagesGroup = t("newLook.palette.groupPages");
    const actionsGroup = t("newLook.palette.groupActions");
    const profilesGroup = t("newLook.palette.groupProfiles");
    const modsGroup = t("newLook.palette.groupMods");
    const serversGroup = t("newLook.palette.groupServers");
    const settingsGroup = t("newLook.palette.groupSettings");
    const items: CmdItem[] = [];

    // Actions first when Play is available
    if (ctl.canPlay && ctl.installed) {
      items.push({
        id: "act:play",
        group: actionsGroup,
        title: t("newLook.palette.playAction"),
        sub: ctl.profileName ? t("newLook.profileLabel", { name: ctl.profileName }) : "Enshrouded",
        desc: t("play.label"),
        badge: "play",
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
          badge: "action",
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
          badge: "action",
          keywords: "unmodded vanilla launch",
          icon: <Play />,
          run: () => { onClose(); ctl.play("vanilla"); },
        },
      );
    }
    if (game) {
      items.push({
        id: "act:open-folder",
        group: actionsGroup,
        title: t("newLook.palette.openFolderAction"),
        sub: game.path,
        desc: game.path,
        badge: "folder",
        keywords: "explorer finder directory game",
        icon: <FolderOpen />,
        run: () => { onClose(); void api.appOpenPath(game.path).catch((e) => toast.error(e)); },
      });
    }
    items.push({
      id: "act:toggle-look",
      group: actionsGroup,
      title: newLook ? t("newLook.palette.toggleLookAction") : t("newLook.palette.tryLookAction"),
      sub: t("settings.groups.look"),
      desc: t("newLook.settingHint"),
      badge: "theme",
      keywords: "design theme ui classic modern frostdev look",
      icon: <Sparkles />,
      run: () => { onClose(); void setNewLook(qc, !newLook); },
    });

    // Pages (every desktop route, including hidden/Tools routes)
    const addPage = (id: string, title: string, desc: string, to: string, icon: ReactNode, keywords = "") =>
      items.push({ id: `page:${id}`, group: pagesGroup, title, sub: to, desc, badge: "page", keywords, icon, run: () => go(to) });

    addPage("play", t("nav.play"), t("play.label"), "/", <Gamepad2 />, "home mods list");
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

    // Profiles
    const canSwitch = game && ctl.installed && !ctl.running && !ctl.starting;
    for (const p of canSwitch ? profiles.data ?? [] : []) {
      const isActive = activeProfile.data?.profileId === p.id;
      items.push({
        id: `profile:${p.id}`,
        group: profilesGroup,
        title: p.name,
        sub: t("newLook.palette.switchProfile"),
        desc: isActive ? t("newLook.palette.active") : t("newLook.palette.switchProfile"),
        badge: isActive ? t("newLook.palette.active") : "profile",
        badgeOn: isActive,
        keywords: `profile switch ${p.id}`,
        icon: <Layers />,
        run: () => {
          onClose();
          if (!game || isActive) { nav("/settings#profiles"); return; }
          void (async () => {
            const revert = await showActive(qc, game.id, p.id);
            try {
              await api.profileActivate(p.id, game.id);
              invalidateGame(qc, game.id);
              toast.ok(t("newLook.profileLabel", { name: p.name }));
            } catch (e) {
              revert();
              toast.error(e);
            }
          })();
        },
      });
    }

    // Servers
    for (const srv of servers.data ?? []) {
      items.push({
        id: `server:${srv.id}`,
        group: serversGroup,
        title: srv.name || srv.id,
        sub: `/servers/${srv.id}/overview`,
        desc: `${srv.kind ?? "server"} · ${srv.id}`,
        badge: "server",
        keywords: `server dedicated ${srv.id}`,
        icon: <Server />,
        run: () => go(`/servers/${encodeURIComponent(srv.id)}/overview`),
      });
    }

    // Installed library mods (filter into Play mod list)
    for (const m of lib.data ?? []) {
      const name = m.name || m.id;
      items.push({
        id: `mod:${m.kind}:${m.id}`,
        group: modsGroup,
        title: name,
        sub: `${m.kind} · ${m.id}`,
        desc: m.versions[0]?.version ? `v${m.versions[0].version}` : m.id,
        badge: m.kind,
        keywords: `mod ${m.id} ${m.kind}`,
        icon: <ModIcon kind={m.kind} entry={iconRef(m.kind, m, null)} />,
        run: () => go(`/?filter=${encodeURIComponent(name)}`),
      });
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
        badge: "setting",
        keywords: `settings ${g.id} ${sec}`,
        icon: <Cog />,
        run: () => go(`/settings#${g.id}`),
      });
    }

    return items;
  }, [t, ctl, game, profiles.data, activeProfile.data?.profileId, servers.data, lib.data, nexus, community, crucible, newLook, settings.data, qc]);

  const hits = useMemo(() => {
    const tokens = query.trim().toLowerCase().split(/\s+/).filter(Boolean);
    if (!tokens.length) {
      // Show concise curated top set before typing: Actions + Pages + Profiles + Servers
      const defaultGroups = new Set([
        t("newLook.palette.groupActions"),
        t("newLook.palette.groupPages"),
        t("newLook.palette.groupProfiles"),
        t("newLook.palette.groupServers"),
      ]);
      return allItems.filter((it) => defaultGroups.has(it.group)).slice(0, 26);
    }
    return allItems
      .map((item) => ({ item, score: matches(item, tokens) }))
      .filter((x) => x.score > 0)
      .sort((a, b) => b.score - a.score)
      .slice(0, 32)
      .map((x) => x.item);
  }, [allItems, query, t]);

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
  const selected = filtered[safeIdx];

  const onKeyDown = (e: React.KeyboardEvent) => {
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
      selected.run();
    }
  };

  useEffect(() => {
    const el = listRef.current?.querySelector<HTMLElement>(".k-cmd-item.active");
    el?.scrollIntoView({ block: "nearest" });
  }, [safeIdx, selected?.id]);

  return (
    <div className="k-cmd-backdrop" role="presentation" onMouseDown={(e) => { if (e.target === e.currentTarget) onClose(); }}>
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
              aria-activedescendant={selected ? `kiln-command-${safeIdx}` : undefined}
              className="k-cmd-input"
              value={query}
              onChange={(e) => setQuery(e.target.value)}
              placeholder={t("newLook.palette.placeholder")}
              aria-label={t("newLook.palette.title")}
            />
            <button type="button" tabIndex={-1} className="k-cmd-esc" aria-label={t("common.close")} onClick={onClose}>Esc</button>
          </div>
        </div>
        <div className="k-cmd-body">
          <div ref={listRef} id="kiln-command-list" className="k-cmd-list" role="listbox" aria-label={t("newLook.palette.title")}>
            {grouped.length === 0 ? (
              <div className="k-cmd-empty">{t("newLook.palette.empty")}</div>
            ) : (
              grouped.map(({group, rows}) => (
                <div key={group}>
                  <div className="k-cmd-group-label">{group}</div>
                  <div className="k-cmd-items">
                    {rows.map(({ item, flatIndex }) => {
                      const active = flatIndex === safeIdx;
                      return (
                        <button
                          key={item.id}
                          id={`kiln-command-${flatIndex}`}
                          tabIndex={-1}
                          title={item.desc}
                          type="button"
                          role="option"
                          aria-selected={active}
                          className={"k-cmd-item" + (active ? " active" : "")}
                          onMouseMove={() => { if (!active) setIdx(flatIndex); }}
                          onClick={() => item.run()}
                        >
                          <span className="k-cmd-item-icon" aria-hidden>{item.icon}</span>
                          <span className="k-cmd-item-main">
                            <span className="k-cmd-item-title">{item.title}</span>
                            {item.sub && (item.group === t("newLook.palette.groupMods") || item.id === "act:play" || item.id === "act:open-folder") && (
                              <span className="k-cmd-item-sub">{item.sub}</span>
                            )}
                          </span>
                          {item.badgeOn && <span className="k-cmd-badge on">{item.badge}</span>}
                          {item.group === t("newLook.palette.groupMods") && <span className="k-cmd-badge">{item.desc}</span>}
                          {active && <span className="k-cmd-enter" aria-hidden>↵</span>}
                        </button>
                      );
                    })}
                  </div>
                </div>
              ))
            )}
          </div>
        </div>
        <div className="k-cmd-foot">
          <span><kbd>↑</kbd><kbd>↓</kbd>{t("newLook.palette.move")}</span>
          <span><kbd>↵</kbd>{t("newLook.palette.open")}</span>
          <span><kbd>Tab</kbd>{t("newLook.palette.nextGroup")}</span>
          <span className="k-cmd-foot-right">{PALETTE_MOD}K</span>
        </div>
      </div>
    </div>
  );
}
