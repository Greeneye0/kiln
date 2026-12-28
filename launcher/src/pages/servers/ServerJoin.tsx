// "Join at" (1.0.0, Goose): what a player types into the game's Join > Dedicated server > Search by IPv4 for a server
// on this PC. The addresses come from kiln_manage::server::join (this PC, the home network, VPNs marked); the launcher
// asks no outside service for the address the internet sees, so one sentence says what friends from outside need.
import { Copy } from "lucide-react";
import { useQuery } from "@tanstack/react-query";
import * as api from "../../api/commands";
import { IconButton, errorText } from "../../ui";
import { useT } from "../../i18n";
import { sk } from "./serverApi";
import { copyText } from "./ServerFolder";

export function ServerJoin({ id, running }: { id: string; running: boolean }) {
  const t = useT();
  // an adapter can come and go (Wi-Fi, a VPN): read again now and then
  const q = useQuery({ queryKey: sk.join(id), queryFn: () => api.serverJoin(id), refetchInterval: 30_000, retry: false });
  const j = q.data;
  if (!j) return q.error ? <p className="k-muted k-sjoin-error">{t("servers.join.unread", { reason: errorText(q.error) })}</p> : null;
  // an adapter's name only where it tells two apart
  const several = (kind: api.ServerJoinKind) => j.addresses.filter((a) => a.kind === kind).length > 1;
  const isPublic = j.addresses.some((a) => a.kind === "public");
  return (
    <section className="k-sjoin" aria-label={t("servers.join.title")} data-testid="server-join">
      <div className="k-section-title">{t("servers.join.title")}</div>
      <dl>
        {j.addresses.map((a) => (
          <div key={a.address} data-kind={a.kind}>
            <dt>{t(`servers.join.kind.${a.kind}`)}{a.adapter && (a.kind === "vpn" || several(a.kind)) && <small> ({a.adapter})</small>}</dt>
            <dd><span className="k-mono">{a.address}</span>
              <IconButton size="s" label={t("servers.join.copyAddress", { address: a.address })} icon={<Copy />} onClick={() => void copyText(a.address, t("servers.join.copied"))} /></dd>
          </div>
        ))}
        <div data-kind="port">
          <dt>{t("servers.join.port")}</dt>
          <dd><span className="k-mono">{j.port}</span>
            <IconButton size="s" label={t("servers.join.copyPort", { port: String(j.port) })} icon={<Copy />} onClick={() => void copyText(String(j.port), t("servers.join.portCopied"))} /></dd>
        </div>
      </dl>
      <p>{t("servers.join.how")}{!running && <> {t("servers.join.stopped")}</>}</p>
      {j.only ? <p>{t("servers.join.only", { address: j.only })}</p>
        : <p>{isPublic ? t("servers.join.outsidePublic", { port: String(j.port) }) : t("servers.join.outside", { port: String(j.port) })}</p>}
    </section>
  );
}
