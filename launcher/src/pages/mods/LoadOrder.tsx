// /mods/order: every mod that is on, of every kind, in the order a start brings them up (docs/kiln/architecture.md
// "Boot", native-mods.md "Phases"): native mods in the proxy (dllmain), when Kiln starts (early), the plugins (Kiln's
// own and the ones that run other loaders' mods, each starting its own), native mods after them (boot), Kiln mods at
// the main menu in the order Kiln resolves, then what starts with the player's own world. Then what is on but will not
// load, and what is off. A client or a server side. Native order inside a phase is set on Native and DLLs.
import { useQuery } from "@tanstack/react-query";
import { useEffect, useRef, useState, type ReactNode } from "react";
import { MoreHorizontal } from "lucide-react";
import { Link, useNavigate } from "react-router-dom";
import * as api from "../../api/commands";
import type { ModKind, NativePhase, ResolvePreview, RunSide } from "../../api/commands";
import { qk, useActiveProfile, useGame } from "../../api/hooks";
import { KIND_NAME, KIND_PLUGIN, KIND_SHORT, KIND_TONE, MOD_KINDS, NOT_RUNNING_KINDS } from "../../api/kinds";
import { IconSwitch, ModIcon, iconRef } from "../../shell/modIcons";
import { crossEngineNames, fromGameFolder, isCrossEngineSameName, rowBaseLabel, rowKind, rowLabel, type ModRow } from "../../shell/mods";
import { useMods } from "../../shell/useMods";
import { Badge, Button, Menu, Segmented, Skeleton, errorText, toast } from "../../ui";
import { ProfileAside, useActivation, useOpenSettings } from "../profiles/ProfileLayout";
import { rich, t, useT } from "../../i18n";

interface Step { id: string; title: string; hint: string; rows: { row: ModRow; num?: number; note?: string; tag?: "placedByKiln" | "gameFolder" }[]; groups?: { kind: ModKind; rows: ModRow[] }[] }

/** English loader names for the copied plain-text mod list (shared in bug reports across locales). */
const LOADER_LABEL: Record<ModKind, string> = {
  kiln: "Kiln", native: "Native", plugin: "Plugin", emf: "EMF", eml: "EML", xhl: "XHL",
  shroudforge: "ShroudForge", set: "SET", greeneye: "Greeneye", flame: "Flame",
  shroudtopia: "Shroudtopia", enshwick: "Enshwick", shroudlink: "shroudlink", ember: "Ember", dllmod: "ModLoader",
};

const STEP_LABEL = (id: string, side: RunSide): string => {
  switch (id) {
    case "dllmain": return "In the proxy, before Kiln";
    case "early": return "As Kiln starts";
    case "plugins": return "Kiln's plugins";
    case "boot": return "After the plugins";
    case "menu": return side === "client" ? "At the main menu" : "When the server world starts";
    case "world": return side === "client" ? "With your world" : "At the first world";
    case "folder": return "From the game folder";
    default: return id;
  }
};

const oneLine = (s: string | null | undefined): string => (s ?? "").replace(/[\r\n]+/g, " ").trim();

function whyNotLoading(r: ModRow, preview: ResolvePreview | null): string {
  const rej = r.kind === "kiln" ? preview?.kiln.rejected.find((x) => x.id === r.id) : undefined;
  const natRej = r.kind === "native" ? preview?.native.find((n) => n.id === r.id)?.reason ?? undefined : undefined;
  return rej?.reason ?? natRej ?? r.note?.title ?? r.wontRun ?? r.note?.text ?? "";
}

function formatModLine(r: ModRow, status: string, num?: number, shared: ReadonlySet<string> = new Set()): string {
  const prefix = num !== undefined ? `${num}. ` : "- ";
  const rawVer = oneLine(r.version);
  const ver = rawVer ? ` ${rawVer}` : "";
  const kind = r.kind ?? r.found?.kind ?? null;
  const loader = kind ? ` [${LOADER_LABEL[kind] ?? kind}]` : "";
  const name = oneLine(r.name) || oneLine(r.id);
  const idTag = isCrossEngineSameName(r, shared) && oneLine(r.id) ? ` (${oneLine(r.id)})` : "";
  return `${prefix}${name}${idTag}${ver}${loader} (${status})`;
}

