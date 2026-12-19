// ServerCharacters wire format. Keep both the server and file paths on the same values. Names are
// portable. A row's opaque storage key stays on the server it came from and never goes in a profile.
import { callAdmin } from "../../../api/admin";
import * as api from "../../../api/commands";
import { t } from "../../../i18n";

export const parts = ["quests", "knowledge", "level", "skills", "inventory", "equipment", "buffs", "appearance", "spawn", "modData"] as const;
export type Part = typeof parts[number];
export type Rule = "keep" | "reset";
export type Item = {
  name: string; count?: number; slot?: number; level?: number; maxUpgrades?: number; upgrades?: number; perks?: string[];
  socket?: { name: string; level: number } | null;
};
export type Inventory = {
  main: Item[]; extra?: Item[]; mainPages?: number; backpackPages?: number;
  references?: Record<string, number>; actionbar?: number[]; flag?: number; materials?: (string | null)[];
};
export type Equipment = { slots: Record<string, Item> };
type Knowledge = { values: Record<string, number>; full?: boolean; records?: Record<string, api.Json> };
export type Values = {
  quests: Knowledge; knowledge: Knowledge;
  level: { level: number; xp?: number };
  skills: { nodes: { name: string; level: number }[]; unspent?: number };
  inventory: Inventory; equipment: Equipment;
  buffs: { data: string; hunger?: string; attributes?: number[] }; appearance: Appearance;
  spawn: { kind: string; x?: number; y?: number; z?: number };
  modData: Record<string, Rule | Record<string, api.Json>>;
};
/** A set look: the captured 38 bytes (base64) and/or CharacterCatalog names ("Preset 07", "Skin 03", "Hair: Pony Bun",
 *  "female", "none"); names apply over the data, or over the joining player's own look without it (Kiln.Saves). Since
 *  Kiln 0.2.0-dev.33.18 also `parts` (a BodyPartSlot name other than hair and beard -> a part's name, or "none") and
 *  `shape` (the body size: height, width, labels, colliders, step, camera, each above 0): the look editor (Appearance.jsx
 *  ProfileLook) shows the parts as cards that can be taken off and picks the height and width from figure tiles, keeping
 *  the other factors as they are. */
export const lookNames = ["body", "preset", "voice", "hair", "beard", "hairColor", "beardColor", "skin", "eyeBrows", "eyes"] as const;
export const shapeFactors = ["height", "width", "labels", "colliders", "step", "camera"] as const;
export type Appearance = { data?: string; parts?: Record<string, string>; shape?: Partial<Record<typeof shapeFactors[number], number>> }
  & Partial<Record<typeof lookNames[number], string>>;
/** Neither data, a name, a body part nor a shape: the server refuses it. */
export const appearanceEmpty = (a: Appearance) => typeof a.data !== "string" && !lookNames.some(n => typeof a[n] === "string")
  && a.parts === undefined && a.shape === undefined;
export type Rules = { [P in Part]: Rule | { set: Values[P] } };
export type Profile = { name: string; displayName: string; revision: number; parts: Rules };
export type Options = {
  enabled: boolean; mode: "persist" | "everyJoin"; key: "account" | "character";
  profile: { default: string; roles?: Record<string, string>; players?: Record<string, string> };
};
export type Character = { key: string; name: string; level: number | null; lastSeen: string; pending: boolean; profile: string; revision: number };
export type Mod = { id: string; name?: string | null };
export type Overview = { options: Options; names: string[]; mods: Mod[]; characters: Character[]; levelCap?: number | null; skillPointsPerLevel?: number | null; enabled?: boolean; reason?: string | null };
export type Target = { id: string; live: boolean };

const defaults: Options = { enabled: false, mode: "persist", key: "character", profile: { default: "fresh" } };
const file = "server-characters.json";
const path = (name: string) => `character-profiles/${name}.json`;
const validName = (s: string) => typeof s === "string" && /^[a-z0-9_-]{1,64}$/.test(s) && !/^(con|prn|aux|nul|com[1-9]|lpt[1-9])$/.test(s);
export const fresh: Profile = {
  name: "fresh", displayName: "Fresh", revision: 1,
  parts: { quests: "reset", knowledge: "reset", level: "reset", skills: "reset", inventory: "reset",
    equipment: "reset", buffs: "reset", appearance: "keep", spawn: "reset", modData: "reset" },
};

