// Control-port servers (0.2.0-dev.33.2): the pure parts of "Link a remote Kiln server" and the server's page
// (src/pages/servers/controlApi.ts): the form's checks (an empty password keeps the kept one when editing), a pasted
// host:port, the spec a sign-in sends (the pin shown, no password; the kept salt and KDF only for the same login), the
// pin in groups, a changed key and a missing password read from the backend's errors, the state words, what each role
// may do and which logs it reads, the countdown and line picks, the mods' order and why, the host's locked settings,
// generated passwords (the server's alphabet, 24 characters without look-alikes, unbiased), login and token names (the
// port's own rules), and the failures said in plain words.
import { expect, test } from "bun:test";
import {
  COUNTDOWNS, FULL_RETRY_S, HOST_LISTS, LOG_LINES, MIN_PASSWORD, auditArgsText, auditNewestFirst, blankControlForm, can, controlFormProblems, controlSpecOf, formOfControl, fullRetrying, generatePassword,
  hostListOf, hostStateWord, isFull, isLocked, controlProblem, lastExitText, logFiles, modOrder, needsSecret, pinChangeOf, pinGroups, removedAt, removedLabel, retryAfter, serverFull, settingsChanges,
  splitAddress, taskSaid, tokenNameOk, userNameOk, whenFull, whyKey,
  type ControlForm, type ControlLinked, type ControlProbe, type HostAudit, type HostListOp, type HostMod, type HostTask,
} from "../src/pages/servers/controlApi";
import { backupReason } from "../src/pages/servers/settingsWords";
import { hasKey, setLanguage } from "../src/i18n";
import { mockInvoke } from "../src/api/mock";
import { controlTaskLeftOut } from "../src/pages/servers/ControlCards";

test("a failed upload where every part was refused keeps all reasons alongside partial successes", () => {
  const failed = { id: "1", kind: "add", state: "failed" as const, result: null,
    error: { code: "refused", detail: { refused: [{ name: "A", why: "client" }, { name: "B", why: "off" }] } } };
  const rows = controlTaskLeftOut([failed, { id: "2", kind: "add", state: "done", result: { leftOut: ["C: skipped"] } }]);
  expect(rows.map((r) => [r.name, r.reason])).toEqual([["A", "client"], ["B", "off"], ["C", "skipped"]]);
});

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
  // the port's own login rule (it answers 400 to any other name): no spaces, not starting with "." or "-"
  expect(controlFormProblems(form({ user: "own er" }))).toEqual(["user"]);
  expect(controlFormProblems(form({ user: "-owner" }))).toEqual(["user"]);
  expect(controlFormProblems(form({ user: "Ops.Team_2" }))).toEqual([]);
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
  // the run log is the operators' (the port answers a viewer's 403)
  expect(logFiles("kilnctl", "viewer")).toEqual(["game", "kiln"]);
  expect(logFiles("kilnctl", "operator")).toEqual(["game", "kiln", "run"]);
  expect(logFiles("kilnctl", "owner")).toEqual(["game", "kiln", "run"]);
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

test("generated passwords: the server's alphabet, 24 characters in groups of four, no look-alikes, every character reachable", () => {
  const p = generatePassword();
  expect(p).toMatch(/^[2-9a-z]{4}(-[2-9a-z]{4}){5}$/);
  expect(p.replace(/-/g, "")).toHaveLength(24);
  expect(p).not.toMatch(/[01ilo]/);
  expect(p.length).toBeGreaterThanOrEqual(MIN_PASSWORD);
  // bytes past the alphabet's last whole multiple are skipped (no bias): only 255s give nothing, then real bytes
  let calls = 0;
  const q = generatePassword((n) => { calls++; return calls === 1 ? new Uint8Array(n).fill(255) : Uint8Array.from({ length: n }, (_, i) => i); });
  expect(calls).toBe(2);
  expect(q.startsWith("2345-6789-abcd")).toBe(true);
  expect(new Set(Array.from({ length: 50 }, () => generatePassword())).size).toBe(50);
});