export interface ModListFormatOptions {
  profileName?: string | null;
  side: RunSide;
  rows: ModRow[];
  preview: ResolvePreview | null;
}

/** Plain-text mod list in exact load order, suitable for pasting into bug reports for mod authors. */
export function formatModList({ profileName, side, rows, preview }: ModListFormatOptions): string {
  const { steps: list, notLoading, off } = steps(rows, preview, side);
  if (!list.length && !notLoading.length && !off.length) return "";
  const shared = crossEngineNames(rows);
  const name = oneLine(profileName);
  const blocks: string[] = [name ? `Profile: ${name} (${side})` : `Mod list (${side})`];
  for (const s of list) {
    const lines: string[] = [`${STEP_LABEL(s.id, side)}:`];
    for (const x of s.rows) {
      const status = x.tag === "placedByKiln" ? "enabled, placed by Kiln" : x.tag === "gameFolder" ? "enabled, game folder" : "enabled";
      lines.push(formatModLine(x.row, status, x.num, shared));
    }
    for (const g of s.groups ?? []) {
      for (const r of g.rows) lines.push(formatModLine(r, "enabled", undefined, shared));
    }
    blocks.push(lines.join("\n"));
  }
  if (notLoading.length) {
    const lines = ["On, but not loading:"];
    for (const r of notLoading) {
      const why = oneLine(whyNotLoading(r, preview));
      lines.push(formatModLine(r, why ? `enabled, not loading: ${why}` : "enabled, not loading", undefined, shared));
    }
    blocks.push(lines.join("\n"));
  }
  if (off.length) {
    const lines = ["Off:"];
    for (const r of off) lines.push(formatModLine(r, "disabled", undefined, shared));
    blocks.push(lines.join("\n"));
  }
  return `${blocks.join("\n\n")}\n`;
}

/** Copies the formatted load order to the clipboard and reports the result via toast. */
export async function copyLoadOrder(
  text: string,
  count: number,
  write?: ((s: string) => Promise<void>) | null,
): Promise<boolean> {
  if (!text) return false;
  try {
    const writer = write === undefined
      ? (typeof navigator !== "undefined" && typeof navigator.clipboard?.writeText === "function"
          ? (s: string) => navigator.clipboard.writeText(s)
          : null)
      : write;
    if (!writer) throw new Error(t("mods.order.noClipboard"));
    await writer(text);
    toast.ok(t("mods.order.copiedTitle"), t("mods.order.copiedDetail", { count }));
    return true;
  } catch (e) {
    toast.error(e, t("mods.order.copyFailed"));
    return false;
  }
}

function engineHint(kind: ModKind): string | undefined {
  switch (kind) {
    case "xhl": return t("mods.order.hintXhl");
    case "ember": return t("mods.order.hintEmber");
    default: return undefined;
  }
}

