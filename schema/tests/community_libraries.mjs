// SPDX-License-Identifier: MIT
// Offline editor checks. The token readers also enforce duplicate keys, SemVer and direct grants.
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import Ajv2020 from "../../launcher/node_modules/ajv/dist/2020.js";

const read = name => readFileSync(new URL("../" + name, import.meta.url), "utf8");
const fixture = name => read("fixtures/libraries/" + name + ".json");
const ajv = new Ajv2020({ strict: false, validateFormats: false, allErrors: true });
const validate = ajv.compile(JSON.parse(read("kiln.mod.schema.json")));
for (const name of ["market", "shop", "loyalty", "travel", "voyager", "observation/watcher", "legacy",
                    "blocks/wick", "blocks/camp-lights", "data/mint-shop"]) {
  assert(validate(JSON.parse(fixture(name))), name + JSON.stringify(validate.errors));
}
for (const row of JSON.parse(fixture("contract-cases")).cases) {
  // Duplicate tokens, exact integer bounds and uniqueness by individual field are parser checks.
  if (row.parserOnly) continue;
  const input = JSON.parse(fixture("market").replaceAll(row.replace, row.with));
  assert.equal(validate(input), row.accept, JSON.stringify(row) + JSON.stringify(validate.errors));
}
for (const observations of [{}, [], {"api.last": "depart"}, {"last": "voyager:api.depart"}, {"api.last": 1}]) {
  const watcher = JSON.parse(fixture("observation/watcher"));
  watcher.libraries.observations = observations;
  assert.equal(validate(watcher), false, JSON.stringify(observations));
}
console.log("Library editor schema accepts the reference packages and rejects malformed contract shapes.");

ajv.addSchema(JSON.parse(read("registry-function.schema.json")));
const functions = ajv.compile(JSON.parse(read("library-functions.schema.json")));
const valid = JSON.parse(fixture("observation/gameFunctions"));
assert(functions(valid), JSON.stringify(functions.errors));
for (const invalid of [
  { stableId: 1 }, { order: {} }, { trusted: true }, { stability: "internal" },
  { side: "both" }, { modes: ["observe", "cancel"] }, { taps: [] }, { thread: "any" },
  { address: 4 }, { returns: "opaquePtr" }, { displayName: "line\nbreak" },
  { params: [{ name: "destination", type: "u32", reg: "rdx" }] },
]) {
  assert.equal(functions({ ...valid, entries: [{ ...valid.entries[0], ...invalid }] }), false, JSON.stringify(invalid));
}
console.log("Private observation mapping follows the restricted registry schema.");

const selection = ajv.compile(JSON.parse(read("libraries.lock.schema.json")));
const source = { label: "amber", origin: "file", id: "amber", version: "1.0.0", path: "data/amber-1.0.0.kiln",
                 sha256: "ab".repeat(32) };
const input = { kind: "declaration", provider: "mint" };
const document = row => ({ format: 1, mode: "server", sources: [{ ...source, ...row }] });
for (const valid of [{}, { registryInput: input }, { registryInput: { kind: "contributor", provider: "market" } }])
  assert(selection(document(valid)), JSON.stringify(selection.errors));
for (const invalid of [{ label: "Bad label" }, { sha256: "ab" }, { origin: "download" }, { url: "remote" },
  { path: "/amber.kiln" }, { path: "a/../amber.kiln" }, { path: "a//amber.kiln" }, { path: "amber.dll" },
  { path: "C:\\amber.kiln" }, { registryInput: { kind: "declaration" } },
  { registryInput: { ...input, kind: "code" } }, { registryInput: { ...input, unchecked: true } }])
  assert(!selection(document(invalid)), JSON.stringify(invalid));
assert(!selection({ ...document({}), sources: [source, source] }));
console.log("Offline lock shape, path and explicit registry input roles validated.");

const sample = (name, file = "kiln.mod.json") =>
  JSON.parse(read("../mods/samples/Community/Local/" + name + "/" + file));
for (const name of ["Almanac", "Amber", "Barometer", "Chime", "Clockbook", "Cloudwatch", "Dungeon", "FirstQuote",
                    "Guild", "Ledger", "Loyalty", "Market", "MarketPrices", "Mint", "MintShop", "QuoteReminder",
                    "Rates", "Shop", "Skytime", "Timetable", "Travel", "Weatherlog"]) {
  assert(validate(sample(name)), name + JSON.stringify(validate.errors));
}
for (const [name, key] of [["Skytime", "provides"], ["Weatherlog", "uses"]]) {
  for (const fields of [{ input: "u32" }, { stage: "after" }, { role: "client" }, { units: "ticks" },
                        { sides: ["client"] }, { capabilities: ["weatherSample", "other"] }]) {
    const manifest = sample(name);
    Object.assign(manifest.libraries[key][0], fields);
    assert.equal(validate(manifest), false, name + JSON.stringify(fields));
  }
  assert(!validate({ ...sample(name), side: "both" }));
}
for (const name of ["Skytime", "Barometer"]) {
  const descriptor = sample(name, "gameFunctions.json");
  assert(functions(descriptor), name + JSON.stringify(functions.errors));
  for (const fields of [{ id: "foreign:api.field" }, { mapping: "other.label" }, { argument: "at" },
                        { catalog: "other.function" }, { capability: "other" }, { mode: "call" },
                        { symbol: "other" }, { address: 4 }, { trusted: true }]) {
    assert(!functions({ ...descriptor, entries: [{ ...descriptor.entries[0], ...fields }] }), JSON.stringify(fields));
  }
  assert(!functions({ ...descriptor, entries: [...descriptor.entries, ...valid.entries] }));
}
console.log("Installed C# examples and the checked catalog projection match the editor schema.");