export function nextProfile(names: string[]): Profile {
  let n = 1;
  while (names.includes(`starter-${n}`)) n++;
  return { ...fresh, name: `starter-${n}`, displayName: t("servers.characters.starter", { n }) };
}

export function withDefaults(raw: Options): Options {
  const opts = { ...defaults, ...raw, profile: { ...defaults.profile, ...raw?.profile } };
  if (!raw || typeof raw !== "object" || Array.isArray(raw) || typeof opts.enabled !== "boolean"
    || !["character", "account"].includes(opts.key) || !["persist", "everyJoin"].includes(opts.mode)
    || (raw.profile !== undefined && (!raw.profile || typeof raw.profile !== "object" || Array.isArray(raw.profile)))
    || [opts.profile.players, opts.profile.roles].some(map => map !== undefined &&
      (!object(map) || Object.values(map).some(name => !validName(name))))
    || Object.keys(opts.profile.roles ?? {}).some(role => !role.trim())
    || Object.keys(opts.profile.players ?? {}).some(id => !/^[1-9][0-9]{0,19}$/.test(id)
      || (id.length === 20 && id > "18446744073709551615"))
    || !validName(opts.profile.default)) throw new Error(t("servers.characters.invalidOptions"));
  return opts;
}

async function read<T>(id: string, file: string) {
  const doc = await api.configRead({ server: id }, file);
  if (doc.errors.length || doc.values == null) throw new Error(t("servers.characters.invalid", { file }));
  return doc.values as T;
}

async function stopped(id: string): Promise<Overview> {
  const files = (await api.configList({ server: id })).map(f => f.file);
  const names = files.flatMap(f => {
    const match = /^character-profiles\/([a-z0-9_-]+)\.json$/.exec(f);
    return match && validName(match[1]) ? [match[1]] : [];
  });
  const options = files.includes(file) ? await read<Options>(id, file) : defaults;
  const mods = (await api.serverMods(id)).filter(m => m.enabled && (!m.kind || m.kind === "kiln"));
  return { names, options, mods, characters: [] };
}

export async function overview({ live, id }: Target): Promise<Overview> {
  const result = live ? await callAdmin<Overview>(id, "server_characters") : await stopped(id);
  withDefaults(result.options);
  result.names = Array.from(new Set(["fresh", ...result.names.filter(validName).sort()]));
  return result;
}

async function write(id: string, file: string, data: unknown) {
  // The status query on the open page polls. Check again after any slow file reads.
  if ((await api.serverStatus(id)).state !== "stopped") throw new Error(t("servers.characters.notStopped"));
  return api.configWrite({ server: id }, file, JSON.stringify(data, null, 2) + "\n");
}
export async function saveOptions({ live, id }: Target, options: Options, previous: Options) {
  if (live) return callAdmin<Options>(id, "server_character_options", { options, previous });
  const latest = await stopped(id);
  if (JSON.stringify(latest.options) !== JSON.stringify(previous)) throw new Error(t("servers.characters.stale"));
  // The list can change while the settings form is open.
  if (options.enabled && [options.profile.default, ...Object.values(options.profile.roles ?? {}), ...Object.values(options.profile.players ?? {})]
    .some(name => name !== "fresh" && !latest.names.includes(name))) throw new Error(t("servers.characters.stale"));
  await write(id, file, options);
  return options;
}

// Hand-authored files on a stopped server have not passed the service validator yet.
// Require the shapes the visual controls rely on before offering to edit a file.
function object(value: unknown): value is Record<string, unknown> {
  return !!value && typeof value === "object" && !Array.isArray(value);
}
const named = (item: unknown) => object(item) && typeof item.name === "string" && !!item.name.trim()
  && (item.perks == null || (Array.isArray(item.perks) && item.perks.length <= 5
    && item.perks.every(name => typeof name === "string" && !!name.trim())));
