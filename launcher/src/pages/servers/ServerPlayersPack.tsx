// (0.2.0-dev.32.37, Pawz: "grab pack code, installs all mods, join server, get all settings") The server Modpack page's
// "Pack code for players": the server's pack on Crucible, made from what it runs (server_players_pack /
// kiln_manage::server::players_pack): its mods from the Library, the client-only mods the owner picks for players (a
// visual picker of the Library, no ids typed), every setting of those mods in the server's kiln/config (client configs
// too, as the players' defaults whether locked or not) and its game settings. Share makes a link-only Crucible pack
// (crucible_share_server) and shows its code and link; a later share is the pack's next version under the same code.
// Shown only while Crucible is on. (review) What looks private stays home (kiln_manage::server::players_pack: keys that
// name addresses, ports, bans, admins, ids..., values shaped like an IP or e-mail address or a secret): the card lists
// those keys under the settings left out. The pack is "Server pack" unless the owner names it, never the server's name.
// A rented server (RentedServer.tsx, `rented`): its mods from the launcher's copy of its folder, its settings read over
// its connection, read only (rented_players_settings; the share reads them again first).
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { Plus, X } from "lucide-react";
import { useMemo, useState } from "react";
import * as api from "../../api/commands";
import type { CrucibleShareResult, LibraryEntry, PlayersPackPart, PlayersPackPick, PlayersPackPlan } from "../../api/commands";
import { useLibrary } from "../../api/hooks";
import { useT } from "../../i18n";
import { ModIcon } from "../../shell/modIcons";
import { Banner, Button, Card, IconButton, Modal, TextInput, WellInput, fmtTime, runTask, toast } from "../../ui";
import { LinkRows, changeWords } from "../../crucible/Share";
import { copyText, crucibleError, useCrucibleOn } from "../../crucible/state";
import { clientOnly, pickRows } from "./playersPack";

export const ppk = {
  plan: (id: string) => ["server_players_pack", id] as const,
  shared: (id: string) => ["crucible_server_shared", id] as const,
  read: (id: string) => ["rented_players_settings_last", id] as const,
};

/** A settings file (or key) left out, in the player's words. */
function leftOutWhy(t: ReturnType<typeof useT>, f: PlayersPackPlan["settingsLeftOut"][number]): string {
  if (f.why === "not-in-pack") return t("servers.playersPack.notInPack");
  if (f.why === "full") return t("servers.playersPack.full");
  if (f.why === "private") return t("servers.playersPack.private");
  if (f.why === "unknown") return t("servers.playersPack.unknownSetting");
  return f.why;
}

export default function ServerPlayersPack({ id, name, rented = false }: { id: string; name: string; rented?: boolean }) {
  const on = useCrucibleOn();
  if (!on) return null;
  return <PlayersPackCard id={id} name={name} rented={rented} />;
}

