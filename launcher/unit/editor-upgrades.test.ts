import { beforeEach, expect, test } from "bun:test";
import { Children, createElement, isValidElement, type ReactElement, type ReactNode } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { editorMockHandlers } from "../src/api/mockEditor";
// @ts-ignore: the editor is plain JavaScript
import { Inspector } from "../src/editor/kiln/Inspector.jsx";
// @ts-ignore
import { EditorEnv } from "../src/editor/kiln/env.jsx";
// @ts-ignore
import { Stepper, UpgradePick, RarityPick } from "../src/editor/kiln/parts.jsx";
// @ts-ignore
import { newEntry, itemName } from "../src/editor/src/gamedata.js";
// @ts-ignore: a namespace, so a rule missing from the module fails its own tests
import * as levels from "../src/editor/kiln/levels.js";
// @ts-ignore
import * as session from "../src/editor/kiln/session.js";
// @ts-ignore
import api from "../src/editor/src/tauri-api.js";
import { setLanguage } from "../src/i18n";
// @ts-ignore
import { parseCharacter, buildCharacter } from "../src/editor/shared/character.mjs";
// @ts-ignore
import { replaceSlots } from "../src/editor/shared/inventory.mjs";
// @ts-ignore
import * as sv2c from "../src/editor/shared/sv2c-web.mjs";
import items from "../src/editor/data/items.json";
import skills from "../src/editor/data/skills.json";

type Entry = { slot: number; itemId: number; count: number; level?: number; upgrades?: number; maxUpgrades?: number; socket?: string };
type Element = ReactElement<Record<string, any>>;
beforeEach(() => setLanguage("en"));
const isItem = (id: number) => Object.hasOwn(items, id);
const isSkill = (id: number) => Object.hasOwn(skills.nodes, id);
const reject = (code: string, message: string): never => { throw Object.assign(new Error(message), { code }); };

async function character() {
  const h = editorMockHandlers(reject as never, () => false);
  const list = await h.editor_list_saves({}) as { path: string }[];
  const bytes = new Uint8Array(await h.editor_read_file({ path: list[0].path }) as ArrayBuffer);
  await sv2c.init();
  const save = await sv2c.parse(bytes, () => { throw new Error("compressed"); }, ["player_character"]);
  return parseCharacter(save.blocks.find((b: { name: string }) => b.name === "player_character").payload, isItem, isSkill);
}

// children and a Row's note (the level's rule and warning live there)
function elements(node: ReactNode): Element[] {
  return Children.toArray(node).flatMap((child) => isValidElement(child)
    ? [child as Element, ...elements((child as Element).props.children), ...elements((child as Element).props.note)] : []);
}

// Read the real Inspector's controls without a browser or module mocks. The probe supplies React's render context
// for ItemForm's useEditorEnv; its returned element tree retains the actual edit callbacks.
function form(entry: Entry, onChange: (entry: Entry) => void, env: Record<string, any> = { deck: false }): Element[] {
  const inspector = Inspector({ entry, onChange });
  const item = elements(inspector).find((e) => typeof e.type === "function")!;
  let controls: Element[] = [];
  function Probe() {
    controls = elements((item.type as (props: unknown) => ReactNode)(item.props));
    return null;
  }
  renderToStaticMarkup(createElement(EditorEnv.Provider, { value: env }, createElement(Probe)));
  return controls;
}

test("an upgrade from a loaded level-255 item cannot wrap its saved level byte to zero", async () => {
  const c = await character();
  const original = { ...c.main.find((e: Entry) => e.slot === 24), level: 255, upgrades: 0, maxUpgrades: 5 };
  let edited: Entry = original;
  const controls = form(original, (e) => { edited = e; });
  controls.find((e) => e.type === UpgradePick)!.props.onChange(1);
  c.main = c.main.map((e: Entry) => e.slot === original.slot ? edited : e);
  const roundTrip = parseCharacter(buildCharacter(c), isItem, isSkill);
  expect(roundTrip.main.find((e: Entry) => e.slot === original.slot).level).toBe(edited.level);
  // the edit moves the level to one the game keeps (the Eclipsed Blade: 1 to 55, plus the upgrade)
  expect(edited.level).toBe(56);
});

