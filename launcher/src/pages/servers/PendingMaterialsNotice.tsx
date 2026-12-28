// (1.0.0) New building or terrain materials defined while this running local server is up wait for the next start
// (ServerStatus.pendingMaterials, kiln_manage::server::pending_materials): until that restart players with these mods
// may not be able to join. Said plainly at the top of the server's pages with the page's own Restart flow.
import { useQueryClient } from "@tanstack/react-query";
import type { PendingMaterialMod, PendingMaterials } from "../../api/commands";
import { useT } from "../../i18n";
import { Banner, Button } from "../../ui";
import { useServer, useServerStatus } from "./serverApi";
import { runFlow, useServerFlow } from "./serverActions";
import { restartFlow } from "./serverFlows";

/** Display names of the mods with waiting materials (display name, else id), as the server page shows mods elsewhere. */
export function pendingModNames(mods: readonly PendingMaterialMod[]): string {
  return mods.map((m) => m.name?.trim() || m.id).join(", ");
}

export interface PendingMaterialsViewProps {
  pending: PendingMaterials;
  /** an action of this server runs */
  busy: boolean;
  /** a restart of this server is in progress */
  restarting?: boolean;
  onRestart: () => void;
}

/** The notice itself (no data of its own: unit/server-pending-materials.test.tsx). */
export function PendingMaterialsView({ pending, busy, restarting = false, onRestart }: PendingMaterialsViewProps) {
  const t = useT();
  if (pending.count <= 0 || pending.mods.length === 0) return null;
  const mods = pendingModNames(pending.mods);
  return (
    <Banner tone="warn" title={t("servers.pendingMaterials.title")}
      actions={<Button size="s" variant="primary" disabled={busy} loading={restarting} onClick={onRestart}>{t("servers.head.restart")}</Button>}>
      <span data-pending-materials={pending.count}>{t("servers.pendingMaterials.body", { count: pending.count, mods })}</span>
    </Banner>
  );
}

/** The notice for server `id`, while it runs and new building or terrain materials wait for the next start. */
export function PendingMaterialsNotice({ id }: { id: string }) {
  const qc = useQueryClient();
  const st = useServerStatus(id);
  const srv = useServer(id);
  const flow = useServerFlow(id);
  const pending = st.data?.state === "running" ? st.data.pendingMaterials : null;
  if (!pending || pending.count <= 0 || pending.mods.length === 0) return null;
  const name = srv.data?.name ?? id;
  const busy = flow?.state === "running";
  const restarting = busy && flow?.kind === "restart";
  const onRestart = () => void runFlow(qc, id, restartFlow(id, name));
  return <PendingMaterialsView pending={pending} busy={busy} restarting={restarting} onRestart={onRestart} />;
}
