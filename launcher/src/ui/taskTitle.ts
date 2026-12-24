// Turns backend task and rented-plan titles (English strings over kiln://task or Plan.title) into ongoing
// ("what is happening") phrasing in the launcher's active language. Supports both the ongoing backend titles and
// legacy imperative titles so older mocks, fixtures, and saved records display consistently. Unknown titles pass through.
import { t, type TFunction } from "../i18n";

const EXACT: Record<string, string> = {
  "Installing Kiln": "ui.taskTitles.installingKilnBare",
  "Install Kiln": "ui.taskTitles.installingKilnBare",
  "Uninstalling Kiln": "ui.taskTitles.uninstallingKiln",
  "Uninstall Kiln": "ui.taskTitles.uninstallingKiln",
  "Preparing game art": "ui.taskTitles.preparingGameArt",
  "Prepare game art": "ui.taskTitles.preparingGameArt",
  "Preparing character art": "ui.taskTitles.preparingCharacterArt",
  "Prepare character art": "ui.taskTitles.preparingCharacterArt",
  "Extracting map art": "ui.taskTitles.extractingMapArt",
  "Extract map art": "ui.taskTitles.extractingMapArt",
  "Importing editor art": "ui.taskTitles.importingEditorArt",
  "Import editor art": "ui.taskTitles.importingEditorArt",
  "Importing map assets": "ui.taskTitles.importingMapAssets",
  "Import map assets": "ui.taskTitles.importingMapAssets",
  "Cooking mods": "ui.taskTitles.cookingMods",
  "Cook mods": "ui.taskTitles.cookingMods",
  "Cooking mods in the background": "ui.taskTitles.cookingModsBackground",
  "Cook mods in the background": "ui.taskTitles.cookingModsBackground",
  "Game data for OnBoot mods": "ui.taskTitles.bootSnapshot",
  "Updating the launcher": "ui.taskTitles.updatingLauncher",
  "Update the launcher": "ui.taskTitles.updatingLauncher",
  "Switching to the beta": "ui.taskTitles.switchingToBeta",
  "Switch to the beta": "ui.taskTitles.switchingToBeta",
  "Switching back to the release": "ui.taskTitles.switchingToRelease",
  "Switch back to the release": "ui.taskTitles.switchingToRelease",
  "Moving the data folder": "ui.taskTitles.movingDataFolder",
  "Move the data folder": "ui.taskTitles.movingDataFolder",
  "Removing the old data folder": "ui.taskTitles.removingOldDataFolder",
  "Remove the old data folder": "ui.taskTitles.removingOldDataFolder",
  "Removing the unfinished copy": "ui.taskTitles.removingUnfinishedCopy",
  "Remove the unfinished copy": "ui.taskTitles.removingUnfinishedCopy",
  "Signing in to Nexus Mods": "ui.taskTitles.signingInNexus",
  "Sign in to Nexus Mods": "ui.taskTitles.signingInNexus",
  "Adding from Nexus Mods": "ui.taskTitles.addingFromNexus",
  "Add from Nexus Mods": "ui.taskTitles.addingFromNexus",
  "Installing a pack": "ui.taskTitles.installingPack",
  "Updating a pack": "ui.taskTitles.updatingPack",
  "Applying a pack update": "ui.taskTitles.applyingPackUpdate",
  "Saving the pack as a file": "ui.taskTitles.savingPackFile",
  "Checking the pack": "ui.taskTitles.checkingPack",
  "Making the test instance": "ui.taskTitles.makingTestInstance",
  "Building the server pack": "ui.taskTitles.buildingServerPack",
  "Checking the server pack": "ui.taskTitles.checkingServerPack",
  "Change nothing": "ui.taskTitles.noChanges",
};