test("login and token names (the port's own rules), last exits", () => {
  for (const ok of ["owner", "Friend", "ops.team_2", "a", "_svc", "x".repeat(64)]) expect(userNameOk(ok)).toBe(true);
  for (const bad of ["", "-x", ".x", "a b", "x".repeat(65), "café", "a/b"]) expect(userNameOk(bad)).toBe(false);
  for (const ok of ["grafana", "Uptime check", "café", "x".repeat(64)]) expect(tokenNameOk(ok)).toBe(true);
  for (const bad of ["", "   ", "x".repeat(65), "a\nb", "tab\there"]) expect(tokenNameOk(bad)).toBe(false);
  expect(lastExitText(null)).toBeNull();
  expect(lastExitText(1)).toBe("exit 1");
  expect(lastExitText({ code: 75, reason: "restart" })).toBe("exit 75 (restart)");
  expect(lastExitText({ code: null, reason: "stopped" })).toBe("stopped");
});

test("failures in plain words: no answer, too slow, not a control port, the port's wait, busy, a clash, signed out", () => {
  const key = (e: unknown) => controlProblem(e)?.key ?? null;
  expect(key({ code: "network", message: "x", detail: { portCode: "network" } })).toBe("servers.control.problem.unreachable");
  expect(key({ code: "network", message: "x", detail: { portCode: "closed" } })).toBe("servers.control.problem.unreachable");
  expect(key({ code: "network", message: "connection timed out" })).toBe("servers.control.problem.unreachable");
  expect(key({ code: "timeout", message: "x" })).toBe("servers.control.problem.timeout");
  expect(key({ code: "network", message: "x", detail: { portCode: "tls" } })).toBe("servers.control.problem.notPort");
  expect(key({ code: "unsupported", message: "x", detail: { portCode: "unsupported" } })).toBe("servers.control.problem.notPort");
  // 429 with Retry-After (failed logins, too many pending from one address, too many from its network): the wait, in
  // seconds below 2 minutes, in whole minutes (rounded up) from there
  expect(controlProblem({ code: "busy", message: "x", detail: { portCode: "rate_limited", retryAfter: 7.6, status: 429 } })).toEqual({ key: "servers.control.problem.wait", vars: { s: 8 } });
  expect(controlProblem({ code: "busy", message: "x", detail: { portCode: "rate_limited", retryAfter: 119, status: 429 } })).toEqual({ key: "servers.control.problem.wait", vars: { s: 119 } });
  expect(controlProblem({ code: "busy", message: "x", detail: { portCode: "rate_limited", retryAfter: 120, status: 429 } })).toEqual({ key: "servers.control.problem.waitLong", vars: { m: 2 } });
  expect(controlProblem({ code: "busy", message: "x", detail: { portCode: "rate_limited", retryAfter: 3601, status: 429 } })).toEqual({ key: "servers.control.problem.waitLong", vars: { m: 61 } });
  expect(controlProblem({ code: "busy", message: "x", detail: { portCode: "rate_limited" } })?.vars).toEqual({ s: 5 });
  expect(key({ code: "busy", message: "x", detail: { portCode: "busy", status: 503 } })).toBe("servers.control.problem.busy");
  expect(key({ code: "conflict", message: "x", detail: { portCode: "conflict", status: 409 } })).toBe("servers.control.problem.conflict");
  expect(key({ code: "auth_failed", message: "x", detail: { portCode: "auth_required" } })).toBe("servers.control.problem.signedOut");
  // this launcher's own calls to one server at their limit: busy too
  expect(key({ code: "busy", message: "x", detail: { portCode: "busy" } })).toBe("servers.control.problem.busy");
  // an upload refused while it went out (under 16 KiB a minute, or broken off): said as such, not as a bad request
  expect(key({ code: "invalid_argument", message: "the upload is too slow", detail: { portCode: "bad_request", status: 400, upload: "broke" } })).toBe("servers.control.problem.uploadBroke");
  expect(key({ code: "invalid_argument", message: "x", detail: { portCode: "bad_request", status: 400 } })).toBeNull();
  // past 256 logins or tokens: the port's 409 `refused` (a name in use is `conflict`)
  expect(isFull({ code: "refused", message: "x", detail: { portCode: "refused", status: 409 } })).toBe(true);
  expect(isFull({ code: "conflict", message: "x", detail: { portCode: "conflict", status: 409 } })).toBe(false);
  expect(isFull({ code: "refused", message: "x", detail: { portCode: "disk_full", status: 507 } })).toBe(false);
  // the rest keep the backend's own sentence
  expect(key({ code: "auth_failed", message: "x", detail: { portCode: "auth_failed" } })).toBeNull();
  expect(key({ code: "permission", message: "x", detail: { portCode: "forbidden" } })).toBeNull();
  expect(key(null)).toBeNull();
});