function PlayersPackCard({ id, name, rented }: { id: string; name: string; rented: boolean }) {
  const t = useT();
  const qc = useQueryClient();
  const plan = useQuery({ queryKey: ppk.plan(id), queryFn: () => api.serverPlayersPack(id), retry: false });
  const shared = useQuery({ queryKey: ppk.shared(id), queryFn: () => api.crucibleServerShared(id), retry: false });
  const read = useQuery({ queryKey: ppk.read(id), queryFn: () => api.rentedPlayersSettingsLast(id), enabled: rented, retry: false });
  const [picking, setPicking] = useState(false);
  const [busy, setBusy] = useState(false);
  const [reading, setReading] = useState(false);
  const [result, setResult] = useState<CrucibleShareResult | null>(null);
  const [title, setTitle] = useState<string | null>(null);
  const p = plan.data;
  const s = shared.data;
  const pack = result?.pack ?? s?.pack ?? null;
  const changed = s?.changed ?? null;
  const savedTitle = p?.setup.title ?? "";
  const refresh = () => {
    void qc.invalidateQueries({ queryKey: ppk.plan(id) }); void qc.invalidateQueries({ queryKey: ppk.shared(id) });
    if (rented) void qc.invalidateQueries({ queryKey: ppk.read(id) });
  };
  const setPicks = async (picks: PlayersPackPick[], name: string | null = savedTitle) => {
    try { await api.serverPlayersPackSet(id, picks, name); refresh(); }
    catch (e) { toast.error(e, t("servers.playersPack.pickFailed")); }
  };
  const saveTitle = () => { if (title != null && title.trim() !== savedTitle) void setPicks(p?.setup.clientMods ?? [], title.trim()).then(() => setTitle(null)); };
  const readSettings = async () => {
    setReading(true);
    try { await runTask(() => api.rentedPlayersSettings(id), { quiet: true }); refresh(); }
    catch (e) { toast.error(e, t("servers.playersPack.readFailed")); }
    finally { setReading(false); }
  };
  const share = async () => {
    setBusy(true);
    try {
      const r = await runTask<CrucibleShareResult>(() => api.crucibleShareServer(id, savedTitle || null), { quiet: true });
      setResult(r);
      const copied = await copyText(r.pack.code);
      toast.ok(copied ? t("servers.playersPack.codeCopied", { code: r.pack.code }) : t("servers.playersPack.shared"), t("servers.playersPack.versionLine", { number: r.version.number }));
      refresh();
    } catch (e) { toast.error(crucibleError(e, true), t("servers.playersPack.failed")); }
    finally { setBusy(false); }
  };
  const fromServer = p?.mods.filter((m) => m.from === "server") ?? [];
  const forPlayers = p?.mods.filter((m) => m.from === "players") ?? [];
  const picks = p?.setup.clientMods ?? [];
  return (
    <Card title={t("servers.playersPack.title")} sub={t("servers.playersPack.sub")} data-testid="players-pack">
      {plan.error && <Banner tone="warn" title={t("servers.playersPack.title")}>{api.toKilnError(plan.error).message}</Banner>}
      {p && (
        <div className="k-stack" style={{ gap: 12 }}>
          <p className="k-hint" data-testid="players-pack-summary">{t("servers.playersPack.summary", { mods: p.mods.length, files: p.settings.length })}
            {p.gameSettings ? " " + t("servers.playersPack.withGame") : ""}</p>
          {rented && (
            <div className="k-row" style={{ gap: 8, alignItems: "center" }} data-testid="players-pack-rented">
              <span className="k-hint">{read.data ? t("servers.playersPack.rentedRead", { when: fmtTime(read.data.read) }) : t("servers.playersPack.rentedNotRead")}</span>
              <span className="k-spacer" />
              <Button size="s" loading={reading} onClick={() => void readSettings()} data-testid="players-pack-read">{t("servers.playersPack.rentedReadButton")}</Button>
            </div>
          )}
          <label className="k-stack" style={{ gap: 4 }}>
            <span className="kst-h3" style={{ margin: 0 }}>{t("servers.playersPack.nameLabel")}</span>
            <TextInput value={title ?? savedTitle} maxLength={64} placeholder={t("servers.playersPack.namePlaceholder")} data-testid="players-pack-name"
              onChange={(e) => setTitle(e.target.value)} onBlur={saveTitle} onKeyDown={(e) => { if (e.key === "Enter") saveTitle(); }} />
            <span className="k-hint">{t("servers.playersPack.nameHint")}</span>
          </label>
          <section aria-label={t("servers.playersPack.fromServer")} data-testid="players-pack-server">
            <h4 className="kst-h3">{t("servers.playersPack.fromServer")}</h4>
            {fromServer.length ? <ModTiles mods={fromServer} /> : <p className="k-hint">{t("servers.playersPack.noServerMods")}</p>}
          </section>
          <section aria-label={t("servers.playersPack.forPlayers")} data-testid="players-pack-players">
            <div className="k-row" style={{ gap: 8, alignItems: "center" }}>
              <h4 className="kst-h3" style={{ margin: 0 }}>{t("servers.playersPack.forPlayers")}</h4>
              <span className="k-spacer" />
              <Button size="s" icon={<Plus size={14} />} onClick={() => setPicking(true)} data-testid="players-pack-add">{t("servers.playersPack.addMods")}</Button>
            </div>
            <p className="k-hint">{t("servers.playersPack.forPlayersHint")}</p>
            {forPlayers.length > 0 && <ModTiles mods={forPlayers} onRemove={(m) => void setPicks(picks.filter((x) => !(x.kind === m.kind && x.id === m.id)))} />}
          </section>
          {p.leftOut.length > 0 && (
            <Banner tone="warn" title={t("servers.playersPack.leftOutTitle", { count: p.leftOut.length })}>
              <ul data-testid="players-pack-left-out">{p.leftOut.map((m) => <li key={m.kind + ":" + m.id}><b>{m.name ?? m.id}</b> {m.why === "by-hand" ? t("servers.playersPack.whyByHand") : m.why === "layer" ? t("servers.playersPack.whyLayer") : t("servers.playersPack.whyNotInLibrary")}</li>)}</ul>
            </Banner>
          )}
          <details data-testid="players-pack-settings">
            <summary>{t("servers.playersPack.settingsTitle", { count: p.settings.length })}</summary>
            <p className="k-hint">{t("servers.playersPack.settingsHint")}</p>
            <p className="k-hint" data-testid="players-pack-privacy">{t("servers.playersPack.privacyHint")}</p>
            <ul>{p.settings.map((f) => <li key={f.path}><span className="k-mono">{f.path}</span>{f.side === "server" ? <span className="k-hint"> · {t("servers.playersPack.serverOnly")}</span>
              : f.side === "client" ? <span className="k-hint"> · {t("servers.playersPack.playersOnly")}</span> : null}</li>)}</ul>
            {p.settingsLeftOut.length > 0 && (
              <>
                <p className="k-hint">{t("servers.playersPack.settingsLeftOut")}</p>
                <ul data-testid="players-pack-settings-left-out">{p.settingsLeftOut.map((f) => (
                  <li key={f.path + "|" + (f.key ?? "")} data-why={f.why} title={f.detail ?? undefined}>
                    <span className="k-mono">{f.path}{f.key ? " › " + f.key : ""}</span> <span className="k-hint">{leftOutWhy(t, f)}</span>
                  </li>
                ))}</ul>
              </>
            )}
          </details>
          {pack ? (
            <div className="k-stack" style={{ gap: 8 }} data-testid="players-pack-shared">
              {changed && (
                <Banner tone="info" title={t("servers.playersPack.changedTitle")}>
                  {t("crucible.share.updateAsk", { changes: [changeWords(changed), changed.settings ? t("servers.playersPack.settingsChanged") : ""].filter(Boolean).join(", ") })}
                </Banner>
              )}
              <p className="kst-p">{t("servers.playersPack.giveCode", { server: name })}</p>
              <LinkRows url={pack.url} code={pack.code} />
              <div className="k-row" style={{ gap: 8 }}>
                <Button size="s" variant={changed ? "primary" : "secondary"} loading={busy} disabled={!p.mods.length} onClick={() => void share()} data-testid="players-pack-update">{t("servers.playersPack.update")}</Button>
              </div>
            </div>
          ) : (
            <div className="k-row" style={{ gap: 8, alignItems: "center" }}>
              <Button variant="primary" loading={busy} disabled={!p.mods.length} onClick={() => void share()} data-testid="players-pack-share">{t("servers.playersPack.share")}</Button>
              <span className="k-hint">{t("servers.playersPack.shareHint")}</span>
            </div>
          )}
        </div>
      )}
      {picking && p && <PickDialog server={name} onServer={fromServer} picks={picks} onClose={() => setPicking(false)} onSave={(list) => { setPicking(false); void setPicks(list); }} />}
    </Card>
  );
}