const hatId = Number(Object.entries(items).find(([, it]) => it.maxLevel === 10 && it.slot === "Armour_Head")![0]);
const gemId = Number(Object.entries(items).find(([, it]) => it.category === "WeaponGem")![0]);
const hat = (changes: Partial<Entry> = {}): Entry => ({ slot: 0, itemId: hatId, count: 1, level: 12, upgrades: 2, maxUpgrades: 5, ...changes });
const control = (controls: Element[], type: unknown, label?: string) => controls.find((e) => e.type === type && (!label || e.props.label === label))!;

function renderControl(element: Element, env: Record<string, any> = { deck: false }): Element[] {
  let controls: Element[] = [];
  function Probe() {
    controls = elements((element.type as (props: unknown) => ReactNode)(element.props));
    return null;
  }
  renderToStaticMarkup(createElement(EditorEnv.Provider, { value: env }, createElement(Probe)));
  return controls;
}

// Report KR-G6JR: custom levels on crafted armour and eternal spells were saved and the game reset them at once.
const byName = (en: string) => Number(Object.entries(items).find(([, it]) => it.en === en)![0]);
const bullHelmet = byName("Brazen Bull Helmet"); // crafted armour, one level: 30
const eternalFireball = byName("Eternal Fireball III"); // an eternal spell, one level: 45
const eclipsedBlade = byName("Eclipsed Blade"); // loot, levels 1 to 55
const text = (controls: Element[]) => renderToStaticMarkup(createElement("div", null, ...controls.filter((e) => e.props.className?.startsWith?.("ke-note"))));

test("the game's rule: an item keeps upgrades + its type's level range, a one-level item exactly one level", () => {
  expect(levels.keptRange({ slot: 0, itemId: bullHelmet, count: 1, level: 40, upgrades: 2, maxUpgrades: 3 })).toMatchObject({ min: 30, max: 30, lo: 32, hi: 32 });
  expect(levels.keptLevel({ slot: 0, itemId: bullHelmet, count: 1, level: 40, upgrades: 2, maxUpgrades: 3 })).toBe(32);
  expect(levels.keptLevel({ slot: 0, itemId: bullHelmet, count: 1, level: 12, upgrades: 2, maxUpgrades: 3 })).toBe(32);
  expect(levels.keptLevel({ slot: 0, itemId: eternalFireball, count: 1, level: 60, upgrades: 0, maxUpgrades: 5 })).toBe(45);
  expect(levels.keptLevel({ slot: 0, itemId: eternalFireball, count: 1, level: 47, upgrades: 2, maxUpgrades: 5 })).toBe(47);
  expect(levels.keptLevel({ slot: 0, itemId: eclipsedBlade, count: 1, level: 80, upgrades: 2, maxUpgrades: 4 })).toBe(57);
  expect(levels.keptLevel({ slot: 0, itemId: eclipsedBlade, count: 1, level: 30, upgrades: 2, maxUpgrades: 4 })).toBe(30);
  expect(levels.keptLevel({ slot: 0, itemId: eclipsedBlade, count: 1, level: 2, upgrades: 2, maxUpgrades: 4 })).toBe(3);
  // the game subtracts unsigned: a level below its upgrades counts as far above the range
  expect(levels.keptLevel({ slot: 0, itemId: eclipsedBlade, count: 1, level: 1, upgrades: 2, maxUpgrades: 4 })).toBe(57);
  // no rule known: no level, an unknown id, a mod's item
  expect(levels.keptLevel({ slot: 0, itemId: eclipsedBlade, count: 1 })).toBe(null);
  expect(levels.keptLevel({ slot: 0, itemId: 0x7f00abcd, count: 1, level: 9 })).toBe(null);
  const table = items as Record<string, any>;
  const original = table[eclipsedBlade];
  try {
    table[eclipsedBlade] = { ...original, modded: true };
    expect(levels.keptRange({ slot: 0, itemId: eclipsedBlade, count: 1, level: 80 })).toBe(null);
  } finally { table[eclipsedBlade] = original; }
});

