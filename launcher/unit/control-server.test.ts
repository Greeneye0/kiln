// Control-port servers (0.2.0-dev.33.2): the pure parts of "Link a remote Kiln server" and the server's page
// (src/pages/servers/controlApi.ts): the form's checks (an empty password keeps the kept one when editing), a pasted
// host:port, the spec a sign-in sends (the pin shown, no password; the kept salt and KDF only for the same login), the
// pin in groups, a changed key and a missing password read from the backend's errors, the state words, what each role
// may do and which logs it reads, the countdown and line picks, the mods' order and why, the host's locked settings,
// generated passwords (24 characters without look-alikes, unbiased) and login names.
import { expect, test } from "bun:test";
import {
  COUNTDOWNS, LOG_LINES, MIN_PASSWORD, blankControlForm, can, controlFormProblems, controlSpecOf, formOfControl, generatePassword, hostStateWord, isLocked,
  lastExitText, logFiles, modOrder, nameOk, needsSecret, pinChangeOf, pinGroups, retryAfter, settingsChanges, splitAddress, whyKey,
  type ControlForm, type HostMod,
} from "../src/pages/servers/controlApi";

const form = (over: Partial<ControlForm> = {}): ControlForm => ({ ...blankControlForm(), host: "srv1.example.com", secret: "pw", ...over });

test("the form starts at the image's port with the owner's login, and says what keeps it from being sent", () => {
  expect(blankControlForm()).toEqual({ host: "", port: 15637, user: "owner", secret: "", name: "" });
  expect(controlFormProblems(form())).toEqual([]);
  expect(controlFormProblems(form({ host: "" }))).toEqual(["host"]);
  expect(controlFormProblems(form({ host: " srv1" }))).toContain("host");
  expect(controlFormProblems(form({ host: "user@srv1" }))).toContain("host");
  expect(controlFormProblems(form({ host: "srv1/x" }))).toContain("host");
  expect(controlFormProblems(form({ host: "-oProxyCommand=x" }))).toContain("host");
  expect(controlFormProblems(form({ port: 0 }))).toEqual(["port"]);
  expect(controlFormProblems(form({ port: 65536 }))).toEqual(["port"]);
  expect(controlFormProblems(form({ user: "" }))).toEqual(["user"]);
  expect(controlFormProblems(form({ user: "a\nb" }))).toEqual(["user"]);
  expect(controlFormProblems(form({ secret: "" }))).toEqual(["secret"]);
  // editing: an empty password keeps the kept one
  expect(controlFormProblems(form({ secret: "" }), true)).toEqual([]);
  expect(controlFormProblems(form({ name: "x".repeat(65) }))).toEqual(["name"]);
});

test("a pasted address splits into host and port (IPv6 in brackets); anything else stays the host", () => {
  expect(splitAddress("srv1.example.com:443")).toEqual({ host: "srv1.example.com", port: 443 });
  expect(splitAddress(" 203.0.113.9:15637 ")).toEqual({ host: "203.0.113.9", port: 15637 });
  expect(splitAddress("[2001:db8::7]:15637")).toEqual({ host: "2001:db8::7", port: 15637 });
  expect(splitAddress("srv1.example.com")).toBeNull();
  expect(splitAddress("srv1:0")).toBeNull();
  expect(splitAddress("srv1:70000")).toBeNull();
  expect(splitAddress("2001:db8::7")).toBeNull();
});

test("the spec a sign-in sends: the pin shown, never a password; the kept salt and KDF only for the same login", () => {
  const pin = "sha256//AAAA";
  const s = controlSpecOf(form({ secret: "hunter2" }), pin);
  expect(s).toEqual({ host: "srv1.example.com", port: 15637, user: "owner", pin, salt: null, kdf: null, name: null });
  expect(JSON.stringify(s)).not.toContain("hunter2");
  const kept = { host: "srv1.example.com", port: 15637, user: "owner", pin, salt: "00ff", kdf: { alg: "argon2id" as const, m: 65536, t: 3, p: 1 }, name: "Island B" };
  expect(controlSpecOf(form(), pin, kept)).toEqual(kept);
  // another login or another server: its salt is not this one's
  expect(controlSpecOf(form({ user: "friend" }), pin, kept).salt).toBeNull();
  expect(controlSpecOf(form({ port: 443 }), pin, kept).kdf).toBeNull();
  expect(formOfControl("Island B", kept)).toEqual({ host: "srv1.example.com", port: 15637, user: "owner", secret: "", name: "Island B" });
});

test("a pin shows in groups of four after its scheme", () => {
  expect(pinGroups("sha256//kLnCtRlM0ckP1nAbCdEf")).toEqual(["kLnC", "tRlM", "0ckP", "1nAb", "CdEf"]);
  expect(pinGroups("sha256//abcdef")).toEqual(["abcd", "ef"]);
});

test("the backend's errors: a changed key (consent with the new and the kept pin), a password to ask, the port's wait", () => {
  expect(pinChangeOf({ code: "consent_required", message: "changed", detail: { pin: "sha256//new", was: "sha256//old" } })).toEqual({ pin: "sha256//new", was: "sha256//old" });
  expect(pinChangeOf({ code: "consent_required", message: "x", detail: { trust: {} } })).toBeNull();
  expect(pinChangeOf({ code: "auth_failed", message: "x", detail: { pin: "p" } })).toBeNull();
  expect(needsSecret({ code: "auth_failed", message: "x", detail: { needSecret: true } })).toBe(true);
  // a wrong password is no missing one: the dialog says it, the page does not ask again
  expect(needsSecret({ code: "auth_failed", message: "x", detail: { portCode: "auth_failed" } })).toBe(false);
  expect(retryAfter({ code: "busy", message: "wait", detail: { retryAfter: 8 } })).toBe(8);
  expect(retryAfter({ code: "busy", message: "wait" })).toBeNull();
});

