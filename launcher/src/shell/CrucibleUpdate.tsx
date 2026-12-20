// An update a Crucible pack offers for a mod with no update source of its own (kiln_manage::crucible::mod_updates;
// docs/kiln/launcher/crucible.md, "Update checks from Crucible packs"). The dialog says where it comes from (the pack,
// its creator, the pack's credit for the mod), installs it into the Library only on the player's Install, and asks a
// second time unless the copy comes from a pack the player installed and names the same, known authors (0.2.0-dev.32.37:
// the banner says which of other authors, nobody named, or a stranger's pack). The profile is not changed: "Use
// <version>" does that.
// The open dialog is kept here and drawn by CrucibleUpdateHost (main.tsx), not by the notice that opened it: once the
// install is in the Library the next check finds no update, the notice goes, and the dialog went with it before the
// player could choose "Use <version>". For the same reason "Use <version>" is the mods list's own, as it is when the
// player chooses it, never one kept from the notice: a kept one would write to the profile loaded back then.
import { ExternalLink } from "lucide-react";
import { useEffect, useRef, useState } from "react";
import { useLocation } from "react-router-dom";
import { create } from "zustand";
import * as api from "../api/commands";
import type { LibraryRef } from "../api/commands";
import * as up from "../api/updates";
import type { ModUpdateStatus } from "../api/updates";
import { useQueryClient } from "@tanstack/react-query";
import { Badge, Banner, Button, KeyValue, Modal, errorText, fmtBytes, toast, waitTask } from "../ui";
import { useT } from "../i18n";

type Use = (ref: LibraryRef) => void;
/** What the mods list on screen shows: `at` names its game and loaded profile, `use` puts a Library version of a mod in
 *  that profile. */
interface ListProfile { at: string; use: Use }
/** `at`: the list's when the dialog was opened from one of its notices (elsewhere, a server's page, there is no profile
 *  to switch); `row`: what the notice stood in. */
interface OpenUpdate { status: ModUpdateStatus; at?: string; row: Element | null }
const useUpdateDialog = create<{ open: OpenUpdate | null; list: ListProfile | null }>(() => ({ open: null, list: null }));
const closeUpdate = () => useUpdateDialog.setState({ open: null });

/** Opens the dialog for `status` as it is now (a later check does not change or close it). `notice`: the button that
 *  opened it; `canUse`: it stands in the mods list, whose loaded profile can be switched to the new version. */
export const openCrucibleUpdate = (status: ModUpdateStatus, notice: Element, canUse = false) => useUpdateDialog.setState((s) => ({
  open: { status, at: canUse ? s.list?.at : undefined, row: notice.closest('li, [role="row"], aside') },
}));

/** The mods list says which profile it shows (`at`, null: none loaded) and how a mod there is switched to a Library
 *  version; `use` is always the last render's, so it edits the rows as they are now. */
export function useListProfile(at: string | null, use: Use) {
  const now = useRef(use);
  useEffect(() => { now.current = use; });
  useEffect(() => {
    if (at === null) return;
    const list: ListProfile = { at, use: (ref) => now.current(ref) };
    useUpdateDialog.setState({ list });
    return () => useUpdateDialog.setState((s) => (s.list === list ? { list: null } : s));
  }, [at]);
}

/** The dialog gives the focus back to the notice that opened it, which is gone once the update is in the Library: the
 *  focus goes to what took its place in the row (a server's Update), else to the row's mod. */
const refocus = (row: Element | null) => requestAnimationFrame(() => {
  if (document.activeElement && document.activeElement !== document.body) return;
  (row?.querySelector<HTMLElement>("button.k-mod-update") ?? row?.querySelector<HTMLElement>("button.k-mod-name") ?? row?.querySelector<HTMLElement>("button:not([disabled])"))?.focus();
});

/** The one open dialog. It closes when the player goes to another page; "Use <version>" goes when another profile (or
 *  none) is loaded while it is open. */
export function CrucibleUpdateHost() {
  const { open, list } = useUpdateDialog();
  const { pathname } = useLocation();
  useEffect(() => closeUpdate, [pathname]);
  if (!open) return null;
  return <CrucibleUpdateModal status={open.status} onClose={() => { closeUpdate(); refocus(open.row); }} onUse={open.at !== undefined && open.at === list?.at ? list.use : undefined} />;
}

