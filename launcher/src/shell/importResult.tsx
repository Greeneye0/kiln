// What a drop (or an import) did, in words a player reads: the names that were added, what was left out and why, and
// what was not needed. The toast keeps a single left-out reason inline (Toast clamps tall details with "Show all"), and
// "Details" opens the whole list. kiln_manage::library::ImportReport has `skipped` (a reason, no final period: what
// happened and, when the player has to do something, what) and `notes` (information: a loader the package carries,
// which Kiln does not need).
import { useQueryClient } from "@tanstack/react-query";
import { useState } from "react";
import { create } from "zustand";
import * as api from "../api/commands";
import type { GameInstall, ImportReport, LibraryRef } from "../api/commands";
import { qk, useProfiles } from "../api/hooks";
import { Button, Field, Modal, TextInput, toast } from "../ui";
import { importReason } from "../ui/format";
import { formatLocale, t, useT } from "../i18n";
import { outsideText, SHARE_AUTHOR_URL } from "./outsideMods";

/** A reason or note as a sentence: one final period (the backend writes none). */
export function sentence(s: string): string {
  const x = s.trim();
  return !x || /[.!?。！？…][\s)"'”’」』）】»]*$/.test(x) ? x : `${x}.`;
}

/** The file or folder name of a path (a zip entry shows as `<zip>/<entry>`). */
export function baseName(path: string): string {
  const trimmed = path.trim();
  return trimmed.split(/[\\/]/).map((part) => part.trim()).filter(Boolean).pop() ?? trimmed;
}

/** "Night Owl", "Night Owl and Dawn Lamp", "3 mods". */
export function names(m: string[]): string {
  return m.length === 1 ? m[0] : m.length === 2 ? t("shell.importResult.namesTwo", { a: m[0], b: m[1] }) : t("shell.importResult.namesMany", { count: m.length });
}

export interface ImportSummary {
  /** Everything the import took (new or already in the Library), by name. */
  taken: string[];
  /** Left out, with why. */
  left: { file: string; why: string }[];
  /** Not needed, as sentences. */
  notes: string[];
  /** What changes the game outside Kiln, by name (taken all the same); absent: none, or an add kept by an older launcher. */
  outside?: string[];
}

function visibleNotes(notes: readonly string[]): string[] {
  return notes.map((n) => n.trim()).filter(Boolean);
}

function hasDetails(s: ImportSummary): boolean {
  return s.left.length > 0 || visibleNotes(s.notes).length > 0 || !!s.outside?.length;
}

export function summarize(r: ImportReport): ImportSummary {
  const nameOf = (x: LibraryRef) => r.names?.[`${x.kind}/${x.id}`]?.trim() || x.id;
  return {
    taken: [...r.imported, ...r.existing].map(nameOf),
    left: r.skipped.map((s) => ({ file: baseName(s.path), why: sentence(importReason(s.reason)) })),
    notes: visibleNotes((r.notes ?? []).map((n) => sentence(n.text))),
    ...(r.outside?.length ? { outside: r.outside } : {}),
  };
}

/** Toast detail for what was left out or not needed, or undefined when nothing was. Keeps a single left-out item's full
 *  reason inline so long remedies are never hidden behind "X was left out." (Toast clamps long details with "Show all",
 *  and "Details" opens the whole list). */
export function leftOutLine(s: ImportSummary): string | undefined {
  const rest = skippedLine(s);
  // the warning about a mod that changes the game outside Kiln comes first: it is the one to read
  return s.outside?.length ? [outsideText(s.outside), rest].filter(Boolean).join(" ") : rest;
}

/** [leftOutLine] without the warning. */
export function skippedLine(s: ImportSummary): string | undefined {
  if (s.left.length === 1) {
    const file = s.left[0].file.trim();
    const why = s.left[0].why.trim();
    if (why) return file ? t("shell.importResult.fileWhy", { file, why }) : why;
    if (file) return t("shell.importResult.fileLeftOut", { file });
    return t("shell.importResult.nLeftOut", { count: 1 });
  }
  if (s.left.length > 1) return t("shell.importResult.filesLeftOut", { count: s.left.length });
  const notes = visibleNotes(s.notes);
  if (notes.length === 1) return notes[0];
  if (notes.length > 1) return t("shell.importResult.notNeededCount", { count: notes.length });
  return undefined;
}

