// Getting a catalog mod into the game, shared by the desktop Catalog page, the Deck Catalog screen and the nxm link
// listeners (docs/kiln/launcher/catalog.md):
//   premium account  nexus_download: download, check, import, add to the active profile (Undo: profile_revert)
//   free account     the file's page on Nexus Mods opens (Nexus's rule: free downloads go through the site); its
//                    "Mod Manager Download" sends an nxm link back here when Settings has that on
//   nxm link         nexus_link_install, the same as premium with the link's key
// Updating is the same Add on the newer file, only ever on the user's click.
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useEffect, useRef } from "react";
import { useNavigate } from "react-router-dom";
import * as api from "../api/commands";
import type { GameStatus } from "../api/commands";
import { invalidateGame, qk, useGame, useGameStatus, useNexusEnabled } from "../api/hooks";
import * as nx from "../api/nexus";
import type { CatalogFile, InstallReport, NexusAccount } from "../api/nexus";
import { runTask, toast, undoAction } from "../ui";
import { inbox } from "../ui/latest";
import { offerAdded } from "./greeneye";
import { notifyAdd } from "./notices";
import { outsideText } from "./outsideMods";
import { goneBefore, removedLine } from "./addWords";
import { t } from "../i18n";

export const useNexusAccount = () => useQuery({ queryKey: nx.nk.account, queryFn: nx.nexusAccount, staleTime: 60_000, retry: false, enabled: useNexusEnabled() });

/** The requirements worth offering: on Nexus, for Enshrouded, not Kiln, not installed. */
export const offered = (r: InstallReport) => r.requirements.filter((q) => !q.kiln && !q.otherGame && !q.installed);

// A UI switch can unmount the listener while its task is running. Deliver the result to the current UI, or keep
// it until that UI mounts, so the install's Undo and requirements are not lost.
const linkInbox = inbox();
const waitingReports: InstallReport[] = [];
let reportListener: ((r: InstallReport) => void) | undefined;
const reportLink = (r: InstallReport) => reportListener ? reportListener(r) : waitingReports.push(r);

export type AddOutcome = { kind: "added"; report: InstallReport } | { kind: "opened"; url: string } | { kind: "none" };

export function useCatalogInstall() {
  const qc = useQueryClient();
  const { game } = useGame();
  const ref = useRef(game);
  ref.current = game;

  const refresh = (r?: InstallReport | null) => {
    for (const k of [["library_list"], ["profile_resolve"], qk.profiles, nx.nk.installed, ["nexus_search"], ["nexus_mod"]]) qc.invalidateQueries({ queryKey: k });
    if (r?.add.profileId) qc.invalidateQueries({ queryKey: qk.profile(r.add.profileId) });
    if (ref.current) invalidateGame(qc, ref.current.id);
  };

  /** Why nothing can be added now (null: ready). */
  const blocked = (): string | null => {
    const g = ref.current;
    if (!g) return t("shell.catalogInstall.findGameFirst");
    const st = qc.getQueryData<GameStatus>(qk.gameStatus(g.id));
    if (st && !st.runtime.installed) return t("shell.catalogInstall.installKilnFirst");
    return null;
  };

  const undo = async (r: InstallReport) => {
    if (!r.add.profileId || !r.add.changes.length) return;
    // (0.2.0-dev.32.17) an update whose old version "Remove replaced versions" took out of the Library stays updated
    const gone = goneBefore(r.add).length;
    try {
      await api.profileRevert(r.add.profileId, r.add.changes);
      refresh(r);
      if (gone) toast.info(t("shell.drop.undoGone", { count: gone }));
      else toast.ok(t("shell.catalogInstall.removed", { name: r.name }));
    } catch (e) { toast.error(e, t("shell.catalogInstall.undoFailed")); }
  };

  /** Add (or update to) `file` of a mod: premium downloads here, free opens the file's page. */
  const add = async (mod: { id: string; name: string }, file: CatalogFile | null, account: NexusAccount | undefined, filesUrl?: string): Promise<AddOutcome> => {
    const pageUrl = filesUrl ?? `https://www.nexusmods.com/enshrouded/mods/${mod.id}?tab=files${file ? `&file_id=${file.versionGsid}&nmm=1` : ""}`;
    if (!account?.premium || !file) {
      try { await api.appOpenUrl(pageUrl); } catch (e) { toast.error(e); return { kind: "none" }; }
      return { kind: "opened", url: pageUrl };
    }
    const why = blocked();
    if (why) { toast.info(why); return { kind: "none" }; }
    try {
      const g = ref.current!;
      const r = await runTask<InstallReport>(() => nx.nexusDownload(g.id, mod.id, file.versionGsid), { failed: t("shell.catalogInstall.notAdded") });
      refresh(r);
      offerAdded(qc, g, r.add);
      notifyAdd(r.add);
      return { kind: "added", report: r };
    } catch (e) {
      const k = api.toKilnError(e);
      const url = (k.detail as { url?: string } | undefined)?.url;
      if (k.code === "refused" && url) { void api.appOpenUrl(url).catch(() => {}); return { kind: "opened", url }; }
      return { kind: "none" };
    }
  };

  /** A Mod Manager Download link that arrived. */
  const installLink = async (linkId: string): Promise<InstallReport | null> => {
    const g = ref.current;
    if (!g) return null;
    try {
      const r = await runTask<InstallReport>(() => nx.nexusLinkInstall(g.id, linkId), { failed: t("shell.catalogInstall.notAdded") });
      refresh(r);
      offerAdded(qc, g, r.add);
      notifyAdd(r.add);
      return r;
    } catch { refresh(null); return null; }
  };

  return { add, installLink, undo, blocked, refresh };
}

