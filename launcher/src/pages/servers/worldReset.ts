// Reset world (0.2.0-dev.32.37, Pawz's ask for modpack testing): the launcher's AdminHost.useWorldReset (api/adminTauri.ts)
// behind the World rules page's "Reset the world" card (admin/pages/WorldResetCard.tsx). One flow, in the server's activity
// like the others: a stop when it runs, then server_world_reset (the world backed up into a tarball the Backups tab lists,
// checked, then deleted: kiln_manage::server::reset), then a start when chosen. The done toast names the backup and offers
// the Backups tab, and Start when the server was not started again. Only for a server whose folder is on this PC: a
// rented server's world is reset from the game host's panel, a remote one's on that machine.
import { useQuery, useQueryClient, type QueryClient } from "@tanstack/react-query";
import { useNavigate } from "react-router-dom";
import * as api from "../../api/commands";
import type { AdminWorldReset } from "../../api/admin";
import { t } from "../../i18n";
import { toast } from "../../ui";
import { isShown, runFlow, useServerFlow, useServerFlows, type FlowSpec } from "./serverActions";
import { startFlow, stepStart, stepStop } from "./serverFlows";
import { rentedGet, rentedOpenPanel, rk } from "./rentedApi";
import { sk, useServer, useServerStatus, type ServerInstanceX } from "./serverApi";

export interface WorldResetOptions {
  id: string;
  name: string;
  /** the server runs (or starts or stops): it is stopped first */
  running: boolean;
  /** start it again afterwards */
  startAfter: boolean;
}

/** The reset as a flow: [stop] -> back up + reset -> [start]. */
export function worldResetFlow(o: WorldResetOptions): FlowSpec<api.WorldReset> {
  return {
    kind: "reset",
    title: t("servers.reset.flowTitle", { name: o.name }),
    steps: [
      ...(o.running ? [stepStop(o.id)] : []),
      { key: "reset", label: t("servers.reset.step"), run: () => api.serverWorldReset(o.id), result: true },
      ...(o.startAfter ? [stepStart(o.id, o.running)] : []),
    ],
    done: t("servers.reset.done"),
    detail: (r) => (r?.backup?.name ? t("servers.reset.detail", { backup: r.backup.name }) : undefined),
  };
}

/** Who resets this server's world: the launcher (its folder is here), the game host's panel, or its own machine. */
export function worldResetKind(s: Pick<ServerInstanceX, "kind" | "dir" | "runner">): AdminWorldReset["kind"] {
  if (s.runner === "rented") return "rented";
  if (s.kind === "remote" || s.runner === "remote" || !s.dir) return "remote";
  return "local";
}

/** A status that is not stopped is one to stop first (a process, a start or a stop under way). */
export const runsNow = (st: api.ServerStatus | undefined) => !!st && (st.state === "running" || st.state === "starting" || st.state === "stopping" || st.pid != null);

/** Runs the reset flow; done: the toast with the backup, Backups, and Start when it was not started again. */
export async function runWorldReset(qc: QueryClient, o: WorldResetOptions, goBackups: () => void): Promise<boolean> {
  const ok = await runFlow(qc, o.id, worldResetFlow(o));
  void qc.invalidateQueries({ queryKey: sk.backups(o.id) });
  const ended = useServerFlows.getState().flows[o.id];
  // a flow no page shows ended with runFlow's own toast (its detail names the backup)
  if (!ok || !ended || !isShown(o.id, ended)) return ok;
  const result = ended.steps.find((s) => s.key === "reset")?.result as api.WorldReset | undefined;
  const actions = [{ label: t("servers.reset.backups"), onClick: goBackups }];
  if (!o.startAfter) actions.unshift({ label: t("servers.reset.start"), onClick: () => void runFlow(qc, o.id, startFlow(o.id, o.name)) });
  toast.ok(t("servers.reset.toast", { name: o.name }), result?.backup?.name ? t("servers.reset.detail", { backup: result.backup.name }) : undefined, { actions });
  return ok;
}

/** AdminHost.useWorldReset: undefined until the server is read. */
export function useWorldReset(serverId: string): AdminWorldReset | undefined {
  const qc = useQueryClient();
  const nav = useNavigate();
  const srv = useServer(serverId);
  const st = useServerStatus(serverId);
  const flow = useServerFlow(serverId);
  const kind = srv.data ? worldResetKind(srv.data) : undefined;
  const info = useQuery({ queryKey: rk.info(serverId), queryFn: () => rentedGet(serverId), enabled: kind === "rented" });
  if (!srv.data || !kind) return undefined;
  const name = srv.data.name || serverId;
  const running = runsNow(st.data);
  const panel = info.data?.spec?.panelUrl ?? null;
  return {
    kind, name, running,
    busy: flow?.state === "running",
    openPanel: panel ? () => void rentedOpenPanel(serverId).catch((e) => toast.error(e)) : undefined,
    reset: ({ startAfter }) => runWorldReset(qc, { id: serverId, name, running, startAfter }, () => nav(`/servers/${encodeURIComponent(serverId)}/backups`)),
  };
}
