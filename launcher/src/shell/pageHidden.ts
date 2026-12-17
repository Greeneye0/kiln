// (0.2.0-dev.32.9) Whether the page is hidden: its window hidden in the tray (src-tauri/src/tray.rs) or minimised, where
// the system says so. A restart countdown never runs out of sight (shell/UpdateNotice.tsx); a notification says the page
// is hidden (shell/TrayHost.tsx).
// (review) document.visibilityState alone is not enough: WebView2 (Windows) is not told when its window is hidden, so
// the backend says it too (`kiln://tray` "hidden" / "shown", and tray_hidden for a page loaded while hidden).
import { useSyncExternalStore } from "react";
import { onKilnEvent, trayHidden } from "../api/commands";

let inTray = false;
let following = false;
const changes = new Set<() => void>();

function setInTray(on: boolean) {
  if (inTray === on) return;
  inTray = on;
  changes.forEach((f) => f());
}

/** Once, at the first subscriber: the backend's word on the tray. */
function follow() {
  if (following) return;
  following = true;
  // an event heard first is newer than the answer to the question asked at load
  let heard = false;
  void onKilnEvent("kiln://tray", (e) => {
    if (e.kind !== "hidden" && e.kind !== "shown") return;
    heard = true;
    setInTray(e.kind === "hidden");
  }).catch(() => {});
  void trayHidden().then((on) => { if (!heard) setInTray(on); }, () => {});
}

export function subscribePageHidden(changed: () => void) {
  follow();
  changes.add(changed);
  if (typeof document !== "undefined") document.addEventListener("visibilitychange", changed);
  return () => {
    changes.delete(changed);
    if (typeof document !== "undefined") document.removeEventListener("visibilitychange", changed);
  };
}

/** The page is out of sight: hidden in the tray (the backend says it), or document.visibilityState says hidden. */
export function pageHidden(): boolean {
  return inTray || (typeof document !== "undefined" && (document.hidden || document.visibilityState === "hidden"));
}

export function usePageHidden(): boolean {
  return useSyncExternalStore(subscribePageHidden, pageHidden, () => false);
}