test("state words: held wins over the state, unknown without a status", () => {
  expect(hostStateWord(null)).toEqual({ tone: "idle", word: "unknown" });
  expect(hostStateWord({ state: "running", held: false })).toEqual({ tone: "ok", word: "running" });
  expect(hostStateWord({ state: "stopped", held: true })).toEqual({ tone: "warn", word: "held" });
  expect(hostStateWord({ state: "held", held: false })).toEqual({ tone: "warn", word: "held" });
  expect(hostStateWord({ state: "updating", held: false })).toEqual({ tone: "warn", word: "updating" });
  expect(hostStateWord({ state: "stopped", held: false })).toEqual({ tone: "idle", word: "stopped" });
});

test("roles: a viewer only looks; an operator runs the server; the owner also manages access; the logs each may read", () => {
  expect(can("viewer")).toEqual({ operate: false, own: false, download: false });
  expect(can("operator")).toEqual({ operate: true, own: false, download: true });
  expect(can("owner")).toEqual({ operate: true, own: true, download: true });
  expect(can(undefined).operate).toBe(false);
  expect(logFiles("docker", "owner")).toEqual(["game", "kiln", "manager"]);
  expect(logFiles("docker", "operator")).toEqual(["game", "kiln"]);
  expect(logFiles("kilnctl", "viewer")).toEqual(["game", "kiln", "run"]);
});

test("picks, not typed numbers: countdowns and log lines", () => {
  expect([...COUNTDOWNS]).toEqual([0, 30, 60, 120, 300]);
  expect([...LOG_LINES]).toEqual([200, 1000, 5000]);
});

const mod = (over: Partial<HostMod>): HostMod => ({ unit: "kiln/mods/a", id: "a", name: "A", version: "1.0.0", kind: "kiln", enabled: true, origin: "folder", changeable: true, ...over });

test("mods: the changeable first, then the folder's that the host locked, then the host's own; why in words", () => {
  const list = modOrder([
    mod({ id: "k", name: "Kilnwarden", origin: "kilnwarden", changeable: false }),
    mod({ id: "z", name: "Zeta" }),
    mod({ id: "r", name: "Read-only", changeable: false, why: "host-folder-read-only" }),
    mod({ id: "b", name: "Beta", origin: "server" }),
  ]);
  expect(list.map((m) => m.id)).toEqual(["b", "z", "r", "k"]);
  expect(whyKey("host-folder-read-only", "folder")).toBe("servers.control.mods.why.readOnly");
  expect(whyKey(null, "modpack")).toBe("servers.control.mods.why.modpack");
  expect(whyKey(null, "kiln")).toBe("servers.control.mods.why.kiln");
  // a reason the launcher has no words for: the port's own text is shown
  expect(whyKey("something new", "folder")).toBeNull();
});

test("settings: a lock covers its keys; only unlocked changes are sent, one path each", () => {
  expect(isLocked(["gameSettings"], "gameSettings.playerHealthFactor")).toBe(true);
  expect(isLocked(["name"], "name")).toBe(true);
  expect(isLocked(["name"], "nameX")).toBe(false);
  const before = { name: "A", slotCount: 8, gameSettingsPreset: "Default", enableVoiceChat: false, enableTextChat: true, queryPort: 15637 };
  const after = { ...before, name: "B", slotCount: 4, enableTextChat: false, queryPort: 1 };
  expect(settingsChanges(before, after, ["name"])).toEqual([{ path: "slotCount", value: 4 }, { path: "enableTextChat", value: false }]);
  expect(settingsChanges(before, before, [])).toEqual([]);
});

test("generated passwords: 24 characters in groups of four, no look-alikes, every character reachable", () => {
  const p = generatePassword();
  expect(p).toMatch(/^[a-zA-Z0-9]{4}(-[a-zA-Z0-9]{4}){5}$/);
  expect(p.replace(/-/g, "")).toHaveLength(24);
  expect(p).not.toMatch(/[0O1lI5S2Z8B]/);
  expect(p.length).toBeGreaterThanOrEqual(MIN_PASSWORD);
  // bytes past the alphabet's last whole multiple are skipped (no bias): only 255s give nothing, then real bytes
  let calls = 0;
  const q = generatePassword((n) => { calls++; return calls === 1 ? new Uint8Array(n).fill(255) : Uint8Array.from({ length: n }, (_, i) => i); });
  expect(calls).toBe(2);
  expect(q.startsWith("abcd-efgh")).toBe(true);
  expect(new Set(Array.from({ length: 50 }, () => generatePassword())).size).toBe(50);
});

test("login and token names, last exits", () => {
  for (const ok of ["owner", "friend", "ops.team_2", "a"]) expect(nameOk(ok)).toBe(true);
  for (const bad of ["", "Owner", "-x", "a b", "x".repeat(33), "café"]) expect(nameOk(bad)).toBe(false);
  expect(lastExitText(null)).toBeNull();
  expect(lastExitText(1)).toBe("exit 1");
  expect(lastExitText({ code: 75, reason: "restart" })).toBe("exit 75 (restart)");
  expect(lastExitText({ code: null, reason: "stopped" })).toBe("stopped");
});
