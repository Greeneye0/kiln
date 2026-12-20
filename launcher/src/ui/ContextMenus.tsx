// Mounted alongside the router, including startup gates, Deck and portalled dialogs.
import { useCallback, useState } from "react";
import { appClipboardText, appOpenUrl } from "../api/commands";
import { isSafeHttpsUrl } from "../api/statusFeed";
import { t } from "../i18n";
import { MenuList, useRowContextMenu, type MenuAnchor, type MenuItem } from "./Menu";
import { toast } from "./Toast";
import type { contextTarget } from "./menuLogic";

type Field = HTMLInputElement | HTMLTextAreaElement;

async function copy(text: string) {
  try {
    await navigator.clipboard.writeText(text);
    return true;
  } catch {
    toast.error(t("servers.folder.noClipboard"), t("servers.folder.copyFailed"));
    return false;
  }
}

/** Paste's text: the backend reads the OS clipboard (navigator.clipboard would make WebView2 ask the player and
 *  WebKitGTK show its own paste prompt). The webview's read only when the backend cannot read it or refuses (a gate). */
async function clipboardText() {
  try {
    return await appClipboardText();
  } catch {
    return await navigator.clipboard.readText();
  }
}

export function fieldItems(field: Field): MenuItem[] {
  const { value, selectionStart: start, selectionEnd: end, readOnly } = field;
  // WebKit and Chromium don't expose selectionStart on number inputs.
  const password = field.type === "password";
  const selected = password ? "" : start == null || end == null ? window.getSelection()?.toString() ?? "" : value.slice(start, end);
  const replace = (text: string) => {
    // The clipboard promise can finish after a route change, a re-render or another edit.
    if (document.activeElement !== field || field.matches(":disabled") || field.readOnly ||
      field.value !== value || field.selectionStart !== start || field.selectionEnd !== end) return;
    // The engine's plain-text edit goes through React's normal input events and undo stack.
    if (document.execCommand(text ? "insertText" : "delete", false, text)) return;
    if (start == null || end == null) return;
    const room = field.maxLength < 0 ? text.length : Math.max(0, field.maxLength - value.length + end - start);
    field.setRangeText(text.slice(0, room), start, end, "end");
    field.dispatchEvent(new Event("input", { bubbles: true }));
  };
  const needsSelection = { disabled: !selected, title: selected ? undefined : t("contextMenu.selectFirst") };
  const items: MenuItem[] = [];
  if (!password) {
    if (!readOnly) items.push({ label: t("contextMenu.cut"), ...needsSelection, onSelect: async () => {
      if (selected && await copy(selected)) replace("");
    } });
    items.push({ label: t("common.copy"), ...needsSelection, onSelect: () => void copy(selected) });
  }
  if (!readOnly) items.push({ label: t("contextMenu.paste"), onSelect: async () => {
    try {
      const text = await clipboardText();
      if (text) replace(text);
    } catch { toast.error(t("servers.folder.noClipboard")); }
  } });
  items.push({ label: t("contextMenu.selectAll"), onSelect: () => field.select() });
  return items;
}

const unavailable = ":disabled, [aria-disabled=true], [inert] *";
const actionLabel = (control: HTMLElement) =>
  control.dataset.menuAction || control.textContent?.trim() || control.getAttribute("aria-label");

function contextItems(target: ReturnType<typeof contextTarget>): MenuItem[] {
  switch (target.kind) {
    case "field": return fieldItems(target.field);
    case "copy": return [{ label: t("common.copy"), onSelect: () => void copy(target.text) }];
    case "link": {
      const { link, url } = target;
      if (!isSafeHttpsUrl(url)) return [];
      return [
        { label: t("contextMenu.browser"), disabled: link.matches(unavailable),
          title: link.title || (link.matches(unavailable) ? t("contextMenu.busy") : undefined),
          onSelect: () => {
            if (!link.isConnected || link.matches(unavailable) || (link.dataset.menuLink ?? link.getAttribute("href")) !== url) return;
            if (link.matches("button[data-menu-link]")) link.click();
            else void appOpenUrl(url).catch(e => toast.error(e));
          } },
        { label: t("community.posts.copyLink"), onSelect: () => void copy(url) },
      ];
    }
    // Opt in only specific existing controls. Their click handlers own permission checks,
    // confirmation dialogs and navigation. Never infer actions from every button on a page.
    case "actions": return target.actions.map(control => {
      const label = actionLabel(control);
      const disabled = control.matches(unavailable);
      return {
        label, disabled,
        danger: control.matches(".k-btn-danger, .k-btn-danger-fill, [data-menu-danger]"),
        title: control.title || (disabled ? t("contextMenu.busy") : undefined),
        onSelect: () => {
          // A live refresh may have disabled the action or changed its meaning.
          if (control.isConnected && !control.matches(unavailable) && actionLabel(control) === label) control.click();
        },
      };
    });
    default: return [];
  }
}

export function ContextMenus() {
  const [menu, setMenu] = useState<{ anchor: MenuAnchor; items: MenuItem[] } | null>(null);
  const show = useCallback((target: ReturnType<typeof contextTarget>, anchor: MenuAnchor) => {
    const items = contextItems(target);
    setMenu(items.length ? { anchor, items } : null);
  }, []);
  useRowContextMenu(show);
  return <MenuList anchor={menu?.anchor ?? null} label={t("contextMenu.actions")} items={menu?.items ?? []} close={() => setMenu(null)} />;
}
