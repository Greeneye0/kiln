// The modpack consent modal. Play opens it from the refusal banner ("Get modpack") with the
// game's last-server.json. Nothing downloads before the user ticks the box and presses Install: the backend command
// takes the explicit consent flag. https only unless Settings allow http.
// (owner 12-06) The offer usually shows while the game runs: then the install takes the mods and the profile without
// loading it (activate: false, never a file the game holds), and Launch loads it (save backup first) once the game is
// closed. Before, the install failed at its very end with "Close the game first".
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { Download, ShieldAlert } from "lucide-react";
import { useState } from "react";
import * as api from "../../api/commands";
import type { GameId, LastServer, ModpackInstallResult } from "../../api/commands";
import { invalidateGame, qk, useGameStatus, useSettings } from "../../api/hooks";
import { Banner, Button, KeyValue, Modal, Skeleton, Toggle, errorText, fmtBytes, runTask, shortHash, toast } from "../../ui";
import { notifyActivation, notifyActivationOf } from "../../shell/notices";
import { cookBeforePlay, cookingNotice } from "../../shell/cook";
import { rememberLaunch } from "../../shell/play";
import { beginGameFireHold } from "../../shell/gameActive";
import { isAlreadyStarting } from "../../shell/startProgress";
import { useT } from "../../i18n";
// the warning before Play
import { isCanceledStart, launchWithPreflight } from "../../shell/sfiWarnings";

