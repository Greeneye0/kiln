import { describe, expect, test } from "bun:test";
import { emptyRegistryFixture, gateRegistryFixture, nativeShapedReport, registryFixture } from "../tests/fixtures/registryReport";
import { parseRegistryReport, reportFreshness, REPORT_LIMITS } from "../src/registry/report";
import de from "../src/i18n/de.json";
import enText from "../src/i18n/en.json";
import es from "../src/i18n/es.json";
import fr from "../src/i18n/fr.json";
import it from "../src/i18n/it.json";
import ja from "../src/i18n/ja.json";
import ko from "../src/i18n/ko.json";
import pl from "../src/i18n/pl.json";
import ptBR from "../src/i18n/pt-BR.json";
import ru from "../src/i18n/ru.json";
import zhCN from "../src/i18n/zh-CN.json";

const parse = (r: unknown) => parseRegistryReport(JSON.stringify(r));
describe("untrusted registry report", () => {
  test("reads the native format and ordered owners/operations", () => {
    const r = parse(registryFixture());
    expect(r.fields[0].baseOrigin).toBe("archive");
    expect(r.fields[0].writers.map(w => w.owner)).toEqual(["earlier", "stacker"]);
    expect(r.fields[0].writers[1].operation).toBe('{"mul":2}');
    expect(r.fields[0].winner).toBe("stacker");
    expect(r.fields[0].result).toBe("40");
    expect(r.baseOrigin).toBe("live");
  });
  test("empty is a valid report, not a missing file", () => expect(parse(emptyRegistryFixture()).empty).toBe(true));
  test("a declared registry's fields are Kiln fields; a field no registry has is still unknown", () => {
    const row = (registry: string, id: string, field: string) => ({ registry, id, field, applies: "now", base: { origin: "archive", value: 1 },
      writers: [{ kind: "registry", mod: "declared-edit-test", stage: "alter", n: 0, op: { mul: 10 }, value: 10, certainty: "certain" }], result: 10, winner: "declared-edit-test" });
    const fixture = registryFixture();
    const r = parse({ ...fixture, fields: [row("kiln:rarityRolls", "workshop-sample:sample-rolls", "weights.legendary"),
      row("workshop-sample:workshops", "workshop-sample:sawmill", "speed"), row("items", "game:fixture_stack", "noSuchField")],
      counts: { ...fixture.counts, fields: 3 } });
    expect(r.fields.map(f => f.field)).toEqual(["weights.legendary", "speed", r.fields[2].field]);
    expect(r.fields[2].field).not.toBe("noSuchField");
    expect(r.fields[2].field).toContain("noSuchField");
  });
  test("entry outcomes retain bounded Kiln provenance and distinguish pending intent from applied visibility", () => {
    const r = parse({ ...emptyRegistryFixture(),
      added: [{ registry: "items", id: "maker:logs", state: "pendingWorld", mod: "maker", source: "content/entries.json", like: "game:wood", base: "game:wood", address: "0xDEADBEEF" }],
      removed: [{ registry: "loot", id: "game:wood", state: "disabled", mod: "hide", source: "content/hide.json", reason: "hidden by hide" }],
      counts: { fields: 0, conflicts: 0, refused: 0, added: 1, removed: 1 },
    });
    expect(r.entries[0]).toMatchObject({ state: "pendingWorld", owner: "maker", source: "content/entries.json" });
    expect(r.entries[1]).toMatchObject({ state: "disabled", owner: "hide", reason: "hidden by hide" });
    expect(JSON.stringify(r)).not.toContain("DEADBEEF");
    const future = parse({ ...emptyRegistryFixture(), added: [{ registry: "items", id: "maker:logs", state: "future", mod: "x".repeat(10000) }] });
    expect(future.entries[0].state).toBe("");
    expect(future.entries[0].owner.length).toBeLessThanOrEqual(REPORT_LIMITS.text + 1);
  });
  test("refusals retain RestartRequired and Unproven reasons", () => {
    expect(parse(registryFixture()).refused.map(x => x.reason)).toEqual(registryFixture().refused.map(x => x.reason));
  });
  test("edits that wait for a restart are the refused rows with the token, counted over every row", () => {
    const r = parse(registryFixture());
    expect(r.restart.total).toBe(1);  // counts has no restartRequired here (an older Kiln): the rows it lists
    expect(r.restart.rows.map(x => x.owner)).toEqual(["late"]);
    expect(r.restart.rows[0].field).toBe("balance · levelCap");
    const counted = parse({ ...registryFixture(), counts: { ...registryFixture().counts, restartRequired: 7 } });
    expect(counted.restart.total).toBe(7);  // the native cap may leave rows out: the count says how many there are
    expect(counted.restart.rows.length).toBe(1);
    expect(parse(emptyRegistryFixture()).restart).toEqual({ total: 0, rows: [] });
    const raw = parse({ ...emptyRegistryFixture(), refused: [{ mod: "adv", source: "", stage: "alter", n: 0, registry: "items", id: "game:x", field: "secret.member", raw: true, reason: "RestartRequired: the base did not read secret.member at start" }],
      counts: { fields: 0, conflicts: 0, refused: 1, added: 0, removed: 0, restartRequired: 1 } });
    expect(raw.restart.rows[0].reason.startsWith("RestartRequired: ")).toBe(true);  // still counted, the raw path hidden
    expect(JSON.stringify(raw.restart)).not.toContain("secret.member");
    expect(() => parse({ ...registryFixture(), counts: { ...registryFixture().counts, restartRequired: -1 } })).toThrow();
  });
  test("does not upgrade unknown certainty to certain", () => {
    const r = registryFixture(); r.conflicts[0].certainty = "future";
    expect(parse(r).conflicts.map(x => x.certainty)).toEqual(["Unknown", "Best-effort drift"]);
  });
  test("journal naming is not certain observation", () => {
    const r = registryFixture(); r.fields[0].writers[0].certainty = "named";
    expect(parse(r).fields[0].writers[0].certainty).toBe("Named from journal");
  });
  test("archive-writer packages are named and drift rows are labelled best effort", () => {
    const r = registryFixture();
    r.fields[0].writers = [
      { kind: "archiveWriter", who: "shroudforge:alpha", op: 10, value: 10, certainty: "named" },
      { kind: "archiveWriter", who: "eml:bravo", op: 10, value: 10, certainty: "named" },
      { kind: "drift", who: "outside Kiln (best effort; suspects: xhl-core.dll)", op: 12, value: 12, certainty: "bestEffort" },
      ...r.fields[0].writers,
    ] as typeof r.fields[0].writers;
    const out = parse(r).fields[0].writers;
    expect(out.map(w => w.owner).slice(0, 3)).toEqual(["alpha (ShroudForge package)", "bravo (EML package)", "outside Kiln (best effort; suspects: xhl-core.dll)"]);
    expect(out.map(w => w.kind).slice(0, 3)).toEqual(["Wrote this entry before Kiln (archive)", "Wrote this entry before Kiln (archive)", "Changed outside Kiln"]);
    expect(out.map(w => w.certain)).toEqual([false, false, false, true, true]);
    expect(out[2].certainty).toBe("Best-effort drift");
    expect(out[3].kind).toBe("oldPack");
  });
  test("an archive-writer row claims no operation on the field: the journal names the entry", () => {
    const r = registryFixture();
    r.fields[0].writers = [
      { kind: "archiveWriter", who: "shroudforge:alpha", op: 10, value: 10, certainty: "named" },  // an older report's op is not shown either
      { kind: "archiveWriter", who: "eml:bravo", value: 10, certainty: "named" },
      ...r.fields[0].writers,
    ] as typeof r.fields[0].writers;
    const out = parse(r).fields[0].writers;
    expect(out[0].operation).toBe("Not known (kiln-eml's journal names the entry this package wrote, not this field)");
    expect(out[1].operation).toBe(out[0].operation);
    expect(out[1].value).toBe("10");
    expect(out[2].operation).not.toBe(out[0].operation);
  });
  test("an EML pass's journal names a field: the row says the field, still no operation (0.2.0-dev.31.18)", () => {
    const r = registryFixture();
    r.fields[0].writers = [
      { kind: "archiveWriter", who: "eml:bravo", value: 10, certainty: "named", named: "field" },
      { kind: "archiveWriter", who: "eml:alpha", value: 10, certainty: "named", named: "entry" },
      { kind: "archiveWriter", who: "shroudforge:old", value: 10, certainty: "named" },  // a report from before: the entry
      ...r.fields[0].writers,
    ] as typeof r.fields[0].writers;
    const out = parse(r).fields[0].writers;
    expect(out.map(w => w.kind).slice(0, 3)).toEqual(["Wrote this field before Kiln (archive)", "Wrote this entry before Kiln (archive)", "Wrote this entry before Kiln (archive)"]);
    expect(out[0].operation).toBe("Not known (kiln-eml's journal names this field as written by this package, not the value)");
    expect(out[1].operation).toBe("Not known (kiln-eml's journal names the entry this package wrote, not this field)");
    expect(out[0].owner).toBe("bravo (EML package)");
  });
  test("base.journal says whether the archive writer's packages are named", () => {
    const read = parse({ ...registryFixture(), base: { origin: "live", writer: "kiln-eml", journal: { state: "read", packages: 2, entries: 3, truncated: false, text: "x" } } });
    expect(read.journal).toBe("Archive-writer packages named from kiln-eml's change journal: 2 packages, 3 entries (named on the fields they changed, on recipes and loot by their element; an older journal names ShroudForge packages per entry, on items, drops and balance only).");
    const truncated = parse({ ...registryFixture(), base: { origin: "live", writer: "kiln-eml", journal: { state: "read", packages: 1, entries: 1, truncated: true } } });
    expect(truncated.journal).toContain("truncated");
    const none = parse({ ...registryFixture(), base: { origin: "live", writer: "shroudforge-hosted", journal: { state: "none", packages: 0, entries: 0, truncated: false, text: "hosted ShroudForge keeps no change journal" } } });
    expect(none.journal).toBe("Archive-writer packages are not named in this start: hosted ShroudForge keeps no change journal");
    expect(parse({ ...registryFixture(), base: { origin: "live", writer: "none", journal: { state: "none", packages: 0, entries: 0, truncated: false } } }).journal).toBe("");
    expect(parse(registryFixture()).journal).toBe("");  // a report from an older Kiln has no journal
    const stale = parse({ ...registryFixture(), base: { origin: "live", writer: "kiln-eml", journal: { state: "stale", packages: 0, entries: 0, truncated: false, text: "left by an earlier start" } } });
    expect(stale.journal).toBe("Archive-writer packages are not named in this start: left by an earlier start");
  });
  test("hosted ShroudForge's journal, a replayed package's writer and the replay lines (0.2.0-dev.32)", () => {
    const hosted = parse({ ...registryFixture(), base: { origin: "live", writer: "shroudforge-hosted", journal: { state: "read", packages: 2, entries: 3, truncated: false, text: "x", writer: "shroudforge" } } });
    expect(hosted.journal).toBe("Archive-writer packages named from hosted ShroudForge's change journal: 2 packages, 3 entries (named on the fields they changed, on recipes and loot by their element).");
    const r = registryFixture();
    r.fields[0].writers = [
      { kind: "archiveWriter", who: "shroudforge-hosted:unattributed", value: 10, certainty: "named" },
      { kind: "registry", mod: "replay.sf.betterstacks", standIn: true, op: 33, value: 33, certainty: "certain" },
      { kind: "registry", mod: "replay.eml.morestacks", standIn: true, op: 34, value: 34, certainty: "certain" },
      { kind: "registry", mod: "replay.sf.realmod", op: 35, value: 35, certainty: "certain" },
      ...r.fields[0].writers,
    ] as typeof r.fields[0].writers;
    const out = parse({ ...r, replay: [
      { who: "shroudforge:betterstacks", state: "replayed", text: "its Lua was not applied on this game build (boom); its effect recorded on build 0123abcd is replayed through the registry: 1 field(s)", fields: 1, recordedOn: "0123abcd" },
      { who: "", state: "refused", text: "replay/opt-in.json is not {...}: no package is opted in to effect replay", fields: 0 },
    ] });
    expect(out.fields[0].writers.map(w => w.owner).slice(0, 4)).toEqual([
      "A startup write of no package Kiln can name (hosted ShroudForge)",
      "betterstacks (ShroudForge package, replayed from its recorded effect)",
      "morestacks (EML package, replayed from its recorded effect)",
      "replay.sf.realmod",  // a Kiln mod with such an id, no standIn row: named as itself
    ]);
    // a winner that is a stand-in names the package; a Kiln mod of such an id stays itself
    const won = parse({ ...r, fields: [{ ...r.fields[0], winner: "replay.sf.betterstacks" }, { ...r.fields[0], winner: "replay.sf.realmod" }] });
    expect(won.fields.map(f => f.winner)).toEqual(["betterstacks (ShroudForge package, replayed from its recorded effect)", "replay.sf.realmod"]);
    expect(out.replay.map(x => x.line)).toEqual([
      "Effect replay, betterstacks (ShroudForge package): replayed. its Lua was not applied on this game build (boom); its effect recorded on build 0123abcd is replayed through the registry: 1 field(s)",
      "Effect replay, the opt-in file: not replayed. replay/opt-in.json is not {...}: no package is opted in to effect replay",
    ]);
    expect(out.replay.map(x => [x.who, x.state, x.optIn])).toEqual([["shroudforge:betterstacks", "replayed", false], ["", "refused", false]]);
    expect(parse(registryFixture()).replay).toEqual([]);  // a report without replay rows
    expect(() => parse({ ...registryFixture(), replay: [{ who: 7, state: "replayed", text: "x", fields: 0 }] })).toThrow();
  });
  // review-j3: every package is recorded by default and listed with its opt-in (the Conflicts page's toggle); a stand-in
  // writer is named by its package through the row's "mod", so an id with a capital letter (a hashed mod id) reads as itself
  test("effect replay rows: every package with its opt-in, and the stand-in named through the row's mod id", () => {
    const r = registryFixture();
    r.fields[0].writers = [
      { kind: "registry", mod: "replay.sf.betterstacks.1a2b3c4d", standIn: true, op: 33, value: 33, certainty: "certain" },
      ...r.fields[0].writers,
    ] as typeof r.fields[0].writers;
    const out = parse({ ...r, replay: [
      { who: "shroudforge:BetterStacks", state: "replayed", text: "x", fields: 1, optIn: true, mod: "replay.sf.betterstacks.1a2b3c4d" },
      { who: "eml:more-recipes", state: "recorded", text: "its Lua ran this start: its effect is recorded (2 field(s)), replayable after a game update", fields: 2, optIn: false, mod: "replay.eml.more-recipes" },
    ] });
    expect(out.replay.map(x => [x.who, x.state, x.optIn])).toEqual([["shroudforge:BetterStacks", "replayed", true], ["eml:more-recipes", "recorded", false]]);
    expect(out.replay[1].line).toBe("Effect replay, more-recipes (EML package): recorded. its Lua ran this start: its effect is recorded (2 field(s)), replayable after a game update");
    expect(out.fields[0].writers[0].owner).toBe("BetterStacks (ShroudForge package, replayed from its recorded effect)");
    // a conflict line whose loser is the stand-in names the package too
    const lost = parse({ ...r, replay: [{ who: "shroudforge:BetterStacks", state: "replayed", text: "x", fields: 1, optIn: true, mod: "replay.sf.betterstacks.1a2b3c4d" }],
      conflicts: [{ ...r.conflicts[0], winner: "stacker", loser: "replay.sf.betterstacks.1a2b3c4d" }] });
    expect(lost.conflicts[0].loser).toBe("BetterStacks (ShroudForge package, replayed from its recorded effect)");
  });
  // review-j3 (J3b, sfi R3): a run-time writer of kiln mode (kind runtimeWriter, who shroudforge:<package>) is named as an
  // archive-writer package is, with its own kind text; so is the field's winner and a conflict line's writer it names
  test("a run-time writer of kiln mode is named as its package, with its kind", () => {
    const r = registryFixture();
    r.fields[0].writers = [
      ...r.fields[0].writers,
      { kind: "runtimeWriter", who: "shroudforge:big_stacks", op: 777, value: 777, certainty: "named" },
    ] as typeof r.fields[0].writers;
    const out = parse({ ...r, fields: [{ ...r.fields[0], winner: "shroudforge:big_stacks" }],
      conflicts: [{ ...r.conflicts[0], winner: "shroudforge:big_stacks", loser: "stacker" }] });
    const w = out.fields[0].writers[out.fields[0].writers.length - 1];
    expect([w.owner, w.kind, w.certain]).toEqual(["big_stacks (ShroudForge package)", "Changed at run time (Kiln's interpreter)", false]);
    expect(out.fields[0].winner).toBe("big_stacks (ShroudForge package)");
    expect(out.conflicts[0].winner).toBe("big_stacks (ShroudForge package)");
    // named from kiln.assets' write records, not a journal (the J3b lab's registry.json said "Named from journal" here)
    expect(w.certainty).toBe("Named from Kiln's write records");
    const line = parse({ ...r, fields: [{ ...r.fields[0], winner: "shroudforge:big_stacks" }],
      conflicts: [{ ...r.conflicts[0], winner: "shroudforge:big_stacks", loser: "stacker", certainty: "named" }] });
    expect(line.conflicts[0].certainty).toBe("Named from Kiln's write records");
    // a Kiln mod's own id is never read as a package (mod ids have no ':')
    expect(parse({ ...r, fields: [{ ...r.fields[0], winner: "stacker" }] }).fields[0].winner).toBe("stacker");
  });
  test.each(["null", "[]", "{}", "{", '{"format":2}'])("rejects invalid or unsupported document %s", text => {
    expect(() => parseRegistryReport(text)).toThrow();
  });
  test("the Gate's members: live values with holds and removals, events and actions, raw memory without its place, loaders (0.2.0-dev.32)", () => {
    const r = parse(gateRegistryFixture());
    const g = r.gate!;
    expect(g.holds).toBe(2);
    expect(g.holdMods).toBe(1);
    expect(g.worlds).toEqual(["server: step 90 · turns 90 · waiting 0 · turn 12 µs (longest 40) · hold lag 0"]);  // the idle client world is left out
    expect(g.live[0].place).toBe("creatureState.attributes.stamina");
    expect(g.live[0].writers[0]).toEqual({ who: "staminapin", text: "hold: at least, every step · new SDK · keys: 2 · when removed: kept" });
    expect(g.live[1].writers[0].text).toBe("one-time write · old SDK · keys: 1 · when removed: put back");
    // removed: true on a Gate instance writer (since 1.0: mod removed/reloaded, nothing of it left in the value)
    const withGone = gateRegistryFixture();
    (withGone.instance[0].writers as Record<string, unknown>[]).push({ who: "oldpin", kind: "hold:pin", generation: 1, keys: 1, removal: "revert", cadence: "step", removed: true });
    const parsedGone = parse(withGone);
    expect(parsedGone.gate!.live[0].writers[0].text).not.toContain("mod removed");
    expect(parsedGone.gate!.live[0].writers[1]).toEqual({
      who: "oldpin",
      text: "hold: pinned, every step · new SDK · keys: 1 · when removed: put back · mod removed, no longer in effect",
    });
    expect(g.removals.map(x => x.text)).toEqual(["gone · creatureState[e:3.1].health: put back",
      "gone · creatureState[e:3.1].attributes.stamina: left as it is: the game or another writer changed it", "failed · creatureState.health: set aside: the mod did not load"]);
    expect(g.removals[1].who).toBe("Changed by the game");
    expect(g.events[0]).toEqual({ title: "Event impactEvents · damage", writers: ["e1: writes 2 · overridden 1 times by e2", "e2: writes 1"] });
    expect(g.events[1]).toEqual({ title: "Action creatureState.damage", writers: ["oldcombat: calls 5 · by an older API, at once: 5"] });
    expect(g.raw[0].text).toBe("nativetick: memory write · old SDK · data");
    expect(g.raw[0].covered).toBe("This is the Kiln field items.maxStack");
    expect(JSON.stringify(g.raw)).not.toContain("secretTickRate");
    expect(JSON.stringify(g.raw)).not.toContain("DEADBEEF");
    expect(g.loaders).toEqual([{ text: "emf: hosted · packages: emf:big_stacks", ownCode: true, detail: "" },
      { text: "shroudlink: installed beside Kiln · best effort", ownCode: false, detail: "installed beside Kiln" }]);
    expect(r.declared[0].text).toBe("mymod:quests 1.0.0 · declared by mymod · fields: 3 · entries: 2");
    expect(r.assets[0].text).toBe("game:fixture_texture · texture · served: retexture");
    expect(r.assets[0].layers).toEqual(["oldtex · old SDK", "retexture · new SDK · served"]);
    expect(r.assetConflicts).toEqual(["game:fixture_texture: retexture's texture is served over oldtex's"]);
  });
  // review-gate-g14: a raw entry's removal (gate_core.cpp removed_row "raw[<ref>]": a symbol, a game path or an address) shows
  // what became of it under its owner, never where it was: the raw section hides the place, the removed-mods list must too
  test("a raw entry's removal says what became of it without its place", () => {
    const f = gateRegistryFixture();
    f.gate.removals.push({ mod: "nativetick", ref: "raw[sym:game.server.secretTickRate+0x10:4]", outcome: "restored", step: 81 },
      { mod: "nativetick", ref: "raw[game:ItemDesc/secret_wood/m_stackSize]", outcome: "reverted", step: 81 },
      { mod: "nativetick", ref: "raw[addr:0x1f2e3c:8]", outcome: "drifted", step: 81 });
    const g = parse(f).gate!;
    const raw = g.removals.slice(3);
    expect(raw.map(x => x.text)).toEqual(["nativetick · Raw memory: restored", "nativetick · Raw memory: put back",
      "nativetick · Raw memory: left as it is: the game or another writer changed it"]);
    expect(JSON.stringify(g.removals)).not.toMatch(/secretTickRate|secret_wood|m_stackSize|0x1f2e3c|sym:|addr:/);
    expect(g.removals[0].text).toBe("gone · creatureState[e:3.1].health: put back");  // a Kiln field keeps its name
  });
  // review-gate-g14: rows the native report left out at its cap (gate.truncated) and rows past this view's own limit are
  // counted, never dropped silently
  test("the Gate's sections count the rows left out, the native report's and this view's", () => {
    const f = gateRegistryFixture();
    expect(parse(f).gate!.omitted).toBe(0);
    f.gate.truncated = { removals: 3, raw: 1 } as typeof f.gate.truncated;
    f.instance = Array.from({ length: REPORT_LIMITS.rows + 2 }, (_, i) => ({ ...f.instance[0], field: `f${i}` }));
    const g = parse(f).gate!;
    expect(g.live).toHaveLength(REPORT_LIMITS.rows);
    expect(g.omitted).toBe(3 + 1 + 2);
  });
  test("a definitions writer says its generation and a game-based op both values; the field says old-SDK layers lie below new ones", () => {
    const r = parse(gateRegistryFixture());
    const logs = r.fields.find(f => f.id === "game:fixture_logs")!;
    expect(logs.mixed).toBe(true);
    expect(logs.writers.map(w => w.generation)).toEqual(["old SDK", "new SDK"]);
    expect(logs.writers[1].stacked).toBe("Computed on the game's 250; 2000 had it stacked on the value beneath");
    expect(logs.writers[0].stacked).toBe("");
    expect(r.fields[0].mixed).toBe(false);
  });
  test("a report without the Gate has none; a Gate member this launcher cannot read leaves the definitions readable", () => {
    const old = parse(registryFixture());
    expect(old.gate).toBeNull();
    expect(old.gateUnreadable).toBe(false);
    expect(old.declared).toEqual([]);
    const bad = parse({ ...gateRegistryFixture(), instance: [null] });
    expect(bad.gate).toBeNull();
    expect(bad.gateUnreadable).toBe(true);
    expect(bad.fields).toHaveLength(2);
    // review-gate-g14: each member on its own: an unreadable Gate member leaves the declared registries and the assets readable
    const one = parse({ ...gateRegistryFixture(), gate: { format: 1, written: "x" } });
    expect([one.gate, one.gateUnreadable]).toEqual([null, true]);
    expect(one.declared.map(d => d.text)).toEqual(["mymod:quests 1.0.0 · declared by mymod · fields: 3 · entries: 2"]);
    expect(one.assets.map(a => a.text)).toEqual(["game:fixture_texture · texture · served: retexture"]);
    const assetsBad = parse({ ...gateRegistryFixture(), assets: { entries: "x" } });
    expect(assetsBad.gate?.holds).toBe(2);
    expect(assetsBad.declared).toHaveLength(1);
    expect([assetsBad.assets, assetsBad.gateUnreadable]).toEqual([[], true]);
  });
  test("rejects oversized input before JSON parsing", () => expect(() => parseRegistryReport(" ".repeat(REPORT_LIMITS.bytes + 1))).toThrow("8 MiB"));
  test("an oversized report says where to read it in full", () => expect(() => parseRegistryReport(" ".repeat(REPORT_LIMITS.bytes + 1))).toThrow("kiln/state/registry.json"));
  test("a native-shaped 5,000-field report (about 1.4 MiB) parses", () => {
    const text = JSON.stringify(nativeShapedReport(5000));
    expect(text.length).toBeGreaterThan(1024 * 1024);
    const out = parseRegistryReport(text);
    expect(out.fields.length).toBe(REPORT_LIMITS.rows);
    expect(out.omitted).toBe(5000 - REPORT_LIMITS.rows);
  });
  test("a native-shaped report at the native field cap (20,000 rows) parses and counts what is left out", () => {
    const text = JSON.stringify(nativeShapedReport(20_000, 1, 26_000));
    expect(text.length).toBeLessThanOrEqual(REPORT_LIMITS.bytes);
    const out = parseRegistryReport(text);
    expect(out.fields.length).toBe(REPORT_LIMITS.rows);
    expect(out.omitted).toBe(26_000 - REPORT_LIMITS.rows);
  });
  test("hostile structure within the byte cap stays bounded", () => {
    expect(() => parseRegistryReport("[" + "[],".repeat(1_000_000) + "[]]")).toThrow("structure limit");
  });
  test("caps nesting before JSON parsing", () => expect(() => parseRegistryReport("[".repeat(70) + "0" + "]".repeat(70))).toThrow("nesting"));
  test("ignores unknown members without rendering them", () => {
    expect(JSON.stringify(parse({ ...registryFixture(), offset: "0xDEADBEEF", gameFunction: "SecretFunction" }))).not.toContain("SecretFunction");
  });
  test("refuses malformed rows instead of silently showing an empty report", () => {
    const r = { ...registryFixture(), fields: [null] };
    expect(() => parse(r)).toThrow();
  });
  test("bounds rows, writers and text and discloses omissions", () => {
    const r = registryFixture();
    r.fields = Array.from({ length: REPORT_LIMITS.rows + 1 }, () => ({ ...r.fields[0] }));
    r.fields[0].writers = Array.from({ length: 80 }, (_, n) => ({ ...r.fields[0].writers[0], mod: `writer${n}` }));
    r.refused[0].reason = "x".repeat(10000);
    const out = parse(r);
    expect(out.fields.length).toBe(REPORT_LIMITS.rows);
    expect(out.fields[0].writers.length).toBe(REPORT_LIMITS.writers);
    expect(out.fields[0].writers.at(-1)?.owner).toBe("writer79");
    expect(out.fields[0].writersOmitted).toBe(16);
    expect(out.refused[0].reason.length).toBeLessThanOrEqual(REPORT_LIMITS.text + 1);
    expect(out.omitted).toBeGreaterThan(0);
  });
  test("native truncation and list omission counts are visible", () => {
    const r = registryFixture();
    const field = { ...r.fields[0], writersLeftOut: 4, resultEntriesLeftOut: 6, base: { ...r.fields[0].base, entriesLeftOut: 3 } };
    const out = parse({ ...r, fields: [field], truncated: { ...r.truncated, fields: 20 } });
    expect(out.omitted).toBe(20);
    expect(out.fields[0].writersOmitted).toBe(4);
    expect(out.fields[0].result).toContain("6 omitted");
    expect(out.fields[0].base).toContain("3 omitted");
  });
  test("writer chains cut by native or by this view are counted for the report banner", () => {
    const r = registryFixture();
    const out = parse({ ...r, truncated: { ...r.truncated, writers: 7 } });
    expect(out.omitted).toBe(0);
    expect(out.writersOmitted).toBe(7);
    const many = { ...r.fields[0], writers: Array.from({ length: 70 }, (_, n) => ({ ...r.fields[0].writers[0], mod: `w${n}` })) };
    expect(parse({ ...r, fields: [many], truncated: { ...r.truncated, writers: 7 } }).writersOmitted).toBe(13);
  });
  test("a list-element writer keeps the element it changed; an element the lock does not know is hidden", () => {
    const r = registryFixture();
    const row = { ...r.fields[0], registry: "drops", id: "game:fixture_drops", field: "entries", writers: [
      { kind: "registry", mod: "loot", stage: "alter", n: 0, element: "entries[3].chance", op: { set: 0.5 }, value: 0.5, certainty: "certain" },
      { kind: "registry", mod: "odd", stage: "alter", n: 1, element: "SecretList[2].member", op: { set: 1 }, value: 1, certainty: "certain" },
      { kind: "registry", mod: "plain", stage: "alter", n: 2, op: 3, value: 3, certainty: "certain" },
    ] };
    const out = parse({ ...r, fields: [row] });
    expect(out.fields[0].writers.map(w => w.element)).toEqual(["entries[3].chance", "element details hidden", ""]);
    expect(JSON.stringify(out)).not.toContain("SecretList");
  });
  test("a raw map (buffs.configs, 0.2.0-dev.32): a key's own row, a writer that named a field by its key, its conflict and refusal say raw map", () => {
    const r = registryFixture();
    const buff = { registry: "buffs", id: "game:buff_748645cd", applies: "now", base: { origin: "archive", value: 7 } };
    const out = parse({ ...r,
      fields: [{ ...buff, field: "configs.0x33333333", rawMap: true, writers: [
                 { kind: "registry", mod: "power", stage: "alter", n: 0, op: 9, value: 9, certainty: "certain" }], result: 9, winner: "power" },
               { ...buff, field: "magnitude", base: { origin: "archive", value: 3 }, writers: [
                 { kind: "registry", mod: "named", stage: "alter", n: 0, op: 5, value: 5, certainty: "certain" },
                 { kind: "registry", mod: "power", stage: "alter", n: 1, op: 6, value: 6, rawMap: "configs.0xfe2ff8bc", certainty: "certain" },
                 { kind: "registry", mod: "odd", stage: "alter", n: 2, op: 7, value: 7, rawMap: "SecretList.0xfe2ff8bc", certainty: "certain" }],
                 result: 7, winner: "odd" }],
      conflicts: [{ field: "buffs[game:buff_748645cd].magnitude", registry: "buffs", id: "game:buff_748645cd", kind: "overridden", winner: "power", loser: "named",
                    certainty: "certain", rawMap: "configs.0xfe2ff8bc",
                    text: "buffs[game:buff_748645cd].magnitude (as configs.0xfe2ff8bc, raw map): power sets 6 over named's 5 (the later one wins) at 0xDEADBEEF" }],
      refused: [{ mod: "power", source: "content/raw.json", stage: "alter", n: 3, registry: "buffs", id: "game:buff_748645cd", field: "configs.0x44444444", rawMap: true,
                  reason: "buffs[game:buff_748645cd].configs.0x44444444: this buff carries no config 0x44444444 (a raw map edits the configs an entry has, it adds none); this edit was not applied" }],
    });
    expect(out.fields[0].rawMap).toBe(true);
    expect(out.fields[0].field).toBe("configs.0x33333333 (raw map: what this config means is not proven)");
    expect(out.fields[1].rawMap).toBe(false);
    expect(out.fields[1].writers.map(w => w.rawMap)).toEqual(["", "configs.0xfe2ff8bc", ""]);  // a key of no map field is no raw map key
    expect(out.conflicts[0].rawMap).toBe("configs.0xfe2ff8bc");
    expect(out.conflicts[0].text).toContain("configs.0xfe2ff8bc");
    expect(out.conflicts[0].text).not.toContain("DEADBEEF");  // a native address stays hidden
    expect(out.refused[0].field).toBe("buffs · game:buff_748645cd · configs.0x44444444");
    expect(JSON.stringify(out)).not.toContain("SecretList");
  });
  test("a conflict on a raw map key's own chain is labelled raw map, never 'named two ways'; a refusal keeps the key it names (review)", () => {
    const r = registryFixture();
    // two mods on a key no named field names: native report.cpp puts the key itself in the line's rawMap (compose.cpp apply_targets)
    const out = parse({ ...r,
      conflicts: [{ field: "buffs[game:buff_748645cd].configs.0x33333333", registry: "buffs", id: "game:buff_748645cd", kind: "overridden", winner: "b", loser: "a",
                    certainty: "certain", rawMap: "configs.0x33333333",
                    text: "buffs[game:buff_748645cd].configs.0x33333333 (raw map): b's value 9 overrides a's 8 (the later one wins)" }],
      refused: [{ mod: "power", source: "content/raw.json", stage: "alter", n: 3, registry: "buffs", id: "game:buff_748645cd", field: "configs.0x44444444", rawMap: true,
                  reason: "buffs[game:buff_748645cd].configs.0x44444444: this buff carries no config 0x44444444 (a raw map edits the configs an entry has, it adds none); this edit was not applied" }],
    });
    expect(out.conflicts[0].rawMap).toBe("");  // no named field takes part: not "one target named two ways"
    expect(out.conflicts[0].field).toBe("buffs[game:buff_748645cd].configs.0x33333333 (raw map: what this config means is not proven)");
    expect(out.refused[0].reason).toContain("carries no config 0x44444444");  // a config id the row names is no native detail
    expect(out.refused[0].reason).not.toContain("native detail hidden");
    // an address-like hex elsewhere stays hidden
    const hidden = parse({ ...r, refused: [{ mod: "m", stage: "alter", registry: "buffs", id: "game:buff_748645cd", field: "configs.0x44444444", rawMap: true,
                                            reason: "buffs[game:buff_748645cd].configs.0x44444444: failed at 0x7ff6deadbeef" }] });
    expect(hidden.refused[0].reason).not.toContain("7ff6deadbeef");
  });
  test("raw paths and native offsets never enter the view model", () => {
    const r = registryFixture();
    const field = { ...r.fields[0], raw: true, field: "SecretSetup.Offset" };
    const out = parse({ ...r, fields: [field], refused: [{ ...r.refused[0], reason: "Unmapped at RVA 0xDEADBEEF" }] });
    expect(JSON.stringify(out)).not.toContain("SecretSetup");
    expect(JSON.stringify(out)).not.toContain("DEADBEEF");
    expect(out.fields[0].field).toBe("Advanced field (details hidden)");
  });
  test("raw conflict/refusal paths stay hidden even without a retained field row", () => {
    const r = registryFixture();
    const out = parse({ ...r, fields: [],
      conflicts: [{ ...r.conflicts[0], field: "items[game:fixture_stack].SecretSetup.Offset", raw: true, text: "SecretSetup.Offset changed" }],
      refused: [{ ...r.refused[0], registry: "items", field: "SecretSetup.Offset", raw: true, reason: "Unproven: SecretSetup.Offset (mapping missing)" }],
    });
    expect(JSON.stringify(out)).not.toContain("SecretSetup");
  });
  test("live raw bind refusals hide repeated member paths while ordinary unknown-field reasons remain readable", () => {
    const r = registryFixture();
    const out = parse({ ...r, refused: [
      { mod: "advanced-mod", source: "content/raw.json", stage: "alter", n: 9,
        registry: "items", id: "game:fixture_stack", field: "Missing.Member", raw: true,
        reason: "items[game:fixture_stack].raw:Missing.Member: the member Missing.Member is not a writable member on this game build; this edit was not applied" },
      { mod: "advanced-mod", source: "content/raw.json", stage: "alter", n: 10,
        registry: "items", id: "game:fixture_stack", field: "maxStackSize", raw: true,
        reason: "items[game:fixture_stack].raw:maxStackSize: the member maxStackSize is not a writable member on this game build; this edit was not applied" },
      { mod: "typo", source: "content/typo.json", stage: "alter", n: 11,
        registry: "items", id: "game:fixture_stack", field: "maxStak",
        reason: "items has no field \"maxStak\"" },
    ] });
    expect(out.refused.slice(0, 2).map(row => row.field)).toEqual([
      "Advanced field (details hidden)", "Advanced field (details hidden)",
    ]);
    expect(JSON.stringify(out.refused)).not.toContain("Missing.Member");
    expect(JSON.stringify(out.refused)).not.toContain("maxStackSize");
    expect(out.refused[2].reason).toBe("items has no field \"maxStak\"");
    expect(out.refused[2].field).toContain("maxStak");
  });
  test("a refusal of a misspelled Kiln field keeps its native reason and is not called Advanced", () => {
    const r = registryFixture();
    const out = parse({ ...r, refused: [{ mod: "typo", source: "content/a.json", stage: "alter", n: 0, registry: "items", id: "game:fixture_stack",
      field: "maxStak", reason: "items has no field \"maxStak\"" }] });
    expect(out.refused[0].reason).toBe("items has no field \"maxStak\"");
    expect(out.refused[0].field).toContain("maxStak");
    expect(out.refused[0].field).toContain("Field unknown to this launcher");
    expect(JSON.stringify(out.refused)).not.toContain("Advanced");
  });
  test("a field or conflict a newer Kiln names is labelled unknown to this launcher, not Advanced", () => {
    const r = registryFixture();
    const out = parse({ ...r, fields: [{ ...r.fields[0], field: "futureField" }],
      conflicts: [{ ...r.conflicts[0], field: "items[game:fixture_stack].futureField", text: "stacker composes on earlier" }] });
    expect(out.fields[0].field).toBe("futureField (Field unknown to this launcher)");
    expect(out.conflicts[0].field).toBe("items[game:fixture_stack].futureField (Field unknown to this launcher)");
    expect(out.conflicts[0].text).toBe("stacker composes on earlier");
  });
  test("a refusal on a Kiln element path keeps its reason verbatim", () => {
    const r = registryFixture();
    const reason = "Unproven: drops.entries[2].chance is not proven for this build (no verified mapping); this edit was not applied";
    const out = parse({ ...r, refused: [{ mod: "loot", source: "", stage: "alter", n: 0, registry: "drops", id: "game:fixture_drops", field: "entries[2].chance", reason }] });
    expect(out.refused[0].reason).toBe(reason);
    expect(out.refused[0].field).toBe("drops · game:fixture_drops · entries[2].chance");
  });
  test("a refusal the runtime marks raw stays hidden", () => {
    const r = registryFixture();
    const out = parse({ ...r, refused: [{ mod: "adv", source: "", stage: "alter", n: 0, registry: "items", field: "SecretSetup.Member", raw: true,
      reason: "game:x: no entry" }] });
    expect(JSON.stringify(out.refused)).not.toContain("SecretSetup");
    expect(out.refused[0].field).toBe("Advanced field (details hidden)");
  });
  test("a Kiln field's conflict text never names a raw path a mod wrote", () => {
    const r = registryFixture();
    const out = parse({ ...r, conflicts: [
      { ...r.conflicts[0], kind: "overridden", text: "items[game:fixture_stack].maxStack: b sets 5 over a's raw path SecretDesc.m_stackSize (one place in the game on two scales; the later value wins)" },
      { ...r.conflicts[0], kind: "exclusive", text: "Conflict (one place, two scales): items[game:fixture_stack].maxStack and raw path SecretDesc.m_stackSize are one place in the game, which Kiln converts between them; a writes raw path SecretDesc.m_stackSize there and no conversion of a relative change is known here: b's relative edit is refused (a value would win)" },
    ] });
    expect(JSON.stringify(out.conflicts)).not.toContain("SecretDesc");
    expect(out.conflicts[0].text).toContain("raw path (details hidden)");
    expect(out.conflicts[1].text).toContain("items[game:fixture_stack].maxStack and raw path (details hidden) are one place");
  });
  test("a Kiln field's refusal reason never names a raw path a mod wrote", () => {
    const r = registryFixture();
    const out = parse({ ...r, refused: [
      { ...r.refused[1], reason: "Conflict (one place, two scales): items[game:fixture_stack].maxStack and raw path SecretDesc.m_stackSize are one place" },
      { ...r.refused[1], field: "", reason: "game:x: raw path \"SecretDesc.Member\" does not resolve on this game build (no member)" },
      { ...r.refused[1], field: "", reason: "items[game:x].raw:secretdesc.member: needs a restart; this edit was not applied" },
      { ...r.refused[1], field: "", reason: "Conflict (exclusive): a also writes items[game:x].SecretDesc.Member (raw); the later edit is refused" },
    ] });
    expect(JSON.stringify(out.refused).toLowerCase()).not.toContain("secretdesc");
    expect(out.refused[0].reason).toContain("items[game:fixture_stack].maxStack");
  });
  test("field rows carry stable keys by registry, id and field (not by position)", () => {
    const r = registryFixture();
    const a = { ...r.fields[0], id: "game:a" }, b = { ...r.fields[0], id: "game:b" };
    const one = parse({ ...r, fields: [a, b, b] }), two = parse({ ...r, fields: [b, a] });
    expect(one.fields.map(f => f.key)).toEqual(["items|game:a|maxStack|0", "items|game:b|maxStack|0", "items|game:b|maxStack|1"]);
    expect(two.fields[1].key).toBe(one.fields[0].key);
  });
  test("zero-width and bidi marks are removed and truncation never splits a surrogate pair", () => {
    const r = registryFixture();
    const out = parse({ ...r, refused: [{ ...r.refused[0], mod: "ev\u200bil\u200e\u200f\u061c\u2060\ufeff", reason: "x".repeat(REPORT_LIMITS.text - 1) + "😀tail" }] });
    expect(out.refused[0].owner).toBe("evil");
    expect(out.refused[0].reason).not.toMatch(/[\ud800-\udbff](?![\udc00-\udfff])/);
  });
  test("record members hidden from a value are marked, not silently dropped", () => {
    const r = registryFixture();
    const out = parse({ ...r, fields: [{ ...r.fields[0], result: { offset: 3, item: "game:x" } }] });
    expect(out.fields[0].result).toContain("game:x");
    expect(out.fields[0].result).toContain("1 hidden");
  });
  test("HTML is kept as plain text, never interpreted", () => {
    const r = registryFixture(); r.refused[0].reason = '<img src=x onerror="alert(1)">';
    expect(parse(r).refused[0].reason).toBe(r.refused[0].reason);
  });
  test("deep or wide values are bounded, not recursively stringified wholesale", () => {
    const r = registryFixture();
    const out = parse({ ...r, fields: [{ ...r.fields[0], result: Array(500).fill("value") }] });
    expect(out.fields[0].result.length).toBeLessThan(2000);
    expect(out.fields[0].result).toContain("omitted");
  });
});
describe("snapshot freshness", () => {
  const now = Date.now();
  const written = new Date(now - 1000).toISOString();
  test("stopped game is stale", () => expect(reportFreshness(written, { running: false }, now)).toContain("not running"));
  test("report from a previous process start is stale", () => expect(reportFreshness(written, { running: true, started: new Date(now).toISOString() }, now)).toContain("current game start"));
  test("old snapshot is stale even when the game is running", () => expect(reportFreshness(new Date(now - 86400001).toISOString(), { running: true }, now)).toContain("24 hours"));
  test("future clock is not presented as fresh", () => expect(reportFreshness(new Date(now + 600000).toISOString(), { running: true }, now)).not.toBeNull());
  test("unknown process state is explicit", () => expect(reportFreshness(written, undefined, now)).toContain("cannot be verified"));
  test("invalid process-start timestamp cannot establish freshness", () => expect(reportFreshness(written, { running: true, started: "invalid" }, now)).toContain("cannot be verified"));
  test("snapshot from this start is not stale", () => expect(reportFreshness(written, { running: true, started: new Date(now - 2000).toISOString() }, now)).toBeNull());
});

