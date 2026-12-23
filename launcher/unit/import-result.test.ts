// kiln#285 (big_stacks): a long skip reason (> 110 chars) must not hide the actual remedy behind
// "{file} was left out." Covers long reasons, long file names, translated reasons/locales,
// multiple skipped files, notes, empty-reason fallbacks, and healthy imports.
import { afterEach, beforeEach, expect, test } from "bun:test";
import { readdirSync, readFileSync } from "node:fs";
import { join } from "node:path";
import type { ImportReport } from "../src/api/commands";
import { registerLocale, resetLocalesForTests, setLanguage, t } from "../src/i18n";

const store = new Map<string, string>();
(globalThis as { localStorage?: unknown }).localStorage ??= {
  getItem: (k: string) => store.get(k) ?? null,
  setItem: (k: string, v: string) => void store.set(k, v),
  removeItem: (k: string) => void store.delete(k),
};

const importResult = await import("../src/shell/importResult");
const {
  baseName,
  detailsAction,
  leftOutLine,
  sentence,
  staysIfDetails,
  summarize,
  useImportDetails,
  useRecentAdds,
} = importResult;

const BIG_STACKS_REASON =
  "an EMF mod without its DLL (big_stacks.dll): the source files of an EMF mod, or a copy missing its DLL. " +
  "The DLL is usually in EMF's game\\emf\\mods\\big_stacks\\ folder in the same download: add the whole download, or that folder, instead";

const BIG_STACKS_PAIRED_REASON =
  "an EMF mod without its DLL (big_stacks.dll): its DLL is in game\\emf\\mods\\big_stacks\\ of the same download, and that folder is added as this mod";

function loadLocale(tag: string): unknown {
  return JSON.parse(readFileSync(join(import.meta.dir, "..", "src", "i18n", `${tag}.json`), "utf8"));
}

function report(partial: Partial<ImportReport> = {}): ImportReport {
  return {
    imported: [],
    existing: [],
    skipped: [],
    notes: [],
    names: {},
    ...partial,
  };
}

beforeEach(() => {
  resetLocalesForTests();
  setLanguage("en");
  useRecentAdds.setState({ adds: [] });
  useImportDetails.setState({ open: null });
  localStorage.removeItem("kiln.recentAdds");
});

afterEach(() => {
  resetLocalesForTests();
  setLanguage("en");
});

test("big_stacks missing-DLL rejection over 110 chars keeps diagnosis and full remedy inline", () => {
  const sum = summarize(report({
    skipped: [{ path: "C:\\Downloads\\EMF\\mods\\big_stacks", reason: BIG_STACKS_REASON }],
  }));
  expect(sum.left).toEqual([{ file: "big_stacks", why: `${BIG_STACKS_REASON}.` }]);

  const line = leftOutLine(sum);
  expect(line).toBe(`big_stacks: ${BIG_STACKS_REASON}.`);
  expect(line).not.toBe("big_stacks was left out.");
  expect(line).toContain("an EMF mod without its DLL (big_stacks.dll)");
  expect(line).toContain("game\\emf\\mods\\big_stacks\\");
  expect(line).toContain("add the whole download, or that folder, instead.");

  const details = { heading: "Nothing was added", summary: sum };
  expect(detailsAction(details)).toHaveLength(1);
  expect(staysIfDetails(details)).toEqual({ ms: 0 });
});

