// KR-PQ84: unit tests for the unified game-active fire teardown controller (shell/gameActive.ts) and
// explicit WebGL resource release (shell/Stage.tsx releaseWebGl).
import { describe, expect, test } from "bun:test";
import { createGameActiveController, GAME_EXIT_GRACE_MS } from "../src/shell/gameActive";
import { releaseWebGl } from "../src/shell/Stage";

function fakeClock() {
  let time = 10_000;
  let seq = 0;
  const timers = new Map<number, { at: number; fn: () => void }>();
  const setTimer = (fn: () => void, ms: number) => {
    const id = ++seq;
    timers.set(id, { at: time + Math.max(0, ms), fn });
    return id as unknown as ReturnType<typeof setTimeout>;
  };
  const clearTimer = (id: ReturnType<typeof setTimeout>) => {
    timers.delete(id as unknown as number);
  };
  const advance = (ms: number) => {
    const target = time + ms;
    for (;;) {
      let nextId: number | null = null;
      let nextAt = Infinity;
      for (const [id, entry] of timers) {
        if (entry.at <= target && entry.at < nextAt) {
          nextAt = entry.at;
          nextId = id;
        }
      }
      if (nextId === null) break;
      const entry = timers.get(nextId)!;
      timers.delete(nextId);
      time = entry.at;
      entry.fn();
    }
    time = target;
  };
  return { now: () => time, setTimer, clearTimer, advance, pendingTimers: () => timers.size };
}

