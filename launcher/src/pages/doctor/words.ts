// A Kiln Doctor finding's words in the player's language: the Doctor page and the quick check before Play
// (components/SfiWarningDialog.tsx) say the same thing.
import type { DoctorFinding } from "../../api/commands";
import { hasKey, type TFunction } from "../../i18n";
import { fmtTime } from "../../ui/format";

/** The kiln-files finding's case: another DLL at dinput8.dll, files missing, files changed, or both. */
export function kilnFilesCase(f: DoctorFinding): "foreign" | "missing" | "changed" | "both" {
  if (f.args.proxy) return "foreign";
  if (Number(f.args.missing ?? 0) === 0) return "changed";
  return Number(f.args.changed ?? 0) > 0 ? "both" : "missing";
}

/** The finding's words in the player's language (the backend's English when this launcher has no words for it). */
export function doctorWords(t: TFunction, f: DoctorFinding): { title: string; text: string } {
  const words = findingWords(t, f);
  const note = toolkitNote(t, f);
  // the backend's English (no words here) already ends with the note
  return note && words.text !== f.text ? { title: words.title, text: `${words.text} ${note}` } : words;
}

/** What the Embervale Toolkit adds to the game-data finding (kiln_manage doctor::toolkit): that it is there, and that
 *  it is the likely writer of the changed files, or writes them too. */
function toolkitNote(t: TFunction, f: DoctorFinding): string {
  const a = f.args;
  const key = (k: string) => (hasKey(`doctor.finding.embervale-toolkit.${k}`) ? t(`doctor.finding.embervale-toolkit.${k}`, a) : "");
  if (!a.toolkit) return "";
  return [key(a.toolkit === "probably" ? "hereProbably" : "here"), key(a.toolkitWriter === "likely" ? "writerLikely" : "writerAlso"), key("again")]
    .filter(Boolean)
    .join(" ");
}