test("crafted armour and eternal spells: the level is fixed by the game, the rule is shown, typing is impossible", () => {
  for (const deck of [false, true]) {
    for (const [itemId, level, upgrades, fixed] of [[bullHelmet, 32, 2, 30], [eternalFireball, 45, 0, 45]] as const) {
      let edited: Entry = { slot: 0, itemId, count: 1, level, upgrades, maxUpgrades: 5 };
      const controls = form(edited, (e) => { edited = e; }, { deck, askNumber: () => { throw new Error("no number pad for a fixed level"); } });
      expect(controls.find((e) => e.type === Stepper && e.props.label === "Level")).toBeUndefined();
      expect(renderToStaticMarkup(createElement("div", null, ...controls))).toContain(`>${level}<`);
      expect(text(controls)).toContain(`this item has one level (${fixed}), plus its upgrades. Any other level is reset when the world loads`);
      expect(text(controls)).not.toContain("is reset to");
      // the level still moves with the upgrades, as in the game
      control(controls, UpgradePick).props.onChange(upgrades + 1);
      expect(edited).toMatchObject({ level: fixed + upgrades + 1, upgrades: upgrades + 1 });
    }
  }
});

test("a loot weapon's level edits stay within its range plus upgrades, desktop, keyboard and Deck", () => {
  let edited: Entry = { slot: 0, itemId: eclipsedBlade, count: 1, level: 32, upgrades: 2, maxUpgrades: 4 };
  let level = control(form(edited, (e) => { edited = e; }), Stepper, "Level");
  expect([level.props.min, level.props.max]).toEqual([3, 57]);
  expect(text(form(edited, () => {}))).toContain("The game keeps levels 3 to 57: this item&#x27;s range (1 to 55) plus its upgrades");
  const input = renderControl(level).find((e) => e.type === "input")!;
  input.props.onChange({ target: { value: "256" } });
  expect(edited.level).toBe(57);
  input.props.onChange({ target: { value: "40" } });
  expect(edited.level).toBe(40);
  input.props.onChange({ target: { value: "-1" } });
  expect(edited.level).toBe(3);
  edited = { ...edited, level: 57 };
  level = control(form(edited, (e) => { edited = e; }), Stepper, "Level");
  renderControl(level).find((e) => e.props["aria-label"] === "+1")!.props.onClick();
  expect(edited.level).toBe(57);
  let pad: Record<string, any> = {};
  const env = { deck: true, askNumber: (o: Record<string, any>) => { pad = o; } };
  level = control(form(edited, (e) => { edited = e; }, env), Stepper, "Level");
  renderControl(level, env).find((e) => e.props["data-deck-id"])!.props.onClick();
  expect([pad.min, pad.max]).toEqual([3, 57]);
  pad.onDone(999);
  expect(edited.level).toBe(57);
  // upgrades move the level and the range together
  control(form(edited, (e) => { edited = e; }), UpgradePick).props.onChange(4);
  expect(edited).toMatchObject({ level: 59, upgrades: 4 });
});

test("an item without upgrades (a gem in the bag, an item kept at one level): the rule says no upgrades", () => {
  let edited: Entry = { slot: 0, itemId: gemId, count: 1, level: 40 };
  const controls = form(edited, (e) => { edited = e; });
  expect(text(controls)).toContain("The game keeps levels 1 to 105 for this item. Any other level is reset when the world loads.");
  expect(text(controls)).not.toContain("upgrades");
  const level = control(controls, Stepper, "Level");
  expect([level.props.min, level.props.max]).toEqual([1, 105]);
  const fixed = form({ slot: 0, itemId: eternalFireball, count: 1, level: 45 }, () => {});
  expect(text(fixed)).toContain("Fixed by the game: this item has one level (45). Any other level is reset when the world loads.");
});

