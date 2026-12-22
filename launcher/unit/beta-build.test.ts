// shell/betaBuild.ts: a mod built with a beta says so on its row. The cases are NewerRuntimeTests.cs's too.
import { describe, expect, test } from "bun:test";
import { betaBuild, betaBuildNote, betaOf } from "../src/shell/betaBuild";

describe("a beta build's stamp", () => {
  test.each([
    ["1.0.0+20261222.abc1234.beta.2", 2],
    ["1.0.0+beta.3", 3],
    ["1.0.0+20261222.abc1234", null],
    ["1.0.0", null],
    ["1.0.0-beta.2", null],
    ["1.0.0+20261222.abc1234.beta.0", null],
    ["1.0.0+20261222.abc1234.beta.02", null],
    ["1.0.0+20261222.abc1234.notbeta.2", null],
    ["1.0.0+20261222.abc1234.beta.2.more", null],
  ])("%s", (version, beta) => expect(betaOf(version)).toBe(beta));
});

describe("what the row says", () => {
  const say = (built: string, runtime: string) => {
    const b = betaBuild(built, runtime);
    return b && betaBuildNote(b).text;
  };
  test("nothing on the beta it was built with", () => {
    expect(say("1.0.0+20261222.a.beta.2", "1.0.0+20261223.b.beta.2")).toBeNull();
  });
  test("build it again: on the release, a later beta, a later release", () => {
    expect(say("1.0.0+20261222.a.beta.2", "1.0.0+20270101.b")).toBe("Built with 1.0.0 beta 2; build it again for 1.0.0");
    expect(say("1.0.0+20261222.a.beta.2", "1.0.0+20261230.b.beta.3")).toBe("Built with 1.0.0 beta 2; build it again for 1.0.0");
    expect(say("1.0.0+20261222.a.beta.2", "1.1.0+20270201.b")).toBe("Built with 1.0.0 beta 2; build it again for 1.1.0");
  });
  test("a newer beta than the game's Kiln: update Kiln, not the mod", () => {
    expect(say("1.0.0+20261230.a.beta.3", "1.0.0+20261223.b.beta.2")).toBe("Built with 1.0.0 beta 3, newer than this Kiln (beta 2): update Kiln");
  });
  test("an older Kiln, a release build and an odd stamp say nothing here", () => {
    expect(say("1.0.0+20261222.a.beta.1", "0.2.0-dev.33.26+20261222.b")).toBeNull();
    expect(say("1.1.0+20270201.a.beta.1", "1.0.0+20270101.b")).toBeNull();
    expect(say("1.0.0+20270101.a", "1.0.0+20261222.b.beta.1")).toBeNull();
    expect(say("soon+20261222.a.beta.1", "1.0.0")).toBeNull();
    expect(say("1.0.0+20261222.a.beta.1", "unknown")).toBeNull();
  });
});