// An appearance's body parts and shape, as Kiln.Saves takes them (it checks the names against the server's catalog).
const lookParts = (v: unknown) => object(v) && Object.keys(v).length > 0
  && Object.entries(v).every(([slot, name]) => !!slot.trim() && typeof name === "string" && !!name.trim());
const lookShape = (v: unknown) => object(v)
  && Object.entries(v).every(([k, n]) => (shapeFactors as readonly string[]).includes(k) && typeof n === "number" && Number.isFinite(n) && n > 0);

function validRule(part: string, rule: unknown) {
  if (!parts.includes(part as Part)) return false;
  if (rule === "keep" || rule === "reset") return true;
  if (!object(rule) || Object.keys(rule).length !== 1 || !object(rule.set)) return false;
  const value = rule.set;
  switch (part) {
    case "level": return Number.isSafeInteger(value.level) && Number(value.level) >= 1;
    case "skills": return Array.isArray(value.nodes) && value.nodes.every(node =>
      named(node) && (node.level === undefined || Number.isInteger(node.level)));
    case "inventory": return Array.isArray(value.main) && value.main.every(named)
      && (value.extra === undefined || (Array.isArray(value.extra) && value.extra.every(named)))
      && [value.mainPages, value.backpackPages].every(n => n === undefined || (Number.isInteger(n) && Number(n) >= 0 && Number(n) <= 16));
    case "equipment": return object(value.slots) && Object.values(value.slots).every(named);
    case "appearance": return (value.data === undefined || typeof value.data === "string")
      && Object.entries(value).every(([k, v]) => k === "data" || (k === "parts" ? lookParts(v) : k === "shape" ? lookShape(v)
        : (lookNames as readonly string[]).includes(k) && typeof v === "string" && !!v.trim()))
      && !appearanceEmpty(value as Appearance);
    case "buffs": return typeof value.data === "string";
    case "quests": case "knowledge": return object(value.values);
    case "spawn": return typeof value.kind === "string";
    case "modData": return Object.values(value).every(x => x === "keep" || x === "reset" || object(x));
    default: return false;
  }
}

export async function getProfile({ live, id }: Target, name: string): Promise<Profile> {
  if (name === "fresh") return fresh;
  if (!validName(name)) throw new Error(t("servers.characters.invalidName"));
  const data = live ? await callAdmin<Profile>(id, "character_profile_get", { name }) : await read<Profile>(id, path(name));
  if (data.name !== name || typeof data.displayName !== "string" || !data.displayName.trim()
    || !Number.isSafeInteger(data.revision) || data.revision < 1 || !object(data.parts)
    || Object.entries(data.parts).some(([part, rule]) => !validRule(part, rule)))
    throw new Error(t("servers.characters.invalid", { file: path(name) }));
  return { ...data, parts: { ...fresh.parts, ...data.parts } };
}

// An opaque mod value can contain a 64-bit integer, already rounded when the webview
// parsed the JSON. Refuse to serialize it back to a different value.
function unsafeNumber(value: unknown): boolean {
  if (typeof value === "number") return !Number.isFinite(value) || (Number.isInteger(value) && !Number.isSafeInteger(value));
  return value != null && typeof value === "object" && Object.values(value).some(unsafeNumber);
}

export async function saveProfile(target: Target, profile: Profile) {
  const { id, live } = target;
  if (profile.name === "fresh" || !validName(profile.name)) throw new Error(t("servers.characters.invalidName"));
  const unsafe = parts.find(part => unsafeNumber(profile.parts[part]));
  if (unsafe) throw new Error(t("servers.characters.unsafeNumber", { part: t(`servers.characters.${unsafe}`) }));
  if (live) return callAdmin(id, "character_profile_save", { profile });
  const files = await api.configList({ server: id });
  const current = files.some(f => f.file === path(profile.name)) ? (await getProfile(target, profile.name)).revision : 0;
  if (profile.revision !== current + 1) throw new Error(t("servers.characters.stale"));
  await write(id, path(profile.name), profile);
}