// Review (registry-eml-journal): the Conflicts page's archive-writer texts are in every locale with English's placeholders,
// the EML pass's field-level ones included, and no locale still says a recipe or loot entry is never named (an EML pass
// names them by their element).
test("every locale has the archive-writer texts, the EML pass's field-level ones too, with English's placeholders", () => {
  const keys = ["journal.read", "journal.truncated", "archiveUnattributed", "archiveOp", "archiveOpField", "kind.archiveWriter", "kind.archiveWriterField", "certaintyHint",
    // review-j3: the effect replay card (its toggle writes the opt-in file)
    "replay.row", "replay.title", "replay.sub", "replay.toggle", "replay.toggleFor", "replay.saved", "replay.notSaved", "replay.unavailable", "replay.none",
    // review-j3 (J3b): a run-time writer's kind
    "kind.runtimeWriter", "certainty.namedRecords"];
  const at = (o: unknown, k: string) => k.split(".").reduce<unknown>((x, p) => (x as Record<string, unknown> | undefined)?.[p], (o as Record<string, unknown>).registry);
  const ph = (s: unknown) => (String(s).match(/\{[a-z]+\}/gi) ?? []).sort().join();
  const old: Record<string, string> = { de: "Rezept- oder Beute-Eintrag wird nicht benannt", es: "no se nombra ninguna entrada de receta", fr: "recette ou de butin n'est pas nommée",
    it: "ricetta o di bottino non viene indicata", ja: "レシピやルートのエントリは特定されません", ko: "레시피나 전리품 항목은 확인하지 않습니다", pl: "wpis receptury ani łupu nie jest nazywany",
    ptBR: "receita ou de saque não é nomeada", ru: "запись рецепта или добычи не называется", zhCN: "不指认配方或战利品条目" };
  for (const [name, loc] of Object.entries({ de, es, fr, it, ja, ko, pl, ptBR, ru, zhCN })) {
    for (const k of keys) {
      expect(typeof at(loc, k), `${name} ${k}`).toBe("string");
      expect(ph(at(loc, k)), `${name} ${k}`).toBe(ph(at(enText, k)));
    }
    expect(String(at(loc, "journal.read")).includes(old[name]), `${name}: journal.read says recipes and loot are never named`).toBe(false);
  }
});