function findingWords(t: TFunction, f: DoctorFinding): { title: string; text: string } {
  if (f.id === "greeneye-support") return {
    title: f.args.support === "off" ? t("companions.off") : t("companions.unverified"),
    text: [t("companions.affected", { mods: f.args.mods }), f.args.support === "off" ? t("companions.install") : t("common.openRuntime")].join(" · "),
  };
  const base = f.check === "kiln-files" ? `doctor.finding.kiln-files.${kilnFilesCase(f)}` : `doctor.finding.${f.check}`;
  if (!hasKey(`${base}.title`)) return { title: f.title, text: f.text };
  const count = Number(f.args.count ?? f.args.missing ?? f.args.changed ?? 0);
  const args = { ...f.args, count };
  const title = t(`${base}.title`, args);
  const text = t(`${base}.text`, args);
  if (f.check === "kiln-files") {
    const mixedNote = f.args.mixedPaired && hasKey("doctor.finding.kiln-files.foreign.mixedNote")
      ? t("doctor.finding.kiln-files.foreign.mixedNote", args)
      : "";
    const ge = f.args.greeneye
      ? [t("companions.affected", { mods: f.args.greeneye }), f.args.greeneyeMissing ? t("companions.quarantine") : ""].filter(Boolean).join(" · ")
      : "";
    return { title, text: [text, mixedNote, ge].filter(Boolean).join(" ") };
  }
  if (f.check === "mixed-components") {
    const reason = f.args.reason;
    const rTitle = reason && hasKey(`${base}.${reason}Title`) ? t(`${base}.${reason}Title`, args) : title;
    const rText = reason && hasKey(`${base}.${reason}`) ? t(`${base}.${reason}`, args) : text;
    const kilnOk = reason === "incomplete" && f.args.kilnHealthy === "true" && hasKey(`${base}.kilnHealthyNote`)
      ? t(`${base}.kilnHealthyNote`, args)
      : "";
    return { title: rTitle, text: [kilnOk, rText].filter(Boolean).join(" ") };
  }
  if (f.check === "unlisted-mods") {
    const reason = f.args.reason;
    const rTitle = reason && hasKey(`${base}.${reason}Title`) ? t(`${base}.${reason}Title`, args) : title;
    const rText = reason && hasKey(`${base}.${reason}`) ? t(`${base}.${reason}`, args) : text;
    return { title: rTitle, text: rText };
  }
  if (f.check === "startup-loader") {
    const plugins = f.args.plugins && hasKey(`${base}.plugins`) ? t(`${base}.plugins`, args) : "";
    return { title, text: [text, plugins].filter(Boolean).join(" ") };
  }
  if (f.check === "community-libraries") {
    const { reason } = f.args;
    const detail = reason && hasKey(`${base}.${reason}`) ? t(`${base}.${reason}`, args) : "";
    if (!detail) return { title: f.title || title, text: f.text || text };
    return { title, text: [detail, text].filter(Boolean).join(" ") };
  }
  if (f.check === "voxel-store") {
    if (f.args.reason === "capped") {
      return {
        title: hasKey(`${base}.cappedTitle`) ? t(`${base}.cappedTitle`, args) : title,
        text: hasKey(`${base}.capped`) ? t(`${base}.capped`, args) : text,
      };
    }
    const worldsNote = f.args.worlds && hasKey(`${base}.worldsNote`) ? t(`${base}.worldsNote`, args) : "";
    return { title, text: [text, worldsNote].filter(Boolean).join(" ") };
  }
  if (f.check === "missing-content") {
    const kept = f.args.kept && hasKey(`${base}.kept`) ? t(`${base}.kept`, args) : "";
    // nothing was lost: what a missing mod placed stands as plain things of the game
    if (f.args.reason === "kept" && hasKey(`${base}.keptTitle`) && hasKey(`${base}.keptText`)) {
      return { title: t(`${base}.keptTitle`, args), text: [t(`${base}.keptText`, args), kept].filter(Boolean).join(" ") };
    }
    const parts = (["placed", "items"] as const).map((k) => f.args[k] && hasKey(`${base}.${k}`) ? t(`${base}.${k}`, args) : "");
    const copy = f.args.reason && hasKey(`${base}.${f.args.reason}`) ? t(`${base}.${f.args.reason}`, args) : "";
    return { title, text: [text, ...parts, kept, copy].filter(Boolean).join(" ") };
  }
  if (f.check === "creature-room") {
    const parts = (["template", "sequence"] as const).flatMap((table) => [
      f.args[`${table}Left`] && hasKey(`${base}.${table}`) ? t(`${base}.${table}`, args) : "",
      f.args[`${table}Users`] && hasKey(`${base}.${table}Users`) ? t(`${base}.${table}Users`, args) : "",
    ]);
    return { title, text: [text, ...parts].filter(Boolean).join(" ") };
  }
  if (f.check === "effect-textures" || f.check === "effect-data") {
    const parts = (["texture", "effect", "mods"] as const).map((k) => (f.args[k] && hasKey(`${base}.${k}`) ? t(`${base}.${k}`, args) : ""));
    return { title, text: [text, ...parts].filter(Boolean).join(" ") };
  }
  if (f.check === "program-room") {
    // Native most_first appends two English labels among the mod IDs. IDs themselves cannot contain spaces.
    const names = (list: string) => list.split(", ").map((part) => {
      const unknown = /^a mod (\d+)$/.exec(part);
      if (unknown) return t(`${base}.unknown`, { programs: unknown[1] });
      const more = /^(\d+) more (\d+)$/.exec(part);
      return more ? t(`${base}.more`, { groups: more[1], programs: more[2] }) : part;
    }).join(", ");
    const parts = (["mods", "out"] as const).map((k) => (f.args[k] && hasKey(`${base}.${k}`) ? t(`${base}.${k}`, { ...args, [k]: names(f.args[k]) }) : ""));
    return { title, text: [text, ...parts].filter(Boolean).join(" ") };
  }
  if (f.check === "model-room") {
    const parts = (["model", "mod", "models"] as const).map((k) => (f.args[k] && hasKey(`${base}.${k}`) ? t(`${base}.${k}`, args) : ""));
    return { title, text: [text, ...parts].filter(Boolean).join(" ") };
  }
  if (f.check === "compat-layers" || f.check === "embervale-toolkit" || f.check === "emf-lua-host") {
    const reason = f.args.reason;
    const rTitle = reason && hasKey(`${base}.${reason}Title`) ? t(`${base}.${reason}Title`, args) : title;
    const rText = reason && hasKey(`${base}.${reason}`) ? t(`${base}.${reason}`, args) : text;
    return { title: rTitle, text: rText };
  }
  if (f.check !== "game-data") return { title, text };
  const { reason, backupFile } = f.args;
  const mods = f.args.mods ? t(`${base}.affectedMods`, args) : "";
  if (reason === "mixed") {
    const mixedTitle = hasKey(`${base}.mixedTitle`) ? t(`${base}.mixedTitle`, args) : title;
    const snap = f.args.snapshot && hasKey(`${base}.snapshot`) ? t(`${base}.snapshot`, args) : "";
    return { title: mixedTitle, text: [t("mcpConfirm.line.doctorRestoreEml", args), snap, mods].filter(Boolean).join(" ") };
  }
  if (reason === "standaloneEml") {
    const emlTitle = hasKey(`${base}.standaloneEmlTitle`) ? t(`${base}.standaloneEmlTitle`, args) : title;
    const emlText = hasKey(`${base}.standaloneEml`) ? t(`${base}.standaloneEml`, args) : text;
    return { title: emlTitle, text: [emlText, mods].filter(Boolean).join(" ") };
  }
  if (reason === "verifyLoop") {
    // (0.2.0-dev.33.13) Steam's check already ran and the files changed again: steps, never another check. The size
    // line of the mismatch it replaces leads; Kiln's own find of the loader and its old backup follows, when it has one.
    // (33.25, KR-2QZ6) a request Kiln has not seen finish ("waiting") is no proof that Steam's check ran, so never the
    // verifyLoop words: its own (verifyLoopWaitingTitle, verifyLoopWaiting, with the request's time in the shown
    // language's format). A launcher without them shows the backend's English, which words it by the record's state.
    const loop = f.args.verifyState === "waiting" ? "verifyLoopWaiting" : "verifyLoop";
    if (!hasKey(`${base}.${loop}Title`) || !hasKey(`${base}.${loop}`)) return { title: f.title || title, text: f.text || [text, mods].filter(Boolean).join(" ") };
    const { mismatch } = f.args;
    const detail = (mismatch === "size" || mismatch === "missing" || mismatch === "different") && hasKey(`${base}.${mismatch}`) ? t(`${base}.${mismatch}`, args) : "";
    const found = f.args.staleBackupLoaders && f.args.staleBackupFiles && hasKey(`${base}.verifyLoopLoaders`) ? t(`${base}.verifyLoopLoaders`, args) : "";
    const loopArgs = { ...args, verifyAt: f.args.verifyAt ? fmtTime(f.args.verifyAt) : "" };
    return { title: t(`${base}.${loop}Title`, loopArgs), text: [detail, t(`${base}.${loop}`, loopArgs), found, mods].filter(Boolean).join(" ") };
  }
  if (reason === "staleBackupAfterVerify") {
    const kTitle = `${base}.staleBackupAfterVerifyTitle`;
    const kText = `${base}.staleBackupAfterVerify`;
    const modNote = f.args.modifiedEml && hasKey(`${base}.modifiedEmlNote`) ? t(`${base}.modifiedEmlNote`, args) : "";
    if (hasKey(kTitle) && hasKey(kText)) {
      return { title: t(kTitle, args), text: [t(kText, args), modNote, mods].filter(Boolean).join(" ") };
    }
    return { title: f.title || title, text: f.text || [text, mods].filter(Boolean).join(" ") };
  }
  if (f.args.staleBackupLoaders) {
    const kTitle = `${base}.staleBackupLoopTitle`;
    const kText = `${base}.staleBackupLoop`;
    const modNote = f.args.modifiedEml && hasKey(`${base}.modifiedEmlNote`) ? t(`${base}.modifiedEmlNote`, args) : "";
    if (hasKey(kTitle) && hasKey(kText)) {
      return { title: t(kTitle, args), text: [t(kText, args), modNote, mods].filter(Boolean).join(" ") };
    }
    return { title: f.title || title, text: f.text || [text, mods].filter(Boolean).join(" ") };
  }
  if (!reason || !hasKey(`${base}.${reason}`)) return { title, text: [text, mods].filter(Boolean).join(" ") };
  const detail = t(`${base}.${reason}`, args);
  const backup = reason === "startup" || reason === "emlBackup" || reason === "sfStale"
    ? ""
    : t(`${base}.${backupFile ? "missingBackup" : "changedBackup"}`, args);
  return { title, text: [detail, backup, text, mods].filter(Boolean).join(" ") };
}