export interface DetailsData {
  /** "Added to My mods", "Imported": what the first list is. */
  heading: string;
  summary: ImportSummary;
  /** Why the mods are not in a profile, when they are not. */
  libraryOnly?: string | null;
}

export const useImportDetails = create<{ open: DetailsData | null }>(() => ({ open: null }));
export const showImportDetails = (d: DetailsData) => useImportDetails.setState({ open: d });

// ---- the last adds, to read again after their toast is gone (inbox 42: the toast went before it was read) ----

/** One add as "Last adds" lists it: its details and when it finished. */
export interface RecentAdd extends DetailsData {
  /** ISO time. */
  when: string;
}

const RECENT_KEY = "kiln.recentAdds";
const RECENT_MAX = 10;

function isRecentAdd(x: unknown): x is RecentAdd {
  if (!x || typeof x !== "object") return false;
  const r = x as Partial<RecentAdd>;
  if (typeof r.when !== "string" || typeof r.heading !== "string" || !r.summary || typeof r.summary !== "object") return false;
  const s = r.summary as Partial<ImportSummary>;
  return Array.isArray(s.taken) && Array.isArray(s.left) && Array.isArray(s.notes)
    && s.taken.every((item) => typeof item === "string")
    && s.left.every((item) => !!item && typeof item === "object" && typeof item.file === "string" && typeof item.why === "string")
    && s.notes.every((item) => typeof item === "string")
    && (s.outside === undefined || (Array.isArray(s.outside) && s.outside.every((item) => typeof item === "string")));
}

export function loadRecent(): RecentAdd[] {
  try {
    const v = JSON.parse(localStorage.getItem(RECENT_KEY) ?? "[]") as unknown;
    return Array.isArray(v) ? v.filter(isRecentAdd).slice(0, RECENT_MAX) : [];
  } catch { return []; }
}

/** The last adds of this launcher, newest first, kept across restarts (localStorage). */
export const useRecentAdds = create<{ adds: RecentAdd[] }>(() => ({ adds: loadRecent() }));

/** Keeps `d` as the newest of the last adds. */
export function rememberAdd(d: DetailsData) {
  const adds = [{ ...d, when: new Date().toISOString() }, ...useRecentAdds.getState().adds].slice(0, RECENT_MAX);
  useRecentAdds.setState({ adds });
  try { localStorage.setItem(RECENT_KEY, JSON.stringify(adds)); } catch { /* full or unavailable: kept for this window only */ }
}

/** The toast action that opens the details; only when there is something to read. The add is kept for "Last adds"
 *  either way: every add's toast is made through here. */
export function detailsAction(d: DetailsData): { label: string; onClick: () => void }[] {
  rememberAdd(d);
  return hasDetails(d.summary) ? [{ label: t("shell.importResult.details"), onClick: () => showImportDetails(d) }] : [];
}

/** Toast options for an add's toast: one with something left out or not needed stays until the player closes it (a toast
 *  with actions went after 8 s, before its reasons were read: inbox 42). */
export function staysIfDetails(d: DetailsData): { ms?: number } {
  return hasDetails(d.summary) ? { ms: 0 } : {};
}

/** "Last adds" for the main list's bar: what the last adds took, left out and did not need, with each one's details.
 *  Nothing while there were none. */