test("other real >110-char backend skip reasons stay visible instead of collapsing to 'was left out'", () => {
  const cases: [string, string][] = [
    ["EMF.zip/mods/big_stacks", BIG_STACKS_PAIRED_REASON],
    [
      "dinput8.dll",
      "dinput8.dll is Ultimate ASI Loader: don't copy it over Kiln's own dinput8.dll; name it xinput9_1_0.dll and list that in dinput8-chain.ini (Kiln wiki)",
    ],
    [
      "better_stacks",
      "Better Stacks 1.2.0 is a ShroudForge Lua mod: it runs through ShroudForge, which Kiln hosts when ShroudForge is installed in the game folder",
    ],
    [
      "lua_pack",
      "has Lua files but no mod.json: not a mod package (ShroudForge mods need mod.json with id, name and version)",
    ],
    [
      "bad_id_mod",
      "kiln.mod.json gives the id \"My Mod\", which is not a Kiln mod id (lower case letters, digits, . _ -, at most 64): the author has to change it",
    ],
  ];

  for (const [path, reason] of cases) {
    const sum = summarize(report({ skipped: [{ path, reason }] }));
    const file = baseName(path);
    const line = leftOutLine(sum);
    expect(line).toBe(`${file}: ${reason}.`);
    expect(line).not.toBe(`${file} was left out.`);
  }
});

test("long file names do not hide short or long skip reasons", () => {
  const longName =
    "Enshrouded_Big_Stacks_Expanded_Inventory_Edition_v2_4_1_Final_Release_Updated_For_Hotfix_9_1234567890_NexusMods_Archive.zip";
  expect(longName.length).toBeGreaterThan(110);

  const shortWhy = summarize(report({
    skipped: [{ path: `C:\\Downloads\\${longName}`, reason: "No kiln.mod.json" }],
  }));
  expect(leftOutLine(shortWhy)).toBe(`${longName}: No kiln.mod.json.`);

  const longWhy = summarize(report({
    skipped: [{ path: `/home/player/Downloads/${longName}`, reason: BIG_STACKS_REASON }],
  }));
  const line = leftOutLine(longWhy);
  expect(line).toBe(`${longName}: ${BIG_STACKS_REASON}.`);
  expect(line).toContain("game\\emf\\mods\\big_stacks\\");
});

test("translated reasons and localized separators stay intact over 110 chars and respect CJK punctuation", () => {
  for (const tag of ["fr", "de", "zh-CN", "ja"]) registerLocale(tag, loadLocale(tag));

  const frReason =
    "un mod EMF sans sa DLL (big_stacks.dll) : fichiers sources ou copie incomplète. " +
    "La DLL se trouve généralement dans le dossier game\\emf\\mods\\big_stacks\\ du même téléchargement : ajoutez ce dossier à la place.";
  setLanguage("fr");
  const frSum = summarize(report({ skipped: [{ path: "mods/big_stacks", reason: frReason }] }));
  expect(leftOutLine(frSum)).toBe(`big_stacks\u00a0: ${frReason}`);  // French: a no-break space before the colon
  expect(leftOutLine(frSum)).not.toContain("laissé de côté");

  const deReason =
    "ein EMF-Mod ohne seine DLL (big_stacks.dll): Quelldateien oder eine Kopie ohne DLL. " +
    "Die DLL liegt meist im Ordner game\\emf\\mods\\big_stacks\\ desselben Downloads: füge stattdessen diesen Ordner hinzu";
  setLanguage("de");
  const deSum = summarize(report({ skipped: [{ path: "mods/big_stacks", reason: deReason }] }));
  expect(leftOutLine(deSum)).toBe(`big_stacks: ${deReason}.`);
  expect(leftOutLine(deSum)).not.toContain("ausgelassen");

  const zhReason =
    "缺少 DLL（big_stacks.dll）的 EMF 模组：这是源码文件夹或缺少 DLL 的副本。" +
    "该 DLL 通常位于同一下载包的 game\\emf\\mods\\big_stacks\\ 文件夹中，请改为添加整个下载包或该文件夹。";
  expect(sentence(zhReason)).toBe(zhReason); // full-width '。' must not gain a trailing ASCII '.'
  setLanguage("zh-CN");
  const zhSum = summarize(report({ skipped: [{ path: "mods/big_stacks", reason: zhReason }] }));
  expect(leftOutLine(zhSum)).toBe(`big_stacks：${zhReason}`);
  expect(leftOutLine(zhSum)).not.toContain("已跳过");

  const jaReason =
    "DLL（big_stacks.dll）のない EMF MOD です。ソースファイルまたは DLL が不足しているコピーの可能性があります。" +
    "通常は同じダウンロード内の game\\emf\\mods\\big_stacks\\ フォルダにあるため、そのフォルダまたはダウンロード全体を追加してください。";
  expect(sentence(jaReason)).toBe(jaReason);
  setLanguage("ja");
  const jaSum = summarize(report({ skipped: [{ path: "mods/big_stacks", reason: jaReason }] }));
  expect(leftOutLine(jaSum)).toBe(`big_stacks: ${jaReason}`);
  expect(leftOutLine(jaSum)).not.toContain("除外しました");
});

