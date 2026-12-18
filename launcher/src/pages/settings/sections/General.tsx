// Settings > General: the launcher's language and Kiln's in the game, the fire, the header's tabs, Steam Deck, the app
// menu entry, the tray and desktop notifications.
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { Eye, EyeOff, Lock, RefreshCw } from "lucide-react";
import { useNavigate } from "react-router-dom";
import * as api from "../../../api/commands";
import type { Json, UiMode } from "../../../api/commands";
import { qk, useAppInfo, useGame, useGameStatus, useSettings } from "../../../api/hooks";
import { GAME_AUTO, GAME_LANGUAGES } from "../../../components/LanguageSettings";
import { saveSettings, saveUiMode, switchUi, uiModeOf } from "../../../deck/mode";
import { languageName, languages, useT } from "../../../i18n";
import { applyLanguage, userLocalesKey, useUserLocales } from "../../../i18n/LanguageSync";
import { Button, IconButton, PathText, Segmented, Select, Toggle, getPath, toast } from "../../../ui";
import { Group, Hi, SettingRow, useSettingsView } from "../parts";
import { hearthMotionOf, setHearthMotion, useNewLook } from "../../../shell/newLook";
import { LookPicker } from "../../../components/LookPicker";
import { setFestive, useFestiveSwitch } from "../../../shell/season";
import { trayKey } from "../../../shell/trayNotify";
import { NAV_MAIN, NAV_SIDE } from "../../../shell/nav";
import { allTabsShown, anyTabChoice, chooseTab, isFixedTab, resetTabs, showAllTabs, tabWanted, type TabChoices } from "../../../shell/navTabs";
import { useShown as useCommunityShown } from "../../../community/state";

export function GeneralSection() {
  return (
    <>
      <LanguageGroup />
      <LookGroup />
      <TabsGroup />
      <DeckGroup />
      <ComputerGroup />
      <TrayGroup />
    </>
  );
}

/** The launcher's language (LauncherSettings.language, applied at once: src/i18n) and the language of Kiln's own texts in
 *  the game (kiln.json `ui.language`: "auto" follows the game's text language; components/LanguageSettings.tsx). */