export function RecentAddsButton() {
  const t = useT();
  const adds = useRecentAdds((s) => s.adds);
  const [open, setOpen] = useState(false);
  if (!adds.length) return null;
  const when = (iso: string) => {
    const at = new Date(iso);
    return Number.isNaN(at.getTime()) ? iso : at.toLocaleString(formatLocale());
  };
  return (
    <>
      <button type="button" className="k-link" onClick={() => setOpen(true)} title={t("shell.importResult.lastAddsTip")}>
        {t("shell.importResult.lastAdds")}
      </button>
      <Modal open={open} onClose={() => setOpen(false)} title={t("shell.importResult.lastAdds")} width={640} footer={<Button onClick={() => setOpen(false)}>{t("common.done")}</Button>}>
        <div className="k-stack" style={{ minWidth: 0, overflowWrap: "anywhere" }}>
          <p className="k-hint">{t("shell.importResult.lastAddsHint", { count: RECENT_MAX })}</p>
          {adds.map((a, i) => {
            const label = a.summary.taken.length ? t("shell.importResult.headingList", { heading: a.heading, list: a.summary.taken.join(", ") }) : a.heading;
            const noteCount = visibleNotes(a.summary.notes).length;
            return (
              <div key={`${a.when}-${i}`} className="k-list-item" style={{ flexWrap: "wrap", alignItems: "baseline", rowGap: 2, padding: "6px 8px" }}>
                <span className="k-muted">{when(a.when)}</span>
                <span style={{ flex: "1 1 180px", minWidth: 0 }} className="k-ellipsis" title={label}>
                  {label}
                </span>
                {(a.summary.left.length > 0 || noteCount > 0) && (
                  <span className="k-hint">
                    {[a.summary.left.length ? t("shell.importResult.nLeftOut", { count: a.summary.left.length }) : "", noteCount ? t("shell.importResult.nNotNeeded", { count: noteCount }) : ""].filter(Boolean).join(", ")}
                  </span>
                )}
                <Button variant="ghost" onClick={() => { setOpen(false); showImportDetails(a); }}>{t("shell.importResult.details")}</Button>
              </div>
            );
          })}
        </div>
      </Modal>
    </>
  );
}

/** The details of an import: what was taken, what was left out and why, what was not needed. Mounted once in the shell. */
export function ImportDetails() {
  const d = useImportDetails((s) => s.open);
  const close = () => useImportDetails.setState({ open: null });
  return <ImportDetailsModal data={d} onClose={close} />;
}

export function ImportDetailsModal({ data, onClose }: { data: DetailsData | null; onClose: () => void }) {
  const t = useT();
  const notes = data ? visibleNotes(data.summary.notes) : [];
  return (
    <Modal open={!!data} onClose={onClose} title={t("shell.importResult.whatAdded")} width={560} footer={<Button onClick={onClose}>{t("common.ok")}</Button>}>
      {data && (
        <div className="k-stack" style={{ minWidth: 0, overflowWrap: "anywhere" }}>
          <div style={{ minWidth: 0 }}>
            <div className="k-hint">{data.heading}</div>
            {data.summary.taken.length ? <div style={{ overflowWrap: "anywhere" }}>{data.summary.taken.join(", ")}</div> : <div className="k-muted">{t("shell.importResult.nothing")}</div>}
          </div>
          {data.libraryOnly?.trim() && <span className="k-hint" style={{ overflowWrap: "anywhere" }}>{sentence(data.libraryOnly)}</span>}
          {!!data.summary.outside?.length && (
            <div className="k-stack" style={{ gap: 4, minWidth: 0 }} data-testid="import-outside">
              <div className="k-hint k-tone-warn">{t("shell.outside.mark")}</div>
              <span style={{ minWidth: 0, overflowWrap: "anywhere" }}>{outsideText(data.summary.outside)}</span>
              <button type="button" className="k-link" style={{ alignSelf: "flex-start" }} onClick={() => void api.appOpenUrl(SHARE_AUTHOR_URL).catch((e) => toast.error(e))}>
                {t("shell.outside.ask")}
              </button>
            </div>
          )}
          {data.summary.left.length > 0 && (
            <div className="k-stack" style={{ gap: 4, minWidth: 0 }}>
              <div className="k-hint">{t("shell.importResult.leftOut")}</div>
              {data.summary.left.map((l, i) => {
                const file = l.file.trim();
                const why = l.why.trim();
                return (
                  <div key={`${l.file}-${i}`} className="k-list-item" style={{ flexWrap: "wrap", alignItems: "baseline", rowGap: 2, padding: "6px 8px" }}>
                    {file && <span className="k-mono" style={{ minWidth: 0, maxWidth: "100%", overflowWrap: "anywhere" }} title={file}>{file}</span>}
                    {why && <span className="k-muted" style={{ flexBasis: "100%", minWidth: 0, overflowWrap: "anywhere" }}>{why}</span>}
                    {!file && !why && <span className="k-muted">{t("shell.importResult.nLeftOut", { count: 1 })}</span>}
                  </div>
                );
              })}
            </div>
          )}
          {notes.length > 0 && (
            <div className="k-stack" style={{ gap: 4, minWidth: 0 }}>
              <div className="k-hint">{t("shell.importResult.notNeeded")}</div>
              {notes.map((n, i) => <span key={`${n}-${i}`} className="k-muted" style={{ minWidth: 0, overflowWrap: "anywhere" }}>{n}</span>)}
            </div>
          )}
        </div>
      )}
    </Modal>
  );
}

