// The Hearth fire in Deck mode: the same WebGL shader as the desktop stage (shell/Stage.tsx: the brick wall, the
// pointed arch, the chamber with its flames, the floor, the haze and the embers), laid out for the Deck frame. On Home
// the mouth stands where the Play button is (.deck-mouth, measured each frame, so it lifts with the focus); on every
// other tab it springs into the pilot light at the top right. The camera leans a little toward the focused control
// (there is no pointer). Heat follows the game: unlit without a game, a flare while it starts, embers while it runs,
// hotter while Play is focused.
// Budget as on the desktop: at most 1000 px wide, ~30 fps on Home, ~9 fps on other tabs, full rate only while the mouth
// moves or the heat changes; a still frame while the game runs or the launcher's window has no focus (the GPU is the
// game's), nothing while hidden. Off (the CSS mouth and glow stay): Settings' Animated fire off,
// KILN_LAUNCHER_NO_WEBGL=1, or no WebGL.
// Steady against what a Deck does to a window (0.2.0-dev.33.4, the fire that flickered on the way back to Home):
//  - the heat has one owner at a time: Home's own while Home is up (deckFire.home), the top bar's (deckFire.heat) on
//    every other tab, so the two never overwrite each other's value (fireHeat);
//  - a window that has focus is never left still because a focus event was missed (the loop asks document.hasFocus()
//    again before it settles for a still frame);
//  - a lost WebGL context is built again when the driver gives it back (webglcontextrestored), instead of leaving the CSS
//    arch in the shader's place until the launcher restarts.
import { useEffect, useRef, useState, type RefObject } from "react";
import { FRAG, UNIFORMS, VERT, flatDrawing, stageCanvas, type Heat } from "../shell/Stage";

/** Written by the Deck screens; read by the loop each frame. `heat` is the top bar's (the game's state, on every tab);
 *  `home` is Home's own while it is mounted (null away from it): Home knows more than the bar does (a profile being applied,
 *  Kiln being installed), and the two used to write the same field, so whichever rendered last decided the heat. */
export const deckFire = { play: false, heat: "idle" as Heat, home: null as Heat | null, hot: false, game: false };

let wakeDeck: (() => void) | null = null;
/** Nudges a parked DeckFire loop (reduced motion, unfocused, or after state/route changes). */
export function wakeDeckFire() { wakeDeck?.(); }

/** The heat the fire burns at: Home's while Home is up, else the top bar's. */
export function fireHeat(i: Pick<typeof deckFire, "play" | "heat" | "home">): Heat {
  return i.play && i.home ? i.home : i.heat;
}

/** The eased heat's goal for what the screens wrote (Home's play focus and the game's running state included). */
export function fireTarget(i: typeof deckFire): number {
  switch (fireHeat(i)) {
    case "flare": return 1.75;
    case "embers": return 0.85;
    case "low": return 0.45;
    case "unlit": return i.play ? 0.1 : 0.22;
    default: return i.hot ? 0.98 : i.play ? 0.64 : 0.8;
  }
}