ajv.addSchema(JSON.parse(read("common.schema.json")));
const state = ajv.compile(JSON.parse(read("state-mods.schema.json")));
for (const name of ["ordered", "mismatch", "optional", "overridden", "dependency", "unmatched", "recursion", "repacked"]) {
  const sample = JSON.parse(fixture("state/" + name));
  assert(state(sample), name + JSON.stringify(state.errors));
  if (name === "recursion") {
    const guard = sample.mods[0].library.members.find(m => m.id === "market:api.quote").lastCallRefusal;
    const path = [...guard.path];
    guard.path[0] = "/private/path";
    assert(!state(sample));
    guard.path = Array(17).fill("market:api.quote");
    assert(!state(sample));
    guard.path = path;
  }
  if (name === "unmatched") {
    const discount = sample.mods.find(m => m.id === "market").library.members.find(m => m.id === "market:api.discount");
    const row = discount.order[0];
    assert.equal(row.unmatchedAfter, 1);
    for (const bad of [-1, 9, "1", 0.5]) {
      discount.order[0] = { ...row, unmatchedAfter: bad };
      assert.equal(state(sample), false);
    }
    discount.order[0] = row;
  }
  const member = sample.mods[0].library.members[0];
  const report = sample.mods[0].library;
  for (const invalid of [
    { format: 2 }, { owner: "bad/path" }, { fn: "0x1234" }, { members: Array(65).fill(member) },
    { members: [{ ...member, payload: {} }] }, { members: [{ ...member, chain: [] }] },
    { members: [{ ...member, chain: Array(17).fill("shop") }] },
    { members: [{ ...member, chain: ["shop", "market", "../private"] }] },
    { members: [{ ...member, scope: "process" }] }, { members: [{ ...member, status: "OK" }] },
    { members: [{ ...member, id: "api.unqualified" }] }, { members: [{ ...member, calls: -1 }] },
  ]) {
    sample.mods[0].library = { ...report, ...invalid };
    assert.equal(state(sample), false, name + " accepted invalid " + Object.keys(invalid).join());
  }
  delete sample.mods[0].library;
  assert(state(sample), "existing mods.json must stay valid");
}
console.log("Host diagnostics carry only revision 1 members with bounded public fields.");

for (const [name, changes] of [["market", "changes"], ["mint", "mint-changes"]]) {
  const data = fixture("data/" + name);
  assert(validate(JSON.parse(data)), JSON.stringify(validate.errors));
  for (const change of JSON.parse(fixture("data/" + changes))) {
    const proposed = data.replaceAll(change.replace, change.with);
    assert.notEqual(data, proposed);
    if (!change.parserOnly) assert.equal(validate(JSON.parse(proposed)), change.accept, JSON.stringify(change));
  }
}
console.log("Applied scalar input requirements validated against the shared vectors.");

for (const name of ["orchard", "stall", "signs"]) {
  assert(validate(JSON.parse(fixture("peers/" + name))), name + JSON.stringify(validate.errors));
}
for (const change of JSON.parse(fixture("peers/changes"))) {
  const input = fixture("peers/" + change.name);
  const proposed = input.replaceAll(change.replace, change.with);
  assert.notEqual(input, proposed);
  if (!change.parserOnly) assert.equal(validate(JSON.parse(proposed)), false, JSON.stringify(change));
}
// Peer protocol members must not declare gameFunction either.
{
  const peerOrchard = JSON.parse(fixture("peers/orchard"));
  peerOrchard.apiVersion = "0.2.64";
  peerOrchard.libraries.peers[0].members[0] = {
    id: "stall:api.display", major: 1, range: "^1", kind: "gameFunction",
    role: "client", thread: "clientTick", scope: "world", effect: "query",
    input: "u32", output: { type: "text", maxBytes: 32 }, units: "priceLabel", modes: ["call"]
  };
  assert.equal(validate(peerOrchard), false, "peers must reject gameFunction");
}
console.log("Companion package declarations and local client requirements follow the peer vectors.");

for (const name of ["game-functions/orchard", "game-functions/harvester", "game-functions/banner"]) {
  assert(validate(JSON.parse(fixture(name))), name + JSON.stringify(validate.errors));
}
const gfBase = fixture("game-functions/orchard");
for (const row of JSON.parse(fixture("game-functions/cases")).cases) {
  if (row.parserOnly) continue;
  const proposed = gfBase.replace(row.replace, row.with);
  assert.notEqual(proposed, gfBase, "unused gameFunction case " + row.id);
  assert.equal(validate(JSON.parse(proposed)), row.accept, row.id + ": " + JSON.stringify(validate.errors));
}
// Consumer uses must also enforce the 0.2.64 API floor and modes rules.
{
  const harvester = JSON.parse(fixture("game-functions/harvester"));
  assert.equal(validate({ ...harvester, apiVersion: "0.2.63" }), false, "uses gameFunction on 0.2.63");
  assert.equal(validate({ ...harvester, apiVersion: "=0.2.63-libraries.1" }), false, "uses gameFunction on fixture");
}
// Weather observation rules remain enforced when declared on apiVersion 0.2.64.
{
  const sky64 = { ...sample("Skytime"), apiVersion: "0.2.64" };
  assert(validate(sky64), "Skytime on 0.2.64: " + JSON.stringify(validate.errors));
  const badSky64 = structuredClone(sky64);
  badSky64.libraries.provides[0].input = "u32";
  assert.equal(validate(badSky64), false, "non-weather function on 0.2.64 must fail");
  assert.equal(validate({ ...sky64, side: "both" }), false, "weather function on side both with 0.2.64 must fail");
}
assert(state(JSON.parse(fixture("state/game-function"))), "state/game-function: " + JSON.stringify(state.errors));
console.log("Game-function contracts, 0.2.64 floor, weather preservation and state diagnostics validated.");