test("a loaded level the game resets is shown as saved, with a warning and the level the game keeps on offer", () => {
  for (const deck of [false, true]) {
    let edited: Entry = { slot: 0, itemId: bullHelmet, count: 1, level: 40, upgrades: 2, maxUpgrades: 3 };
    let calls = 0;
    const controls = form(edited, (e) => { calls++; edited = e; }, { deck });
    expect(calls).toBe(0);
    expect(renderToStaticMarkup(createElement("div", null, ...controls))).toContain(">40<");
    expect(text(controls)).toContain("Level 40 is reset to 32 when the world loads.");
    const use = controls.find((e) => e.type === "button" && e.props["data-deck-id"] === "item-level-kept")!;
    expect(renderToStaticMarkup(use)).toContain("Use 32");
    use.props.onClick();
    expect(edited.level).toBe(32);
  }
});

test("new items from the catalog get a level the game keeps", () => {
  expect(newEntry(eternalFireball, 0, 1, undefined, 50).level).toBe(45);
  expect(newEntry(bullHelmet, 0, 1, undefined, 50).level).toBe(30);
  expect(newEntry(eclipsedBlade, 0, 1, undefined, 60).level).toBe(55);
  expect(newEntry(eclipsedBlade, 0, 1, undefined, 20).level).toBe(20);
  expect(newEntry(gemId, 0, 1, undefined, 999).level).toBe(105);
  // a template is a new item too: its level moves into the rule, its upgrades and rarity stay
  expect(newEntry(bullHelmet, 3, 1, { slot: 9, itemId: bullHelmet, count: 1, level: 99, upgrades: 2, maxUpgrades: 3 }))
    .toMatchObject({ slot: 3, level: 32, upgrades: 2, maxUpgrades: 3 });
});

test("Save says which saved levels the game will reset: worn, inventory and backpack", () => {
  const model = {
    equipment: [{ slot: 5, itemId: bullHelmet, count: 1, level: 40, upgrades: 2, maxUpgrades: 3 }, { slot: 6, itemId: bullHelmet, count: 1, level: 32, upgrades: 2, maxUpgrades: 3 }],
    main: [{ slot: 1, itemId: eternalFireball, count: 1, level: 60, upgrades: 0, maxUpgrades: 5 }, { slot: 2, itemId: eclipsedBlade, count: 1, level: 40, upgrades: 2, maxUpgrades: 4 }],
    extra: [{ slot: 0, itemId: 0x7f00abcd, count: 1, level: 200 }],
  };
  expect(levels.levelResets(model).map((r: { entry: Entry; kept: number }) => [r.entry.slot, r.kept])).toEqual([[5, 32], [1, 45]]);
  expect(session.levelResetNote(model)).toBe("When the world loads, the game resets the level of 2 items: Brazen Bull Helmet 40 → 32, Eternal Fireball III 60 → 45.");
  expect(session.levelResetNote({ ...model, equipment: [], main: model.main.slice(1) })).toBe(null);
});

// Review of fix-save-levels: rebalance_perks_and_level counts the upgrades only for a type with perks (perkIds[0] set;
// docs/re/items.md "Levels the game keeps"). A type without perks (the Wooden Shield, starter armour, the stone tools,
// torches, gems) keeps exactly its range, whatever upgrades the save holds. The editor's own new items of such a type
// carry an upgrade slot (newEntry), so an upgrade edit used to be saved as a level the game resets, then warned about
// the level the game had kept.
const woodenShield = byName("Wooden Shield"); // no perks, one level: 3
const shield = (changes: Partial<Entry> = {}): Entry => ({ slot: 0, itemId: woodenShield, count: 1, level: 3, upgrades: 0, maxUpgrades: 1, ...changes });

