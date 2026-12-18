// shell/renderReport.ts: the frame sample's numbers and its life (inbox 94: a slow path shows as numbers in launcher.log).
import { describe, expect, test } from "bun:test";
import { FRAME_DELAY, FRAME_MS, WEBGL_NOT_PROBED, frameStats, sampleFrames, webglName, type FrameDeps } from "../src/shell/renderReport";

describe("frameStats", () => {
  test("gaps between frames: count, median, 95th percentile, longest, the ones over 50 ms", () => {
    // 60 a second, then two long frames
    const t = [0];
    for (let i = 0; i < 18; i += 1) t.push(t[t.length - 1] + 16.7);
    t.push(t[t.length - 1] + 66, t[t.length - 1] + 66 + 120);
    const s = frameStats(t)!;
    expect(s.frames).toBe(20);
    expect(s.p50).toBe(16.7);
    expect(s.max).toBe(120);
    expect(s.p95).toBe(120);
    expect(s.slow).toBe(2);
    expect(s.ms).toBe(Math.round((18 * 16.7 + 186) * 10) / 10);
  });
  test("too few frames say nothing", () => {
    expect(frameStats([])).toBeNull();
    expect(frameStats([0, 16])).toBeNull();
  });
});

/** A clock of frames 16 ms apart and one timer, driven by hand. */
function fake(ok: () => boolean) {
  let now = 0, timer: (() => void) | null = null;
  const frames: ((t: number) => void)[] = [];
  const sent: unknown[] = [];
  const d: FrameDeps = {
    ok,
    frame: (cb) => { frames.push(cb); return frames.length; },
    cancelFrame: () => { frames.length = 0; },
    wait: (cb, ms) => { expect(ms).toBe(FRAME_DELAY); timer = cb; return 1; },
    cancelWait: () => { timer = null; },
    send: (s) => sent.push(s),
  };
  return {
    d, sent,
    fire: () => { const t = timer; timer = null; t?.(); },
    run: (n: number) => { for (let i = 0; i < n && frames.length; i += 1) { const cb = frames.shift()!; cb(now); now += 16; } },
  };
}

describe("sampleFrames", () => {
  test("waits, samples FRAME_MS of frames, sends once", () => {
    const f = fake(() => true);
    sampleFrames(f.d);
    f.run(10);
    expect(f.sent).toHaveLength(0); // nothing before the delay
    f.fire();
    f.run(1000);
    expect(f.sent).toHaveLength(1);
    const s = f.sent[0] as { frames: number; ms: number; p50: number };
    expect(s.ms).toBeGreaterThanOrEqual(FRAME_MS);
    expect(s.p50).toBe(16);
  });
  test("leaving Play (or a hidden window) drops the sample", () => {
    let on = true;
    const f = fake(() => on);
    sampleFrames(f.d);
    f.fire();
    f.run(20);
    on = false;
    f.run(1000);
    expect(f.sent).toHaveLength(0);
  });
  test("cancelled before the delay: no frames are asked for", () => {
    const f = fake(() => true);
    const cancel = sampleFrames(f.d);
    cancel();
    f.fire();
    f.run(1000);
    expect(f.sent).toHaveLength(0);
  });
});

describe("webglName", () => {
  test("Hearth Dusk: no throwaway context at all (33.12 R3: its hearth is CSS, zero WebGL contexts)", () => {
    let made = 0;
    const doc = {
      documentElement: { dataset: { look: "new" } },
      createElement: () => { made += 1; return { getContext: () => { made += 1; return null; } }; },
    } as unknown as Document;
    expect(webglName(doc)).toBe(WEBGL_NOT_PROBED);
    expect(made).toBe(0);
    // Classic still asks
    (doc.documentElement as unknown as { dataset: { look?: string } }).dataset.look = undefined;
    expect(webglName(doc)).toBe("none");
    expect(made).toBe(2);
  });

  test("releases throwaway context via WEBGL_lose_context and shrinks canvas to 1x1", () => {
    let lost = 0;
    const canvas = {
      width: 300,
      height: 150,
      getContext: () => ({
        VERSION: 1,
        RENDERER: 2,
        isContextLost: () => false,
        getExtension: (n: string) =>
          n === "WEBGL_debug_renderer_info" ? { UNMASKED_RENDERER_WEBGL: 99 }
            : n === "WEBGL_lose_context" ? { loseContext: () => { lost += 1; } }
            : null,
        getParameter: (p: number) => (p === 1 ? "WebGL 1.0" : p === 99 ? "Mock GPU" : "Fallback"),
      }),
    };
    const doc = { createElement: () => canvas } as unknown as Document;
    expect(webglName(doc)).toBe("WebGL 1.0 / Mock GPU");
    expect(lost).toBe(1);
    expect(canvas.width).toBe(1);
    expect(canvas.height).toBe(1);
  });

  test("handles missing WEBGL_lose_context, null context, and throwing loseContext/getParameter cleanly", () => {
    // 1. Missing WEBGL_lose_context
    const c1 = {
      width: 300,
      height: 150,
      getContext: () => ({
        VERSION: 1,
        RENDERER: 2,
        getExtension: () => null,
        getParameter: (p: number) => (p === 1 ? "WebGL 1.0" : "Fallback GPU"),
      }),
    };
    expect(webglName({ createElement: () => c1 } as unknown as Document)).toBe("WebGL 1.0 / Fallback GPU");
    expect([c1.width, c1.height]).toEqual([1, 1]);

    // 2. Null context
    const c2 = { width: 300, height: 150, getContext: () => null };
    expect(webglName({ createElement: () => c2 } as unknown as Document)).toBe("none");
    expect([c2.width, c2.height]).toEqual([1, 1]);

    // 3. Throwing loseContext still preserves renderer name and shrinks canvas
    const c3 = {
      width: 300,
      height: 150,
      getContext: () => ({
        VERSION: 1,
        RENDERER: 2,
        getExtension: (n: string) => (n === "WEBGL_lose_context" ? { loseContext: () => { throw new Error("fail"); } } : null),
        getParameter: (p: number) => (p === 1 ? "WebGL 1.0" : "Good GPU"),
      }),
    };
    expect(webglName({ createElement: () => c3 } as unknown as Document)).toBe("WebGL 1.0 / Good GPU");
    expect([c3.width, c3.height]).toEqual([1, 1]);

    // 4. Throwing getParameter still calls loseContext and shrinks canvas
    let lost4 = 0;
    const c4 = {
      width: 300,
      height: 150,
      getContext: () => ({
        VERSION: 1,
        RENDERER: 2,
        getExtension: (n: string) => (n === "WEBGL_lose_context" ? { loseContext: () => { lost4 += 1; } } : null),
        getParameter: () => { throw new Error("driver error"); },
      }),
    };
    expect(webglName({ createElement: () => c4 } as unknown as Document)).toBe("none");
    expect(lost4).toBe(1);
    expect([c4.width, c4.height]).toEqual([1, 1]);
  });
});