// dev.32 (owner 11-29, option A): registry.json's rows name their entries ("displayName", "displayNameSource", native report.cpp
// add_names); a row shows the name, the id stays its identity (hover, search). A report without names reads as before.
describe("entry names", () => {
  const named = () => {
    const r = registryFixture();
    return {
      ...r,
      fields: r.fields.map(f => ({ ...f, displayName: "Fixture Stack", displayNameSource: "game" })),
      conflicts: r.conflicts.map(c => ({ ...c, displayName: "Fixture Stack", displayNameSource: "game" })),
      refused: [{ ...r.refused[0], id: "game:balance", displayName: "Balance", displayNameSource: "derived" }, r.refused[1],
        { mod: "adv", source: "", stage: "alter", n: 2, registry: "items", id: "game:x", field: "secret.member", raw: true, reason: "Unproven: hidden", displayName: "X" }],
      added: [{ registry: "items", id: "blades:edge", state: "registered", mod: "blades", displayName: "Keen‮ Edge\u0007", displayNameSource: "mod" }],
      counts: { ...r.counts, refused: 3, added: 1 },
    };
  };
  test("each row carries its entry's name beside the id", () => {
    const r = parse(named());
    expect(r.fields[0].name).toBe("Fixture Stack");
    expect(r.fields[0].id).toBe("game:fixture_stack");
    expect(r.conflicts[0]).toMatchObject({ name: "Fixture Stack", registry: "items", id: "game:fixture_stack", place: "maxStack", field: "items[game:fixture_stack].maxStack" });
    expect(r.refused[0]).toMatchObject({ name: "Balance", registry: "balance", id: "game:balance", place: "levelCap", field: "balance · game:balance · levelCap" });
    expect(r.entries[0]).toMatchObject({ name: "Keen Edge", id: "blades:edge" });  // controls and bidi marks are dropped
  });
  test("a report without names reads as before (the rows show their ids)", () => {
    const r = parse(registryFixture());
    expect(r.fields[0].name).toBe("");
    expect(r.conflicts.every(c => c.name === "")).toBe(true);
    expect(r.refused.every(x => x.name === "")).toBe(true);
    expect(r.refused[1]).toMatchObject({ name: "", field: "items · maxStack", place: "maxStack" });
  });
  test("a hidden field's row takes no name and never shows its raw path", () => {
    const r = parse(named());
    expect(r.refused[2]).toMatchObject({ name: "", place: "" });
    expect(JSON.stringify(r.refused[2])).not.toContain("secret.member");
    const conflict = parse({ ...named(), conflicts: [{ ...named().conflicts[0], raw: true, field: "items[game:fixture_stack].raw:Desc.m_secret" }] }).conflicts[0];
    expect(conflict.name).toBe("");
    expect(JSON.stringify(conflict)).not.toContain("m_secret");
  });
  test("a name that is not text is no name, and a blank one too", () => {
    const r = named();
    r.fields[0] = { ...r.fields[0], displayName: 7 as unknown as string };
    r.conflicts[0] = { ...r.conflicts[0], displayName: "   " };
    const p = parse(r);
    expect(p.fields[0].name).toBe("");
    expect(p.conflicts[0].name).toBe("");
  });
});