test("a type without perks keeps exactly its range: upgrades in the save do not count", () => {
  expect(levels.keptRange(shield({ upgrades: 1 }))).toMatchObject({ min: 3, max: 3, lo: 3, hi: 3 });
  expect(levels.keptLevel(shield({ upgrades: 1 }))).toBe(3);
  expect(levels.keptLevel(shield({ level: 4, upgrades: 1 }))).toBe(3);
  expect(levels.keptLevel(shield({ level: 0, upgrades: 1 }))).toBe(3); // no unsigned wrap without upgrades
  // a type with perks still counts them (the Brazen Bull Helmet: 30 plus the upgrade)
  expect(levels.keptLevel({ ...shield({ upgrades: 1 }), itemId: bullHelmet })).toBe(31);
  // the editor's new shield, then an upgrade: the level stays the one the game keeps
  const made = newEntry(woodenShield, 0, 1, undefined, 20);
  expect(made).toMatchObject({ level: 3, upgrades: 0, maxUpgrades: 1 });
  let edited: Entry = made;
  control(form(edited, (e) => { edited = e; }), UpgradePick).props.onChange(1);
  expect(edited).toMatchObject({ level: 3, upgrades: 1 });
  expect(levels.clampItemLevel(edited, 4)).toBe(3);
  // what the game keeps is not flagged, and the rule promises no upgrades
  for (const deck of [false, true]) {
    const controls = form(shield({ upgrades: 1 }), () => {}, { deck });
    expect(text(controls)).toContain("Fixed by the game: this item has one level (3). Any other level is reset when the world loads.");
    expect(text(controls)).not.toContain("plus its upgrades");
    expect(text(controls)).not.toContain("is reset to");
    expect(text(controls)).not.toMatch(/= base \d/); // no "base 2 + 1 upgrade" split: the game counts none
  }
  expect(levels.levelResets({ equipment: [shield({ upgrades: 1 })], main: [shield({ level: 4, upgrades: 1 })] })
    .map((r: { entry: Entry; kept: number }) => [r.entry.level, r.kept])).toEqual([[4, 3]]);
});

test("upgrades and rarity preserve the base level, within the instance upgrade capacity", () => {
  let edited = hat();
  let controls = form(edited, (e) => { edited = e; });
  control(controls, UpgradePick).props.onChange(5);
  expect(edited).toMatchObject({ level: 15, upgrades: 5, maxUpgrades: 5 });
  controls = form(edited, (e) => { edited = e; });
  control(controls, RarityPick).props.onChange(1);
  expect(edited).toMatchObject({ level: 11, upgrades: 1, maxUpgrades: 1 });
});

// A mod's item: the editor does not know the game's range for it, so only the save's byte bounds its level.
const modded = <T,>(run: () => T): T => {
  const table = items as Record<string, any>;
  const original = table[hatId];
  table[hatId] = { ...original, modded: true };
  try { return run(); } finally { table[hatId] = original; }
};

test("typed and pasted levels of a mod's item fit the byte", () => modded(() => {
  let edited = hat();
  const controls = form(edited, (e) => { edited = e; });
  expect(text(controls)).toContain("An item from a mod: the editor cannot tell which levels the game keeps for it.");
  const level = control(controls, Stepper, "Level");
  expect(level.props.max).toBe(255);
  const input = renderControl(level).find((e) => e.type === "input")!;
  input.props.onChange({ target: { value: "256" } }); // typed or pasted
  expect(edited.level).toBe(255);
  input.props.onChange({ target: { value: "11.9" } });
  expect(edited.level).toBe(11);
  input.props.onChange({ target: { value: "-1" } });
  expect(edited.level).toBe(2); // total level cannot be less than applied upgrades
}));

test("a keyboard step and the Deck number pad use the same byte limit for a mod's item", () => modded(() => {
  let edited = hat({ level: 254 });
  let level = control(form(edited, (e) => { edited = e; }), Stepper, "Level");
  const plus = renderControl(level).find((e) => e.props["aria-label"] === "+1")!;
  plus.props.onClick(); // the same handler is activated by Enter/Space or Deck A
  expect(edited.level).toBe(255);
  let pad: Record<string, any> = {};
  const env = { deck: true, askNumber: (o: Record<string, any>) => { pad = o; } };
  level = control(form(edited, (e) => { edited = e; }, env), Stepper, "Level");
  renderControl(level, env).find((e) => e.props["data-deck-id"])!.props.onClick();
  expect(pad.max).toBe(255);
  pad.onDone(999);
  expect(edited.level).toBe(255);
  pad.onDone(11.9);
  expect(edited.level).toBe(11);
  pad.onDone(-1);
  expect(edited.level).toBe(2);
}));

