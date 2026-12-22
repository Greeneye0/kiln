// "Install with Kiln" links for one .kiln mod (commands/mod_link.rs, kiln_manage::install_link;
// docs/kiln/launcher/install-links.md). Mounted beside DatapackHost, so the desktop and the Deck UI both have it.
//   1. The first look: where the link points, whether Kiln knows that site, whether the link pins a checksum. Nothing
//      is downloaded until the player chooses Download and check.
//   2. Download and check (mod_link_fetch, a task the player can cancel): the file is downloaded, hashed and checked as
//      a .kiln package; the review shows what its manifest says it is, where the file came from (the link's site, and
//      the site that sent the file after a redirect), the warning, and the trust box, unticked (the Crucible pack
//      preview's rule: Install waits for it).
//   3. Install: mod_link_ready (the reviewed bytes are unchanged), then the ordinary add of a dropped .kiln
//      (shell/drop.tsx useAddMods -> library_add): the same toasts, Undo, "add to the active profile" setting and
//      Install-Kiln prompt. No second install path. The download goes once it is added or the player said no.
// A kiln:// link this version cannot open (one from a newer Kiln, or a broken one) arrives here as UNKNOWN_LINK: one
// short dialog says so.
import { ShieldAlert } from "lucide-react";
import { useEffect, useRef, useState } from "react";
import * as api from "../api/commands";
import { useT } from "../i18n";
import { Banner, Button, KeyValue, Modal, runTask } from "../ui";
import { fmtBytes } from "../ui/format";
import { useAddMods } from "./drop";
import "../crucible/crucible.css";

/** kiln_manage::crucible::links::UNKNOWN */
const UNKNOWN_LINK = "kiln://unknown";

export function ModLinkHost() {
  const [pending, setPending] = useState<string[]>([]);
  useEffect(() => {
    if (!api.isTauri()) return;
    let live = true;
    let off: (() => void) | undefined;
    const take = async () => {
      const links = await api.modLinks().catch(() => []);
      if (live && links.length) setPending((current) => [...new Set([...current, ...links])].slice(0, 20));
    };
    void api.onKilnEvent("kiln://mod-link", () => void take()).then((unlisten) => {
      if (!live) { unlisten(); return; }
      off = unlisten;
      void take();
    }).catch(() => { if (live) void take(); });
    return () => { live = false; off?.(); };
  }, []);
  const link = pending[0];
  if (link === UNKNOWN_LINK) return <UnknownLink close={() => setPending((all) => all.slice(1))} />;
  // a page that sends link after link: each waits its turn, and one click drops the rest
  return link ? <ModLinkReview key={link} link={link} waiting={pending.length - 1} close={() => setPending((all) => all.slice(1))}
    skipOthers={() => setPending((all) => all.slice(0, 1))} /> : null;
}

export function UnknownLink({ close }: { close: () => void }) {
  const t = useT();
  return <Modal open onClose={close} title={t("modLink.unknownTitle")}
    footer={<Button variant="primary" onClick={close}>{t("common.ok")}</Button>}>
    <p data-testid="mod-link-unknown">{t("modLink.unknownText")}</p>
  </Modal>;
}

type Busy = "fetch" | "install" | null;

function ModLinkReview({ link, close, waiting, skipOthers }: { link: string; close: () => void; waiting: number; skipOthers: () => void }) {
  const t = useT();
  const addMods = useAddMods();
  const [info, setInfo] = useState<api.ModLinkInfo>();
  const [fetched, setFetched] = useState<api.ModLinkFetched>();
  const [error, setError] = useState<string>();
  const [busy, setBusy] = useState<Busy>(null);
  const [trust, setTrust] = useState(false);
  const task = useRef<string | null>(null);
  // the download this modal holds: removed when it closes without an install
  const held = useRef<string | null>(null);
  useEffect(() => {
    let live = true;
    void api.modLinkInfo(link).then((i) => { if (live) setInfo(i); }).catch((e) => { if (live) setError(api.toKilnError(e).message); });
    return () => {
      live = false;
      if (held.current) void api.modLinkDiscard(held.current).catch(() => {});
    };
  }, [link]);

  const check = async () => {
    if (busy || !info?.allowed) return;
    setBusy("fetch");
    setError(undefined);
    try {
      const f = await runTask<api.ModLinkFetched>(async () => { const id = await api.modLinkFetch(link); task.current = id; return id; }, { quiet: true });
      held.current = f.id;
      setFetched(f);
    } catch (e) {
      const k = api.toKilnError(e);
      if (k.code !== "canceled") setError(k.message);
    } finally {
      task.current = null;
      setBusy(null);
    }
  };

  const install = async () => {
    if (busy || !fetched || !trust) return;
    setBusy("install");
    setError(undefined);
    let path: string;
    try {
      path = await api.modLinkReady(fetched.id, fetched.sha256);
    } catch (e) {
      setError(api.toKilnError(e).message);
      setBusy(null);
      return;
    }
    // the add says how it went (added with Undo, already on, Install Kiln first, refused); the modal's work is done.
    // Kept when nothing was added: the Install-Kiln prompt may still add this path (an unused download goes after a day).
    held.current = null;
    const r = await addMods([path]).catch(() => null);
    if (r) void api.modLinkDiscard(fetched.id).catch(() => {});
    close();
  };

  const cancel = () => {
    if (busy === "fetch" && task.current) { void api.taskCancel(task.current).catch(() => {}); return; }
    if (!busy) close();
  };

  const footer = <>
    {waiting > 0 && <Button variant="ghost" disabled={!!busy} onClick={skipOthers} data-testid="mod-link-skip-others">{t("modLink.skipOthers", { count: waiting })}</Button>}
    <Button disabled={busy === "install"} onClick={cancel}>{t("common.cancel")}</Button>
    {fetched
      ? <Button variant="primary" disabled={!!busy || !trust} loading={busy === "install"} onClick={() => void install()} data-testid="mod-link-install">
          {t(busy === "install" ? "modLink.installing" : "modLink.install")}</Button>
      : info && <Button variant="primary" disabled={!!busy || !info.allowed} loading={busy === "fetch"} onClick={() => void check()} data-testid="mod-link-check">
          {t(busy === "fetch" ? "modLink.checking" : "modLink.check")}</Button>}
  </>;

  return <Modal open onClose={cancel} locked={!!busy} title={t("modLink.title")} footer={footer}>
    <ModLinkBody info={info} fetched={fetched} trust={trust} onTrust={setTrust} disabled={!!busy} />
    {error && <div role="alert"><Banner tone="err">{error}</Banner></div>}
  </Modal>;
}