function LanguageGroup() {
  const t = useT();
  const qc = useQueryClient();
  const s = useSettings();
  const files = useUserLocales();
  const v = useSettingsView();
  const { game } = useGame();
  const status = useGameStatus(game?.id);
  const nav = useNavigate();
  const key = qk.kilnJson(game?.id ?? "");
  const doc = useQuery({ queryKey: key, queryFn: () => api.configKilnRead(game!.id), enabled: !!game });
  const setGame = useMutation({
    mutationFn: (v: string) => api.configKilnSet(game!.id, "ui.language", v),
    onSuccess: (d) => qc.setQueryData(key, d),
    onError: (e) => toast.error(e),
  });

  const pref = s.data?.language || "system";
  const launcherOptions = [
    { value: "system", label: t("languageSettings.system") },
    ...languages().map((l) => ({ value: l.tag, label: l.name })),
  ];
  if (!launcherOptions.some((o) => o.value.toLowerCase() === pref.toLowerCase())) launcherOptions.push({ value: pref, label: pref });
  const choose = (v: string) => {
    applyLanguage(v);
    void saveSettings(qc, () => ({ language: v === "system" ? null : v }));
  };

  const installed = status.data?.runtime.installed;
  const raw = doc.data ? getPath(doc.data.values as Json, "ui.language") : undefined;
  const ingame = typeof raw === "string" && raw ? raw : GAME_AUTO;
  const gameOptions = [{ value: GAME_AUTO, label: t("languageSettings.gameAuto") }, ...GAME_LANGUAGES.map((tag) => ({ value: tag, label: languageName(tag) }))];
  if (!gameOptions.some((o) => o.value.toLowerCase() === ingame.toLowerCase())) gameOptions.push({ value: ingame, label: ingame });
  const gameBlocked = !game ? t("languageSettings.gameNoGame") : status.data && !installed ? t("languageSettings.gameNoKiln") : null;
  const item = v.items.get("language.launcher");
  // a translation file that did not read says so under the row, More or not
  const fileErrors = files.data?.errors ?? [];

  return (
    <Group id="language" items={["language.launcher", "language.game"]}>
      <SettingRow id="language.launcher" htmlFor="st-lang"
        hint={fileErrors.length ? <>
          {item?.hint && <Hi text={item.hint} />}
          {fileErrors.map((e) => <span key={e.file} className="k-error-text" style={{ display: "block" }}>{t("languageSettings.filesBad", e.file, e.message)}</span>)}
        </> : undefined}
        control={<Select id="st-lang" value={launcherOptions.find((o) => o.value.toLowerCase() === pref.toLowerCase())?.value ?? pref}
          disabled={!s.data} onChange={choose} options={launcherOptions} />}
        moreExtra={files.data && (
          <span className="k-row" style={{ gap: 6, flexWrap: "wrap" }} data-testid="language-files">
            <span>{t("languageSettings.files")}</span>
            <PathText path={files.data.dir} />
            <IconButton size="s" label={t("languageSettings.filesReload")} icon={<RefreshCw />}
              onClick={() => void qc.fetchQuery({ queryKey: userLocalesKey, staleTime: 0 }).then(
                (r) => toast.ok(t("languageSettings.filesRead", { count: (r as { tags: string[] }).tags.length })),
                (e) => toast.error(e))} />
          </span>
        )} />
      <SettingRow id="language.game" htmlFor="st-lang-game" tag={t("settings.tag.thisGame")}
        // no Kiln yet: Runtime installs it, a button away (its header tab may be hidden: General > Tabs)
        hint={gameBlocked && game ? <>{gameBlocked} <button type="button" className="k-link" onClick={() => nav("/runtime")}>{t("settings.kilnJson.openRuntime")}</button></> : gameBlocked ?? undefined}
        control={<Select id="st-lang-game" value={gameOptions.find((o) => o.value.toLowerCase() === ingame.toLowerCase())?.value ?? ingame}
          disabled={!!gameBlocked || !doc.data || setGame.isPending} onChange={(v) => setGame.mutate(v)} options={gameOptions} />} />
    </Group>
  );
}

/** (0.2.0-dev.33.12) The launcher's look: Hearth Dusk or Classic Hearth as two cards (components/LookPicker.tsx; an
 *  explicit choice either way: shell/newLook.ts). Under it the look's own motion: "Animated hearth" in Hearth Dusk (CSS,
 *  never WebGL; it stops while the game runs), "Animated fire" in Classic (the WebGL fire on Play; off, or
 *  KILN_LAUNCHER_NO_WEBGL=1 for one start, draws the plain Play button, the same one a machine without WebGL gets). And
 *  during the festive season (shell/season.ts) its look, on unless the player switched it off (kept in local storage for
 *  the season). */
function LookGroup() {
  const qc = useQueryClient();
  const s = useSettings();
  const info = useAppInfo();
  const forced = !!info.data?.noWebgl;
  const festive = useFestiveSwitch();
  const newLook = useNewLook();
  const motion = newLook ? "hearthMotion" : "fire";
  const items = festive.offered ? ["newLook", motion, "festive"] : ["newLook", motion];
  return (
    <Group id="look" items={items}>
      <SettingRow id="newLook" wide control={<LookPicker id="st-look" />} />
      {newLook ? (
        <SettingRow id="hearthMotion" htmlFor="st-hearth-motion"
          control={<Toggle id="st-hearth-motion" checked={hearthMotionOf(s.data)} disabled={!s.data}
            onChange={(on) => void setHearthMotion(qc, on)} />} />
      ) : (
        <SettingRow id="fire" htmlFor="st-fire"
          control={<Toggle id="st-fire" checked={!forced && s.data?.animatedFire !== false} disabled={forced || !s.data}
            onChange={(on) => void saveSettings(qc, () => ({ animatedFire: on }))} />} />
      )}
      {festive.offered && (
        <SettingRow id="festive" htmlFor="st-festive"
          control={<Toggle id="st-festive" checked={festive.on} onChange={(on) => setFestive(on)} />} />
      )}
    </Group>
  );
}

