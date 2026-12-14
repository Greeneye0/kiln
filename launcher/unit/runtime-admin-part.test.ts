// JaceTheGrayOne's 32.36 report: Kilnwarden on a game client said "Needs kiln-admin *" (the admin part was server-only),
// a hand copy of kiln/mods/kiln-admin said "Loads from the game folder", and Runtime's load chain showed the proxy's
// version next to the last start's core version. 32.37: the admin part is optional on a client (the bundle's
// optionalSides, which the backend's BundlePart gives as sides + defaultSides), a hand copy says what it is, and the
// chain's core step is the core file's version.
import { expect, test } from "bun:test";
import type { BootJson, FoundMod, InstallReceipt, InstallState, RuntimeBundle } from "../src/api/commands";
import { coreStep } from "../src/shell/chainCore";
import { foundNote } from "../src/shell/mods";
import { deselectedFor, isDefault, partRows, resolveParts } from "../src/shell/parts";

const BOTH = ["server", "client"] as RuntimeBundle["sides"];
const bundle: RuntimeBundle = {
  version: "0.2.0-dev.32.37+20261211.abcdef1", kiln: "0.2.0-dev.32.37", file: "/fixture/b.zip", sha256: "x", created: null, sides: BOTH,
  components: ["admin", "core", "sigdb-client", "sigdb-server"],
  parts: [
    { name: "core", sides: BOTH, default: true },
    { name: "sigdb-client", sides: ["client"], default: true, requires: ["core"] },
    { name: "sigdb-server", sides: ["server"], default: true, requires: ["core"] },
    { name: "admin", sides: BOTH, default: true, defaultSides: ["server"], requires: ["core"] },
  ],
};
const receipt = (side: "client" | "server", components: string[]): InstallReceipt => ({
  format: 1, installId: "g", installed: "2026-12-11T00:00:00Z", side, files: [], replaced: [],
  runtime: { version: bundle.version, components, deselected: [] },
});
const admin = bundle.parts!.find((p) => p.name === "admin")!;

test("the admin part is a default on a server and offered, not installed, on a client", () => {
  expect(isDefault(admin, "server")).toBe(true);
  expect(isDefault(admin, "client")).toBe(false);
  expect(isDefault(bundle.parts![0], "client")).toBe(true);
  expect(resolveParts(bundle, "client", null)).toEqual(["core", "sigdb-client"]);
  expect(resolveParts(bundle, "server", null)).toEqual(["admin", "core", "sigdb-server"]);
  // an update keeps a client's admin part once it has it, and adds none without
  expect(resolveParts(bundle, "client", receipt("client", ["admin", "core", "sigdb-client"]))).toContain("admin");
  expect(resolveParts(bundle, "client", receipt("client", ["core", "sigdb-client"]))).not.toContain("admin");
  // leaving it out on a client is no opt-out (it is no default there); on a server it is
  expect(deselectedFor(bundle, "client", ["core", "sigdb-client"], null)).toEqual([]);
  expect(deselectedFor(bundle, "server", ["core", "sigdb-server"], null)).toEqual(["admin"]);
  expect(partRows(bundle, "client", receipt("client", ["core", "sigdb-client"])).find((r) => r.name === "admin")?.state).toBe("optional");
});

test("an older backend's part without defaultSides is a default on every side it has", () => {
  expect(isDefault({ name: "emf", sides: BOTH, default: true }, "client")).toBe(true);
  expect(isDefault({ name: "samples", sides: ["server"], default: false }, "server")).toBe(false);
  expect(isDefault({ name: "x", sides: ["server"], default: true }, "client")).toBe(false);
});

const found = (over: Partial<FoundMod> = {}): FoundMod => ({
  kind: "kiln", name: "Kiln Admin (file bridge + KAP/1)", id: "kiln-admin", version: "0.2.0", path: "kiln/mods/kiln-admin",
  state: "loads", via: "kiln", reason: "Kiln drop-ins are on in this profile.", ...over,
});

test("a hand copy of the admin part says what it is, not just that it loads", () => {
  const n = foundNote(found({ partCopy: "admin" }));
  expect(n.text).toBe("Kiln's admin part, copied in by hand");
  expect(n.tone).toBe("warn");
  expect(n.title).toContain("Kiln's updates and Repair don't touch it");
  // Runtime adds the part (its tab is hidden by default): a link beside the note, not just the tooltip's words
  expect(n.link).toEqual({ label: "Open Runtime", to: "/runtime" });
  expect(foundNote(found()).text).toBe("Loads from the game folder");
  expect(foundNote(found()).link).toBeUndefined();
});

const boot = (kiln: string): BootJson => ({ format: 1, kiln, pid: 1, written: "2026-12-10T00:00:00Z", side: "client", hooks: true, generation: 1, capabilities: [] } as unknown as BootJson);
const state = (proxy: string | null, core: string | null | undefined): InstallState => ({
  installed: true, receipt: receipt("client", ["core"]), modified: [], upgradeAvailable: null,
  proxy: proxy ? { kind: "kiln", version: proxy } as InstallState["proxy"] : null, coreVersion: core,
});

test("the chain's core step is the core file's version; the last start's only when it was another", () => {
  // Jace: updated to 32.36, not started yet; boot.json is 32.32's
  expect(coreStep(state("0.2.0-dev.32.36", "0.2.0-dev.32.36"), boot("0.2.0-dev.32.32")))
    .toEqual({ what: "Kiln 0.2.0-dev.32.36 (the last start ran 0.2.0-dev.32.32)", differs: false });
  expect(coreStep(state("0.2.0-dev.32.36", "0.2.0-dev.32.36"), boot("0.2.0-dev.32.36"))).toEqual({ what: "Kiln 0.2.0-dev.32.36", differs: false });
  // a core really older than the proxy
  expect(coreStep(state("0.2.0-dev.32.36", "0.2.0-dev.32.32"), null)).toEqual({ what: "Kiln 0.2.0-dev.32.32", differs: true });
  // an older backend (no coreVersion): the last start's, as before, and nothing said to differ
  expect(coreStep(state("0.2.0-dev.32.36", undefined), boot("0.2.0-dev.32.32"))).toEqual({ what: "Kiln 0.2.0-dev.32.32", differs: false });
  expect(coreStep(undefined, null)).toEqual({ what: "Kiln", differs: false });
  // build metadata never counts: a dev build's receipt version against the markers, a boot.json with it
  expect(coreStep(state("0.2.0-dev", "0.2.0-dev+20261106.0f0a3f6"), boot("0.2.0-dev+20261106.0f0a3f6")))
    .toEqual({ what: "Kiln 0.2.0-dev+20261106.0f0a3f6", differs: false });
  expect(coreStep(state("0.2.0-dev.32.37", "0.2.0-dev.32.36+20261210.8d4bccf"), null).differs).toBe(true);
});
