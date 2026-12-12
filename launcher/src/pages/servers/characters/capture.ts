// Use the editor's exact block reader, with no editing session and no save writer. Only named parts
// enter the draft. In particular, never send an SV2C, character_data, fog, voiceover or a file path.
import { Buffer } from "buffer";
import { callAdmin } from "../../../api/admin";
import * as api from "../../../api/commands";
import { t } from "../../../i18n";
import { errorText } from "../../../ui";
// @ts-ignore Vendored JavaScript save editor.
import { init, parse, characterName } from "../../../editor/shared/sv2c-web.mjs";
// @ts-ignore Vendored JavaScript save editor.
import { readExactCharacter } from "../../../editor/shared/character-exact.mjs";
// @ts-ignore Vendored JavaScript save editor.
import { modDataIn } from "../../../editor/shared/character.mjs";
// @ts-ignore Vendored JavaScript save editor.
import { parseBlock } from "../../../editor/shared/knowledge.mjs";
// @ts-ignore Vendored JavaScript save editor.
import { items, skills } from "../../../editor/src/gamedata.js";
import type { Item, Part, Profile, Target, Values } from "./profiles";

export const slots = ["VanityHead", "VanityUpperBody", "VanityArms", "VanityLowerBody", "VanityFeet",
  "ArmourHead", "ArmourUpperBody", "ArmourArms", "ArmourLowerBody", "ArmourFeet",
  "Ring0", "Ring1", "Shield", "HookShot", "Glider", "Backpack"];
export const references = ["rangedWeapon", "arrow", "spell", "fishingBait"];
export type CatalogItem = { debug: string; en: string; slot: string; category: string; maxStack: number; rarity: string };
export const catalog: Record<number, CatalogItem> = items;
type SkillNode = { type: string; maxLevel: number; en: string; x: number; y: number };
const nodes: Record<number, SkillNode> = skills.nodes;

export function skillName(id: number) {
  const node = nodes[id];
  if (!node?.en) throw new Error(t("servers.characters.unknownSkill"));
  return `${node.en}@${Math.round(node.x)},${Math.round(node.y)}`;
}
const skillIds = new Map<string, number>();
for (const id of Object.keys(nodes).map(Number)) {
  const name = nodes[id].en;
  if (!name || nodes[id].type === "Root") continue;
  const key = name.toLowerCase();
  skillIds.set(key, skillIds.has(key) ? 0 : id);
  skillIds.set(skillName(id).toLowerCase(), id);
}
export const skillId = (name: string) => skillIds.get(name.toLowerCase());

type RawItem = Omit<Item, "name" | "socket"> & { itemId: number; flags?: number; socket?: string };
type RecordData = {
  version: number; level: number; xp: number; skills: { id: number; level: number }[];
  mainPages: number; backpackPages: number; main: RawItem[]; extra: RawItem[];
  equipment: (RawItem | null)[]; references: (number | null)[]; _prefix: Buffer; _tail: Buffer;
};
const debugName = (id: number) => {
  const name = catalog[id]?.debug;
  if (!name) throw new Error(t("servers.characters.unknownItem"));
  return name;
};
export function namedItem({ itemId, flags: _flags, socket, ...rest }: RawItem): Item {
  const item: Item = { ...rest, name: debugName(itemId) };
  if (socket) {
    const data = Buffer.from(socket, "hex");
    const gem = data.readUInt32LE(0);
    item.socket = gem ? { name: debugName(gem), level: data[4] } : { name: "", level: 0 };
  }
  return item;
}

// Equipment is identified by its semantic slot, and the wire encoder regenerates dense
// indices as pieces are added or removed. Inventory slots, in contrast, remain positional.
export function wornItem({ slot: _slot, ...item }: Item): Item { return item; }