test("in plain words after the port's round 3: no place left for the login, an upload signed out on the way, a cut download", () => {
  const key = (e: unknown) => controlProblem(e)?.key ?? null;
  // 503 `full` (said once the client's waits and tries are spent): not this launcher's own limit, nor `busy`
  expect(key({ code: "busy", message: "the server is full; try again", detail: { portCode: "full", status: 503 } })).toBe("servers.control.problem.full");
  expect(key({ code: "busy", message: "x", detail: { portCode: "busy", status: 503 } })).toBe("servers.control.problem.busy");
  // 401 "signed out" after the file began: its own words, not the plain "signed out" (nothing is sent again on its own)
  expect(key({ code: "auth_failed", message: "signed out", detail: { portCode: "auth_required", status: 401, upload: "signedOut" } })).toBe("servers.control.problem.uploadSignedOut");
  // a download whose body ended early (the port cuts it within a second of its login going, or the line broke)
  expect(key({ code: "network", message: "the download stopped at 5 of 9 bytes", detail: { download: "cut", at: 5, total: 9 } })).toBe("servers.control.problem.downloadCut");
  expect(key({ code: "io", message: "the download stopped", detail: { download: "cut", portCode: "network" } })).toBe("servers.control.problem.downloadCut");
});

test("a full server after the port's round 4: only the code says it; a page's reads ask again with longer waits, in plain words", () => {
  // the backend's errors as react-query hands them to `retry` (typed Error there)
  const full = { name: "KilnError", code: "busy", message: "the server is full; try again", detail: { portCode: "full", status: 503 } };
  const busy = { name: "KilnError", code: "busy", message: "this login has 64 requests in flight", detail: { portCode: "busy", status: 503 } };
  expect(serverFull(full)).toBe(true);
  // `busy` (ops in flight, uploads waiting, a task under way) is not full, closing or not; nor is the older detail.full
  expect(serverFull(busy)).toBe(false);
  expect(serverFull({ code: "busy", message: "x", detail: { portCode: "busy", status: 503, full: true } })).toBe(false);
  expect(serverFull(null)).toBe(false);
  // a read asks a full server again as long as the page is open, and nothing else again
  expect([0, 1, 5, 50].every((n) => whenFull.retry(n, full))).toBe(true);
  expect(whenFull.retry(0, busy)).toBe(false);
  expect(whenFull.retry(0, { code: "network", message: "x", detail: { portCode: "network" } } as unknown as Error)).toBe(false);
  // after 2 s, 5 s, 10 s, 20 s, then every 30 s (the backend already waited 1 s and 3 s)
  expect([0, 1, 2, 3, 4, 5, 9].map((n) => whenFull.retryDelay(n))).toEqual([2000, 5000, 10_000, 20_000, 30_000, 30_000, 30_000]);
  expect(FULL_RETRY_S[0]).toBeGreaterThanOrEqual(2);
  // the plain words show only while it asks again
  expect(fullRetrying({ isFetching: true, failureReason: full })).toBe(true);
  expect(fullRetrying({ isFetching: false, failureReason: full })).toBe(false);
  expect(fullRetrying({ isFetching: true, failureReason: busy })).toBe(false);
  expect(fullRetrying({ isFetching: true, failureReason: null })).toBe(false);
});