/** The modal's content for each step: the first look (`info`), then the review (`fetched`). */
export function ModLinkBody({ info, fetched, trust, onTrust, disabled }: {
  info?: api.ModLinkInfo; fetched?: api.ModLinkFetched; trust: boolean; onTrust: (on: boolean) => void; disabled?: boolean;
}) {
  const t = useT();
  if (fetched) {
    const m = fetched.mod;
    const host = fetched.linkHost;
    // every site the download passed: each one chose where it went next, so the warning and the trust box name them all
    const sites = [...new Set(fetched.hops.length ? fetched.hops : [host])];
    const one = sites.length === 1;
    const named = sites.join(", ");
    return <div className="kcr-trust" data-testid="mod-link-review">
      {/* the manifest's words, as it says them (Rust left out hidden and direction characters); bdi keeps each apart */}
      <p><strong><bdi>{m.name}</bdi></strong> · <bdi>{m.version}</bdi><br /><code>{m.id}</code></p>
      {m.authors.length > 0 && <p className="k-muted">{t("modLink.by", { names: m.authors.join(", ") })}</p>}
      {m.description && <p><bdi>{m.description}</bdi></p>}
      {m.hiddenCharacters && <Banner tone="warn">{t("modLink.hiddenCharacters")}</Banner>}
      {fetched.library && <div data-testid="mod-link-replaces"><Banner tone="warn">{t("modLink.replaces", { name: fetched.library.name, versions: fetched.library.versions.join(", "), id: m.id })}</Banner></div>}
      <KeyValue rows={[
        [t("modLink.source"), fetched.fileHost === host ? host : t("modLink.servedBy", { link: host, file: fetched.fileHost })],
        fetched.hops.length > 1 && [t("modLink.route"), <span key="r" data-testid="mod-link-route">{fetched.hops.join(" → ")}</span>],
        [t("modLink.address"), <code key="a" style={{ overflowWrap: "anywhere" }}>{fetched.address}</code>],
        [t("modLink.size"), fmtBytes(fetched.size)],
        ["SHA-256", <code key="s" title={fetched.sha256}>{fetched.sha256.slice(0, 16)}…{fetched.pinned && <> · {t("modLink.matches")}</>}</code>],
        [t("modLink.contains"), m.code ? t("modLink.code") : t("modLink.dataOnly")],
        m.requires.length > 0 && [t("modLink.needs"), m.requires.join(", ")],
      ]} />
      {fetched.unknownHosts.map((h) => <Banner key={h} tone="warn">{t("modLink.unknownSite", { host: h })}</Banner>)}
      <div className="kcr-warn" data-testid="mod-link-warning"><ShieldAlert size={18} aria-hidden />
        <span>{one
          ? (m.code ? t("modLink.warningCode", { host }) : t("modLink.warningData", { host }))
          : (m.code ? t("modLink.warningCodeSites", { hosts: named }) : t("modLink.warningDataSites", { hosts: named }))}</span></div>
      <label className="kcr-tick"><input type="checkbox" className="k-check" checked={trust} disabled={disabled}
        onChange={(e) => onTrust(e.target.checked)} data-testid="mod-link-trust" />
        <span>{one ? t("modLink.trust", { host }) : t("modLink.trustSites", { hosts: named })}</span></label>
      {!trust && <p className="k-hint kcr-tick-hint">{t("modLink.tickFirst")}</p>}
    </div>;
  }
  if (!info) return <p role="status">{t("modLink.loading")}</p>;
  return <div className="kcr-trust" data-testid="mod-link-first-look">
    <p>{t("modLink.from", { host: info.host })}</p>
    <KeyValue rows={[
      [t("modLink.address"), <code key="a" style={{ overflowWrap: "anywhere" }}>{info.address}</code>],
      [t("modLink.checksum"), info.sha256 ? t("modLink.pinned") : t("modLink.noChecksum")],
    ]} />
    {!info.allowed
      ? <Banner tone="err">{t("modLink.notAllowed", { host: info.host })}</Banner>
      : !info.siteKnown && <Banner tone="warn">{t("modLink.unknownSite", { host: info.host })}</Banner>}
    <p className="k-hint">{t("modLink.nothingYet")}</p>
  </div>;
}
