// /servers/:id/configs: the server's mod configs. While it runs: live, through Kiln.Admin (each change checked by Kiln
// and applied at once, except entries marked Restart). While it is stopped: the files (comments kept), applied at the
// next start. (0.2.0-dev.32.25) `?mod=<id>` (the Mods page's "Open its settings"): that mod's file first.
// (0.2.0-dev.32.37) "Locked for players": which mod settings players have to take from the server (`?view=locks` opens it
// first); live it is AdminConfigsPage's second view, stopped it is ServerConfigLocks, built from the files.
// (since 1.0) "Open config folder": ConfigEditor has it for the files; the live page gets the same button here, for a server
// on this PC: it names the server, and config_open_folder works out its kiln/config and refuses one on another machine.
import { useState } from "react";
import { useParams, useSearchParams } from "react-router-dom";
import AdminConfigsPage from "../../admin/pages/AdminConfigsPage";
import { ConfigEditor, ConfigFolderButton } from "../../components/ConfigEditor";
import { Page, PageHeader, Segmented } from "../../ui";
import { useServer, useServerStatus } from "./serverApi";
import { useT } from "../../i18n";
import { ServerConfigLocks } from "./ServerConfigLocks";
import { isRemote } from "./serverAddMods";

export default function ServerConfigsPage() {
  const t = useT();
  const { id = "" } = useParams();
  const st = useServerStatus(id);
  const srv = useServer(id).data;
  const local = !!srv?.dir && !isRemote(srv);  // a remote server's record can name a folder too: the other machine's
  const [params] = useSearchParams();
  const mod = params.get("mod") ?? undefined;
  const first = params.get("view") === "locks" ? "locks" : "settings";
  const [view, setView] = useState<"settings" | "locks">(first);
  if (st.data?.state === "running") return (
    <AdminConfigsPage initial={mod} view={first}
      actions={local ? <ConfigFolderButton target={{ server: id }} /> : undefined} />
  );
  return (
    <Page>
      <PageHeader title={t("servers.configs.title")} sub={view === "locks" ? t("admin.locks.subStopped") : t("servers.configs.sub")}
        actions={<Segmented aria-label={t("admin.locks.view")} value={view} onChange={setView}
          options={[{ id: "settings", label: t("admin.locks.tabSettings") }, { id: "locks", label: t("admin.locks.tabLocks") }]} />} />
      {view === "locks" ? <ServerConfigLocks id={id} /> : <ConfigEditor target={{ server: id }} initial={mod} />}
    </Page>
  );
}
