import { expect, test } from "bun:test";
import { renderToStaticMarkup } from "react-dom/server";
import { fieldItems } from "../src/ui/ContextMenus";
import { Menu, menuPress } from "../src/ui/Menu";
import { suppressWebviewMenu, contextKey, contextTarget, fieldSelector, menuIndex, menuPosition, rowControls, rowSelector } from "../src/ui/menuLogic";

test("capture cancels the webview menu without swallowing the app's event", () => {
  const receiver = new EventTarget();
  receiver.addEventListener("contextmenu", suppressWebviewMenu);
  let received = false;
  receiver.addEventListener("contextmenu", e => { received = e.defaultPrevented; });
  expect(receiver.dispatchEvent(new Event("contextmenu", { cancelable: true }))).toBe(false);
  expect(received).toBe(true);
});

test("More stays lazy and leaves controller input alone while closed", () => {
  const button = renderToStaticMarkup(<Menu icon="…" label="More for Alpha" items={() => { throw Error("opened prematurely"); }} />);
  expect(button).toContain("data-k-menu");
  expect(button).toContain('aria-expanded="false"');
  expect(button).not.toContain('role="menu"');
  expect(menuPress("Enter")).toBe(false);
});

test("the innermost row supplies its own controls, fields and selected text take precedence", () => {
  const more = { closest: () => row, querySelector: () => ({ disabled: false }) };
  const other = { closest: () => ({}) };
  const action = { closest: () => row };
  const row = {
    querySelectorAll: (sel: string) => sel === "[data-k-menu]" ? [other, more] : [action],
    matches: () => false,
  } as unknown as Element;
  const leaf = (kind = "", disabled = false) => ({
    closest: (sel: string) => (kind && sel.includes(kind)) ? { dataset: { menuCopy: "/full/path", menuLink: "https://example.org" }, matches: () => false }
      : sel === rowSelector ? row : null,
    matches: (sel: string) => sel === fieldSelector && kind === "field" || sel === ":disabled" && disabled,
  } as unknown as Element);
  expect(rowControls(row, "[data-k-menu]")).toEqual([more]);
  expect(contextTarget(leaf(), "")).toEqual({ kind: "more", trigger: more });
  expect(contextTarget(leaf(".leaflet-container"), "x").kind).toBe("none");
  expect(contextTarget(leaf(".ke-node"), "").kind).toBe("none");
  expect(contextTarget(leaf("field"), "selected").kind).toBe("field");
  expect(contextTarget(leaf("field", true), "").kind).toBe("none");
  expect(contextTarget(leaf("data-menu-link"), "part")).toEqual({ kind: "copy", text: "part" });
  expect(contextTarget(leaf("data-menu-link"), "").kind).toBe("link");
  expect(contextTarget(leaf("data-menu-copy"), "")).toEqual({ kind: "copy", text: "/full/path" });
  row.querySelectorAll = ((sel: string) => sel === "[data-menu-action]" ? [action] : []) as unknown as Element["querySelectorAll"];
  expect(contextTarget(leaf(), "")).toEqual({ kind: "actions", actions: [action] });
  expect(contextTarget({ closest: () => null, matches: () => false } as unknown as Element, "")).toEqual({ kind: "none" });
});

test("editable fields, read-only fields, empty selections and passwords", () => {
  const field = { value: "test", selectionStart: 0, selectionEnd: 0, type: "text", readOnly: false } as HTMLInputElement;
  const labels = () => fieldItems(field).map(it => it.label);
  expect(labels()).toEqual(["Cut", "Copy", "Paste", "Select all"]);
  expect(fieldItems(field).filter(it => it.disabled).map(it => it.title)).toEqual(["Select some text first", "Select some text first"]);
  field.selectionEnd = 4;
  expect(fieldItems(field).some(it => it.disabled)).toBe(false);
  field.readOnly = true;
  expect(labels()).toEqual(["Copy", "Select all"]);
  field.type = "password";
  field.readOnly = false;
  expect(labels()).toEqual(["Paste", "Select all"]);
});

test("keyboard context shortcuts, wrapping, Home and End over enabled choices", () => {
  const key = { key: "F10", ctrlKey: false, shiftKey: false, altKey: false, metaKey: false };
  expect(contextKey(key)).toBe(false);
  expect(contextKey({ ...key, shiftKey: true })).toBe(true);
  expect(contextKey({ ...key, key: "ContextMenu" })).toBe(true);
  expect(contextKey({ ...key, ctrlKey: true, shiftKey: true })).toBe(false);
  expect(menuIndex("ArrowDown", 2, 3)).toBe(0);
  expect(menuIndex("ArrowUp", 0, 3)).toBe(2);
  expect(menuIndex("Home", 1, 3)).toBe(0);
  expect(menuIndex("End", 1, 3)).toBe(2);
  expect(menuIndex("ArrowDown", 0, 0)).toBe(-1);
  expect(menuIndex("F10", 0, 3)).toBe(-1);
});

test("a translated menu flips at either edge and scrolls when neither side fits", () => {
  expect(menuPosition({ x: 40, y: 50 }, 240, 140, 640, 480)).toMatchObject({ left: 40, top: 50 });
  expect(menuPosition({ x: 630, y: 470 }, 240, 140, 640, 480)).toMatchObject({ left: 390, top: 330 });
  for (const x of [0, 320, 640]) for (const y of [0, 220, 480]) {
    const p = menuPosition({ x, y }, 490, 770, 640, 480);
    expect(p.left).toBeGreaterThanOrEqual(8);
    expect(p.left + 490).toBeLessThanOrEqual(632);
    expect(p.top).toBeGreaterThanOrEqual(8);
    expect(p.top + p.maxHeight).toBeLessThanOrEqual(472);
  }
});