function ModTiles({ mods, onRemove }: { mods: PlayersPackPart[]; onRemove?: (m: PlayersPackPart) => void }) {
  const t = useT();
  return (
    <ul className="k-pp-tiles">
      {mods.map((m) => (
        <li key={m.kind + ":" + m.id} className="k-pp-tile" data-testid={"players-pack-mod-" + m.id} title={m.id}>
          <ModIcon kind={m.kind} entry={{ kind: m.kind, id: m.id, version: m.version, hash: m.hash }} />
          <span className="k-pp-name">{m.name ?? m.id} <span className="k-muted">{m.version}</span></span>
          {m.needs === "server" && <span className="k-badge k-tone-idle">{t("servers.playersPack.serverOnly")}</span>}
          {m.needs === "players" && <span className="k-badge k-tone-info">{t("servers.playersPack.playersOnly")}</span>}
          {onRemove && <IconButton size="s" label={t("servers.playersPack.remove", { name: m.name ?? m.id })} icon={<X />} onClick={() => onRemove(m)} />}
        </li>
      ))}
    </ul>
  );
}

/** The Library as cards to tick: the mods players get with the pack beside the server's own. */
function PickDialog({ server, onServer, picks, onClose, onSave }: { server: string; onServer: PlayersPackPart[]; picks: PlayersPackPick[]; onClose: () => void; onSave: (p: PlayersPackPick[]) => void }) {
  const t = useT();
  const lib = useLibrary(null);
  const [q, setQ] = useState("");
  const [sel, setSel] = useState<Set<string>>(() => new Set(picks.map((p) => p.kind + "/" + p.id)));
  const rows = useMemo(() => pickRows(lib.data ?? [], onServer, q), [lib.data, onServer, q]);
  const toggle = (e: LibraryEntry) => setSel((s) => { const n = new Set(s); const k = e.kind + "/" + e.id; if (n.has(k)) n.delete(k); else n.add(k); return n; });
  const save = () => onSave([...sel].map((k) => { const [kind, ...rest] = k.split("/"); return { kind: kind as PlayersPackPick["kind"], id: rest.join("/") }; }));
  return (
    <Modal open onClose={onClose} width={640} title={t("servers.playersPack.pickTitle", { server })}
      footer={<><Button variant="ghost" onClick={onClose}>{t("common.cancel")}</Button>
        <Button variant="primary" onClick={save} data-testid="players-pack-pick-save">{t("servers.playersPack.pickSave", { count: sel.size })}</Button></>}>
      <p className="kst-p">{t("servers.playersPack.pickLead")}</p>
      <WellInput label={t("servers.mods.filter")} value={q} onChange={(e) => setQ(e.target.value)} onClear={() => setQ("")} />
      <ul className="k-pp-pick" data-testid="players-pack-pick">
        {rows.map((e) => {
          const k = e.kind + "/" + e.id;
          const v = e.versions.find((x) => !x.kept) ?? e.versions[0];
          return (
            <li key={k}>
              <label className={"k-pp-pick-row" + (sel.has(k) ? " on" : "")} data-testid={"players-pack-pick-" + e.id}>
                <input type="checkbox" className="k-check" checked={sel.has(k)} onChange={() => toggle(e)} />
                <ModIcon kind={e.kind} entry={v ? { kind: e.kind, id: e.id, version: v.version, hash: v.hash } : null} />
                <span className="k-pp-name">{e.name || e.id} <span className="k-muted">{v?.version}</span></span>
                {clientOnly(e) && <span className="k-badge k-tone-info">{t("servers.playersPack.clientOnly")}</span>}
              </label>
            </li>
          );
        })}
        {!rows.length && <li className="k-hint">{lib.isLoading ? t("servers.mods.reading") : t("servers.playersPack.pickNone")}</li>}
      </ul>
    </Modal>
  );
}