test("empty reason falls back to localized fileLeftOut; empty file with reason omits stray colon", () => {
  registerLocale("fr", loadLocale("fr"));
  registerLocale("zh-CN", loadLocale("zh-CN"));

  expect(leftOutLine({ taken: [], left: [{ file: "big_stacks", why: "" }], notes: [] })).toBe("big_stacks was left out.");
  expect(leftOutLine({ taken: [], left: [{ file: "big_stacks", why: "   " }], notes: [] })).toBe("big_stacks was left out.");

  setLanguage("fr");
  expect(leftOutLine({ taken: [], left: [{ file: "big_stacks", why: "" }], notes: [] })).toBe("big_stacks a été laissé de côté.");

  setLanguage("zh-CN");
  expect(leftOutLine({ taken: [], left: [{ file: "big_stacks", why: "" }], notes: [] })).toBe("已跳过 big_stacks。");

  setLanguage("en");
  expect(leftOutLine({ taken: [], left: [{ file: "", why: "No kiln.mod.json." }], notes: [] })).toBe("No kiln.mod.json.");
});

test("multiple files: single skip alongside added mod shows full reason; multiple skips show localized count", () => {
  registerLocale("fr", loadLocale("fr"));
  registerLocale("zh-CN", loadLocale("zh-CN"));

  const mixed = summarize(report({
    imported: [{ kind: "kiln", id: "night-owl", version: "1.2.0", hash: "abc" }],
    names: { "kiln/night-owl": "Night Owl" },
    skipped: [{ path: "EMF.zip/mods/big_stacks", reason: BIG_STACKS_REASON }],
  }));
  expect(mixed.taken).toEqual(["Night Owl"]);
  expect(leftOutLine(mixed)).toBe(`big_stacks: ${BIG_STACKS_REASON}.`);

  const multi = summarize(report({
    skipped: [
      { path: "C:\\Downloads\\EMF\\mods\\big_stacks", reason: BIG_STACKS_REASON },
      { path: "C:\\Downloads\\EMF\\readme.txt", reason: "no supported mod manifest or identifiable mod entry point" },
    ],
  }));
  expect(multi.left).toHaveLength(2);
  expect(multi.left[0].why).toContain("game\\emf\\mods\\big_stacks\\");
  expect(leftOutLine(multi)).toBe("2 files were left out.");

  setLanguage("fr");
  expect(leftOutLine(multi)).toBe("2 fichiers ont été laissés de côté.");

  setLanguage("zh-CN");
  expect(leftOutLine(multi)).toBe("已跳过 2 个文件。");

  setLanguage("en");
  const details = { heading: "Nothing was added", summary: multi };
  expect(detailsAction(details)).toHaveLength(1);
  expect(staysIfDetails(details)).toEqual({ ms: 0 });
});