test("the audit is newest first by time: a line written late with an older time goes where its time is", () => {
  const line = (at: string, op: string): HostAudit => ({ at, op, ok: true });
  // the file's order (newest last), with a held-back line written after newer ones
  const file = [line("2026-12-13T09:30:00Z", "a"), line("2026-12-13T09:40:00Z", "b"), line("2026-12-13T09:35:00Z", "late"), line("2026-12-13T09:41:00Z", "c")];
  expect(auditNewestFirst(file).map((x) => x.op)).toEqual(["c", "b", "late", "a"]);
  // the same time keeps the file's order (later is newer); a time that does not read goes last
  const same = [line("2026-12-13T09:30:00Z", "first"), line("garbage", "?"), line("2026-12-13T09:30:00Z", "second")];
  expect(auditNewestFirst(same).map((x) => x.op)).toEqual(["second", "first", "?"]);
  expect(auditNewestFirst([])).toEqual([]);
  // the input is not changed
  expect(file.map((x) => x.op)).toEqual(["a", "b", "late", "c"]);
});

test("audit args show as the port kept them, on one line", () => {
  expect(auditArgsText(undefined)).toBeNull();
  expect(auditArgsText(null)).toBeNull();
  expect(auditArgsText({})).toBeNull();
  expect(auditArgsText({ name: "ann", role: "viewer" })).toBe('{"name":"ann","role":"viewer"}');
  // the port's cuts come through as they are
  expect(auditArgsText({ bytes: 912345 })).toBe('{"bytes":912345}');
  expect(auditArgsText({ list: ["a", "… 8 more"], "…": 3 })).toBe('{"list":["a","… 8 more"],"…":3}');
  expect(auditArgsText({ s: "abc…" })).toBe('{"s":"abc…"}');
  // something that is not an object still shows (a string as it is)
  expect(auditArgsText("…")).toBe("…");
  expect(auditArgsText([1, 2])).toBe("[1,2]");
  // long: cut here too, by characters (never inside a surrogate pair)
  const long = auditArgsText({ name: "x".repeat(400) })!;
  expect([...long].length).toBe(161);
  expect(long.endsWith("…")).toBe(true);
  const emoji = auditArgsText({ e: "🔥".repeat(200) }, 10)!;
  expect([...emoji].length).toBe(11);
  expect(auditArgsText({ name: "x".repeat(400) }, 4200)).toBe(JSON.stringify({ name: "x".repeat(400) }));
});

// The port's list ops answer an object holding the list (control::server); a bare list was read as "not iterable" by
// the cards (a player's report after 33.2): the list comes from its key, and a shape the launcher does not read is an
// error the card shows, never an empty list.
test("a list op's answer is read from its key; a bare list or another shape is an error, not an empty list", () => {
  const mods = [{ unit: "kiln/mods/a", id: "a" }];
  expect(hostListOf("host.mods", { mods })).toEqual(mods);
  expect(hostListOf("host.mods_removed", { removed: [] })).toEqual([]);
  expect(hostListOf("host.backups", {})).toEqual([]);
  expect(hostListOf("host.audit", { entries: null })).toEqual([]);
  expect(() => hostListOf("host.mods", mods)).toThrow(/host\.mods/);
  expect(() => hostListOf("host.backups", { backups: { a: 1 } })).toThrow(/"backups"/);
  expect(() => hostListOf("host.users", null)).toThrow();
  expect(() => hostListOf("host.tokens", "x")).toThrow();
});

test("a removed mod is named by the mods in its backup or the host folder's source, its stamp read as a time", () => {
  expect(removedLabel({ name: "island-b-20261211T081500Z", from: "server", mods: [{ id: "night-owl", name: "Night Owl" }, { id: "dusk" }] })).toBe("Night Owl, dusk");
  expect(removedLabel({ name: "20261210T190200Z/kiln/old-maps", unit: "kiln/old-maps", from: "folder" })).toBe("kiln/old-maps");
  expect(removedLabel({ name: "only-a-name" })).toBe("only-a-name");
  expect(removedAt({ name: "x", at: "20261210T190200Z" })).toBe("2026-12-10T19:02:00Z");
  expect(removedAt({ name: "x", at: "20261210T190200Z-2" })).toBe("2026-12-10T19:02:00Z");
  expect(removedAt({ name: "x", at: "2026-12-11T08:15:00Z" })).toBe("2026-12-11T08:15:00Z");
  expect(removedAt({ name: "x" })).toBeNull();
});

