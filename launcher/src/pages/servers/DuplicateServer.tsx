// "Duplicate" (1.0.0, requiredfield: a second server to try mods on): the ··· menu of a row in the server list and the
// server's Overview. One dialog: the new server's name, id, folder and port (filled with free ones:
// server_duplicate_plan), and whether its world comes along; then the copy as it runs (server_duplicate,
// kiln_manage::server::duplicate), like the new-server wizard's install. Closing it leaves the copy running, and
// Duplicate opens on it again until it ends. The world is off at first: a test server without it can't be mistaken for
// the real one, and the copy is small.
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useEffect, useState } from "react";
import { useNavigate } from "react-router-dom";
import { create } from "zustand";
import * as api from "../../api/commands";
import { Banner, Button, Field, Modal, NumberInput, PathPicker, Skeleton, TextInput, Toggle, errorText, fmtBytes, toast } from "../../ui";
import { t as tr, useT } from "../../i18n";
import { ABSOLUTE, NAME_MAX_BYTES, Progress, SERVER_ID, nameFits, utf8Bytes } from "./NewServerWizard";
import { useServers, type ServerInstanceX } from "./serverApi";
import { cancelStep, retryFlow, runFlow, useServerFlows, type FlowSpec } from "./serverActions";
import "./servers-list.css";

interface DuplicateStore {
  /** the server the dialog is open for */
  from: ServerInstanceX | null;
  /** the copy whose flow the dialog shows (null: the form) */
  flowId: string | null;
  open: (from: ServerInstanceX) => void;
  close: () => void;
}

export const useDuplicate = create<DuplicateStore>((set, get) => ({
  from: null,
  flowId: null,
  open: (from) => {
    const id = get().flowId;
    set({ from, flowId: id && useServerFlows.getState().flows[id]?.state === "running" ? id : null });
  },
  close: () => set({ from: null }),
}));

/** A server this PC has the files of can be copied. */
export const canDuplicate = (s: ServerInstanceX | undefined) =>
  !!s?.dir && s.kind !== "remote" && (s.runner === undefined || s.runner === "kilnctl" || s.runner === "steam" || s.runner === "windows");

/** "Lab (copy)", cut so it fits where the backend counts bytes. */
export function copyName(name: string, t: (key: string, vars: { name: string }) => string): string {
  let base = name;
  while (base && utf8Bytes(t("servers.duplicate.copyName", { name: base })) > NAME_MAX_BYTES) base = [...base].slice(0, -1).join("").trimEnd();
  return t("servers.duplicate.copyName", { name: base });
}

function duplicateFlow(spec: api.DuplicateSpec): FlowSpec<api.Duplicated> {
  return {
    kind: "duplicate",
    title: tr("servers.duplicate.flowTitle", { name: spec.name }),
    steps: [{ key: "duplicate", label: spec.withWorld ? tr("servers.duplicate.stepWorld") : tr("servers.duplicate.step"), cancel: "cancel", run: () => api.serverDuplicate(spec) }],
    done: tr("servers.duplicate.done", { name: spec.name }),
  };
}

export function DuplicateServer() {
  const from = useDuplicate((s) => s.from);
  return from ? <Dialog key={from.id} from={from} /> : null;
}