describe("gameActive controller", () => {
  test("default exit grace period is 3 seconds", () => {
    expect(GAME_EXIT_GRACE_MS).toBe(3_000);
  });

  test("beginLaunch flushes synchronously on rise and clears immediately on preflight cancel/error", () => {
    const clock = fakeClock();
    let flushes = 0;
    const states: boolean[] = [];
    const ctl = createGameActiveController({
      ...clock,
      flush: (fn) => { flushes += 1; fn(); },
    });
    ctl.subscribe(() => states.push(ctl.isActive()));

    expect(ctl.isActive()).toBe(false);
    const hold = ctl.beginLaunch("client-steam");
    expect(ctl.isActive()).toBe(true);
    expect(flushes).toBe(1);
    expect(states).toEqual([true]);

    // Canceled in preflight or errored before Steam started the game: restores immediately without a 3 s hang.
    hold.release();
    expect(ctl.isActive()).toBe(false);
    expect(states).toEqual([true, false]);
    expect(clock.pendingTimers()).toBe(0);

    // Calling release() twice is a safe no-op.
    hold.release();
    expect(ctl.isActive()).toBe(false);
  });

  test("Play -> pending Steam wait -> running -> stopped -> 3 s grace -> restored has zero gap and zero thrash", () => {
    const clock = fakeClock();
    const transitions: boolean[] = [];
    const ctl = createGameActiveController({ ...clock, steamWaitMs: 120_000, flush: (fn) => fn() });
    ctl.subscribe(() => transitions.push(ctl.isActive()));

    // 1. Play clicked: hold starts synchronously before launch_begin.
    const hold = ctl.beginLaunch("client-steam");
    expect(ctl.isActive()).toBe(true);

    // 2. launch_play succeeds: markPending runs BEFORE hold.release() -> continuous active state.
    ctl.markPending("client-steam");
    hold.release();
    expect(ctl.isActive()).toBe(true);
    expect(transitions).toEqual([true]);

    // 3. Routine game_status poll returning running:false while Steam spawns the game must NOT drop pending.
    ctl.setRunning("client-steam", false);
    expect(ctl.isActive()).toBe(true);
    expect(transitions).toEqual([true]);

    // 4. 2 s later watch.rs sees the process: running supersedes pending.
    clock.advance(2_000);
    ctl.setRunning("client-steam", true, { flush: true });
    expect(ctl.isActive()).toBe(true);

    // 5. 5 s later game exits (well under steamWaitMs): enters 3 s grace, NOT stuck for remaining 115 s!
    clock.advance(5_000);
    ctl.noteStopped("client-steam");
    expect(ctl.isActive()).toBe(true);

    clock.advance(GAME_EXIT_GRACE_MS - 1);
    expect(ctl.isActive()).toBe(true);

    clock.advance(1);
    expect(ctl.isActive()).toBe(false);
    expect(transitions).toEqual([true, false]);
    expect(clock.pendingTimers()).toBe(0);
  });

  test("transient restart or poll blip during the 3 s grace cancels cooldown without thrashing", () => {
    const clock = fakeClock();
    const transitions: boolean[] = [];
    const ctl = createGameActiveController({ ...clock, flush: (fn) => fn() });
    ctl.subscribe(() => transitions.push(ctl.isActive()));

    ctl.setRunning("client-steam", true, { flush: true });
    ctl.noteStopped("client-steam");
    clock.advance(1_500);
    expect(ctl.isActive()).toBe(true);

    // Brief status blip or quick relaunch cancels the grace timer cleanly.
    ctl.setRunning("client-steam", true);
    clock.advance(5_000);
    expect(ctl.isActive()).toBe(true);
    expect(transitions).toEqual([true]);

    // Real stop restarts a full 3 s grace period.
    ctl.setRunning("client-steam", false);
    clock.advance(GAME_EXIT_GRACE_MS - 10);
    expect(ctl.isActive()).toBe(true);
    clock.advance(10);
    expect(ctl.isActive()).toBe(false);
    expect(transitions).toEqual([true, false]);
  });

  test("multiple client installs stay active until the last client exits, then hold 3 s grace", () => {
    const clock = fakeClock();
    const ctl = createGameActiveController({ ...clock, flush: (fn) => fn() });

    ctl.setRunning("client-a", true, { flush: true });
    ctl.setRunning("client-b", true, { flush: true });
    expect(ctl.isActive()).toBe(true);

    ctl.noteStopped("client-a");
    clock.advance(10_000);
    expect(ctl.isActive()).toBe(true);

    ctl.noteStopped("client-b");
    clock.advance(GAME_EXIT_GRACE_MS - 1);
    expect(ctl.isActive()).toBe(true);
    clock.advance(1);
    expect(ctl.isActive()).toBe(false);
  });

  test("explicit stopped event during pending start (fast crash before started event) clears pending and enters grace", () => {
    const clock = fakeClock();
    const ctl = createGameActiveController({ ...clock, steamWaitMs: 120_000, flush: (fn) => fn() });

    ctl.markPending("client-steam");
    expect(ctl.isActive()).toBe(true);
    clock.advance(250);
    ctl.noteStopped("client-steam");
    expect(ctl.isActive()).toBe(true);
    clock.advance(GAME_EXIT_GRACE_MS);
    expect(ctl.isActive()).toBe(false);
  });

  test("duplicate stopped event when already inactive does not spuriously turn fire off", () => {
    const clock = fakeClock();
    const ctl = createGameActiveController({ ...clock, flush: (fn) => fn() });
    ctl.noteStopped("client-steam");
    expect(ctl.isActive()).toBe(false);
    expect(clock.pendingTimers()).toBe(0);
  });

  test("Stop waiting (clearPending) and pending timeout both restore cleanly", () => {
    const clock = fakeClock();
    const ctl = createGameActiveController({ ...clock, steamWaitMs: 60_000, flush: (fn) => fn() });

    ctl.markPending("client-steam");
    expect(ctl.isActive()).toBe(true);
    ctl.clearPending("client-steam");
    expect(ctl.isActive()).toBe(false);

    // Timeout fallback if Steam never spawns the process.
    ctl.markPending("client-steam", 10_000);
    expect(ctl.isActive()).toBe(true);
    clock.advance(9_999);
    expect(ctl.isActive()).toBe(true);
    clock.advance(1);
    expect(ctl.isActive()).toBe(false);
  });

  test("syncKnownClients prunes removed running installs without disturbing unrelated synthetic ids", () => {
    const clock = fakeClock();
    const ctl = createGameActiveController({ ...clock, flush: (fn) => fn() });

    ctl.syncKnownClients(["client-steam", "client-alt"]);
    ctl.setRunning("client-alt", true);
    expect(ctl.isActive()).toBe(true);

    // Removing client-alt from game_list releases it after exit grace.
    ctl.syncKnownClients(["client-steam"]);
    expect(ctl.isActive()).toBe(true);
    clock.advance(GAME_EXIT_GRACE_MS);
    expect(ctl.isActive()).toBe(false);

    // Synthetic id not previously in knownClients stays tracked when game_list refreshes.
    ctl.setRunning("client-external", true);
    ctl.syncKnownClients(["client-steam"]);
    expect(ctl.isActive()).toBe(true);
  });
});