/** The steps of a start for one side, from the preview and the rows of the main list. */
export function steps(rows: ModRow[], preview: ResolvePreview | null, side: RunSide): { steps: Step[]; notLoading: ModRow[]; off: ModRow[] } {
  const on = rows.filter((r) => r.on && !r.found);
  const nat = (ph: NativePhase) => (preview?.native ?? []).filter((n) => n.phase === ph && n.enabled && !n.reason)
    .map((n) => on.find((r) => r.kind === "native" && r.id === n.id)).filter((r): r is ModRow => !!r);
  const kiln = (preview?.kiln.order ?? []).map((id) => on.find((r) => r.kind === "kiln" && r.id === id)).filter((r): r is ModRow => !!r);
  const world = (preview?.withWorld ?? []).map((id) => on.find((r) => r.kind === "kiln" && r.id === id)).filter((r): r is ModRow => !!r);
  const engines = MOD_KINDS.filter((k) => k !== "kiln" && k !== "native").map((kind) => ({ kind, rows: on.filter((r) => r.kind === kind && !r.wontRun && !NOT_RUNNING_KINDS.includes(kind)) }))
    .filter((g) => g.rows.length);
  // packages Kiln places in the game folder, which the game loads itself (no Kiln phase)
  const kilnPlaced = (preview?.native ?? []).filter(fromGameFolder)
    .map((n) => on.find((r) => r.kind === "native" && r.id === n.id)).filter((r): r is ModRow => !!r);
  const placed = new Set([...nat("dllmain"), ...nat("early"), ...nat("boot"), ...nat("world"), ...kiln, ...world, ...engines.flatMap((g) => g.rows), ...kilnPlaced]);
  const notLoading = on.filter((r) => !placed.has(r) && (!!preview || (r.kind !== "kiln" && r.kind !== "native")));
  const numbered = (list: ModRow[]) => list.map((row, i) => ({ row, num: i + 1 }));
  const s: Step[] = [
    { id: "dllmain", title: t("mods.order.dllmainTitle"), hint: t("mods.order.dllmainHint"), rows: numbered(nat("dllmain")) },
    { id: "early", title: t("mods.order.earlyTitle"), hint: t("mods.order.earlyHint"), rows: numbered(nat("early")) },
    { id: "plugins", title: t("mods.order.pluginsTitle"), hint: t("mods.order.pluginsHint"), rows: [], groups: engines },
    { id: "boot", title: t("mods.order.bootTitle"), hint: t("mods.order.bootHint"), rows: numbered(nat("boot")) },
    { id: "menu", title: side === "client" ? t("mods.order.menuTitleClient") : t("mods.order.menuTitleServer"), hint: t("mods.order.menuHint"), rows: numbered(kiln) },
    { id: "world", title: side === "client" ? t("mods.order.worldTitleClient") : t("mods.order.worldTitleServer"), hint: side === "client" ? t("mods.order.worldHintClient") : t("mods.order.worldHintServer"),
      rows: [...world.map((row) => ({ row })), ...numbered(nat("world"))] },
    { id: "folder", title: t("mods.order.folderTitle"), hint: t("mods.order.folderHint"),
      rows: [
        ...kilnPlaced.map((row) => ({ row, note: t("mods.order.placedByKiln"), tag: "placedByKiln" as const })),
        ...rows.filter((r) => r.found?.state === "loads").map((row) => ({ row, note: t("mods.order.gameFolder"), tag: "gameFolder" as const })),
      ] },
  ];
  return { steps: s.filter((x) => x.rows.length || x.groups?.length), notLoading, off: rows.filter((r) => !r.on && !r.found) };
}