const PATTERNS: readonly [RegExp, (m: RegExpMatchArray, tr: TFunction) => string][] = [
  [/^(?:Installing|Install) Kiln (.+) on (.+)$/, (m, tr) => tr("ui.taskTitles.installingKilnOn", { version: m[1], server: m[2] })],
  [/^(?:Installing|Install) Kiln (.+)$/, (m, tr) => tr("ui.taskTitles.installingKiln", { version: m[1] })],
  [/^(?:Updating|Update) Kiln (.+) to (.+)$/, (m, tr) => tr("ui.taskTitles.updatingKiln", { from: m[1], to: m[2] })],
  [/^Updating (.+) \(SteamCMD\)$/, (m, tr) => tr("ui.taskTitles.updatingServerSteam", { server: m[1] })],
  [/^Checking (.+)'s files \(SteamCMD\)$/, (m, tr) => tr("ui.taskTitles.checkingServerFiles", { server: m[1] })],
  [/^(?:Repairing|Repair) Kiln (.+)$/, (m, tr) => tr("ui.taskTitles.repairingKiln", { version: m[1] })],
  [/^(?:Rolling back|Roll back) to (.+)$/, (m, tr) => tr("ui.taskTitles.rollingBack", { version: m[1] })],
  [/^(?:Cooking|Cook) (.+)$/, (m, tr) => tr("ui.taskTitles.cookingMod", { name: m[1] })],
  [/^(?:Importing|Import) (\d+) items$/, (m, tr) => tr("ui.taskTitles.importingItems", { count: Number(m[1]) })],
  [/^(?:Importing|Import) (.+)$/, (m, tr) => tr("ui.taskTitles.importingOne", { name: m[1] })],
  [/^Syncing mods to (.+)$/, (m, tr) => tr("ui.taskTitles.syncingModsTo", { server: m[1] })],
  [/^(?:Adding|Add) mods to (.+)$/, (m, tr) => tr("ui.taskTitles.addingModsTo", { server: m[1] })],
  [/^(?:Adding|Add) (\d+) items$/, (m, tr) => tr("ui.taskTitles.addingItems", { count: Number(m[1]) })],
  [/^(?:Adding|Add) (.+)$/, (m, tr) => tr("ui.taskTitles.addingOne", { name: m[1] })],
  [/^Reading the drop for (.+)$/, (m, tr) => tr("ui.taskTitles.readingDrop", { server: m[1] })],
  [/^Reading the settings of (.+)$/, (m, tr) => tr("ui.taskTitles.readingSettings", { server: m[1] })],
  [/^(?:Reading|Read) (\d+) items$/, (m, tr) => tr("ui.taskTitles.readingItems", { count: Number(m[1]) })],
  [/^(?:Reading|Read) (.+)$/, (m, tr) => tr("ui.taskTitles.readingOne", { name: m[1] })],
  [/^(?:Downloading|Download) a mod from (.+)$/, (m, tr) => tr("ui.taskTitles.downloadingFrom", { host: m[1] })],
  [/^(?:Downloading|Download) (.+) from (.+)$/, (m, tr) => tr("ui.taskTitles.downloadingPathFrom", { name: m[1], server: m[2] })],
  [/^(?:Downloading|Download) (.+)$/, (m, tr) => tr("ui.taskTitles.downloadingOne", { name: m[1] })],
  [/^Planning Kiln (.+) on (.+)$/, (m, tr) => tr("ui.taskTitles.planningKiln", { version: m[1], server: m[2] })],
  [/^Planning a change on (.+)$/, (m, tr) => tr("ui.taskTitles.planningChange", { server: m[1] })],
  [/^Writing to (.+)$/, (m, tr) => tr("ui.taskTitles.writingTo", { server: m[1] })],
  [/^Installing modpack from (.+)$/, (m, tr) => tr("ui.taskTitles.installingModpackFrom", { url: m[1] })],
  [/^Installing modpack (.+)$/, (m, tr) => tr("ui.taskTitles.installingModpack", { name: m[1] })],
  [/^Starting (.+)$/, (m, tr) => tr("ui.taskTitles.starting", { server: m[1] })],
  [/^Stopping (.+)$/, (m, tr) => tr("ui.taskTitles.stopping", { server: m[1] })],
  [/^Restarting (.+)$/, (m, tr) => tr("ui.taskTitles.restarting", { server: m[1] })],
  [/^Backing up (.+)$/, (m, tr) => tr("ui.taskTitles.backingUp", { server: m[1] })],
  [/^Restoring (.+) on (.+)$/, (m, tr) => tr("ui.taskTitles.restoringOn", { name: m[1], server: m[2] })],
  [/^Resetting the world of (.+)$/, (m, tr) => tr("ui.taskTitles.resettingWorld", { server: m[1] })],
  [/^Putting back mods on (.+)$/, (m, tr) => tr("ui.taskTitles.puttingBackMods", { server: m[1] })],
  [/^(?:Putting back|Put back) the backup (.+)$/, (m, tr) => tr("ui.taskTitles.puttingBackBackup", { name: m[1] })],
  [/^Removing (\d+) mod(?:s|\(s\)) from (.+)$/, (m, tr) => tr("ui.taskTitles.removingModsFrom", { count: Number(m[1]), server: m[2] })],
  [/^Removing (.+) from (.+)$/, (m, tr) => tr("ui.taskTitles.removingOneFrom", { name: m[1], server: m[2] })],
  [/^(?:Removing|Remove) (.+)$/, (m, tr) => tr("ui.taskTitles.removingOne", { name: m[1] })],
  [/^(?:Switching|Switch) (.+) on$/, (m, tr) => tr("ui.taskTitles.switchingOn", { name: m[1] })],
  [/^(?:Switching|Switch) (.+) off$/, (m, tr) => tr("ui.taskTitles.switchingOff", { name: m[1] })],
  [/^Building modpack (.+)$/, (m, tr) => tr("ui.taskTitles.buildingModpack", { name: m[1] })],
  [/^Creating server (.+)$/, (m, tr) => tr("ui.taskTitles.creatingServer", { name: m[1] })],
];

export function displayTaskTitle(title: string, tr: TFunction = t): string {
  const exact = EXACT[title];
  if (exact) return tr(exact);
  for (const [re, fmt] of PATTERNS) {
    const m = title.match(re);
    if (m) return fmt(m, tr);
  }
  return title;
}

const EXACT_MESSAGES: Record<string, string> = {
  "Waiting for the launcher's other work": "shell.cook.taskWaiting",
  "Paused while the game runs": "shell.cook.taskPausedRunning",
  "Paused while the game starts": "shell.cook.taskPausedStarting",
  "Paused while Steam updates the game": "shell.cook.taskPausedSteam",
  "Preparing mods for the next start": "shell.cook.prepNextStart",
  "Mods prepared for the next start": "shell.cook.prepNextStartDone",
  "Preparing the game's files": "shell.startProgress.sfPassPreparing",
  "Preparing the game's files: writing game data": "shell.startProgress.sfPassCommit",
  "Preparing ShroudForge mods": "shell.startProgress.sfPassPreparing",
};

const BIDI_CONTROL = /[\u061C\u200E\u200F\u202A-\u202E\u2066-\u2069]/g;
const CONTROL_OR_SEP = /[\u0000-\u001F\u007F-\u009F\u2028\u2029]/g;
const RTL_CHAR = /[\u0590-\u08FF\uFB1D-\uFDFF\uFE70-\uFEFF]/;
const MAX_MOD_NAME_CHARS = 160;

/** Cleans a mod display name for single-line progress (strips bidi overrides/isolates, replaces control and Unicode
 *  line/paragraph separators with spaces, collapses whitespace, and caps length). */
export function cleanModName(raw: string): string {
  const cleaned = raw.replace(BIDI_CONTROL, "").replace(CONTROL_OR_SEP, " ").replace(/\s+/g, " ").trim();
  return cleaned.length > MAX_MOD_NAME_CHARS ? cleaned.slice(0, MAX_MOD_NAME_CHARS).trimEnd() : cleaned;
}

/** Wraps RTL mod names in Unicode First Strong Isolate (FSI..PDI) so surrounding Latin/number counts never reorder. */
export function isolateModName(name: string): string {
  return RTL_CHAR.test(name) ? `\u2068${name}\u2069` : name;
}

const MESSAGE_PATTERNS: readonly [RegExp, (m: RegExpMatchArray, tr: TFunction) => string][] = [
  [/^Preparing mods for the next start: (\d+) of (\d+)$/, (m, tr) => tr("shell.cook.prepNextStartCount", { done: Number(m[1]), total: Number(m[2]) })],
  [/^Preparing the game's files: (\d+) of (\d+)$/, (m, tr) => tr("shell.startProgress.sfPassCount", { current: Number(m[1]), total: Number(m[2]) })],
  [/^Preparing the game's files: ([\s\S]+), (\d+) of (\d+)$/, (m, tr) => {
    const mod = cleanModName(m[1]);
    return mod
      ? tr("shell.startProgress.sfPassMod", { mod: isolateModName(mod), current: Number(m[2]), total: Number(m[3]) })
      : tr("shell.startProgress.sfPassCount", { current: Number(m[2]), total: Number(m[3]) });
  }],
  [/^Preparing ShroudForge mods: ([\s\S]+) \((\d+) of (\d+)\)$/, (m, tr) => {
    const mod = cleanModName(m[1]);
    return mod
      ? tr("shell.startProgress.sfPassMod", { mod: isolateModName(mod), current: Number(m[2]), total: Number(m[3]) })
      : tr("shell.startProgress.sfPassCount", { current: Number(m[2]), total: Number(m[3]) });
  }],
  [/^Cooking (\d+) mods \((\d+) of (\d+) done, (\d+) failed\)$/, (m, tr) => tr("shell.cook.taskMultiFailed", { active: Number(m[1]), done: Number(m[2]), total: Number(m[3]), failed: Number(m[4]) })],
  [/^Cooking (\d+) mods \((\d+) of (\d+) done\)$/, (m, tr) => tr("shell.cook.taskMulti", { active: Number(m[1]), done: Number(m[2]), total: Number(m[3]) })],
  [/^Cooking (.+) \((\d+) of (\d+)\)$/, (m, tr) => tr("shell.cook.taskOneOf", { name: m[1], n: Number(m[2]), total: Number(m[3]) })],
  [/^(\d+) cooked, (\d+) failed \((.+)\)$/, (m, tr) => tr("shell.cook.taskDoneFailed", { done: Number(m[1]), failed: Number(m[2]), names: m[3] })],
  [/^(\d+) cooked$/, (m, tr) => tr("shell.cook.taskDone", { count: Number(m[1]) })],
];

/** Translates structured English cook task messages (background cook, Play cook, start progress) into the active
 *  locale; raw tool output lines and unknown messages pass through unchanged. */
export function displayTaskMessage(message: string, tr: TFunction = t): string {
  const exact = EXACT_MESSAGES[message];
  if (exact) return tr(exact);
  for (const [re, fmt] of MESSAGE_PATTERNS) {
    const m = message.match(re);
    if (m) return fmt(m, tr);
  }
  return message;
}