export type Draft = {
  profile: Profile;
  from?: string;
  warnings?: Partial<Record<Part, string>>;
};
export async function localCapture(path: string, template: Profile, target: Target, resolveKnowledge: boolean): Promise<Draft> {
  if (await api.editorGameRunning()) throw new Error(t("servers.characters.gameRunning"));
  await init();
  const save = await parse(new Uint8Array(await api.editorReadFile(path)),
    async (b: Uint8Array) => new Uint8Array(await api.editorZstdDecompress(b)),
    ["character_data", "player_character", ...(resolveKnowledge ? ["player_knowledge"] : [])]);
  const block = (name: string) => save.blocks.find((b: { name: string }) => b.name === name);
  const pc = block("player_character");
  if (!pc?.payload || modDataIn(pc.payload).length) throw new Error(t("servers.characters.unsupportedSave"));
  const version = pc.head.readUInt32LE(10);
  if (version < 5) throw new Error(t("servers.characters.unsupportedSave"));
  const c: RecordData = readExactCharacter(pc.payload, version);
  const parts = { ...template.parts };
  const warnings: Draft["warnings"] = {};
  const capture = <P extends Part>(part: P, build: () => Values[P]) => {
    try { Object.assign(parts, { [part]: { set: build() } }); }
    catch (e) { warnings[part] = errorText(e); }
  };
  capture("level", () => ({ level: c.level, xp: c.xp }));
  // The root is implicit in the server tree. Retain inactive multi-level nodes with their stored zero level.
  capture("skills", () => ({ nodes: c.skills.filter(s => nodes[s.id]?.type !== "Root")
    .map(s => ({ name: skillName(s.id), level: nodes[s.id].maxLevel === 0 ? 1 : s.level })) }));
  capture("appearance", () => ({ data: Buffer.from(c._prefix.subarray(0, 38)).toString("base64") }));
  capture("buffs", () => {
    const attributes = Array.from({ length: 5 }, (_, i) => c._prefix.readFloatLE(38 + i * 4));
    if (attributes.some(x => !Number.isFinite(x) || x < 0 || x > 1)) throw new Error(t("servers.characters.unknownBuffs"));
    return {
      data: Buffer.from(c._prefix.subarray(38 + 20 + 12 + 5 * c.skills.length)).toString("base64"),
      attributes,
      ...(version >= 6 ? { hunger: new DataView(c._tail.buffer, c._tail.byteOffset).getBigInt64(5, true).toString() } : {}),
    };
  });
  capture("inventory", () => ({
    mainPages: c.mainPages, backpackPages: c.backpackPages, main: c.main.map(namedItem), extra: c.extra.map(namedItem),
    references: Object.fromEntries(c.references.flatMap((ref, i) => ref === null ? [] : [[references[i], ref]])),
    flag: c._tail[c._tail.length - 17],
    materials: Array.from({ length: 4 }, (_, i) => {
      const id = c._tail.readUInt32LE(c._tail.length - 16 + i * 4);
      return id ? debugName(id) : null;
    }),
    actionbar: [c._tail.readUInt16LE(0), c._tail.readUInt16LE(2), c._tail[4]],
  }));
  capture("equipment", () => ({
    slots: Object.fromEntries(c.equipment.flatMap((item, i) => item ? [[slots[i], wornItem(namedItem(item))]] : [])),
  }));
  // Spawn belongs to the world. The local character file has no per-mod server rules.
  warnings.spawn = t("servers.characters.noSpawn");
  warnings.modData = t("servers.characters.noMods");
  if (target.live && resolveKnowledge) {
    try {
      const { entries } = parseBlock(block("player_knowledge")?.payload);
      const result = await callAdmin<Pick<Values, "quests" | "knowledge">>(target.id, "character_profile_knowledge", { entries });
      parts.quests = { set: result.quests };
      parts.knowledge = { set: result.knowledge };
    } catch (e) { warnings.quests = warnings.knowledge = errorText(e); }
  } else warnings.quests = warnings.knowledge = t("servers.characters.noKnowledge");
  return { profile: { ...template, parts }, from: characterName(save), warnings };
}
