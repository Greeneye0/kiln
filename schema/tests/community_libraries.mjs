// SPDX-License-Identifier: MIT
// Offline editor checks. The token readers also enforce duplicate keys, SemVer and direct grants.
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import Ajv2020 from "../../launcher/node_modules/ajv/dist/2020.js";

const read = name => readFileSync(new URL("../" + name, import.meta.url), "utf8");
const fixture = name => read("fixtures/libraries/" + name + ".json");
const ajv = new Ajv2020({ strict: false, validateFormats: false, allErrors: true });
const validate = ajv.compile(JSON.parse(read("kiln.mod.schema.json")));
for (const name of ["market", "shop", "loyalty", "travel", "voyager", "observation/watcher", "legacy"]) {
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
console.log("Library editor schema accepts all seven packages and rejects malformed contract shapes.");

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
