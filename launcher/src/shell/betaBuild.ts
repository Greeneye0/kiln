// A Kiln mod built with a test build of a release says so on its row, because the mod API can change between betas and
// Kiln never refuses a mod for it. The stamps are kiln.mod.json's `kilnBuild.version` and the game's runtime version
// ("1.0.0+20261222.0f0a3f6.beta.2"). kiln.log says the same (managed/Kiln.Host/KilnBuild.cs, BetaNote): keep the rules
// and the cases of launcher/unit/beta-build.test.ts and NewerRuntimeTests.cs together.
import { t } from "../i18n";

/** The test build's number of a beta's build stamp, else null. */
export function betaOf(version: string): number | null {
  const m = /\+(?:[0-9A-Za-z-]+\.)*beta\.([1-9][0-9]{0,8})$/.exec(version);
  return m ? Number(m[1]) : null;
}

/** X.Y.Z of a build stamp, without its pre-release and build parts; null when it has none. */
function release(version: string): number[] | null {
  const parts = version.split("+")[0].split("-")[0].split(".");
  if (!parts.length || parts.length > 3 || !parts.every((p) => /^[0-9]+$/.test(p))) return null;
  return [0, 1, 2].map((i) => Number(parts[i] ?? 0));
}

export interface BetaBuild {
  /** The release the mod's beta was of, "1.0.0". */
  built: string;
  beta: number;
  /** The release to build it again for: the game's Kiln's. */
  target: string;
  /** The game's Kiln is an earlier beta of the same release than the mod's: its number. Update Kiln, not the mod. */
  older: number | null;
}

/** What to say about a mod built with `builtWith` on the Kiln `runtime`; null when it was not built with a beta, runs on
 *  that very beta, or the Kiln is of an earlier release (the "needs a newer Kiln" notice says that). */
export function betaBuild(builtWith: string, runtime: string): BetaBuild | null {
  const beta = betaOf(builtWith), mine = release(builtWith), theirs = release(runtime);
  if (beta === null || !mine || !theirs) return null;
  const order = [0, 1, 2].map((i) => Math.sign(theirs[i] - mine[i])).find((s) => s !== 0) ?? 0;
  const on = betaOf(runtime);
  if (order < 0 || (order === 0 && on === beta)) return null;
  return { built: mine.join("."), beta, target: theirs.join("."), older: order === 0 && on !== null && on < beta ? on : null };
}

/** The row's words for it. */
export function betaBuildNote(b: BetaBuild): { text: string; tone: "warn"; title: string } {
  const text = b.older === null
    ? t("shell.mods.betaBuilt", { version: b.built, n: b.beta, target: b.target })
    : t("shell.mods.betaBuiltNewer", { version: b.built, n: b.beta, game: b.older });
  return { text, tone: "warn", title: t("shell.mods.betaBuiltTip") };
}