test("notes remain intact when nothing was skipped, and skipped files take precedence over notes", () => {
  const longNote =
    "Night Owl: its cooked files (assets/cooked) were left out. They are made on each PC from its own game, never shipped: cook the mod on this one (kiln cook).";
  const oneNote = summarize(report({
    imported: [{ kind: "kiln", id: "night-owl", version: "1.2.0", hash: "abc" }],
    names: { "kiln/night-owl": "Night Owl" },
    notes: [{ path: "night-owl.zip", text: longNote }],
  }));
  expect(leftOutLine(oneNote)).toBe(longNote);

  const twoNotes = summarize(report({
    notes: [
      { path: "dinput8.dll", text: "dinput8.dll is EMF's loader: not needed" },
      { path: "dbghelp.dll", text: "dbghelp.dll is EML's loader: not needed" },
    ],
  }));
  expect(leftOutLine(twoNotes)).toBe("2 things in it are not needed.");

  const both = summarize(report({
    skipped: [{ path: "mods/big_stacks", reason: BIG_STACKS_REASON }],
    notes: [{ path: "dinput8.dll", text: "dinput8.dll is EMF's loader: not needed" }],
  }));
  expect(leftOutLine(both)).toBe(`big_stacks: ${BIG_STACKS_REASON}.`);
});

test("healthy complete mod import produces no leftOutLine, no Details action, and no persistent toast", () => {
  const healthy = summarize(report({
    imported: [{ kind: "emf", id: "big_stacks", version: "1.0.0", hash: "deadbeef" }],
    names: { "emf/big_stacks": "Big Stacks" },
    skipped: [],
    notes: [],
  }));
  expect(healthy).toEqual({ taken: ["Big Stacks"], left: [], notes: [] });
  expect(leftOutLine(healthy)).toBeUndefined();

  const details = { heading: "Added and switched on", summary: healthy };
  expect(detailsAction(details)).toEqual([]);
  expect(staysIfDetails(details)).toEqual({});
});

test("every shipped locale keeps long remedies inline, formats fallbacks, and localizes counts/details", () => {
  const i18nDir = join(import.meta.dir, "..", "src", "i18n");
  const tags = readdirSync(i18nDir)
    .filter((f) => f.endsWith(".json"))
    .map((f) => f.replace(/\.json$/, ""))
    .sort();
  expect(tags.length).toBeGreaterThanOrEqual(11);

  for (const tag of tags) {
    if (tag !== "en") registerLocale(tag, loadLocale(tag));
  }

  const single = summarize(report({ skipped: [{ path: "mods/big_stacks", reason: BIG_STACKS_REASON }] }));
  const emptyWhy = { taken: [], left: [{ file: "big_stacks", why: "" }], notes: [] };
  const multi = summarize(report({
    skipped: [
      { path: "mods/big_stacks", reason: BIG_STACKS_REASON },
      { path: "mods/life_skills", reason: BIG_STACKS_PAIRED_REASON },
    ],
  }));
  const twoNotes = summarize(report({
    notes: [
      { path: "dinput8.dll", text: "dinput8.dll is EMF's loader: not needed" },
      { path: "dbghelp.dll", text: "dbghelp.dll is EML's loader: not needed" },
    ],
  }));

  for (const tag of tags) {
    setLanguage(tag);
    const line = leftOutLine(single);
    expect(line).toBe(t("shell.importResult.fileWhy", { file: "big_stacks", why: `${BIG_STACKS_REASON}.` }));
    expect(line).not.toBe(t("shell.importResult.fileLeftOut", { file: "big_stacks" }));
    expect(leftOutLine(emptyWhy)).toBe(t("shell.importResult.fileLeftOut", { file: "big_stacks" }));
    expect(leftOutLine(multi)).toBe(t("shell.importResult.filesLeftOut", { count: 2 }));
    expect(leftOutLine(twoNotes)).toBe(t("shell.importResult.notNeededCount", { count: 2 }));
    expect(detailsAction({ heading: "Nothing was added", summary: single })[0]?.label).toBe(t("shell.importResult.details"));
  }
});

