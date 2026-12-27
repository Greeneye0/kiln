// Putting a pack on a server (pack::install_server), shared by Pack Studio's "Put on a server" and (0.2.0-dev.32.37,
// Pawz) a Crucible code put on a server from its Mods page: the preview of what goes on and what comes off, then the asks
// (taking off a mod that changes skill costs, adding one that changes characters, replacing a copy put there by hand,
// stopping a running server) before the backend changes anything; the result toast has Undo for the mods that came off.
import type { QueryClient } from "@tanstack/react-query";
import { useNavigate } from "react-router-dom";
import { toKilnError, type PackServerInstallPlan, type PackServerInstallResult, type ServerExactOptions, type TaskId } from "../../api/commands";
import { confirm } from "../../admin/ui";
import { kilnOld, kilnOldIn } from "../../crucible/KilnOld";
import { t, useT } from "../../i18n";
import { Banner, Button, runTask, toast, undoAction } from "../../ui";
import { EffectBadges, askFirst } from "./ServerModsPanes";
import { LeftOutBanner } from "./ServerModsDrop";
import { entryKey as addEntryKey, leftOutOf, type LeftOutPart } from "./serverAddMods";
import { askOf, joinAsk } from "./serverModsModel";
import { undoRemoval } from "./serverModsFlows";
import { runFlow } from "./serverActions";
import { stepStart, stepStop } from "./serverFlows";

/** The pack needs a newer Kiln than the server is known to have: the backend refuses it, so Put on the server stays off. */
export const serverKilnOld = (p: PackServerInstallPlan | null | undefined): boolean => p?.kiln.ok === false;

/** The Kiln the pack needs and the one the server has, when they don't fit or that is not known. Update Kiln opens the
 *  server's page, which has its Kiln update. */
function ServerKilnNote({ kiln, blocked, server, onLeave, testid }: { kiln: PackServerInstallPlan["kiln"]; blocked?: boolean; server: string; onLeave: () => void; testid: string }) {
  const t = useT();
  const nav = useNavigate();
  if (kiln.ok) return null;
  const needs = kilnOld({ needs: kiln.needs, ok: false });
  const has = !kiln.has ? t("studio.serverPack.kilnNone") : kiln.ok === null ? t("studio.serverPack.kilnUnknown") : t("studio.serverPack.kilnHas", { version: kiln.has.split("+")[0] });
  const text = needs + " " + has;
  if (kiln.ok === null) return <p className={"k-hint" + (blocked ? " k-tone-err" : "")} role={blocked ? "alert" : undefined} data-testid={testid + "-kiln-unknown"}>{text}</p>;
  return (
    <div data-testid={testid + "-kiln-old"}>
      <Banner tone="err" title={t("crucible.preview.kilnOldTitle")}
        actions={<Button size="s" onClick={() => { onLeave(); nav(`/servers/${encodeURIComponent(server)}/overview`); }}>{t("crucible.preview.updateKiln")}</Button>}>{text}</Banner>
    </div>
  );
}

/** What goes on and comes off the server, the Kiln it needs, the skill-cost warning and the running note (`testid`
 *  prefixes the parts; `kilnBlocked`: the pack waits although the server's Kiln is not known). */
export function PackPlanPreview({ plan: p, kilnBlocked, server, onLeave, testid }: { plan: PackServerInstallPlan; kilnBlocked?: boolean; server: string; onLeave: () => void; testid: string }) {
  const t = useT();
  const warned = p.remove.filter((m) => m.effects?.skillCosts?.length);
  const leftOut: LeftOutPart[] = [
    ...(p.refused ?? []).map((i): LeftOutPart => ({ key: addEntryKey(i.entry), name: i.name, reason: i.reason ?? null, source: "refused" })),
    ...(p.leftOut ?? []).map((id): LeftOutPart => ({ key: `kind:${id}`, name: id, reason: t("studio.serverPack.leftOutKind"), source: "refused" })),
    ...(p.notNeeded ?? []).map((i): LeftOutPart => ({ key: `client:${addEntryKey(i.entry)}`, name: i.name, reason: i.reason ?? t("studio.serverPack.leftOutClient"), source: "refused" })),
    ...leftOutOf({ items: [], skipped: [], packSkipped: p.packSkipped }),
  ];
  return (
    <div className="k-stack" style={{ gap: 8, marginTop: 8 }} data-testid={testid + "-preview"}>
      <ServerKilnNote kiln={p.kiln} blocked={kilnBlocked} server={server} onLeave={onLeave} testid={testid} />
      {p.add.length > 0 && (
        <div data-testid={testid + "-on"}>
          <h4 className="kst-h3">{t("studio.serverPack.goesOn")}</h4>
          <ul>{p.add.map((i) => <li key={i.entry.kind + ":" + i.entry.id}>{i.name} <span className="kst-dim">{i.entry.version}</span> <EffectBadges changesCharacters={i.effects?.changesCharacters} changesCharactersIn={i.effects?.changesCharactersIn} world={i.effects?.changesWorldOnly} /></li>)}</ul>
        </div>
      )}
      {p.remove.length > 0 && (
        <div data-testid={testid + "-off"}>
          <h4 className="kst-h3">{t("studio.serverPack.comesOff")}</h4>
          <ul>{p.remove.map((m) => (
            <li key={m.kind + ":" + m.folder} data-warn={m.effects?.skillCosts?.length ? "skill-costs" : undefined}>
              {m.name || m.id} {m.version && <span className="kst-dim">{m.version}</span>} <EffectBadges skillCosts={m.effects?.skillCosts} />
            </li>
          ))}</ul>
          <p className="kst-p kst-dim">{t("studio.serverPack.offNote")}</p>
        </div>
      )}
      <LeftOutBanner title={t("studio.serverPack.leftOutTitle", { count: leftOut.length })} parts={leftOut} testid={testid + "-left-out"} />
      {warned.length > 0 && <Banner tone="warn" title={t("servers.mods.ask.costsTitle", { name: warned.map((m) => m.name || m.id).join(", ") })}>{t("servers.mods.ask.costsText")}</Banner>}
      {p.running && <Banner tone="info" title={t("studio.serverPack.runningTitle")}>{t("studio.serverPack.running")}</Banner>}
    </div>
  );
}