describe("gameFunctions section", () => {
  const sampleGameFunctions = () => ({
    format: 1,
    counts: { registered: 12, resolved: 11, hooked: 2, subscribers: 4, overrides: 2, conflicts: 1, calls: 42, faults: 0 },
    functions: [
      {
        id: "combat.applyDamage",
        stableId: 101,
        displayName: "Apply Damage",
        symbol: "game.combat.apply_damage",
        capability: "combat",
        side: "server",
        stability: "advanced",
        state: "hooked",
        rva: "0x12345678",
        hooked: true,
        subscribers: [{ owner: "mod:alpha", phase: "override" }, { owner: "mod:beta", phase: "override" }],
      },
    ],
    conflicts: [
      {
        function: "combat.applyDamage",
        displayName: "Apply Damage",
        symbol: "game.combat.apply_damage",
        kind: "override",
        winner: "mod:beta",
        winnerLabel: "beta-override",
        losers: [{ owner: "mod:alpha", label: "alpha-override" }, "mod:gamma"],
      },
    ],
    truncated: { functions: 0, conflicts: 0 },
  });

  test("parses gameFunctions summary, rows, and conflicts without leaking RVAs or symbols", () => {
    const r = parse({ ...registryFixture(), gameFunctions: sampleGameFunctions() });
    expect(r.gateUnreadable).toBe(false);
    expect(r.gameFunctions).not.toBeNull();
    const gf = r.gameFunctions!;
    expect(gf).toMatchObject({
      registered: 12,
      resolved: 11,
      hooked: 2,
      subscribers: 4,
      overrides: 2,
      conflictsCount: 1,
      faults: 0,
      omitted: 0,
    });
    expect(gf.functions).toEqual([
      { id: "combat.applyDamage", name: "Apply Damage", side: "server", stability: "advanced", state: "hooked", hooked: true, subscribers: 2 },
    ]);
    expect(gf.conflicts).toEqual([
      { id: "combat.applyDamage", name: "Apply Damage", kind: "override", winner: "mod:beta", losers: ["mod:alpha", "mod:gamma"] },
    ]);
    const serialized = JSON.stringify(gf);
    expect(serialized).not.toContain("0x12345678");
    expect(serialized).not.toContain("game.combat.apply_damage");
  });

  test("redacts raw hex addresses and raw paths inside gameFunctions display strings", () => {
    const gf = sampleGameFunctions();
    gf.conflicts[0].displayName = "Hit at 0xDEADBEEF via raw path SecretDesc.m_dmg";
    gf.conflicts[0].winner = "mod:beta\u200b";
    const parsed = parse({ ...registryFixture(), gameFunctions: gf }).gameFunctions!;
    expect(parsed.conflicts[0].name).not.toContain("DEADBEEF");
    expect(parsed.conflicts[0].name).not.toContain("SecretDesc");
    expect(parsed.conflicts[0].winner).toBe("mod:beta");
  });

  test("omits empty loser owners without crashing on missing label or leaking symbol labels", () => {
    const gf = sampleGameFunctions();
    gf.conflicts[0].losers = [
      { owner: "" },
      { owner: "", label: "combat/SecretSigdbSymbol" },
      { owner: "mod:alpha", label: "combat/OtherSymbol" },
    ] as unknown as typeof gf.conflicts[0]["losers"];
    const r = parse({ ...registryFixture(), gameFunctions: gf });
    expect(r.gateUnreadable).toBe(false);
    expect(r.gameFunctions!.conflicts[0].losers).toEqual(["mod:alpha"]);
    expect(JSON.stringify(r.gameFunctions)).not.toContain("SecretSigdbSymbol");
  });

  test("bounds gameFunctions rows and losers and counts native and view omissions", () => {
    const gf = sampleGameFunctions();
    gf.truncated = { functions: 3, conflicts: 2 };
    gf.functions = Array.from({ length: REPORT_LIMITS.rows + 4 }, (_, i) => ({
      ...gf.functions[0],
      id: `fn.${i}`,
    }));
    gf.conflicts = Array.from({ length: REPORT_LIMITS.rows + 1 }, (_, i) => ({
      ...gf.conflicts[0],
      function: `fn.${i}`,
      losers: Array.from({ length: REPORT_LIMITS.writers + 5 }, (_, j) => ({ owner: `mod:l${j}` })),
    }));
    const parsed = parse({ ...registryFixture(), gameFunctions: gf }).gameFunctions!;
    expect(parsed.functions).toHaveLength(REPORT_LIMITS.rows);
    expect(parsed.conflicts).toHaveLength(REPORT_LIMITS.rows);
    expect(parsed.conflicts[0].losers).toHaveLength(REPORT_LIMITS.writers);
    expect(parsed.omitted).toBe(3 + 2 + 4 + 1);
  });

  test("absent gameFunctions returns null; malformed gameFunctions sets gateUnreadable without breaking fields", () => {
    const older = parse(registryFixture());
    expect(older.gameFunctions).toBeNull();
    expect(older.gateUnreadable).toBe(false);

    const bad = parse({ ...gateRegistryFixture(), gameFunctions: { counts: "bad" } });
    expect(bad.gameFunctions).toBeNull();
    expect(bad.gateUnreadable).toBe(true);
    expect(bad.fields).toHaveLength(2);
    expect(bad.gate?.holds).toBe(2);
  });

  test("every locale has gameFunctions gate strings with matching placeholders", () => {
    const keys = [
      "gate.gameFunctionsTitle",
      "gate.gameFunctionsSub",
      "gate.gameFunctionsSummary",
      "gate.gameFunctionsNoConflicts",
      "gate.gameFunctionsConflictLine",
    ];
    const at = (o: unknown, k: string) => k.split(".").reduce<unknown>((x, p) => (x as Record<string, unknown> | undefined)?.[p], (o as Record<string, unknown>).registry);
    const ph = (s: unknown) => (String(s).match(/\{[a-z]+\}/gi) ?? []).sort().join();
    for (const [name, loc] of Object.entries({ en: enText, de, es, fr, it, ja, ko, pl, ptBR, ru, zhCN })) {
      for (const k of keys) {
        expect(typeof at(loc, k), `${name} ${k}`).toBe("string");
        expect((at(loc, k) as string).length, `${name} ${k}`).toBeGreaterThan(0);
        expect(ph(at(loc, k)), `${name} ${k}`).toBe(ph(at(enText, k)));
      }
    }
  });
});
