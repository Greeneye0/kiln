// (0.2.0-dev.32.17) Kiln is in this server's folder, yet the run that is up never loaded it (ServerStatus.kilnSilent,
// kiln_manage::server::run::kiln_silent_of): Kiln's dinput8.dll writes kiln/logs/proxy.log first thing in every start,
// and this start left none. Said plainly at the top of the server's pages with Repair: stop, install Kiln again (the
// install reads every file back), start again. On Windows the start goes from the desktop when the launcher has the
// "prefer system images" rule (run::spawn_windowless): a possible cause, named only when Windows reports the rule.
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useNavigate } from "react-router-dom";
import * as api from "../../api/commands";
import type { KilnSilent, RuntimeBundle } from "../../api/commands";
import { qk } from "../../api/hooks";
import { useT } from "../../i18n";
import { Banner, Button } from "../../ui";
import { useServer, useServerStatus } from "./serverApi";
import { runFlow, useServerFlow } from "./serverActions";
import { kilnFlow } from "./serverFlows";
import { newestServerBundle, shortKiln } from "./kilnUpdate";

/** The bundle a repair installs: the installed Kiln's own when the launcher has it, else the newest for servers. */
export function repairVersion(installed: string, bundles: RuntimeBundle[] | undefined): string | null {
  const own = (bundles ?? []).find((b) => b.version === installed && b.sides.includes("server"));
  return own?.version ?? newestServerBundle(bundles)?.version ?? null;
}

/** The sentence that says why, when Windows told it (null: only the plain warning). */
export function kilnSilentWhyKey(s: KilnSilent): string | null {
  if (s.serverPrefersSystem32) return "servers.silent.system32";
  if (s.launcherPrefersSystem32) return "servers.silent.launcherSystem32";
  return null;
}

export interface KilnSilentViewProps {
  silent: KilnSilent;
  /** the version Repair installs; null: no runtime for servers (Repair waits) */
  version: string | null;
  /** an action of this server runs */
  busy: boolean;
  onRepair: () => void;
  /** (0.2.0-dev.33.1) Opens the Runtime page (its tab may be hidden): shown when there is no runtime for servers */
  onRuntime?: () => void;
}

/** The warning itself (no data of its own: unit/server-kiln-silent.test.tsx). */
export function KilnSilentView({ silent, version, busy, onRepair, onRuntime }: KilnSilentViewProps) {
  const t = useT();
  const why = kilnSilentWhyKey(silent);
  return (
    <Banner tone="err" title={t("servers.silent.title")}
      actions={<Button size="s" variant="primary" disabled={busy || !version} onClick={onRepair}>{t("servers.silent.repair")}</Button>}>
      <span data-kiln-silent={silent.pid}>{t("servers.silent.body", { version: shortKiln(silent.installed) ?? silent.installed })}</span>
      {why && <>{" "}<span data-kiln-silent-why>{t(why)}</span></>}{" "}
      <span className="k-muted">{version ? t("servers.silent.repairHint", { version: shortKiln(version) ?? version }) : t("servers.silent.noBundle")}</span>
      {!version && onRuntime && <>{" "}<Button size="s" variant="ghost" onClick={onRuntime} data-testid="silent-runtime">{t("servers.goRuntime")}</Button></>}
    </Banner>
  );
}

/** The warning for server `id`, while its status says its run never loaded the Kiln in its folder. */
export function KilnSilentNotice({ id }: { id: string }) {
  const qc = useQueryClient();
  const nav = useNavigate();
  const st = useServerStatus(id);
  const srv = useServer(id);
  const flow = useServerFlow(id);
  const silent = st.data?.kilnSilent;
  const bundles = useQuery({ queryKey: qk.runtimeList, queryFn: api.runtimeList, enabled: !!silent });
  if (!silent) return null;
  const name = srv.data?.name ?? id;
  const version = repairVersion(silent.installed, bundles.data);
  const repair = () => {
    if (!version) return;
    void runFlow<api.InstallResult>(qc, id, kilnFlow({ id, name, version, running: !!st.data?.pid, startAfter: true, from: silent.installed }));
  };
  return <KilnSilentView silent={silent} version={version} busy={flow?.state === "running"} onRepair={repair} onRuntime={() => nav("/runtime")} />;
}