function CrucibleUpdateModal({ status, onClose, onUse }: { status: ModUpdateStatus; onClose: () => void; onUse?: (ref: LibraryRef) => void }) {
  const t = useT();
  const qc = useQueryClient();
  const c = up.crucibleOf(status);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [authors, setAuthors] = useState<up.CrucibleAuthorsConflict | null>(null);
  const [done, setDone] = useState<up.CrucibleInstallResult | null>(null);
  useEffect(() => { setAuthors(null); setError(null); setDone(null); }, [status.libraryRef.id, status.candidateVersion]);
  if (!c) return null;
  const version = status.candidateVersion ?? "";
  const page = up.pageOf(status);
  const link = up.creditLink(c.credit?.source);
  // nothing installable (no archive digest, no newer version): no Install button that does nothing
  const installable = !!up.crucibleInstallRequest(status);
  const install = async (acceptAuthors: boolean) => {
    const req = up.crucibleInstallRequest(status, acceptAuthors);
    if (!req) return;
    setBusy(true); setError(null);
    try {
      const r = await waitTask<up.CrucibleInstallResult>(await up.updatesCrucibleInstall(req));
      setDone(r); setAuthors(null);
      void qc.invalidateQueries({ queryKey: ["library_list"] });
      toast.ok(t("updates.crucible.installed", { name: status.name, version }), onUse ? undefined : t("updates.crucible.installedDetail", { version }));
    } catch (e) {
      const who = up.authorsConflict(e);
      if (who) setAuthors(who);
      else setError(errorText(e));
    } finally { setBusy(false); }
  };
  const names = (l: string[]) => (l.length ? l.join(", ") : t("updates.crucible.nobody"));
  // the second yes, in the words of its reason (kiln_manage::crucible::mod_updates::TrustReason)
  const ask = authors && ({
    authors: [t("updates.crucible.authorsTitle"), t("updates.crucible.authorsBody", { installed: names(authors.installed), candidate: names(authors.candidate) })],
    unknown: [t("updates.crucible.unknownAuthorsTitle"), t("updates.crucible.unknownAuthorsBody", { installed: names(authors.installed), candidate: names(authors.candidate) })],
    "not-installed": [t("updates.crucible.notInstalledTitle"), t("updates.crucible.notInstalledBody", { candidate: names(authors.candidate) })],
  } as const)[authors.reason];

  return (
    <Modal open onClose={onClose} width={600} locked={busy} title={t("updates.crucible.title", { name: status.name })} footer={<>
      {page && <Button variant="ghost" icon={<ExternalLink />} data-menu-link={page} onClick={() => void api.appOpenUrl(page).catch((e) => toast.error(e))}>{t("updates.crucible.openPack")}</Button>}
      {done
        ? <>
          {onUse && <Button variant="primary" onClick={() => { onUse(done.libraryRef); onClose(); }}>{t("updates.crucible.use", { version: done.libraryRef.version })}</Button>}
          <Button onClick={onClose}>{t("updates.crucible.close")}</Button>
        </>
        : <Button variant="primary" loading={busy} disabled={!!authors || !installable} onClick={() => void install(false)}>{t("updates.crucible.install", { version })}</Button>}
    </>}>
      <div className="k-stack" data-crucible-update={`${status.libraryRef.kind}/${status.libraryRef.id}`}>
        <p className="k-hint">{t("updates.crucible.intro", { name: status.name })}</p>
        <KeyValue rows={[
          [t("updates.crucible.installedVersion"), status.installedVersion],
          [t("updates.crucible.newVersion"), <span key="v">{version} <Badge tone="warn">{t("updates.crucible.badge")}</Badge></span>],
          [t("updates.crucible.pack"), <span key="p" data-crucible-pack>{c.packName}</span>],
          [t("updates.crucible.creator"), c.creator ?? t("updates.crucible.unknownCreator")],
          c.credit && [t("updates.crucible.credit"), <span key="c">{c.credit.author}{link && <> · <button type="button" className="k-link" data-menu-link={link} onClick={() => void api.appOpenUrl(link).catch((e) => toast.error(e))}>{t("updates.crucible.creditLink")}</button></>}</span>],
          [t("updates.crucible.where"), c.installed ? t("updates.crucible.fromInstalled") : t("updates.crucible.fromSearch")],
          c.size > 0 && [t("updates.crucible.download"), fmtBytes(c.size)],
        ]} />
        {!done && (
          <Banner tone="warn" title={t("updates.crucible.trustTitle")}>{t("updates.crucible.trustBody")}</Banner>
        )}
        {authors && ask && (
          <Banner tone="err" title={ask[0]} actions={<>
            <Button size="s" onClick={onClose}>{t("updates.crucible.keep")}</Button>
            <Button size="s" variant="danger" loading={busy} onClick={() => void install(true)}>{t("updates.crucible.installAnyway")}</Button>
          </>}>{ask[1]}</Banner>
        )}
        {error && <Banner tone="err" title={t("updates.crucible.failed")}>{error}</Banner>}
        {done && <Banner tone="ok" title={t("updates.crucible.installed", { name: status.name, version: done.libraryRef.version })}>{onUse ? t("updates.crucible.useHint", { version: done.libraryRef.version }) : t("updates.crucible.installedDetail", { version: done.libraryRef.version })}</Banner>}
      </div>
    </Modal>
  );
}