export default function LoadOrder() {
  const t = useT();
  const { game } = useGame();
  const nav = useNavigate();
  const mods = useMods(game);
  const active = useActiveProfile(game?.id);
  const [side, setSide] = useState<RunSide>("client");
  const [copied, setCopied] = useState(false);
  const copiedTimer = useRef<ReturnType<typeof setTimeout> | null>(null);
  const copyGen = useRef(0);
  const act = useActivation();
  const openSettings = useOpenSettings();
  const pid = mods.profileId;
  const preview = useQuery({ queryKey: qk.resolve(pid ?? "", side, game?.id ?? null), queryFn: () => api.profileResolve(pid!, side, game?.id ?? null), enabled: !!pid });
  useEffect(() => {
    copyGen.current += 1;
    setCopied(false);
    if (copiedTimer.current) {
      clearTimeout(copiedTimer.current);
      copiedTimer.current = null;
    }
    return () => {
      copyGen.current += 1;
      if (copiedTimer.current) {
        clearTimeout(copiedTimer.current);
        copiedTimer.current = null;
      }
    };
  }, [pid, side, game?.id]);
  if (!game) return null;
  if (mods.loading) return <Skeleton lines={6} />;
  // where the game reads Kiln mods from (profile::render): players look for them in the game folder and find nothing
  const asideHint = (active.data?.pathMode ?? game.pathMode) === "copy" ? t("mods.order.asideHintCopy") : t("mods.order.asideHintLibrary");
  const { steps: list, notLoading, off } = steps(mods.rows, preview.data ?? null, side);
  const why = (r: ModRow) => whyNotLoading(r, preview.data ?? null);
  // "Kiln plugins" or "<kind> mods", ", by <plugin>" when a plugin runs them, then the engine's note
  const groupLine = (kind: ModKind): ReactNode => {
    const name = kind === "plugin" ? t("mods.order.kilnPlugins") : t("mods.order.kindMods", { kind: KIND_NAME[kind] });
    const plugin = KIND_PLUGIN[kind];
    const label = plugin ? rich("mods.order.byPlugin", { group: name, plugin: <span className="k-mono">{plugin}</span> }) : name;
    const hint = engineHint(kind);
    return hint ? rich("mods.order.withHint", { group: <>{label}</>, hint }) : label;
  };
  const loads = list.reduce((n, s) => n + s.rows.length + (s.groups ?? []).reduce((m, g) => m + g.rows.length, 0), 0);
  const total = loads + notLoading.length + off.length;
  const handleCopy = async () => {
    const gen = ++copyGen.current;
    const text = formatModList({ profileName: mods.profile?.name, side, rows: mods.rows, preview: preview.data ?? null });
    if (await copyLoadOrder(text, total)) {
      if (gen !== copyGen.current) return;
      setCopied(true);
      if (copiedTimer.current) clearTimeout(copiedTimer.current);
      copiedTimer.current = setTimeout(() => {
        setCopied(false);
        copiedTimer.current = null;
      }, 2000);
    }
  };
  const sharedNames = crossEngineNames(mods.rows);
  const row = (r: ModRow, num?: number, note?: string): ReactNode => {
    const label = rowLabel(r, sharedNames);
    const duplicateKind = isCrossEngineSameName(r, sharedNames) ? rowKind(r) : null;
    return (
      <li key={r.key} className={"k-mod k-order-mod" + (r.on ? " on" : "")} data-kind={r.kind ?? undefined}>
        <span className="k-order-n" aria-hidden>{num ?? ""}</span>
        {r.found ? <span className="k-mod-switch found" title={t("mods.list.inGameFolder")}><ModIcon kind={r.kind ?? r.found.kind ?? null} entry={iconRef(r.kind, r.lib, r.entry)} folderIcon={r.folderIcon} /></span>
          : <IconSwitch kind={r.kind} entry={iconRef(r.kind, r.lib, r.entry)} on={r.on} name={label} onChange={(v) => mods.toggle(r, v)} />}
        <span className="k-mod-text">
          <span className="k-mod-name" title={duplicateKind ? label : r.id}>
            {duplicateKind ? rich("companions.sameName", {
              name: <span className="k-mod-name-label">{rowBaseLabel(r)}</span>,
              engine: <span className="k-mod-disambig">{KIND_SHORT[duplicateKind]}</span>,
              id: <span className="k-mod-disambig k-mono">{r.id}</span>,
            }) : label}
          </span>
          {note && <span className="k-mod-note"><span title={note}>{note}</span></span>}
        </span>
        <span className="k-mod-kind">{r.kind && <Badge tone={KIND_TONE[r.kind]} title={KIND_NAME[r.kind]}>{KIND_SHORT[r.kind]}</Badge>}</span>
        <span className="k-mono k-mod-ver">{r.version ?? ""}</span>
        <Menu label={t("mods.list.moreFor", { name: label })} icon={<MoreHorizontal />} size="s" items={[
          ...(r.found ? [] : [{ label: r.on ? t("mods.list.switchOff") : t("mods.list.switchOn"), onSelect: () => mods.toggle(r, !r.on) }]),
          ...(r.kind === "native" ? [{ label: t("mods.order.orderInPhase"), onSelect: () => nav("/mods/native") }] : []),
          { label: t("mods.order.showInList"), onSelect: () => nav("/") },
        ]} />
        {num !== undefined && <span className="k-sr-only">{t("mods.order.loadsNum", { num })}</span>}
      </li>
    );
  };
  return (
    <>
      {preview.data?.warnings.map((w) => <p key={w} className="k-hint k-tone-warn">{w}</p>)}
      <div className="k-scroll k-stack" style={{ gap: 14, paddingBottom: 20 }}>
        <ol className="k-order-steps" aria-label={side === "client" ? t("mods.order.onClient") : t("mods.order.onServer")}>
          {list.map((s) => (
            <li key={s.id} className="k-order-step">
              <div className="k-order-step-head"><span className="k-order-step-title">{s.title}</span><span className="k-hint">{s.hint}</span></div>
              {s.rows.length > 0 && <ul className="k-mods-list k-order-list" aria-label={s.title}>{s.rows.map((x) => row(x.row, x.num, x.note))}</ul>}
              {s.groups?.map((g) => (
                <div key={g.kind} className="k-order-group">
                  <span className="k-hint">{groupLine(g.kind)}</span>
                  <ul className="k-mods-list k-order-list" aria-label={t("mods.order.kindMods", { kind: KIND_SHORT[g.kind] })}>{g.rows.map((r) => row(r))}</ul>
                </div>
              ))}
            </li>
          ))}
        </ol>
        {notLoading.length > 0 && (
          <section className="k-order-step" aria-label={t("mods.order.notLoadingTitle")}>
            <div className="k-order-step-head"><span className="k-order-step-title">{t("mods.order.notLoadingTitle")}</span><span className="k-hint">{t("mods.order.notLoadingHint")}</span></div>
            <ul className="k-mods-list k-order-list">{notLoading.map((r) => row(r, undefined, why(r)))}</ul>
          </section>
        )}
        {off.length > 0 && (
          <section className="k-order-step" aria-label={t("mods.order.offTitle")}>
            <div className="k-order-step-head"><span className="k-order-step-title">{t("mods.order.offTitle")}</span><span className="k-hint">{t("mods.order.offHint")}</span></div>
            <ul className="k-mods-list k-order-list">{off.map((r) => row(r))}</ul>
          </section>
        )}
        {!list.length && !notLoading.length && !off.length && <p className="k-hint">{t("mods.order.noMods")} <Link className="k-link" to="/">{t("mods.allMods")}</Link></p>}
      </div>
      <ProfileAside>
        <span className="k-label" style={{ fontSize: 16 }}>{t("mods.order.loadOrderFor")}</span>
        <div style={{ marginTop: -10 }}>
          <Segmented variant="side" aria-label={t("mods.order.loadOrderFor")} value={side} onChange={setSide} options={[{ id: "client", label: t("mods.order.client") }, { id: "server", label: t("mods.order.server") }]} />
        </div>
        {preview.isLoading ? <Skeleton lines={2} /> : preview.error ? <p className="k-error-text">{errorText(preview.error)}</p> : (
          <p style={{ fontSize: 19, lineHeight: 1.28, color: "var(--k-head)" }}>
            {side === "client" ? t("mods.order.loadsClient", { count: loads }) : t("mods.order.loadsServer", { count: loads })}{notLoading.length ? ` ${t("mods.order.notLoadingCount", { count: notLoading.length })}` : ""}
          </p>
        )}
        <p className="k-hint" style={{ fontSize: 16 }}>{asideHint}</p>
        <div className="k-row" style={{ gap: 8, flexWrap: "wrap" }}>
          <Button data-testid="copy-mod-list" disabled={!total || preview.isLoading || !!preview.error} onClick={() => void handleCopy()}>
            {copied ? t("mods.order.copied") : t("mods.order.copyModList")}
          </Button>
        </div>
        <div className="k-row" style={{ marginTop: "auto", gap: 8, flexWrap: "wrap" }}>
          {act.button}
          <Button onClick={openSettings}>{t("mods.foldersAndNotes")}</Button>
        </div>
      </ProfileAside>
    </>
  );
}
