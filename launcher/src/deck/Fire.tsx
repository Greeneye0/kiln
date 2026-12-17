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
import { useEffect, useLayoutEffect, useRef, type RefObject } from "react";
import { FRAG, UNIFORMS, VERT, isContextLostSafe, releaseWebGl, type Heat } from "../shell/Stage";
import { pageHidden, subscribePageHidden } from "../shell/pageHidden";

/** Written by the Deck screens; read by the loop each frame. `heat` is the top bar's (the game's state, on every tab);
 *  `home` is Home's own while it is mounted (null away from it): Home knows more than the bar does (a profile being applied,
 *  Kiln being installed), and the two used to write the same field, so whichever rendered last decided the heat. */
export const deckFire = { play: false, heat: "idle" as Heat, home: null as Heat | null, hot: false, game: false };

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
  const anchor = useRef<HTMLSpanElement>(null);
  // Synchronous unmount cleanup when flushSync unmounts DeckFire before Steam launches the game (KR-PQ84).
  const teardownRef = useRef<(() => void) | null>(null);
  useLayoutEffect(() => () => { teardownRef.current?.(); }, []);

  useEffect(() => {
    const app = root.current, mark = anchor.current, parent = mark?.parentElement;
    if (!app || !mark || !parent) return;
    const still = !!window.matchMedia?.("(prefers-reduced-motion: reduce)").matches;
    let gl: WebGLRenderingContext | null = null;
    let buf: WebGLBuffer | null = null;
    let prog: WebGLProgram | null = null;
    let vertShader: WebGLShader | null = null;
    let fragShader: WebGLShader | null = null;
    const U: Partial<Record<(typeof UNIFORMS)[number], WebGLUniformLocation | null>> = {};
    let raf = 0, parked = false, tornDown = false;
    let canvas: HTMLCanvasElement | null = null;
    let contextListeners = false;
    let activeListeners = false;
    let unsubHidden: (() => void) | null = null;

    const off = (why: string) => {
      gl = null;
      buf = null;
      prog = null;
      vertShader = null;
      fragShader = null;
      cancelAnimationFrame(raf);
      raf = 0;
      parked = false;
      delete app.dataset.gl;
      if (why) console.warn("Deck fire off:", why);
    };
    if (!enabled) { off(""); return; }

    canvas = document.createElement("canvas");
    canvas.className = "deck-fire-gl";
    canvas.setAttribute("aria-hidden", "true");
    parent.insertBefore(canvas, mark);

    let focused = document.hasFocus?.() ?? true;
    let k = deckFire.play ? 0 : 1, kv = 0;
    let h = deckFire.play && !still ? 0.02 : fireTarget(deckFire);
    const m = [0, 0];
    // the last place the Play mouth stood (its button is gone on other tabs)
    let mouth = { x: 0, y: 0, w: 0 };
    let last = performance.now(), lastDraw = 0, lastSize = "";

    const loop = (ms: number) => {
      if (!gl || !canvas || tornDown || isContextLostSafe(gl)) return;
      if (pageHidden()) { raf = 0; parked = true; return; }
      raf = requestAnimationFrame(loop);
      const dt = Math.min(0.05, Math.max(0.001, (ms - last) / 1000));
      last = ms;
      const i = deckFire;
      const W = app.clientWidth, H = app.clientHeight;
      const rem = parseFloat(getComputedStyle(document.documentElement).fontSize) || 16;
      const btn = i.play ? app.querySelector<HTMLElement>(".deck-mouth") : null;
      if (btn) {
        const r = btn.getBoundingClientRect();
        const a = app.getBoundingClientRect();
        mouth = { x: r.left - a.left, y: r.top - a.top, w: r.width };
      } else if (!mouth.w) {
        const w = 25 * rem;
        mouth = { x: W - 3 * rem - w, y: H - 5.25 * rem - w * 0.88, w };
      }
      const tgt = i.play ? 0 : 1;
      if (still) { k = tgt; kv = 0; }
      else for (let s = 0; s < 2; s += 1) { kv += (-170 * (k - tgt) - 24 * kv) * (dt / 2); k += kv * (dt / 2); }
      const heat = fireTarget(i);
      h += (heat - h) * (1 - Math.exp(-dt * 2.2));
      // the camera leans toward the focused control
      const f = document.activeElement instanceof HTMLElement && app.contains(document.activeElement) ? document.activeElement.getBoundingClientRect() : null;
      const fx = f ? ((f.left + f.width / 2) / W) * 2 - 1 : 0, fy = f ? 1 - ((f.top + f.height / 2) / H) * 2 : 0;
      m[0] += (fx * 0.6 - m[0]) * 0.04; m[1] += (fy * 0.4 - m[1]) * 0.04;
      const t = ms / 1000;
      const F = Math.max(0, Math.min(1, 0.5 + 0.22 * Math.sin(t * 11.3) + 0.16 * Math.sin(t * 6.1 + 1.1) + 0.12 * Math.sin(t * 2.7 + 0.3)));
      // the pilot light: top right, in the tab bar
      const pw = 2.25 * rem, px = W - 1.75 * rem - pw, py = (4.5 * rem - pw * 0.88) / 2;
      const dw = Math.max(14, mouth.w + (pw - mouth.w) * k), dh = dw * 0.88;
      const dx = mouth.x + (px - mouth.x) * k, dy = mouth.y + (py - mouth.y) * k;
      const floor = Math.max(0, H - (mouth.y + mouth.w * 0.88));
      const moving = Math.abs(kv) > 0.004 || Math.abs(k - tgt) > 0.002 || Math.abs(h - heat) > 0.02;
      const size = `${W}x${H}`;
      // a focus event that never came (the window had focus before the page listened) must not leave the fire still
      if (!focused && document.hasFocus?.()) focused = true;
      const away = i.game || !focused;
      const gap = moving || size !== lastSize ? 0 : away ? Infinity : i.play ? 33 : 110;
      if (ms - lastDraw < gap) return;
      lastDraw = ms;
      lastSize = size;
      const S = Math.min(0.72, 1000 / Math.max(W, 1));
      const cw = Math.max(2, Math.round(W * S)), ch = Math.max(2, Math.round(H * S));
      if (canvas.width !== cw || canvas.height !== ch) { canvas.width = cw; canvas.height = ch; gl.viewport(0, 0, cw, ch); }
      gl.uniform2f(U.uR!, cw, ch);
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
      if (!gl || tornDown || !parked || pageHidden()) return;
      parked = false;
      last = performance.now();
      raf = requestAnimationFrame(loop);
    };
    const onFocus = () => { focused = true; resume(); };
    const onBlur = () => { focused = false; };
    const onVisibility = () => {
      if (tornDown || !gl) return;
      if (pageHidden()) {
        if (raf) { cancelAnimationFrame(raf); raf = 0; }
        parked = true;
      } else {
        resume();
      }
    };
    // a lost context (the driver reset, a compositor that suspended the window) takes the shader with it: the CSS arch
    // stands in until the driver gives the context back (preventDefault asks for that), then start() builds it again
    const lost = (e: Event) => { if (tornDown) return; e.preventDefault(); off("context lost"); };
    const restored = () => { if (tornDown) return; start(); };

    const dropContextListeners = () => {
      if (canvas && contextListeners) {
        canvas.removeEventListener("webglcontextlost", lost);
        canvas.removeEventListener("webglcontextrestored", restored);
        contextListeners = false;
      }
    };
    const dropActiveListeners = () => {
      if (activeListeners) {
        window.removeEventListener("focus", onFocus);
        window.removeEventListener("blur", onBlur);
        unsubHidden?.();
        unsubHidden = null;
        activeListeners = false;
      }
    };
    const failPermanent = (why: string, ctx: WebGLRenderingContext | null) => {
      if (tornDown) return;
      tornDown = true;
      dropContextListeners();
      dropActiveListeners();
      off(why);
      const c = canvas;
      canvas = null;
      releaseWebGl(ctx, c);
      c?.remove();
    };

    const start = () => {
      if (tornDown || !canvas) return false;
      let ctx: WebGLRenderingContext | null = null;
      try { ctx = canvas.getContext("webgl", { antialias: false, alpha: false, depth: false, stencil: false, powerPreference: "low-power" }); } catch { ctx = null; }
      if (!ctx) {
        failPermanent("no WebGL", null);
        return false;
      }
      if (isContextLostSafe(ctx)) {
        if (contextListeners) off("context lost");
        else failPermanent("context lost", null);
        return false;
      }
      const mk = (type: number, src: string) => {
        const o = ctx!.createShader(type);
        if (!o) return null;
        ctx!.shaderSource(o, src);
        ctx!.compileShader(o);
        if (!ctx!.getShaderParameter(o, ctx!.COMPILE_STATUS)) {
          console.warn(ctx!.getShaderInfoLog(o));
          ctx!.deleteShader?.(o);
          return null;
        }
        return o;
      };
      const vs = mk(ctx.VERTEX_SHADER, VERT), fs = mk(ctx.FRAGMENT_SHADER, FRAG);
      if (!vs || !fs) {
        if (vs) ctx.deleteShader?.(vs);
        if (fs) ctx.deleteShader?.(fs);
        if (isContextLostSafe(ctx)) {
          if (contextListeners) off("context lost");
          else failPermanent("context lost", null);
          return false;
        }
        failPermanent("shader", ctx);
        return false;
      }
      const p = ctx.createProgram();
      if (!p) {
        ctx.deleteShader?.(vs);
        ctx.deleteShader?.(fs);
        if (isContextLostSafe(ctx)) {
          if (contextListeners) off("context lost");
          else failPermanent("context lost", null);
          return false;
        }
        failPermanent("link", ctx);
        return false;
      }
      ctx.attachShader(p, vs); ctx.attachShader(p, fs); ctx.linkProgram(p);
      if (!ctx.getProgramParameter(p, ctx.LINK_STATUS)) {
        ctx.deleteProgram?.(p);
        ctx.deleteShader?.(vs);
        ctx.deleteShader?.(fs);
        if (isContextLostSafe(ctx)) {
          if (contextListeners) off("context lost");
          else failPermanent("context lost", null);
          return false;
        }
        failPermanent("link", ctx);
        return false;
      }
      gl = ctx;
      prog = p;
      vertShader = vs;
      fragShader = fs;
      gl.useProgram(prog);
      buf = gl.createBuffer();
      gl.bindBuffer(gl.ARRAY_BUFFER, buf);
      gl.bufferData(gl.ARRAY_BUFFER, new Float32Array([-1, -1, 3, -1, -1, 3]), gl.STATIC_DRAW);
      const loc = gl.getAttribLocation(prog, "p");
      if (loc >= 0) {
        gl.enableVertexAttribArray(loc);
        gl.vertexAttribPointer(loc, 2, gl.FLOAT, false, 0, 0);
      }
      for (const n of UNIFORMS) U[n] = gl.getUniformLocation(prog, n);
      if (!contextListeners) {
        canvas.addEventListener("webglcontextlost", lost);
        canvas.addEventListener("webglcontextrestored", restored);
        contextListeners = true;
      }
      if (!activeListeners) {
        window.addEventListener("focus", onFocus);
        window.addEventListener("blur", onBlur);
        unsubHidden = subscribePageHidden(onVisibility);
        activeListeners = true;
      }
      focused = document.hasFocus?.() ?? true;
      k = deckFire.play ? 0 : 1;
      kv = 0;
      h = deckFire.play && !still ? 0.02 : fireTarget(deckFire);
      last = performance.now();
      lastDraw = 0;
      lastSize = "";
      app.dataset.gl = "1";
      if (pageHidden()) {
        parked = true;
      } else {
        parked = false;
        raf = requestAnimationFrame(loop);
      }
      return true;
    };

    const teardown = () => {
      if (tornDown) return;
      tornDown = true;
      if (teardownRef.current === teardown) teardownRef.current = null;
      cancelAnimationFrame(raf);
      raf = 0;
      parked = false;
      // Remove lost/restored listeners FIRST so intentional loseContext() never fires a warning or restore.
      dropContextListeners();
      dropActiveListeners();
      const ctx = gl, b = buf, p = prog, v = vertShader, f = fragShader;
      gl = null;
      buf = null;
      prog = null;
      vertShader = null;
      fragShader = null;
      const c = canvas;
      canvas = null;
      releaseWebGl(ctx, c, { buffer: b, program: p, shaders: [v, f] });
      c?.remove();
      delete app.dataset.gl;
    };

    teardownRef.current = teardown;
    if (!start()) teardownRef.current = null;
    return teardown;
  }, [root, enabled]);
  return <span ref={anchor} hidden aria-hidden />;
}