describe("releaseWebGl", () => {
  test("deletes buffer, program, shaders, invokes WEBGL_lose_context.loseContext(), and shrinks canvas to 1x1", () => {
    const ops: string[] = [];
    const buf = { id: "buf" } as unknown as WebGLBuffer;
    const prog = { id: "prog" } as unknown as WebGLProgram;
    const vs = { id: "vs" } as unknown as WebGLShader;
    const fs = { id: "fs" } as unknown as WebGLShader;
    const gl = {
      isContextLost: () => false,
      deleteBuffer: (b: WebGLBuffer) => ops.push(`deleteBuffer:${(b as unknown as { id: string }).id}`),
      deleteProgram: (p: WebGLProgram) => ops.push(`deleteProgram:${(p as unknown as { id: string }).id}`),
      deleteShader: (s: WebGLShader) => ops.push(`deleteShader:${(s as unknown as { id: string }).id}`),
      getExtension: (name: string) => (name === "WEBGL_lose_context" ? { loseContext: () => ops.push("loseContext") } : null),
    } as unknown as WebGLRenderingContext;
    const canvas = { width: 960, height: 600 } as unknown as HTMLCanvasElement;

    releaseWebGl(gl, canvas, { buffer: buf, program: prog, shaders: [vs, fs] });

    expect(ops).toEqual(["deleteBuffer:buf", "deleteProgram:prog", "deleteShader:vs", "deleteShader:fs", "loseContext"]);
    expect(canvas.width).toBe(1);
    expect(canvas.height).toBe(1);
  });

  test("skips GL calls when context is already lost, and still shrinks canvas to 1x1", () => {
    const ops: string[] = [];
    const gl = {
      isContextLost: () => true,
      deleteBuffer: () => ops.push("deleteBuffer"),
      getExtension: () => ({ loseContext: () => ops.push("loseContext") }),
    } as unknown as WebGLRenderingContext;
    const canvas = { width: 800, height: 500 } as unknown as HTMLCanvasElement;

    releaseWebGl(gl, canvas, { buffer: {} as WebGLBuffer });
    expect(ops).toEqual([]);
    expect(canvas.width).toBe(1);
    expect(canvas.height).toBe(1);
  });

  test("swallows driver errors safely and shrinks canvas even when gl is null", () => {
    const gl = {
      isContextLost: () => { throw new Error("driver gone"); },
    } as unknown as WebGLRenderingContext;
    const canvas = { width: 640, height: 480 } as unknown as HTMLCanvasElement;

    expect(() => releaseWebGl(gl, canvas)).not.toThrow();
    expect(canvas.width).toBe(1);
    expect(canvas.height).toBe(1);

    const canvas2 = { width: 320, height: 240 } as unknown as HTMLCanvasElement;
    expect(() => releaseWebGl(null, canvas2)).not.toThrow();
    expect(canvas2.width).toBe(1);
    expect(canvas2.height).toBe(1);
  });
});