/** The desktop toast for an added mod: its name, Undo, and "Get <requirement>" for what it needs from Nexus Mods. */
export function useReportToast() {
  const nav = useNavigate();
  const { undo } = useCatalogInstall();
  return (r: InstallReport, update = false) => {
    const need = offered(r);
    // a mod that changes the game outside Kiln says so first, and its toast stays until closed
    const outside = r.add.import.outside?.length ? outsideText(r.add.import.outside) : "";
    const stay = outside ? { ms: 0 } : {};
    const more = [
      outside,
      need.length ? t("shell.catalogInstall.needs", { list: need.map((q) => q.name).join(", ") })
        : r.add.missing.length ? t("shell.catalogInstall.needs", { list: r.add.missing.map((m) => m.id).join(", ") }) : "",
      r.add.running ? t("shell.catalogInstall.nextStart") : "",
      removedLine(r.add),
      !r.add.profileId && (r.add.import.imported.length || r.add.import.existing.length) ? t("shell.catalogInstall.noProfile") : "",
    ].filter(Boolean).join(" ");
    const actions = [
      ...(r.add.changes.length ? [undoAction(() => void undo(r))] : []),
      ...need.slice(0, 2).map((q) => ({ label: t("shell.catalogInstall.get", { name: q.name }), onClick: () => nav(`/catalog?mod=${q.modId}`) })),
    ];
    if (r.add.added.length) toast.ok(update ? t("shell.catalogInstall.updated", { name: r.name }) : t("shell.catalogInstall.added", { name: r.name }), more || undefined, { actions, ...stay });
    else if (r.add.already.length) toast.info(t("shell.catalogInstall.onAlready", { name: r.name }), more || undefined, { actions, ...stay });
    else toast.info(t("shell.catalogInstall.inListOff", { name: r.name }), more || undefined, { actions, ...stay });
  };
}

/** Takes the nxm links that arrive (`kiln://nxm`) and adds each; `onReport` shows the outcome (a toast, a dialog). */
export function useNxmLinks(onReport: (r: InstallReport) => void) {
  const nexusEnabled = useNexusEnabled();
  const { installLink, blocked } = useCatalogInstall();
  const { game } = useGame();
  const status = useGameStatus(game?.id);
  const cb = useRef(onReport);
  cb.current = onReport;
  useEffect(() => {
    if (!nexusEnabled) return;
    const listener = (r: InstallReport) => cb.current(r);
    reportListener = listener;
    waitingReports.splice(0).forEach(listener);
    return () => { if (reportListener === listener) reportListener = undefined; };
  }, [nexusEnabled]);
  useEffect(() => {
    if (!nexusEnabled) return;
    let live = true;
    // Passes overlap (one per event), so a second link starts while the first still downloads. A pass that read the inbox
    // before another one was done with a link leaves it alone: trying it again said "That link is gone".
    const take = async () => {
      const read = linkInbox.read();
      let links: nx.PendingLink[] = [];
      try { links = await nx.nexusLinks(); } catch { return; }
      for (const l of links) {
        if (!live || !linkInbox.waits(l.id, read)) continue;
        const why = blocked();
        if (why) { toast.info(t("shell.catalogInstall.downloadWaiting"), why); return; }
        // The first inbox read can beat game discovery/status. A readiness change runs take again below.
        if (!status.data?.runtime.installed) return;
        linkInbox.begin(l.id);
        const r = await installLink(l.id);
        if (r) reportLink(r);
        // refused, and an expired link stays in the inbox: said once, then dismissed (it was tried and said again with
        // every link that came after it)
        else if (l.expired) await nx.nexusLinkDismiss(l.id).catch(() => {});
        linkInbox.end(l.id);
      }
    };
    let off: (() => void) | undefined;
    // Subscribe before reading the inbox so a link arriving between the read and registration is not missed.
    api.onKilnEvent("kiln://nxm", () => void take()).then((f) => {
      if (!live) { f(); return; }
      off = f;
      void take();
    }).catch(() => { if (live) void take(); });
    return () => { live = false; off?.(); };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [nexusEnabled, game?.id, status.data?.runtime.installed]);
}

/** Desktop: mounted once in the shell. */
export function NxmListener() {
  const show = useReportToast();
  useNxmLinks((r) => show(r));
  return null;
}