// ---- a drop that only reached the Library: which profile should take it? ----

export interface PendingProfile {
  game: GameInstall;
  entries: LibraryRef[];
  /** What the mods are called, for the toast. */
  label: string;
  /** Called with the report of the add that followed (the shell's refresh and Undo toast). */
  onAdded: (r: api.AddReport, game: GameInstall) => void;
}

export const usePickProfile = create<{ pending: PendingProfile | null }>(() => ({ pending: null }));

/** "Which profile?": the launcher's profiles, when the drop could not know, and "New profile…" (an empty one, named
 *  here, that takes the mods). Mounted once in the shell. */
export function PickProfile() {
  const t = useT();
  const qc = useQueryClient();
  const pending = usePickProfile((s) => s.pending);
  const profiles = useProfiles();
  const [naming, setNaming] = useState(false);
  const [name, setName] = useState("");
  const [busy, setBusy] = useState(false);
  const close = () => { usePickProfile.setState({ pending: null }); setNaming(false); setName(""); };
  const list = profiles.data ?? [];
  /** Adds the drop to profile `id`; the dialog (and the drop it holds) stays until that worked. */
  const add = async (id: string): Promise<boolean> => {
    if (!pending) return false;
    const p = pending;
    try {
      const r = await api.libraryAddToProfile(p.game.id, id, p.entries);
      close();
      p.onAdded(r, p.game);
      return true;
    } catch (e) { toast.error(e, t("shell.catalogInstall.notAdded")); return false; }
  };
  const pick = async (id: string) => {
    if (busy) return;
    setBusy(true);
    try { await add(id); } finally { setBusy(false); }
  };
  const create = async () => {
    if (!pending || !name.trim() || busy) return;
    setBusy(true);
    try {
      let made: api.Profile;
      try { made = await api.profileCreate(name.trim(), null); } catch (e) { toast.error(e, t("shell.importResult.noProfileMade")); return; }
      await qc.invalidateQueries({ queryKey: qk.profiles });
      if (!(await add(made.id))) {
        // the profile exists, the mods are in the Library: back to the list, where it is now, to try again
        setNaming(false);
        setName("");
        toast.info(t("shell.importResult.madeWithout", { profile: made.name, label: pending.label }), t("shell.importResult.madeWithoutDetail", { profile: made.name, label: pending.label }));
      }
    } finally { setBusy(false); }
  };
  return (
    <Modal open={!!pending} onClose={close} locked={busy} title={t("shell.importResult.whichProfile")} width={440}
      footer={naming
        ? <><Button variant="ghost" onClick={() => setNaming(false)} disabled={busy}>{t("common.back")}</Button><Button variant="primary" disabled={!name.trim()} loading={busy} onClick={() => void create()}>{t("shell.importResult.makeAndAdd")}</Button></>
        : <Button variant="ghost" onClick={close}>{t("shell.importResult.notNow")}</Button>}>
      {pending && (naming ? (
        <Field label={t("shell.importResult.newName")} hint={t("shell.importResult.newNameHint", { label: pending.label })} htmlFor="pick-new-profile">
          <TextInput id="pick-new-profile" data-autofocus value={name} onChange={(e) => setName(e.target.value)}
            onKeyDown={(e) => { if (e.key === "Enter") void create(); }} />
        </Field>
      ) : (
        <div className="k-stack">
          <span className="k-hint">{t("shell.importResult.inListOff", { label: pending.label })}</span>
          {profiles.isLoading ? null : list.map((p) => (
            <button key={p.id} type="button" className="k-menu-item" disabled={busy} onClick={() => void pick(p.id)}>
              <span>{p.name}</span>
              {pending.game && p.active.includes(pending.game.id) && <span className="k-muted"> {t("shell.importResult.loaded")}</span>}
            </button>
          ))}
          {!profiles.isLoading && <button type="button" className="k-menu-item" onClick={() => setNaming(true)}>{t("shell.importResult.newProfile")}</button>}
        </div>
      ))}
    </Modal>
  );
}
