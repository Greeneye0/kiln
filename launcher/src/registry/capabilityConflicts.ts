// Abilities another module's hook or patch keeps off (reason "conflict", Kiln 0.2.0-dev.32.38): read from the
// capabilities file the launcher already reads for Play, so the Conflicts page can name the symbol and the mod to switch off.
import type { CapabilitiesJson } from "../api/commands";

export interface CapabilityConflict {
  /** The ability's name, as kiln.caps lists it (for example `tools.material_lookup`). */
  name: string;
  /** The function that blocked the feature, as sigdb names it. */
  symbol: string;
  /** The redirect destination or "another module" when the diagnostic names none. */
  module: string;
  /** The game-relative file location, when known. */
  path: string;
  /** The row's own text, as Kiln wrote it. */
  text: string;
}

// "symbol <name>: changed by <module>[ [<path>]] (hooked or patched by someone else); ..." (native presentation.cpp qualify_hook).
// Both names and directories can contain brackets. A native location is "game folder" or ends with
// the module name (capture 2), so "Find [beta].dll" stays intact even with a location after it.
const TEXT = /^symbol (\S+): changed by (.+?)(?: \[(game folder|(?:.+[/\\])?\2)\])?(?: \(hooked or patched by someone else\);.*)?$/;

/** The conflict rows of one capabilities report. A report of a newer format, or none, lists nothing: the page never
 * guesses from a file it cannot read. A row that is not "unavailable" for this reason is not a conflict. */
export function capabilityConflicts(caps: CapabilitiesJson | null | undefined): CapabilityConflict[] {
  if (!caps || caps.format !== 1 || !Array.isArray(caps.capabilities)) return [];
  return caps.capabilities
    .filter((row) => row.state === "unavailable" && row.reason === "conflict")
    .map((row) => {
      const m = TEXT.exec(row.reasonText ?? "");
      return { name: row.name, symbol: m?.[1] ?? "", module: m?.[2]?.trim() ?? "", path: m?.[3] ?? "", text: row.reasonText ?? "" };
    })
    .sort((a, b) => a.name.localeCompare(b.name));
}
