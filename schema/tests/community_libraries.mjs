// SPDX-License-Identifier: MIT
// Offline editor checks. The token readers also enforce duplicate keys, SemVer and direct grants.
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import Ajv2020 from "../../launcher/node_modules/ajv/dist/2020.js";

const read = name => readFileSync(new URL("../" + name, import.meta.url), "utf8");
const fixture = name => read("fixtures/libraries/" + name + ".json");
const ajv = new Ajv2020({ strict: false, validateFormats: false, allErrors: true });
const validate = ajv.compile(JSON.parse(read("kiln.mod.schema.json")));
for (const name of ["market", "shop", "loyalty", "travel", "voyager", "legacy"]) {
  assert(validate(JSON.parse(fixture(name))), name + JSON.stringify(validate.errors));
}
for (const row of JSON.parse(fixture("contract-cases")).cases) {
  // Duplicate tokens, exact integer bounds and uniqueness by individual field are parser checks.
  if (row.parserOnly) continue;
  const input = JSON.parse(fixture("market").replaceAll(row.replace, row.with));
  assert.equal(validate(input), row.accept, JSON.stringify(row) + JSON.stringify(validate.errors));
}
console.log("Library editor schema accepts all six packages and rejects malformed contract shapes.");
