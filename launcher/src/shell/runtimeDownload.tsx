// The Kiln runtime a direct launcher downloads (src-tauri/src/pair.rs): it is in the bundle list from the start, with
// `pending` until it is there, so every install offers it like any other bundle and downloads it first. Here: what its
// download is, in words, and the list read again when a download lands, stops or fails.
import { useQueryClient } from "@tanstack/react-query";
import { useEffect } from "react";
import type { RuntimeBundle } from "../api/commands";
import { qk } from "../api/hooks";
import { useT } from "../i18n";
import { fmtBytes, useTasks } from "../ui";

/** The stage of any task while it downloads the runtime (an install, a server's install, the download by itself after a
 *  launcher update, whose kind this is too), and the one after it. */
const DOWNLOADING = "runtime_download";
const STAGES: readonly string[] = [DOWNLOADING, "runtime_install"];

/** Reads the bundle list again when a download's state changes; true while one runs. */
export function useRuntimeDownload(): boolean {
  const qc = useQueryClient();
  // a string that changes with the stage and the end only: not at each progress report
  const at = useTasks((s) => {
    const id = s.order.find((i) => STAGES.includes(s.tasks[i].stage ?? ""));
    return id ? `${id} ${s.tasks[id].stage} ${s.tasks[id].state}` : "";
  });
  useEffect(() => { if (at) void qc.invalidateQueries({ queryKey: qk.runtimeList }); }, [at, qc]);
  return at.endsWith(`${DOWNLOADING} running`);
}

/** "78 MB to download", for a bundle that is not there yet; nothing for one that is. */
export function DownloadSize({ bundle, className = "k-hint" }: { bundle: RuntimeBundle; className?: string }) {
  const t = useT();
  const p = bundle.pending;
  if (!p) return null;
  return (
    <span className={className} data-testid="runtime-download-size">
      {p.arrived > 0 ? t("runtime.download.left", { left: fmtBytes(Math.max(0, p.size - p.arrived)), size: fmtBytes(p.size) }) : t("runtime.download.size", { size: fmtBytes(p.size) })}
      {p.state === "different" && <> {t("runtime.download.again")}</>}
    </span>
  );
}