export function DeckFire({ root, enabled }: { root: RefObject<HTMLDivElement | null>; enabled: boolean }) {
  const ref = useRef<HTMLCanvasElement>(null);
  // counts the contexts the driver gave back: the effect builds the shader again for each
  const [epoch, setEpoch] = useState(0);
  useEffect(() => {
    const app = root.current, canvas = ref.current;
    if (!app || !canvas) return;
    const motion = window.matchMedia?.("(prefers-reduced-motion: reduce)");
    let still = !!motion?.matches;
    const playMs = flatDrawing() ? 66 : 33;
    let gl: WebGLRenderingContext | null = null;
    const U: Partial<Record<(typeof UNIFORMS)[number], WebGLUniformLocation | null>> = {};
    let raf = 0, nap = 0, parked = false;
    const off = (why: string) => {
      gl = null;
      cancelAnimationFrame(raf);
      clearTimeout(nap);
      raf = nap = 0;
      delete app.dataset.gl;
      if (why) console.warn("Deck fire off:", why);
    };
    if (!enabled) { off(""); return; }
    try { gl = canvas.getContext("webgl", { antialias: false, alpha: false, depth: false, stencil: false, powerPreference: "low-power" }); } catch { gl = null; }
    if (!gl) { off("no WebGL"); return; }
    const mk = (type: number, src: string) => {
      const o = gl!.createShader(type)!;
      gl!.shaderSource(o, src);
      gl!.compileShader(o);
      if (!gl!.getShaderParameter(o, gl!.COMPILE_STATUS)) { console.warn(gl!.getShaderInfoLog(o)); return null; }
      return o;
    };
    const vs = mk(gl.VERTEX_SHADER, VERT), fs = mk(gl.FRAGMENT_SHADER, FRAG);
    if (!vs || !fs) { off("shader"); return; }
    const prog = gl.createProgram()!;
    gl.attachShader(prog, vs); gl.attachShader(prog, fs); gl.linkProgram(prog);
    if (!gl.getProgramParameter(prog, gl.LINK_STATUS)) { off("link"); return; }
    gl.useProgram(prog);
    gl.bindBuffer(gl.ARRAY_BUFFER, gl.createBuffer());
    gl.bufferData(gl.ARRAY_BUFFER, new Float32Array([-1, -1, 3, -1, -1, 3]), gl.STATIC_DRAW);
    const loc = gl.getAttribLocation(prog, "p");
    gl.enableVertexAttribArray(loc);
    gl.vertexAttribPointer(loc, 2, gl.FLOAT, false, 0, 0);
    for (const n of UNIFORMS) U[n] = gl.getUniformLocation(prog, n);
    const lost = (e: Event) => { e.preventDefault(); off("context lost"); };
    const restored = () => setEpoch((n) => n + 1);
    canvas.addEventListener("webglcontextlost", lost);
    canvas.addEventListener("webglcontextrestored", restored);
    app.dataset.gl = "1";
    let focused = document.hasFocus?.() ?? true;

    // Cached geometry: measured via ResizeObserver / focusin instead of forcing layout reflows at 60Hz inside RAF.
    let W = app.clientWidth || 1280, H = app.clientHeight || 800;
    let rem = parseFloat(getComputedStyle(document.documentElement).fontSize) || 16;
    let mouth = { x: 0, y: 0, w: 0 };
    let focusPos = { x: 0, y: 0 };
    const measureLayout = () => {
      W = app.clientWidth || 1280;
      H = app.clientHeight || 800;
      rem = parseFloat(getComputedStyle(document.documentElement).fontSize) || 16;
      const btn = deckFire.play ? app.querySelector<HTMLElement>(".deck-mouth") : null;
      if (btn) {
        const r = btn.getBoundingClientRect();
        const a = app.getBoundingClientRect();
        mouth = { x: r.left - a.left, y: r.top - a.top, w: r.width };
      } else if (!mouth.w) {
        const w = 25 * rem;
        mouth = { x: W - 3 * rem - w, y: H - 5.25 * rem - w * 0.88, w };
      }
    };
    const measureFocus = () => {
      const ae = document.activeElement;
      if (ae instanceof HTMLElement && app.contains(ae)) {
        const f = ae.getBoundingClientRect();
        focusPos = {
          x: W > 0 ? ((f.left + f.width / 2) / W) * 2 - 1 : 0,
          y: H > 0 ? 1 - ((f.top + f.height / 2) / H) * 2 : 0,
        };
        if (deckFire.play && ae.classList.contains("deck-mouth")) {
          const a = app.getBoundingClientRect();
          mouth = { x: f.left - a.left, y: f.top - a.top, w: f.width };
        }
      } else {
        focusPos = { x: 0, y: 0 };
      }
    };
    measureLayout();
    measureFocus();

    let k = deckFire.play ? 0 : 1, kv = 0;
    let h = deckFire.play && !still ? 0.02 : fireTarget(deckFire);
    const m = [0, 0];
    let last = performance.now(), lastDraw = 0, lastSize = "", lastStill = "", lastHeight = "", lastPlay = deckFire.play;
    const loop = (ms: number) => {
      if (!gl) return;
      if (document.hidden) { raf = 0; parked = true; return; }
      raf = requestAnimationFrame(loop);
      const dt = Math.min(0.05, Math.max(0.001, (ms - last) / 1000));
      last = ms;
      const i = deckFire;
      if (i.play !== lastPlay) {
        lastPlay = i.play;
        if (i.play) measureLayout();
      }
      const tgt = i.play ? 0 : 1;
      if (still) { k = tgt; kv = 0; h = fireTarget(i); m[0] = focusPos.x * 0.6; m[1] = focusPos.y * 0.4; }
      else {
        for (let s = 0; s < 2; s += 1) { kv += (-170 * (k - tgt) - 24 * kv) * (dt / 2); k += kv * (dt / 2); }
        h += (fireTarget(i) - h) * (1 - Math.exp(-dt * 2.2));
        m[0] += (focusPos.x * 0.6 - m[0]) * 0.04; m[1] += (focusPos.y * 0.4 - m[1]) * 0.04;
      }
      const heat = fireTarget(i);
      const t = ms / 1000;
      const F = still ? 0.5 : Math.max(0, Math.min(1, 0.5 + 0.22 * Math.sin(t * 11.3) + 0.16 * Math.sin(t * 6.1 + 1.1) + 0.12 * Math.sin(t * 2.7 + 0.3)));
      const pw = 2.25 * rem, px = W - 1.75 * rem - pw, py = (4.5 * rem - pw * 0.88) / 2;
      const dw = Math.max(14, mouth.w + (pw - mouth.w) * k), dh = dw * 0.88;
      const dx = mouth.x + (px - mouth.x) * k, dy = mouth.y + (py - mouth.y) * k;
      const floor = Math.max(0, H - (mouth.y + mouth.w * 0.88));
      const band = !i.play && Math.abs(k - 1) < 0.002 && Math.abs(kv) < 0.004;
      const geo = stageCanvas(W, H, band);
      const size = `${W}x${H}x${geo.ch}`;
      if (still) {
        const what = `${dx.toFixed(1)} ${dy.toFixed(1)} ${dw.toFixed(1)} ${heat} ${m[0].toFixed(2)} ${m[1].toFixed(2)} ${size}`;
        if (what === lastStill) { cancelAnimationFrame(raf); raf = 0; parked = true; return; }
        lastStill = what;
      } else {
        lastStill = "";
        if (!focused && document.hasFocus?.()) focused = true;
        const away = i.game || !focused;
        const moving = Math.abs(kv) > 0.004 || Math.abs(k - tgt) > 0.002 || Math.abs(h - heat) > 0.02;
        const gap = moving || size !== lastSize ? 0 : away ? Infinity : i.play ? playMs : 110;
        if (gap === Infinity) {
          cancelAnimationFrame(raf);
          raf = 0;
          if (i.game) {
            nap = window.setTimeout(() => { nap = 0; if (gl && !document.hidden) raf = requestAnimationFrame(loop); }, 250);
          } else {
            parked = true;
          }
          return;
        }
        if (ms - lastDraw < gap) return;
      }
      lastDraw = ms;
      lastSize = size;
      const { S, cw, ch } = geo;
      const cssH = geo.offset ? `${geo.cssH.toFixed(3)}px` : "";
      if (cssH !== lastHeight) { lastHeight = cssH; if (cssH) canvas.style.height = cssH; else canvas.style.removeProperty("height"); }
      if (canvas.width !== cw || canvas.height !== ch) { canvas.width = cw; canvas.height = ch; gl.viewport(0, 0, cw, ch); }
      gl.uniform2f(U.uR!, cw, geo.fullCh);
      gl.uniform1f(U.uO!, geo.offset);
      gl.uniform1f(U.uT!, still ? 12 : t % 1000);
      gl.uniform1f(U.uH!, h);
      gl.uniform1f(U.uF!, F);
      gl.uniform4f(U.uD!, (dx + dw / 2) * S, (H - (dy + dh)) * S, (dw / 2) * S, dh * S);
      gl.uniform2f(U.uM!, m[0], m[1]);
      gl.uniform1f(U.uS!, S);
      gl.uniform1f(U.uL!, floor);
      gl.uniform1f(U.uK!, k);
      gl.drawArrays(gl.TRIANGLES, 0, 3);
    };
    const resume = () => {
      if (!gl || document.hidden) return;
      if (nap) { clearTimeout(nap); nap = 0; }
      if (!parked && raf) return;
      parked = false;
      last = performance.now();
      raf = requestAnimationFrame(loop);
    };
    const onFocus = () => { focused = true; resume(); };
    const onBlur = () => { focused = false; };
    const onVis = () => { if (!document.hidden) resume(); };
    const onFocusIn = () => { measureFocus(); resume(); };
    const onResize = () => { measureLayout(); measureFocus(); resume(); };
    const onMotion = () => { still = !!motion?.matches; resume(); };
    const ro = typeof ResizeObserver !== "undefined" ? new ResizeObserver(onResize) : null;
    ro?.observe(app);
    window.addEventListener("focus", onFocus);
    window.addEventListener("blur", onBlur);
    window.addEventListener("resize", onResize);
    document.addEventListener("visibilitychange", onVis);
    app.addEventListener("focusin", onFocusIn);
    motion?.addEventListener?.("change", onMotion);
    wakeDeck = resume;
    raf = requestAnimationFrame(loop);
    return () => {
      gl = null;
      cancelAnimationFrame(raf);
      clearTimeout(nap);
      raf = nap = 0;
      ro?.disconnect();
      canvas.removeEventListener("webglcontextlost", lost);
      canvas.removeEventListener("webglcontextrestored", restored);
      window.removeEventListener("focus", onFocus);
      window.removeEventListener("blur", onBlur);
      window.removeEventListener("resize", onResize);
      document.removeEventListener("visibilitychange", onVis);
      app.removeEventListener("focusin", onFocusIn);
      motion?.removeEventListener?.("change", onMotion);
      if (wakeDeck === resume) wakeDeck = null;
      canvas.style.removeProperty("height");
      delete app.dataset.gl;
    };
  }, [root, enabled, epoch]);
  return <canvas ref={ref} className="deck-fire-gl" aria-hidden />;
}