export default function ModpackOffer({ gameId, lastServer, open, onClose }: { gameId: GameId; lastServer: LastServer; open: boolean; onClose: () => void }) {
  const t = useT();
  const qc = useQueryClient();
  const settings = useSettings();
  const status = useGameStatus(gameId);
  const pack = lastServer.modpack;
  const preview = useQuery({ queryKey: ["modpack_inspect", gameId, pack?.sha256], queryFn: () => api.modpackInspect(gameId, null), enabled: open && !!pack, retry: false });
  const [agree, setAgree] = useState(false);
  const [busy, setBusy] = useState(false);
  const [done, setDone] = useState<ModpackInstallResult | null>(null);
  const http = !!pack && /^http:\/\//i.test(pack.url);
  const httpOk = !http || !!settings.data?.allowHttpModpacks;
  const name = lastServer.server.name ?? lastServer.server.id ?? t("servers.modpackOffer.thisServer");
  const install = async () => {
    if (!pack) return;
    setBusy(true);
    try {
      // the game runs: install without loading (Launch loads it once the game is closed)
      const activate = !status.data?.running;
      const r = await runTask<ModpackInstallResult>(
        () => api.modpackInstall(gameId, { source: { url: pack.url, sha256: pack.sha256 }, consent: true, allowHttp: http, activate }),
        { done: t("servers.modpackOffer.installed") },
      );
      setDone(r);
      notifyActivation(r.activation);
      invalidateGame(qc, gameId);
    } catch { /* toasted */ } finally {
      setBusy(false);
    }
  };
  const dismiss = async () => {
    try { if (lastServer.server.id) await api.modpackDismiss(gameId, lastServer.server.id); } catch { /* not important */ }
    qc.invalidateQueries({ queryKey: qk.pending(gameId) });
    onClose();
  };
  // Launch starts the active profile (the modpack's, activated by the install) as Play does: the start is timed from
  // here (launch_begin, so its cook and its boot game-data step are steps of the start's bar), its cook first (which
  // writes the active profile again when it changed, then the boot game-data step for OnBoot mods; shell/cook.ts),
  // then the start. As Play's own start ("launch_play"), so the Play surfaces follow it meanwhile.
  const start = useMutation({
    mutationKey: ["launch_play"],
    mutationFn: async () => {
      const hold = beginGameFireHold(gameId);
      try {
        // installed while the game ran: load it now, after a save backup, as the install would have
        if (done && !done.activation) {
          await api.savesBackup(gameId, null);
          const a = await api.profileActivate(done.profile.id, gameId);
          setDone({ ...done, activation: a });
          invalidateGame(qc, gameId);
        }
        await api.launchBegin(gameId, "profile").catch((e) => { if (isAlreadyStarting(e)) throw e; });
        qc.setQueryData(["launch_progress", gameId], null);
        qc.setQueryData<api.BootState | undefined>(qk.launchState(gameId), (old) => (old ? { ...old, preferSystem32: null } : old));
        void qc.invalidateQueries({ queryKey: ["launch_progress", gameId] });
        await cookBeforePlay(gameId, cookingNotice);
        // the warning before Play, as Play's own start has it
        const r = await launchWithPreflight(gameId, { mode: "profile", profileId: done?.profile.id });
        rememberLaunch(gameId, r.mode);
        return r;
      } finally {
        hold.release();
      }
    },
  });
  const launch = async () => {
    setBusy(true);
    try {
      const r = await start.mutateAsync();
      notifyActivation(r.activation);
      onClose();
    } catch (e) {
      // the start ended before the game existed: the launcher stops timing it (not a start pending from before, which
      // refused this one: 0.2.0-dev.31.13)
      if (!isAlreadyStarting(e)) void api.launchEnd(gameId).catch(() => {});
      // Cancel in the warning before Play: nothing opened, no toast
      if (isCanceledStart(e)) return;
      notifyActivationOf(e);
      toast.error(e, t("servers.modpackOffer.launchFailed"));
    } finally {
      setBusy(false);
    }
  };
  const p = preview.data;
  return (
    <Modal open={open} onClose={onClose} locked={busy} width={620} title={done ? t("servers.modpackOffer.installed") : t("servers.modpackOffer.usesMods", { name })}
      footer={done ? (
        <><Button variant="ghost" onClick={onClose} disabled={busy}>{t("common.close")}</Button><Button variant="molten" loading={busy} onClick={launch}>{t("servers.modpackOffer.launch")}</Button></>
      ) : (
        <><Button variant="ghost" onClick={dismiss} disabled={busy}>{t("servers.modpackOffer.notNow")}</Button>
          <Button icon={<Download size={16} />} variant="primary" disabled={!pack || !agree || !httpOk || !!preview.error} loading={busy} onClick={install}>{t("servers.modpackOffer.downloadInstall")}</Button></>
      )}>
      {done ? (
        <div className="k-stack">
          <KeyValue rows={[
            [t("servers.modpackOffer.profile"), done.profile.name],
            [t("servers.modpackOffer.mods"), t("servers.modpackOffer.newInLibrary", { n: done.imported.length })],
            done.backup && [t("servers.modpackOffer.saveBackup"), done.backup.id],
          ]} />
          <div className="k-hint" data-testid="modpack-offer-hint">{done.activation ? t("servers.modpackOffer.loadedHint", { profile: done.profile.name, name })
            : t("servers.modpackOffer.laterHint", { profile: done.profile.name, name })}</div>
        </div>
      ) : !pack ? (
        <Banner tone="info" title={t("servers.modpackOffer.noPack")}>{t("servers.modpackOffer.noPackText", { name })}</Banner>
      ) : (
        <div className="k-stack">
          {lastServer.outcome === "rejected" && <Banner tone="warn" title={t("servers.modpackOffer.refused")}>{lastServer.switchedOff?.length ? t("servers.modpackOffer.modsMissing") : lastServer.reason ?? t("servers.modpackOffer.modsMissing")}</Banner>}
          <KeyValue rows={[
            [t("servers.modpackOffer.server"), lastServer.server.id ? t("servers.modpackOffer.serverWithId", { name, id: lastServer.server.id }) : name],
            [t("servers.modpackOffer.modpack"), `${pack.name ?? "-"} ${pack.version ?? ""}`],
            [t("servers.modpackOffer.from"), <span className="k-mono">{pack.url}</span>],
            [t("servers.modpackOffer.size"), pack.size != null ? fmtBytes(pack.size) : t("servers.modpackOffer.unknown")],
            ["sha256", <span className="k-mono" data-menu-copy={pack.sha256}>{shortHash(pack.sha256)}</span>],
          ]} />
          {preview.isLoading ? <Skeleton lines={2} /> : preview.error ? <Banner tone="err" title={t("servers.modpackOffer.cannotCheck")}>{errorText(preview.error)}</Banner> : p && (
            <div className="k-hint">
              {p.missing.length ? t("servers.modpackOffer.missingHere", { list: p.missing.map((m) => `${m.name ?? m.id} ${m.version}`).join(", ") }) : t("servers.modpackOffer.allThere")}
              {p.nativeCode && ` ${t("servers.modpackOffer.nativeCode")}`}
            </div>
          )}
          {!httpOk && <Banner tone="err" title={t("servers.modpackOffer.notHttps")}>{t("servers.modpackOffer.notHttpsText")}</Banner>}
          <Banner tone="warn" title={t("servers.modpackOffer.runsCode")}>
            <span className="k-row" style={{ gap: 8 }}><ShieldAlert size={16} />{t("servers.modpackOffer.runsCodeText")}</span>
          </Banner>
          <Toggle checked={agree} onChange={setAgree} label={t("servers.modpackOffer.trust", { name })} />
        </div>
      )}
    </Modal>
  );
}
