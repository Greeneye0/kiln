// A Kiln Doctor finding's words in the player's language: the Doctor page and the quick check before Play
// (components/SfiWarningDialog.tsx) say the same thing.
import type { DoctorFinding } from "../../api/commands";
import { hasKey, type TFunction } from "../../i18n";

/** The kiln-files finding's case: another DLL at dinput8.dll, files missing, files changed, or both. */
export function kilnFilesCase(f: DoctorFinding): "foreign" | "missing" | "changed" | "both" {
  if (f.args.proxy) return "foreign";
  if (Number(f.args.missing ?? 0) === 0) return "changed";
  return Number(f.args.changed ?? 0) > 0 ? "both" : "missing";
}

/** The finding's words in the player's language (the backend's English when this launcher has no words for it). */
export function doctorWords(t: TFunction, f: DoctorFinding): { title: string; text: string } {
  const base = f.check === "kiln-files" ? `doctor.finding.kiln-files.${kilnFilesCase(f)}` : `doctor.finding.${f.check}`;
  if (!hasKey(`${base}.title`)) return { title: f.title, text: f.text };
  const count = Number(f.args.count ?? f.args.missing ?? f.args.changed ?? 0);
  const args = { ...f.args, count };
  return { title: t(`${base}.title`, args), text: t(`${base}.text`, args) };
}
