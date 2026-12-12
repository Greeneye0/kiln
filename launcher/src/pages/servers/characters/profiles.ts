// ServerCharacters wire format. Keep both the server and file paths on the same values. Names are
// portable. A row's opaque storage key stays on the server it came from and never goes in a profile.
import { callAdmin } from "../../../api/admin";
import * as api from "../../../api/commands";
import { t } from "../../../i18n";

export const parts = ["quests", "knowledge", "level", "skills", "inventory", "equipment", "buffs", "appearance", "spawn", "modData"] as const;
export type Part = typeof parts[number];
export type Rule = "keep" | "reset";
export type Item = {
  name: string; count?: number; slot?: number; level?: number; maxUpgrades?: number; upgrades?: number;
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
  buffs: { data: string; hunger?: string; attributes?: number[] }; appearance: { data: string };
  spawn: { kind: string; x?: number; y?: number; z?: number };
  modData: Record<string, Rule | Record<string, api.Json>>;
};
export type Rules = { [P in Part]: Rule | { set: Values[P] } };
export type Profile = { name: string; displayName: string; revision: number; parts: Rules };
export type Options = {
  enabled: boolean; mode: "persist" | "everyJoin"; key: "account" | "character";
  profile: { default: string; roles?: Record<string, string>; players?: Record<string, string> };
};
export type Character = { key: string; name: string; level: number | null; lastSeen: string; pending: boolean; profile: string; revision: number };
export type Mod = { id: string; name?: string | null };
export type Overview = { options: Options; names: string[]; mods: Mod[]; characters: Character[]; levelCap?: number | null; enabled?: boolean; reason?: string | null };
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

const write = (id: string, file: string, data: unknown) => api.configWrite({ server: id }, file, JSON.stringify(data, null, 2) + "\n");
export async function saveOptions({ live, id }: Target, options: Options, previous: Options) {
  if (live) return callAdmin<Options>(id, "server_character_options", { options, previous });
  const latest = await stopped(id);
  if (JSON.stringify(latest.options) !== JSON.stringify(previous)) throw new Error(t("servers.characters.stale"));
  await write(id, file, options);
  return options;
}

// Hand-authored files on a stopped server have not passed the service validator yet.
// Require the shapes the visual controls rely on before offering to edit a file.
function object(value: unknown): value is Record<string, unknown> {
  return !!value && typeof value === "object" && !Array.isArray(value);
}
const named = (item: unknown) => object(item) && typeof item.name === "string" && !!item.name.trim();
function validRule(part: string, rule: unknown) {
  if (!parts.includes(part as Part)) return false;
  if (rule === "keep" || rule === "reset") return true;
  if (!object(rule) || Object.keys(rule).length !== 1 || !object(rule.set)) return false;
  const value = rule.set;
  switch (part) {
    case "level": return Number.isSafeInteger(value.level) && Number(value.level) >= 1;
    case "skills": return Array.isArray(value.nodes) && value.nodes.every(named);
    case "inventory": return Array.isArray(value.main) && value.main.every(named)
      && (value.extra === undefined || (Array.isArray(value.extra) && value.extra.every(named)))
      && [value.mainPages, value.backpackPages].every(n => n === undefined || (Number.isInteger(n) && Number(n) >= 0 && Number(n) <= 16));
    case "equipment": return object(value.slots) && Object.values(value.slots).every(named);
    case "appearance": case "buffs": return typeof value.data === "string";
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

export async function saveProfile(target: Target, profile: Profile) {
  const { id, live } = target;
  if (profile.name === "fresh" || !validName(profile.name)) throw new Error(t("servers.characters.invalidName"));
  if (live) return callAdmin(id, "character_profile_save", { profile });
  const files = await api.configList({ server: id });
  const current = files.some(f => f.file === path(profile.name)) ? (await getProfile(target, profile.name)).revision : 0;
  if (profile.revision !== current + 1) throw new Error(t("servers.characters.stale"));
  await write(id, path(profile.name), profile);
}
