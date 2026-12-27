// Rented servers (AlphaNovaLight, 0.2.0-dev.31.33): the pure parts of the link dialog and the plan review
// (src/pages/servers/rentedApi.ts): default ports follow the protocol unless the player typed one, the form's checks
// (plain FTP needs the player's yes, a key file only over SFTP, an empty password keeps the kept one when editing), the
// spec it sends (no secret in it), the trust request and the missing password read from the backend's errors, and when
// a plan needs the "stopped in the host's panel" yes.
import { expect, test } from "bun:test";
import {
  changeCounts, changePath, defaultPort, formOf, formProblems, kilnOffer, needsSecret, needsStopped, portAfter, specOf, trustOf, unreachable,
  type LinkForm, type RentedPlan,
} from "../src/pages/servers/rentedApi";

const form = (over: Partial<LinkForm> = {}): LinkForm => ({
  name: "GTX Ember", protocol: "ftps-explicit", host: "203.0.113.7", port: 21, user: "u123", useKey: false, keyPath: "", secret: "pw",
  dir: "/", plainOk: false, limitKib: 0, panelUrl: "", ...over,
});

test("ports follow the protocol until the player types one", () => {
  expect(defaultPort("sftp")).toBe(22);
  expect(defaultPort("ftps-implicit")).toBe(990);
  expect(portAfter("ftps-explicit", "sftp", 21)).toBe(22);
  expect(portAfter("ftps-explicit", "sftp", 8821)).toBe(8821);
});

test("the form says what keeps it from being sent", () => {
  expect(formProblems(form())).toEqual([]);
  expect(formProblems(form({ host: " a" }))).toContain("host");
  expect(formProblems(form({ host: "user@host" }))).toContain("host");
  expect(formProblems(form({ port: 0 }))).toContain("port");
  expect(formProblems(form({ secret: "" }))).toEqual(["secret"]);
  expect(formProblems(form({ secret: "" }), true)).toEqual([]);
  expect(formProblems(form({ protocol: "ftp" }))).toEqual(["plain"]);
  expect(formProblems(form({ protocol: "ftp", plainOk: true }))).toEqual([]);
  expect(formProblems(form({ protocol: "sftp", useKey: true, secret: "" }))).toEqual(["key"]);
  expect(formProblems(form({ dir: "/srv/../etc" }))).toContain("dir");
  expect(formProblems(form({ dir: "C:/game" }))).toContain("dir");
  expect(formProblems(form({ panelUrl: "javascript:alert(1)" }))).toContain("panel");
});

test("the spec holds no secret, and a key only over SFTP", () => {
  const s = specOf(form({ secret: "hunter2", limitKib: 512.7 }));
  expect(JSON.stringify(s)).not.toContain("hunter2");
  expect(s.auth).toEqual({ kind: "password" });
  expect(s.limitKib).toBe(512);
  expect(specOf(form({ useKey: true, keyPath: "/k" })).auth).toEqual({ kind: "password" });
  expect(specOf(form({ protocol: "sftp", useKey: true, keyPath: " /home/u/.ssh/id " })).auth).toEqual({ kind: "key", path: "/home/u/.ssh/id" });
  expect(specOf(form({ protocol: "ftp", plainOk: true })).plainOk).toBe(true);
  expect(specOf(form({ plainOk: true })).plainOk).toBe(false);
  expect(formOf("x", specOf(form())).secret).toBe("");
});

test("a host key or certificate to trust, and a missing password, come from the errors", () => {
  const trust = { kind: "tls-cert", fingerprint: "SHA256:abc", reason: "self-signed" };
  expect(trustOf({ code: "consent_required", message: "m", detail: { trust } })).toEqual(trust as never);
  expect(trustOf({ code: "consent_required", message: "plain FTP" })).toBeNull();
  expect(trustOf({ code: "io", detail: { trust } })).toBeNull();
  expect(needsSecret({ code: "auth_failed", detail: { needSecret: true } })).toBe(true);
  expect(needsSecret({ code: "auth_failed", message: "refused" })).toBe(false);
});

const plan = (over: Partial<RentedPlan>): RentedPlan => ({ format: 1, id: "p", server: "s", created: "", what: "add", title: "", changes: [], uploadBytes: 0, uploadFiles: 0, notes: [], ...over });

test("a plan's rows, counts, and when it needs the stopped yes", () => {
  const changes = [
    { op: "add", path: "kiln/mods/a", files: 2, bytes: 10 },
    { op: "move", from: "mods/S", to: "kiln/disabled/shroudforge/S" },
    { op: "switchOff", path: "kiln/mods/b" },
  ] as RentedPlan["changes"];
  expect(changePath(changes[1])).toBe("mods/S → kiln/disabled/shroudforge/S");
  expect(changeCounts(changes)).toEqual({ add: 1, replace: 0, remove: 0, move: 1, switch: 1 });
  expect(needsStopped(plan({ changes: changes.slice(0, 1) }))).toBe(false);
  expect(needsStopped(plan({ changes }))).toBe(true);
  expect(needsStopped(plan({ what: "kiln" }))).toBe(true);
  expect(needsStopped(plan({ changes: [{ op: "replace", path: "kiln/native/fps", files: 1, bytes: 1 }] }))).toBe(true);
  expect(needsStopped(plan({ changes: [{ op: "add", path: "emf/mods/tamer", files: 2, bytes: 10 }] }))).toBe(true);
});

test("the Kiln offer: the newest server bundle, an update when the server has another", () => {
  const b = [{ version: "0.2.0-dev.31.33", sides: ["server", "client"] }];
  expect(kilnOffer(b, null)).toEqual({ version: "0.2.0-dev.31.33", update: false });
  expect(kilnOffer(b, "0.2.0-dev.31.31")).toEqual({ version: "0.2.0-dev.31.33", update: true });
  expect(kilnOffer([{ version: "x", sides: ["client"] }], null)).toBeNull();
});

test("only a connection that failed reads as 'could not reach the server' (0.2.0-dev.32.18)", () => {
  expect(unreachable({ code: "network", message: "connecting to 203.0.113.7:58000: connection timed out" })).toBe(true);
  expect(unreachable({ code: "timeout", message: "FTP MLSD: timed out" })).toBe(true);
  // what the server answered: a refused file, an earlier change still to put back, a bundle the launcher lacks, a key
  // the record could not keep
  for (const code of ["permission", "conflict", "not_found", "refused", "io", "internal", "auth_failed"])
    expect(unreachable({ code, message: "x" })).toBe(false);
  expect(unreachable(null)).toBe(false);
  expect(unreachable(new Error("boom"))).toBe(false);
});
