// Creature AI in blocks files: which actions and conditions the schema takes and which it refuses, and the sample's and the test mod's own
// blocks. Run: node schema/tests/npcai_blocks.mjs
import assert from "node:assert/strict";
import { readFileSync, readdirSync } from "node:fs";
import { createRequire } from "node:module";

const require = createRequire(new URL("../../launcher/package.json", import.meta.url));
const Ajv2020 = require("ajv/dist/2020.js");

const read = name => JSON.parse(readFileSync(new URL(`../${name}`, import.meta.url), "utf8"));
const ajv = new Ajv2020({ strict: false, validateFormats: false });
for (const name of ["common", "kiln-vfx", "kiln-quests"]) ajv.addSchema(read(`${name}.schema.json`));
const blocks = read("kiln-blocks.schema.json");
const whole = ajv.compile(blocks);

function check(kind, valid, invalid) {
  const validate = ajv.compile({ $ref: `${blocks.$id}#/$defs/${kind}` });
  for (const value of valid) assert.ok(validate(value), `${kind} ${JSON.stringify(value)}: ${JSON.stringify(validate.errors)}`);
  for (const value of invalid) assert.ok(!validate(value), `${kind} is taken: ${JSON.stringify(value)}`);
}

check("action", [
  { flee: true }, { on: "self", apply: "chilled" }, { summon: "imp" }, { summon: { creature: "imp", count: 16, seconds: 86400, side: "own" } },
  { play: "11111111-1111-1111-1111-111111111111", wait: true }, { type: "PauseAction" }, { type: "SetImmuneAction", immune: true },
], [
  { flee: false }, { summon: null }, { summon: { creature: " " } }, { summon: { creature: "x", count: 1.5 } }, { summon: { creature: "x", count: 17 } },
  { summon: { creature: "x", seconds: -1 } }, { heal: 0.1, summon: "x" }, { apply: null }, { heal: 2 }, { pause: [null, 1] }, {},
]);
check("condition", [
  { inCombat: false }, { state: ["Combat"] }, { enemiesNear: [2, 10] }, { alliesNear: { within: 10 } }, { summonsBelow: 0 }, { healthBelow: 0.5 },
  { not: { inCombat: true } }, { type: "RandomChanceConstrain", chance: 0.5 },
], [
  { summonsBelow: 1.5 }, { enemiesNear: [-1, 10] }, { state: "999" }, { chance: 0.1, hasTarget: true }, { state: [] }, { hitWithin: null }, { not: null },
]);
check("ai", [{ like: "companion", sight: 25 }], [{ like: "nobody" }]);
// A villager without combat takes ai and behaviour too: his side, how far he wanders, his own features, tune, a brain and how it sees, and
// refs to blocks (the block a ref names is checked at load). What only an enemy brain does is refused at its field, as Kiln.Blocks refuses it
// at load; with combat all of it passes.
const civilian = { name: "Tobin", body: "fisher" }, fighter = { ...civilian, combat: {} };
const both = [
  ["ai", "other:guard"], ["ai", { like: "still" }],
  ["ai", { faction: "PlayerAlly", sight: 20, moves: true, fights: false, roam: { fromHome: 25 }, enable: "Roaming",
    tune: { "ActiveNpcState.decisionSetup.sitWeight": "9" } }],
  ["behaviour", "other:moves"], ["behaviour", { brain: "guard" }],
  ["behaviour", { like: "none", attacks: [], rules: [], phases: [], brain: "greeter", perception: { occlusion: "voxels" } }],
];
const jab = { name: "jab", sequence: "8b1ad2c9-5e0c-4c5f-9c43-2a1de04b3f11", range: 3 };
const combatOnly = [
  ["ai", { like: "companion", aggro: 12 }], ["ai", { fights: true }], ["ai", { leash: 30 }], ["ai", { flee: { below: 0.2 } }],
  ["ai", { relations: { Vukah: "neutral" } }], ["ai", { pickTarget: "nearest" }], ["ai", { roam: { min: 2, fromHome: 25 } }],
  ["behaviour", { like: "vukah-melee" }], ["behaviour", { rules: [{ when: [{ inCombat: true }], do: [{ flee: true }] }] }],
  ["behaviour", { attacks: [jab] }], ["behaviour", { pickAttack: "jabs" }],
];
check("npc", [
  civilian, fighter,
  ...both.flatMap(([field, part]) => [{ ...civilian, [field]: part }, { ...fighter, [field]: part }]),
  ...combatOnly.map(([field, part]) => ({ ...fighter, [field]: part })),
  { ...fighter, ai: "guard", behaviour: "moves" },
], [
  ...combatOnly.map(([field, part]) => ({ ...civilian, [field]: part })),
  ...[{ ai: { sight: -1 } }, { behaviour: { brain: 5 } }, { behaviour: "" }, { ai: null }].map(bad => ({ ...fighter, ...bad })),
]);

// The same villager in a blocks file.
const npc = { name: "Tobin", body: "fisher", was: "tobin", talk: "greet", combat: { brain: "companion", styles: ["swordAndShield"] },
  ai: "guard", behaviour: "library:moves" };
const pack = { format: 1, ais: { guard: { like: "companion", sight: 25 } },
  npcs: { renamed: npc, neighbor: { name: "Eli", body: "villager" } } };
const takes = what => assert.ok(whole(pack), `${what}: ${JSON.stringify(whole.errors)}`);
const refuses = what => assert.ok(!whole(pack), `a blocks file is taken: ${what}`);
takes("a villager with combat");
for (const bad of [null, false, { brain: "unknown" }, { styles: [] }, { ai: "guard" }]) {
  npc.combat = bad;
  refuses(`combat ${JSON.stringify(bad)}`);
}
delete npc.combat;
takes("refs without combat");  // the block a ref names is checked at load
npc.ai = { like: "companion", sight: 25 };
refuses("the same written in");  // refused at its field
npc.ai = { faction: "PlayerAlly", roam: { fromHome: 25 } };
takes("a side and a roam without combat");
delete npc.ai;
delete npc.behaviour;
takes("neither");

for (const folder of ["mods/tests/npcai-test/blocks", "mods/samples/CreatureAi/blocks"]) {
  const at = new URL(`../../${folder}/`, import.meta.url), files = readdirSync(at).filter(name => name.endsWith(".json"));
  assert.ok(files.length, `no blocks in ${folder}`);
  for (const name of files) assert.ok(whole(JSON.parse(readFileSync(new URL(name, at), "utf8"))), `${folder}/${name}: ${JSON.stringify(whole.errors)}`);
}
console.log("creature AI blocks schema checks passed");
