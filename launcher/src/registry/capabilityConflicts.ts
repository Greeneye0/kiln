// Abilities another module's hook or patch keeps off (reason "conflict", Kiln 0.2.0-dev.32.38): read from the
// capabilities file the launcher already reads for Play, so the Conflicts page can name the symbol and the mod to switch off.
import type { CapabilitiesJson } from "../api/commands";

export interface CapabilityConflict {
  /** The ability's name, as kiln.caps lists it (for example `tools.material_lookup`). */
  name: string;
  /** The game function Kiln did not hook, as sigdb names it (for example `tools/TerrainConfigLookup`); "" if the text names none. */
  symbol: string;
  /** The module that changed it: its file name, "another module" when the hook map names none. */
  module: string;
  /** The module's path under the game folder or the mods, when the map has one; "" otherwise. */
  path: string;
  /** The row's own text, as Kiln wrote it. */
  text: string;
}

// "symbol <name>: changed by <module>[ [<path>]] (hooked or patched by someone else); ..." (native presentation.cpp qualify_hook).
// Match the native suffix explicitly. File names may contain spaces and parentheses, paths may contain brackets.
const TEXT = /^symbol (\S+): changed by (.+?)(?: \[(.+)\])?(?: \(hooked or patched by someone else\);.*)?$/;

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
