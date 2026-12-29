// What the desktop shell mounts once for Crucible: the pack preview and the update screen (opened from anywhere through
// useCrucibleUi), kiln://crucible links (the first one opens the preview, as nxm links open the catalog's install), the
// share that waited for a Discord sign-in, and the sign-in dialog itself when the Community page is hidden.
import { useEffect } from "react";
import * as api from "../api/commands";
import { SignInDialog } from "../community/SignIn";
import { useCommunityUi, useShown } from "../community/state";
import { PreviewModal } from "./Preview";
import { UpdateModal } from "./Update";
import { resumeTarget } from "./prefill";
import { readClipboard, useCrucibleOn, useCrucibleUi, useStatusFollowsSignIn } from "./state";
import "./crucible.css";

/** Takes the kiln://crucible links that arrive and hands the first to `open`. */
export function useCrucibleLinks(open: (target: string) => void) {
  const on = useCrucibleOn();
  useEffect(() => {
    if (!on) return;
    let live = true, off: (() => void) | undefined;
    const take = async () => {
      let links: string[] = [];
      try { links = await api.crucibleLinks(); } catch { return; }
      if (live && links.length) open(links[0]);
    };
    api.onKilnEvent("kiln://crucible-link", () => void take()).then((f) => { if (!live) { f(); return; } off = f; void take(); }).catch(() => { if (live) void take(); });
    return () => { live = false; off?.(); };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [on]);
}

/** "Come back after installing Kiln" (DESIGN 1.3): once per start, the code the download carried (the installer's note,
 *  the AppImage's name) opens the preview ("Ready to install ..."); the clipboard (the pack link the pack page copied)
 *  only when the start says a pack page's download left a pack waiting without its code, never because the launcher
 *  started or updated (./prefill.ts). Nothing installs without the preview's own clicks. */
export function useCrucibleResume(open: (target: string) => void) {
  const on = useCrucibleOn();
  useEffect(() => {
    if (!on) return;
    let live = true;
    void (async () => {
      let r: api.CrucibleResume;
      try { r = await api.crucibleResume(); } catch { return; }
      const target = await resumeTarget(r, readClipboard);
      if (live && target) open(target);
    })();
    return () => { live = false; };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [on]);
}

export function CrucibleHost() {
  useStatusFollowsSignIn();
  const on = useCrucibleOn();
  const preview = useCrucibleUi((s) => s.preview);
  const update = useCrucibleUi((s) => s.update);
  const updatePath = useCrucibleUi((s) => s.updatePath);
  const openPreview = useCrucibleUi((s) => s.openPreview);
  useCrucibleLinks((target) => openPreview({ kind: "crucible", target }));
  useCrucibleResume((target) => openPreview({ kind: "crucible", target, resume: true }));
  const shown = useShown();
  const signIn = useCommunityUi((s) => s.signIn);
  return (
    <>
      {preview && (on || preview.kind === "file") && <PreviewModal key={preview.kind === "file" ? preview.path : preview.target} source={preview} />}
      {update && (on || updatePath) && <UpdateModal key={update + (updatePath ?? "")} profileId={update} path={updatePath} />}
      {/* the Community host draws the sign-in while the page is shown; sharing needs it either way */}
      {signIn && !shown && <SignInDialog resumeSend={false} />}
    </>
  );
}
