// (0.2.0-dev.32.14) A server process runs from this server's folder that the launcher cannot plainly call its own run
// (ServerStatus.stillRunning, kiln_manage::server::adopt): started outside the launcher or by an older one, another
// process in the place of the run it started, or one with rights this launcher does not have (Windows: started by a
// launcher run as administrator). Said plainly at the top of the server's pages, with Stop (the normal stop: a clean
// stop first) and Keep running (it is this server's run from then on, and the notice goes). Never a silent block.
import { useQueryClient } from "@tanstack/react-query";
import { useState } from "react";
import * as api from "../../api/commands";
import type { StillRunning } from "../../api/commands";
import { acceptStatus } from "../../api/hooks";
import { formatLocale, useT } from "../../i18n";
import { Banner, Button, toast } from "../../ui";
import { sk, useServer, useServerStatus } from "./serverApi";
import { useServerFlow } from "./serverActions";
import { stopServer } from "./serverFlows";

const WHY = ["noRecord", "otherProcess", "rights", "hidden"] as const;

/** The sentence for `why` (an unknown one from a newer backend reads as noRecord's). */
export function stillRunningKey(why: string): string {
  return `servers.still.${(WHY as readonly string[]).includes(why) ? why : "noRecord"}`;
}

export interface StillRunningViewProps {
  still: StillRunning;
  /** a stop or another action of this server runs */
  busy: boolean;
  onStop: () => void;
  onKeep: () => void;
}

/** The notice itself (no data of its own: unit/server-still-running.test.tsx). */
export function StillRunningView({ still, busy, onStop, onKeep }: StillRunningViewProps) {
  const t = useT();
  const started = still.started ? new Date(still.started) : null;
  const when = started && !Number.isNaN(started.getTime()) ? started.toLocaleString(formatLocale(), { dateStyle: "medium", timeStyle: "short" }) : null;
  return (
    <Banner tone="warn" title={t("servers.still.title")}
      actions={<>
        <Button size="s" variant="primary" disabled={busy} onClick={onStop}>{t("servers.head.stop")}</Button>
        <Button size="s" disabled={busy} onClick={onKeep}>{t("servers.still.keep")}</Button>
      </>}>
      <span data-still-why={still.why}>{t(stillRunningKey(still.why))}</span>{" "}
      <span className="k-muted">{when ? t("servers.still.processStarted", { pid: still.pid, time: when }) : t("servers.still.process", { pid: still.pid })}</span>
    </Banner>
  );
}

/** The notice for server `id`, while its status says a process runs that is not plainly its run. */
export function StillRunningNotice({ id }: { id: string }) {
  const t = useT();
  const qc = useQueryClient();
  const st = useServerStatus(id);
  const srv = useServer(id);
  const flow = useServerFlow(id);
  const [keeping, setKeeping] = useState(false);
  const still = st.data?.stillRunning;
  if (!still) return null;
  const name = srv.data?.name ?? id;
  const busy = keeping || flow?.state === "running";
  const keep = async () => {
    setKeeping(true);
    try {
      acceptStatus(qc, sk.status(id), await api.serverKeepRunning(id, still.pid));
    } catch (e) {
      toast.error(e, t("servers.still.keepFailed"));
      void qc.invalidateQueries({ queryKey: sk.status(id) });
    } finally {
      setKeeping(false);
    }
  };
  return <StillRunningView still={still} busy={busy} onStop={() => void stopServer(qc, id, name)} onKeep={() => void keep()} />;
}