test("a done task says what its result says, never its last stage's line; held and failed ones say why", () => {
  const task = (over: Partial<HostTask>): HostTask => ({ id: "t1", kind: "host.update", state: "done", stage: "update", progress: 1, message: "checking for updates", ...over });
  // the port leaves the last stage's line in message (control::server::tasks)
  expect(taskSaid(task({ result: { ok: true, action: "none", notes: [] } }))).toBeNull();
  expect(taskSaid(task({ result: { ok: true, notes: ["Kiln is current.", "", 3, "The game is current."] } }))).toBe("Kiln is current. The game is current.");
  expect(taskSaid(task({ kind: "host.start", result: { ok: true, message: "Server started" } }))).toBe("Server started");
  expect(taskSaid(task({ kind: "host.restart", result: { restarted: true } }))).toBeNull();
  expect(taskSaid(task({ state: "held", message: "held: unverified build" }))).toBe("held: unverified build");
  expect(taskSaid(task({ state: "failed", message: "no" }))).toBe("no");
  expect(taskSaid(null)).toBeNull();
});

// The browser mock (src/api/mock.ts) answers every list op in the port's shape, with the fields the port always writes
// (crates/kiln-manage control::server: host/docker.rs list_backups and mods, host/local.rs entry and removed_list,
// core_op over auth_store's UserInfo and TokenInfo, audit.rs), so the Playwright specs read what a real server sends.
const PORT_FIELDS: Record<HostListOp, string[]> = {
  "host.mods": ["unit", "id", "name", "version", "kind", "enabled", "origin", "changeable", "sha256", "bytes"],
  "host.mods_removed": ["name", "at", "from"],
  "host.backups": ["name", "at", "reason", "gameBuild", "kiln", "bytes", "sha256"],
  "host.users": ["name", "role", "origin", "created", "changed"],
  "host.tokens": ["id", "name", "role", "created", "lastUsed"],
  "host.audit": ["at", "user", "role", "ip", "op", "args", "ok", "code", "ms"],
};

test("the mock answers every list op as the port does: an object with the list under its key, each with the port's fields", async () => {
  expect(Object.keys(PORT_FIELDS).sort()).toEqual(Object.keys(HOST_LISTS).sort());
  const probe = await mockInvoke<ControlProbe>("control_probe", { host: "srv1.example.com", port: 15637, serverId: null });
  const linked = await mockInvoke<ControlLinked>("control_add", {
    name: "Shape check", spec: { host: "srv1.example.com", port: 15637, user: "owner", pin: probe.pin }, secret: "s3cret-pass-word", remember: false,
  });
  for (const op of Object.keys(HOST_LISTS) as HostListOp[]) {
    const data = await mockInvoke<unknown>("control_call", { serverId: linked.server.id, op, args: {} });
    expect(Array.isArray(data)).toBe(false);
    const list = hostListOf<Record<string, unknown>>(op, data);
    expect(list.length).toBeGreaterThan(0);
    for (const item of list) for (const k of PORT_FIELDS[op]) expect([op, k, k in item]).toEqual([op, k, true]);
  }
});

test("a backup's reason is said in words, and one an admin typed stays as it is", () => {
  setLanguage("en");
  const known = ["kiln", "kilnctl", "mods-off", "new-build", "missing-content", "replaced", "pre-restore", "manual", "launcher", "scheduled", "startup", "shutdown", "pre-update", "update", "import"];
  for (const r of known) {
    const said = backupReason(r);
    expect(said).not.toBe("");
    expect(hasKey(said)).toBe(false);
    if (r !== "manual") expect(said).not.toBe(r);
  }
  expect(backupReason("pre-update")).toBe("before an update");
  expect(backupReason("replaced")).toBe("before restore");
  for (const typed of ["before-the-boss", "constructor", "toString"]) expect(backupReason(typed)).toBe(typed);
});