export interface PutPackOptions {
  qc: QueryClient;
  server: { id: string; name: string };
  /** the preview's plan (null: none read; the backend still asks) */
  plan: PackServerInstallPlan | null | undefined;
  /** starts the install task with the player's answers */
  install: (answers: ServerExactOptions) => Promise<TaskId>;
  /** the done toast's title */
  done: string;
  /** the error toast's title */
  failed: string;
  /** a running server's flow: its title and step label */
  flowTitle: string;
  stepLabel: string;
  /** the dialog closes (before a flow; after a direct install) */
  close: () => void;
}

/** The result toast: what came off (Undo), what stayed, the notes. */
function doneToast(o: PutPackOptions, r: PackServerInstallResult) {
  const removed = (r.removed ?? []).map((m) => m.name || m.id);
  const detail = [removed.length ? t("studio.serverPack.removed", { names: removed.join(", ") }) : "",
    r.kept?.length ? t("studio.serverPack.kept", { names: r.kept.join(", ") }) : "", ...(r.notes ?? [])].filter(Boolean).join(" ");
  const backup = r.backup;
  const actions = backup ? [undoAction(() => void undoRemoval({ id: o.server.id, name: o.server.name, qc: o.qc, running: false }, backup), t("servers.mods.undo"))] : [];
  toast.ok(o.done, detail || (r.modpack?.file ?? undefined), backup ? { ms: 20_000, actions } : {});
}

/** Asks what the plan needs, then puts the pack on: a running server as one flow (stop, put on, start again), a stopped
 *  one as a task (a change of the server's mods since the preview: the backend's ask, then once more). Resolves false
 *  when the player said no, or it failed (toasted). */
export async function putPack(o: PutPackOptions): Promise<boolean> {
  const p = o.plan;
  const answers: ServerExactOptions = {};
  if (p) {
    // taking off a mod that changes skill costs costs players the levels they bought at its prices: keeping it is the main choice
    const costs = p.remove.filter((m) => m.effects?.skillCosts?.length);
    if (costs.length) {
      const names = costs.map((m) => m.name || m.id).join(", ");
      const a = await askFirst({ what: "remove", server: o.server.name, others: 1, keepLabel: t("studio.serverPack.keep", { names }),
        ask: { byHand: [], skillCosts: costs.map((m) => ({ id: m.id, name: m.name || m.id, where: m.effects?.skillCosts ?? [] })), changesCharacters: [] } });
      if (!a) return false;
      if (a === "keep") answers.keep = costs.map((m) => ({ kind: m.kind, folder: m.folder }));
      else answers.skillCosts = true;
    }
    const chars = p.add.filter((i) => i.effects?.changesCharacters);
    const byHand = p.add.filter((i) => i.byHand);
    if (chars.length || byHand.length) {
      const a = await askFirst({ what: "add", server: o.server.name, others: 0, ask: { byHand: byHand.map((i) => i.name), skillCosts: [],
        changesCharacters: chars.map((i) => joinAsk(i.entry.id, i.name, i.effects ?? {})) } });
      if (a !== "yes") return false;
      answers.changesCharacters = chars.length > 0;
      answers.replaceByHand = byHand.length > 0;
    }
  }
  if (p?.running) {
    // a stop disconnects the players: asked first
    if (!(await confirm({ title: t("studio.serverPack.stopTitle", { server: o.server.name }), body: t("studio.serverPack.stopText"), ok: t("studio.serverPack.stopGo") }))) return false;
    o.close();
    return runFlow(o.qc, o.server.id, {
      kind: "mods", title: o.flowTitle, done: o.done,
      steps: [stepStop(o.server.id), { key: "pack", label: o.stepLabel, run: () => o.install(answers), result: true, phase: "updating" }, stepStart(o.server.id, true)],
      after: (r: unknown) => doneToast(o, r as PackServerInstallResult),
    });
  }
  try {
    let r: PackServerInstallResult;
    try {
      r = await runTask<PackServerInstallResult>(() => o.install(answers), { quiet: true });
    } catch (e) {
      // the server's mods changed since the preview: the backend asks for what it found
      const more = askOf(e);
      if (!more) throw e;
      const a = await askFirst({ what: more.skillCosts.length ? "remove" : "add", server: o.server.name, ask: more, others: 0 });
      if (a !== "yes") return false;
      r = await runTask<PackServerInstallResult>(() => o.install({ ...answers, skillCosts: true, changesCharacters: true, replaceByHand: true }), { quiet: true });
    }
    doneToast(o, r);
    o.close();
    return true;
  } catch (e) {
    const old = kilnOldIn(e);
    toast.error(old ? { ...toKilnError(e), message: old } : e, o.failed);
    return false;
  } finally {
    void o.qc.invalidateQueries({ queryKey: ["server_mods", o.server.id] });
  }
}