/** (0.2.0-dev.33.1) The header's tabs: one switch per tab, in the header's order (shell/navTabs.ts). Hidden is the header
 *  only: a hidden page still opens from its links, and from here. Play, Settings and About always show. A tab this
 *  launcher does not have now is not listed (Catalog without Nexus, Pack Studio without Crucible, Community with its
 *  page off in Updates & online). Show all and Reset to default (no choices: every tab follows the default again). */
function TabsGroup() {
  const t = useT();
  const qc = useQueryClient();
  const nav = useNavigate();
  const s = useSettings();
  const v = useSettingsView();
  const community = useCommunityShown();
  const choices = s.data?.navTabs;
  const has = (id: string) => (v.ctx.nexus || id !== "catalog") && (v.ctx.crucible || id !== "studio") && (community || id !== "community");
  const tabs = [...NAV_MAIN, ...NAV_SIDE].filter((n) => has(n.id));
  const hideable = tabs.filter((n) => !isFixedTab(n.id)).map((n) => n.id);
  const hidden = tabs.filter((n) => !tabWanted(n.id, choices));
  const save = (change: (cur: TabChoices | undefined) => Record<string, boolean>) => void saveSettings(qc, (cur) => ({ navTabs: change(cur.navTabs) }));
  return (
    <Group id="tabs" items={["navTabs"]} testId="tabs-group"
      actions={<>
        <Button size="s" variant="ghost" disabled={!s.data || allTabsShown(choices, hideable)} onClick={() => save((c) => showAllTabs(c, hideable))}>{t("settings.tabs.showAll")}</Button>
        <Button size="s" variant="ghost" disabled={!s.data || !anyTabChoice(choices)} onClick={() => save(() => resetTabs())}>{t("settings.tabs.reset")}</Button>
      </>}>
      <SettingRow id="navTabs" wide
        control={
          <div className="k-st-tabs-box">
            <div className="k-st-tabs" role="group" aria-label={t("settings.tabs.label")} data-testid="nav-tabs">
              {tabs.map((n) => {
                const fixed = isFixedTab(n.id), on = tabWanted(n.id, choices);
                return (
                  <button key={n.id} type="button" role="switch" aria-checked={on} disabled={fixed || !s.data} data-tab={n.id}
                    className={"k-st-tab" + (on ? " on" : "") + (fixed ? " fixed" : "")}
                    title={fixed ? t("settings.tabs.fixedTitle", { tab: n.label }) : on ? t("settings.tabs.shownTitle", { tab: n.label }) : t("settings.tabs.hiddenTitle", { tab: n.label })}
                    onClick={() => save((c) => chooseTab(c, n.id, !on))}>
                    {fixed ? <Lock aria-hidden /> : on ? <Eye aria-hidden /> : <EyeOff aria-hidden />}
                    <span>{n.label}</span>
                  </button>
                );
              })}
            </div>
            <span className="k-st-hint">{t("settings.tabs.fixed")}</span>
            {hidden.length > 0 && (
              <span className="k-st-hint" data-testid="nav-tabs-hidden">
                {t("settings.tabs.openHidden")}{" "}
                {hidden.map((n, i) => (
                  <span key={n.id}>{i > 0 && " · "}<button type="button" className="k-link" onClick={() => nav(n.to)}>{n.label}</button></span>
                ))}
              </span>
            )}
          </div>
        } />
    </Group>
  );
}

/** The Steam Deck UI: start in it (auto / always / never), open it now (deck/mode.tsx). */
function DeckGroup() {
  const t = useT();
  const qc = useQueryClient();
  const nav = useNavigate();
  const s = useSettings();
  const mode: UiMode = uiModeOf(s.data);
  return (
    <Group id="deck" items={["deck.startIn"]}
      actions={<Button size="s" onClick={() => switchUi(nav, "deck")}>{t("deck.modeCard.open")}</Button>}>
      {s.data && (
        <SettingRow id="deck.startIn"
          control={<Segmented<UiMode> aria-label={t("deck.modeCard.startIn")} value={mode} onChange={(v) => void saveUiMode(qc, v)}
            options={[{ id: "auto", label: t("deck.modeCard.auto") }, { id: "deck", label: t("deck.modeCard.deck") }, { id: "desktop", label: t("deck.modeCard.desktop") }]} />} />
      )}
    </Group>
  );
}