/** (0.2.0-dev.33.13) The stale-backup loop's loaders, each with its own action as the backend groups them
 *  (kiln_manage doctor::stale_backup `loader_action_args`: Runtime for a dinput8.dll loader, out of the game folder,
 *  off in its chain file), then the modified EML note. "" when the backend named no action. */
function staleLoaderActions(t: TFunction, a: Record<string, string>): string {
  const actions = [
    a.staleLoadersRuntime ? t("doctor.steps.game-data.loaderRuntime", { file: a.staleLoadersRuntime }) : "",
    a.staleLoadersMove ? t("doctor.steps.game-data.loaderMove", { files: a.staleLoadersMove }) : "",
    a.staleLoadersChain ? t("doctor.steps.game-data.loaderChain", { files: a.staleLoadersChain }) : "",
    a.staleLoadersEmfChain ? t("doctor.steps.game-data.loaderEmfChain", { files: a.staleLoadersEmfChain }) : "",
  ].filter(Boolean);
  if (!actions.length) return "";
  const note = a.modifiedEml ? t("doctor.steps.game-data.loaderModified", { modifiedEml: a.modifiedEml }) : "";
  return [...actions, note].filter(Boolean).join(" ");
}

/** An Advice finding's numbered steps in the player's language, falling back to the backend's English steps. */
export function doctorSteps(t: TFunction, f: DoctorFinding): string[] {
  const steps = f.fix?.kind === "advice" ? f.fix.steps : [];
  if (!steps.length) return [];
  const reason = f.args.reason;
  // (0.2.0-dev.33.13) a repeated Steam check with the old backup and the other loaders Kiln found: the old backup goes
  // first, then each loader's own action. Without those actions, the backend's steps (never a loader's label to move).
  if (reason === "verifyLoop" && f.args.staleBackupLoaders && f.args.staleBackupFiles) {
    const loaders = staleLoaderActions(t, f.args);
    return loaders && hasKey("doctor.steps.game-data.verifyLoopLoaders")
      ? t("doctor.steps.game-data.verifyLoopLoaders", { ...f.args, loaders }).split("\n").filter(Boolean)
      : steps;
  }
  const reasonKey = reason ? `doctor.steps.${f.check}.${reason}` : "";
  if (reasonKey && hasKey(reasonKey)) return t(reasonKey, f.args).split("\n").filter(Boolean);
  if (hasKey(`doctor.steps.${f.check}`)) return t(`doctor.steps.${f.check}`, f.args).split("\n").filter(Boolean);
  return steps;
}