// Owner rule (no id line under names, 11-29): the inspector names the item and gives its facts; the game's internal
// name (Armor_T5_..._Helmet) is no line of its own, only on a hover over the name.
test("the inspector shows the item's name, its internal game name only on a hover, desktop and Deck", () => {
  const debug: string = (items as Record<string, any>)[bullHelmet].debug;
  expect(debug).toMatch(/^Armor_/);
  for (const deck of [false, true]) {
    const html = renderToStaticMarkup(createElement(EditorEnv.Provider, { value: { deck } },
      createElement(Inspector, { entry: { slot: 5, itemId: bullHelmet, count: 1, level: 31, upgrades: 1, maxUpgrades: 3 }, onChange: () => {} })));
    expect(html).toContain(">Brazen Bull Helmet</h2>");
    // no text shows it (the hover and the icon's file name aside)
    expect(html.replace(/ (title|src)="[^"]*"/g, "")).not.toContain(debug);
    expect(html).toContain(`title="${debug}"`);
    expect(html).not.toContain("ke-debug");
  }
});

test("socketed gems fit the byte (the socket's level is not re-levelled by the item rule)", () => {
  const bytes = Buffer.alloc(5);
  bytes.writeUInt32LE(gemId);
  bytes[4] = 200;
  let edited = hat({ socket: bytes.toString("hex") });
  const level = control(form(edited, (e) => { edited = e; }), Stepper, "Gem level");
  expect(level.props.value).toBe(200); // loaded value is shown, not normalized on render
  expect(level.props.max).toBe(255);
  renderControl(level).find((e) => e.type === "input")!.props.onChange({ target: { value: "999" } });
  expect(Buffer.from(edited.socket!, "hex")[4]).toBe(255);
});

test("loaded out-of-range levels, upgrades and rarity are not changed by rendering or an unrelated edit", async () => {
  const c = await character();
  const original = hat({ level: 255, upgrades: 7, maxUpgrades: 9, count: 2 });
  c.main = [{ ...original }];
  const before = buildCharacter(c);
  let edited = original;
  let calls = 0;
  const controls = form(original, (e) => { calls++; edited = e; });
  expect(calls).toBe(0);
  expect(renderToStaticMarkup(createElement("div", null, ...controls))).toContain(">255<");
  const upgrades = control(controls, UpgradePick);
  expect(upgrades.props.value).toBe(7);
  expect(upgrades.props.max).toBe(9);
  expect(renderToStaticMarkup(control(controls, RarityPick))).toContain(">9</span>");
  // the game will reset this level: the editor says so and changes nothing by itself
  expect(text(controls)).toContain("Level 255 is reset to 17 when the world loads.");
  control(controls, Stepper, "Amount").props.onChange(1);
  expect(edited).toMatchObject({ level: 255, upgrades: 7, maxUpgrades: 9, count: 1 });
  c.main = [original];
  expect(Buffer.compare(buildCharacter(parseCharacter(before, isItem, isSkill)), before)).toBe(0);
});

test("moving and duplicating loaded values preserve their level, rarity, upgrades and socket", async () => {
  const c = await character();
  const original = hat({ level: 255, upgrades: 7, maxUpgrades: 9, socket: "00000000ff" });
  const model = { ...c, main: [original], extra: [] };
  const moved = replaceSlots(model, [["main:0", null], ["extra:0", original]]);
  const duplicated = replaceSlots(moved, [["main:1", moved.extra[0]]]);
  expect(moved.extra[0]).toEqual(original);
  expect(duplicated.main[0]).toEqual({ ...original, slot: 1 });
  const saved = parseCharacter(buildCharacter(duplicated), isItem, isSkill);
  expect(saved.extra[0]).toMatchObject(original);
  expect(saved.main[0]).toMatchObject({ ...original, slot: 1 });
});

test("upgrade edits use the saved instance capacity, not a fixed five-upgrade cap", () => {
  let edited = hat({ level: 255, upgrades: 7, maxUpgrades: 9 });
  control(form(edited, (e) => { edited = e; }), UpgradePick).props.onChange(255);
  // rarity was not edited; the edited level is the one the game keeps (the hat's one level, 10, plus 9 upgrades)
  expect(edited).toMatchObject({ level: 19, upgrades: 9, maxUpgrades: 9 });
});

test("a catalog template is a new item and bounds its level, applied upgrades and rarity", () => {
  const entry = newEntry(hatId, 3, 1, hat({ level: 999, upgrades: 999, maxUpgrades: 999 }));
  expect(entry).toMatchObject({ slot: 3, count: 1, level: 255, upgrades: 255, maxUpgrades: 255 });
  // the hat's one level is 10: the game would give a level-0 hat level 10
  expect(newEntry(hatId, 3, 1, hat({ level: -1, upgrades: -1, maxUpgrades: -1 })))
    .toMatchObject({ level: 10, upgrades: 0, maxUpgrades: 0 });
  modded(() => expect(newEntry(hatId, 3, 1, hat({ level: -1, upgrades: -1, maxUpgrades: -1 })))
    .toMatchObject({ level: 0, upgrades: 0, maxUpgrades: 0 }));
});

test("unknown, incomplete and modded item data fall back to the byte bound", () => {
  const table = items as Record<string, any>;
  const original = table[hatId];
  for (const info of [undefined, { ...original, maxLevel: undefined }, { ...original, minLevel: 0, maxLevel: 0 }, { ...original, modded: true }]) {
    try {
      if (info) table[hatId] = info; else delete table[hatId];
      let edited = hat({ level: 255, upgrades: 0, maxUpgrades: 255 });
      const controls = form(edited, (e) => { edited = e; });
      expect(control(controls, Stepper, "Level").props.max).toBe(255);
      expect(control(controls, UpgradePick).props.max).toBe(255);
      control(controls, UpgradePick).props.onChange(256);
      expect(edited.upgrades).toBe(255);
      expect(edited.level).toBe(255);
    } finally { table[hatId] = original; }
  }
});

test("even item data above the byte range cannot make catalog levels overflow", () => {
  const table = items as Record<string, any>;
  const original = table[hatId];
  try {
    table[hatId] = { ...original, minLevel: 300, maxLevel: 999 };
    expect(newEntry(hatId, 0, 1, undefined, 999).level).toBe(255);
  } finally { table[hatId] = original; }
});

test("the real save API keeps byte-sized values above the catalog limits", async () => {
  const [file] = await api.listSaves();
  const model = await api.openSave(file.path);
  const index = model.main.findIndex((e: Entry) => e.slot === 24);
  const changed = { ...model, main: model.main.map((e: Entry, i: number) => i === index ? { ...e, level: 255, upgrades: 7, maxUpgrades: 9 } : e) };
  const saved = await api.writeSave(file.path, changed);
  expect(saved.model.main[index]).toMatchObject({ level: 255, upgrades: 7, maxUpgrades: 9 });
});

test("the real save API refuses non-byte levels and upgrades before serialization", async () => {
  const [file] = await api.listSaves();
  const model = await api.openSave(file.path);
  for (const [key, value] of [["level", 256], ["level", -1], ["level", 1.5], ["level", NaN], ["level", Infinity], ["upgrades", 256], ["maxUpgrades", 256]] as const) {
    const changed = { ...model, main: model.main.map((e: Entry, i: number) => i === 0 ? { ...e, [key]: value } : e) };
    await expect(api.writeSave(file.path, changed)).rejects.toThrow("Item levels and upgrades must be whole numbers from 0 to 255.");
  }
});

test("#320 the save API identifies both items and the displayed slot in each container", async () => {
  const [file] = await api.listSaves();
  const model = await api.openSave(file.path);
  const [a, b] = model.main;
  for (const [container, n] of [["main", 1], ["extra", 25]] as const) {
    const changed = { ...model, [container]: [{ ...a, slot: 0 }, { ...b, slot: 0 }] };
    await expect(api.writeSave(file.path, changed)).rejects.toThrow(`${n} · ${itemName(a.itemId)} / ${itemName(b.itemId)}`);
  }
});

test("#320 the save API rejects a stack outside the saved backpack even with an edited page count", async () => {
  const [file] = await api.listSaves();
  const model = await api.openSave(file.path);
  const changed = { ...model, backpackPages: 16, extra: [{ ...model.main[0], slot: 127 }] };
  await expect(api.writeSave(file.path, changed)).rejects.toThrow();
  expect((await api.openSave(file.path)).extra).toEqual(model.extra);
});