/** Linux AppImage: the app menu entry Kiln writes so taskbars and docks show its icon (desktop.rs); off and not offered
 *  while an AppImage integrator (Gear Lever) has its own entry for it (#156). */
function ComputerGroup() {
  const t = useT();
  const qc = useQueryClient();
  const info = useAppInfo();
  const desktop = info.data?.desktop;
  if (!desktop) return null;
  const setDesktop = (on: boolean) => api.appDesktopSet(on).then((next) => {
    qc.setQueryData(qk.appInfo, (cur: api.AppInfo | undefined) => (cur ? { ...cur, desktop: next } : cur));
    toast.ok(on ? t("settings.appearance.desktopOn") : t("settings.appearance.desktopOff"));
  }).catch((e) => toast.error(e));
  return (
    <Group id="computer" items={["desktop"]}>
      <SettingRow id="desktop" htmlFor="st-desktop"
        control={<Toggle id="st-desktop" checked={desktop.on && desktop.installed} disabled={!!desktop.integrator}
          onChange={(on) => void setDesktop(on)} />} />
    </Group>
  );
}

/** Why a row of the tray group is off on this system, in words (null: it is not). */
export function trayBlocked(t: (key: string) => string, st: api.TrayStatus | undefined, row: "tray" | "notify"): string | null {
  if (!st) return null;
  // the keys written out, so the i18n check (scripts/i18n-check.ts --source) finds each one
  if (row === "tray") {
    if (st.tray) return null;
    switch (st.noTray) {
      case "gamescope": return t("settings.tray.noTray.gamescope");
      case "noHost": return t("settings.tray.noTray.noHost");
      case "noLibrary": return t("settings.tray.noTray.noLibrary");
      default: return t("settings.tray.noTray.platform");
    }
  }
  if (st.notifications) return null;
  return st.noTray === "gamescope" ? t("settings.tray.noTray.gamescope") : t("settings.tray.noNotify");
}

/** (0.2.0-dev.32.9) "Keep running in the tray when closed" (off by default: closing has always quit the launcher) and
 *  "Desktop notifications" (on by default: only while the launcher is out of sight, once per event). A system without a
 *  tray (Steam Deck Game Mode, a desktop that shows no tray icons) or without notifications says so on the row, its
 *  switch off; nothing else changes. src-tauri/src/tray.rs, notify.rs. */
function TrayGroup() {
  const t = useT();
  const qc = useQueryClient();
  const s = useSettings();
  const status = useQuery({ queryKey: trayKey, queryFn: api.trayStatus, staleTime: 5_000 });
  const st = status.data;
  const noTray = trayBlocked(t, st, "tray");
  const noNotify = trayBlocked(t, st, "notify");
  const keep = s.data?.trayOnClose === true;
  const notify = s.data?.desktopNotifications !== false;
  const save = (change: Partial<api.LauncherSettings>) =>
    saveSettings(qc, () => change).then(() => qc.invalidateQueries({ queryKey: trayKey }));
  return (
    <Group id="tray" items={["trayOnClose", "desktopNotifications"]} testId="tray-group">
      <SettingRow id="trayOnClose" htmlFor="st-tray" hint={noTray ?? undefined} testId="tray-row"
        control={<Toggle id="st-tray" checked={keep && !noTray} disabled={!s.data || !st || !!noTray}
          onChange={(on) => void save({ trayOnClose: on })} />} />
      <SettingRow id="desktopNotifications" htmlFor="st-notify" hint={noNotify ?? undefined} testId="notify-row"
        control={<Toggle id="st-notify" checked={notify && !noNotify} disabled={!s.data || !st || !!noNotify}
          onChange={(on) => void save({ desktopNotifications: on })} />} />
    </Group>
  );
}