function Dialog({ from }: { from: ServerInstanceX }) {
  const t = useT();
  const qc = useQueryClient();
  const nav = useNavigate();
  const { flowId, close } = useDuplicate();
  const flow = useServerFlows((s) => (flowId ? s.flows[flowId] : undefined));
  const servers = useServers().data ?? [];
  const plan = useQuery({ queryKey: ["server_duplicate_plan", from.id], queryFn: () => api.serverDuplicatePlan(from.id), enabled: !flow, retry: false, staleTime: 0, gcTime: 0, refetchOnWindowFocus: false });
  const [spec, setSpec] = useState<api.DuplicateSpec | null>(null);
  useEffect(() => {
    const p = plan.data;
    if (p) setSpec((s) => s ?? { from: from.id, id: p.id, name: copyName(from.name, t), dir: p.dir, port: p.port, withWorld: false });
    // eslint-disable-next-line react-hooks/exhaustive-deps -- fills the form once
  }, [plan.data]);
  // the form comes after the dialog, which had only its buttons to give the focus to (ui/Modal.tsx)
  const filled = !!spec;
  useEffect(() => { if (filled) document.getElementById("dup-name")?.focus(); }, [filled]);
  const set = (p: Partial<api.DuplicateSpec>) => setSpec((s) => s && { ...s, ...p });

  if (flow) {
    const result = flow.steps[0]?.result as api.Duplicated | undefined;
    const openCopy = () => { close(); nav(`/servers/${encodeURIComponent(flow.serverId)}/overview`); };
    return (
      <Modal open onClose={close} title={flow.title} width={660} footer={
        flow.state === "running" ? <>
          <span className="k-wiz-foot-note">{t("servers.duplicate.keepsGoing")}</span>
          <Button variant="ghost" onClick={() => cancelStep(flow.serverId).catch((e) => toast.error(e))}>{t("servers.duplicate.cancel")}</Button>
          <Button onClick={close}>{t("common.close")}</Button>
        </> : flow.state === "done" ? <>
          <Button variant="ghost" onClick={close}>{t("common.close")}</Button>
          <Button variant="primary" onClick={openCopy}>{t("servers.wizard.open")}</Button>
        </> : <>
          <Button variant="ghost" onClick={close}>{t("common.close")}</Button>
          <Button onClick={() => useDuplicate.setState({ flowId: null })}>{t("common.back")}</Button>
          <Button variant="primary" onClick={() => void retryFlow(qc, flow.serverId)}>{t("servers.activity.tryAgain")}</Button>
        </>}>
        <Progress flow={flow} halfMade={false} onRuntime={close} />
        {(flow.state === "failed" || flow.state === "canceled") && <p className="k-muted">{t("servers.duplicate.nothingLeft", { name: from.name })}</p>}
        {result && <Result r={result} />}
      </Modal>
    );
  }

  const p = plan.data;
  const idTaken = spec && servers.find((s) => s.id === spec.id);
  const portUser = spec && servers.find((s) => s.kind !== "remote" && (s.port === spec.port || s.queryPort === spec.port));
  const portOk = !!spec && Number.isInteger(spec.port) && spec.port >= 1024 && spec.port <= 65535;
  const idOk = !!spec && SERVER_ID.test(spec.id), dirOk = !!spec && ABSOLUTE.test(spec.dir), nameOk = !!spec && nameFits(spec.name);
  const nameLong = !!spec && utf8Bytes(spec.name.trim()) > NAME_MAX_BYTES;
  const ok = !!p && nameOk && idOk && !idTaken && dirOk && portOk && !portUser;
  const need = p ? p.bytes + (spec?.withWorld ? p.worldBytes : 0) : 0;
  const run = () => {
    if (!spec || !ok) return;
    const s = { ...spec, name: spec.name.trim() };
    useDuplicate.setState({ flowId: s.id });
    void runFlow(qc, s.id, duplicateFlow(s));
  };
  return (
    <Modal open onClose={close} title={t("servers.duplicate.title", { name: from.name })} width={660}
      footer={<>
        <Button variant="ghost" onClick={close}>{t("common.cancel")}</Button>
        <Button variant="primary" onClick={run} disabled={!ok}>{t("servers.duplicate.action")}</Button>
      </>}>
      {plan.error ? <Banner tone="err" title={t("servers.duplicate.cant")}>{errorText(plan.error)}</Banner> : !p || !spec ? <Skeleton lines={4} /> : (
        <div className="k-wiz-form">
          <p className="full k-wiz-result">{t("servers.duplicate.intro")}</p>
          <Field label={t("servers.list.name")} htmlFor="dup-name" error={nameLong ? t("servers.wizard.nameLongBytes") : undefined}>
            <TextInput id="dup-name" data-autofocus value={spec.name} invalid={nameLong} onChange={(e) => set({ name: e.target.value })} />
          </Field>
          <Field label={t("servers.list.id")} htmlFor="dup-id" error={spec.id && !idOk ? t("servers.list.idBad") : idTaken ? t("servers.wizard.idTaken", { name: idTaken.name }) : undefined}>
            <TextInput id="dup-id" mono value={spec.id} invalid={!idOk || !!idTaken} onChange={(e) => set({ id: e.target.value })} />
          </Field>
          <div className="full">
            <Field label={t("servers.list.folder")} htmlFor="dup-dir" hint={t("servers.duplicate.folderHint")} error={spec.dir && !dirOk ? t("servers.wizard.folderBad") : undefined}>
              <PathPicker id="dup-dir" value={spec.dir} onChange={(dir: string) => set({ dir: dir.trim() })} directory />
            </Field>
          </div>
          <Field label={t("servers.list.port")} htmlFor="dup-port" hint={t("servers.list.portHint")}
            error={!portOk ? t("servers.wizard.portBad") : portUser ? t("servers.duplicate.portTaken", { name: portUser.name }) : undefined}>
            <NumberInput id="dup-port" integer value={spec.port} invalid={!portOk || !!portUser} onCommit={(port) => set({ port })} style={{ maxWidth: 130 }} />
          </Field>
          <div className="full">
            <Toggle checked={spec.withWorld} disabled={!p.worldBytes} onChange={(withWorld) => set({ withWorld })} label={t("servers.duplicate.world")}
              hint={!p.worldBytes ? t("servers.duplicate.noWorld") : p.running ? t("servers.duplicate.worldRunning") : t("servers.duplicate.worldHint")} />
          </div>
          <p className={"full k-wiz-result " + (p.free != null && need > p.free ? "k-tone-warn" : "k-muted")} data-testid="duplicate-room">
            {p.free == null ? t("servers.duplicate.size", { size: fmtBytes(need) })
              : need > p.free ? t("servers.duplicate.sizeTight", { size: fmtBytes(need), free: fmtBytes(p.free) })
              : t("servers.duplicate.sizeFree", { size: fmtBytes(need), free: fmtBytes(p.free) })}
          </p>
        </div>
      )}
    </Modal>
  );
}

/** What is different on the copy: new passwords, and what stayed behind, by name. */
function Result({ r }: { r: api.Duplicated }) {
  const t = useT();
  return (
    <div className="k-stack" style={{ gap: 8 }} data-testid="duplicate-result">
      {r.warnings.map((w) => <Banner key={w} tone="warn">{w}</Banner>)}
      {r.shared && <p className="k-wiz-result k-muted">{t("servers.duplicate.shared")}</p>}
      {!!r.newPasswords.length && <p className="k-wiz-result">{t("servers.duplicate.passwords")}</p>}
      {!!r.leftOut.length && <details>
        <summary>{t("servers.duplicate.leftOut", { count: r.leftOut.length })}</summary>
        <ul className="k-mono" style={{ overflowWrap: "anywhere", fontSize: 14 }}>{r.leftOut.map((x) => <li key={x}>{x}</li>)}</ul>
      </details>}
    </div>
  );
}