test("sentence recognizes closing quotes/brackets after terminal punctuation without breaking parentheticals", () => {
  expect(sentence("「フォルダを追加してください。」")).toBe("「フォルダを追加してください。」");
  expect(sentence("（请改为添加整个下载包。）")).toBe("（请改为添加整个下载包。）");
  expect(sentence('See "README."')).toBe('See "README."');
  expect(sentence("« Utilisez ce dossier. »")).toBe("« Utilisez ce dossier. »");
  expect(sentence("See the guide (Kiln wiki)")).toBe("See the guide (Kiln wiki).");
});

test("baseName strips trailing separators and whitespace instead of returning a blank segment", () => {
  expect(baseName("C:\\Downloads\\EMF\\mods\\big_stacks\\   ")).toBe("big_stacks");
  expect(baseName("  /home/player/Downloads/big_stacks/  ")).toBe("big_stacks");
  expect(baseName("   ")).toBe("");
});

test("blank file and blank reason still report a skipped item and never fall through to notes", () => {
  registerLocale("fr", loadLocale("fr"));
  registerLocale("zh-CN", loadLocale("zh-CN"));

  const blankOnly = { taken: [], left: [{ file: "", why: "" }], notes: [] };
  const blankWithNote = {
    taken: ["Night Owl"],
    left: [{ file: "   ", why: "   " }],
    notes: ["dinput8.dll is EMF's loader: not needed."],
  };

  expect(leftOutLine(blankOnly)).toBe("1 left out");
  expect(leftOutLine(blankWithNote)).toBe("1 left out");

  setLanguage("fr");
  expect(leftOutLine(blankWithNote)).toBe("1 laissés de côté");

  setLanguage("zh-CN");
  expect(leftOutLine(blankWithNote)).toBe("跳过 1 项");
});

test("whitespace-only notes do not trigger phantom Details, persistent toasts, or inflated note counts", () => {
  const blankNoteReport = summarize(report({
    imported: [{ kind: "emf", id: "big_stacks", version: "1.0.0", hash: "deadbeef" }],
    names: { "emf/big_stacks": "   " },
    notes: [{ path: "empty.txt", text: "   " }],
  }));
  expect(blankNoteReport.taken).toEqual(["big_stacks"]);
  expect(blankNoteReport.notes).toEqual([]);
  expect(leftOutLine(blankNoteReport)).toBeUndefined();
  expect(detailsAction({ heading: "Added and switched on", summary: blankNoteReport })).toEqual([]);
  expect(staysIfDetails({ heading: "Added and switched on", summary: blankNoteReport })).toEqual({});

  const manualBlankNote = { taken: ["Big Stacks"], left: [], notes: ["   "] };
  expect(leftOutLine(manualBlankNote)).toBeUndefined();
  expect(detailsAction({ heading: "Added and switched on", summary: manualBlankNote })).toEqual([]);
  expect(staysIfDetails({ heading: "Added and switched on", summary: manualBlankNote })).toEqual({});

  const mixedNotes = {
    taken: ["Big Stacks"],
    left: [],
    notes: ["   ", "dinput8.dll is EMF's loader: not needed."],
  };
  expect(leftOutLine(mixedNotes)).toBe("dinput8.dll is EMF's loader: not needed.");
});

test("loadRecent drops malformed persisted entries while keeping valid add history", () => {
  expect(typeof (importResult as { loadRecent?: unknown }).loadRecent).toBe("function");
  const valid = {
    when: "2026-12-15T13:00:00.000Z",
    heading: "Nothing was added",
    summary: { taken: [], left: [{ file: "big_stacks", why: `${BIG_STACKS_REASON}.` }], notes: [] },
  };
  localStorage.setItem("kiln.recentAdds", JSON.stringify([
    valid,
    { when: "2026-12-15T12:00:00.000Z", summary: {} },
    { when: "2026-12-15T11:00:00.000Z", heading: "Broken", summary: { taken: [], left: [{ file: 123 }], notes: [] } },
    null,
  ]));
  const loaded = (importResult as unknown as { loadRecent: () => unknown[] }).loadRecent();
  expect(loaded).toEqual([valid]);
});
