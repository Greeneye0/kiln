// SPDX-License-Identifier: MIT
using Kiln.Registry;
using Xunit;

namespace Kiln.TestKit.Tests;

public sealed class GameFunctionsFakeTests
{
    private sealed class GfModA : Mod;
    private sealed class GfModB : Mod;

    [Fact]
    public void SeedingAndDispatchingWorkThroughBothHooksAndRegistryAndCleanUpOnDispose()
    {
        using (var kiln = new KilnHarness())
        {
            var modA = kiln.Load<GfModA>(new ModManifest("gf-alpha"));
            var modB = kiln.Load<GfModB>(new ModManifest("gf-beta"));
            kiln.Step();

            kiln.GameFunctions
                .Add("engine.internal", stability: GameFunctionStability.Internal, displayName: "Internal Step")
                .Add("ui.frame", stability: GameFunctionStability.Service, displayName: "UI Frame")
                .Add("combat.applyDamage", stability: GameFunctionStability.Advanced, displayName: "Apply Damage", capability: "combat.damage")
                .AddTap("combat.applyDamage", "finalScale", mode: GameFunctionTapMode.Modify, readMask: 1UL << 16, writeMask: 1UL << 16);

            // Registries.GameFunctions exposes service + advanced, hiding internal.
            Assert.True(kiln.As(modA, () => Registries.GameFunctions.Available));
            var regAll = kiln.As(modA, () => Registries.GameFunctions.All());
            Assert.Equal(2, regAll.Count);
            Assert.DoesNotContain(regAll, f => f.Id == "engine.internal");
            Assert.Null(kiln.As(modA, () => Registries.GameFunctions.Find("engine.internal")));
            Assert.Equal("Apply Damage", kiln.As(modA, () => Registries.GameFunctions.Find("combat.applyDamage"))!.DisplayName);

            // Kiln.Hooks GameFunctions accepts Service, Internal, and Advanced entries when modes allow.
            var svcSub = kiln.As(modA, () => GameFunctions.Observe("ui.frame", (ref GameFunctionCall _) => { }));
            Assert.True(svcSub.Ok, svcSub.Reason);
            var intSub = kiln.As(modA, () => GameFunctions.Observe("engine.internal", (ref GameFunctionCall _) => { }));
            Assert.True(intSub.Ok, intSub.Reason);
            svcSub.Handle!.Remove();
            intSub.Handle!.Remove();

            var phases = new List<string>();
            var rBefore = kiln.As(modA, () => GameFunctions.Before("combat.applyDamage", (ref GameFunctionCall c) =>
            {
                phases.Add("before");
                c.SetArgInt(0, c.ArgInt(0) + 5);
            }));
            var rOvA = kiln.As(modA, () => GameFunctions.Override("combat.applyDamage", (ref GameFunctionCall c) =>
            {
                phases.Add("ovA");
                c.CallOriginal();
                c.SetRetInt(c.RetInt() * 2);
            }));
            var rOvB = kiln.As(modB, () => GameFunctions.Override("combat.applyDamage", (ref GameFunctionCall c) =>
            {
                phases.Add("ovB");
                c.CallOriginal();
                c.SetRetInt(c.RetInt() + 100);
            }));
            var rTap = kiln.As(modA, () => GameFunctions.TapModify("combat.applyDamage", "finalScale", (ref Registers regs, nuint _) =>
            {
                regs.Rax = 777;
                regs.Rcx = 999; // outside writeMask -> restored
            }));

            Assert.True(rBefore.Ok, rBefore.Reason);
            Assert.True(rOvA.Ok, rOvA.Reason);
            Assert.True(rOvB.Ok, rOvB.Reason);
            Assert.True(rTap.Ok, rTap.Reason);

            Assert.Equal(3, kiln.GameFunctions.SubscriberCount("combat.applyDamage"));
            Assert.Equal(2, kiln.GameFunctions.OverrideCount("combat.applyDamage"));

            // Dispatch entry: before (+5) -> ovB (later override wins, calls original -> 15, +100 -> 115)
            var result = kiln.GameFunctions.Invoke("combat.applyDamage", args => args[0], 10);
            Assert.Equal(115, result);
            Assert.Equal(["before", "ovB"], phases);

            // Dispatch tap: Rax writable (777), Rcx outside writeMask (stays 42)
            var tapRegs = kiln.GameFunctions.TriggerTap("combat.applyDamage", "finalScale", new Registers { Rax = 1, Rcx = 42 });
            Assert.Equal((nuint)777, tapRegs.Rax);
            Assert.Equal((nuint)42, tapRegs.Rcx);

            // Conflicts surface identically in Kiln.Hooks, Kiln.Registry, and TestKit.
            var hookConflict = Assert.Single(kiln.As(modA, () => GameFunctions.Conflicts()));
            var regConflict = Assert.Single(kiln.As(modA, () => Registries.GameFunctions.Conflicts()));
            var kitConflict = Assert.Single(kiln.GameFunctions.Conflicts());
            Assert.Equal("combat.applyDamage", hookConflict.FunctionId);
            Assert.Equal("combat.applyDamage", regConflict.FunctionId);
            Assert.Equal("combat.applyDamage", kitConflict.FunctionId);
            Assert.Contains("gf-beta", regConflict.Winner);
            Assert.Contains(regConflict.Losers, l => l.Contains("gf-alpha"));

            // Unloading modB revokes its override and clears the conflict.
            kiln.Unload(modB);
            Assert.Empty(kiln.As(modA, () => Registries.GameFunctions.Conflicts()));
            Assert.Equal(1, kiln.GameFunctions.OverrideCount("combat.applyDamage"));

            Assert.Contains(Coverage.All, r => r.Capabilities.Contains("kiln.gate.functions") && r.Kind == CoverageKind.RecordingFake);
        }

        // After KilnHarness.Dispose(), both seams are cleaned up cleanly.
        Assert.False(GameFunctions.Available);
        Assert.False(Registries.GameFunctions.Available);
    }

    // As in the game: a function with no address in this build (unresolved) or with its capability off (unavailable)
    // is not hooked; the hook is refused as a result, and nothing is subscribed.
    [Theory]
    [InlineData(GameFunctionState.Unresolved)]
    [InlineData(GameFunctionState.Unavailable)]
    public void UnresolvedAndUnavailableFunctionsRefuseHooksAndTaps(GameFunctionState state)
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<GfModA>(new ModManifest("gf-state"));
        kiln.Step();
        kiln.GameFunctions
            .Add("combat.offline", displayName: "Offline", state: state)
            .AddTap("combat.offline", "scale", mode: GameFunctionTapMode.Modify, readMask: 1UL << 16, writeMask: 1UL << 16)
            .Add("combat.online", displayName: "Online");

        var entry = kiln.As(mod, () => GameFunctions.Before("combat.offline", (ref GameFunctionCall _) => { }));
        Assert.False(entry.Ok);
        Assert.Contains("unavailable", entry.Reason, StringComparison.OrdinalIgnoreCase);
        var tap = kiln.As(mod, () => GameFunctions.TapObserve("combat.offline", "scale", (ref Registers r, nuint c) => { }));
        Assert.False(tap.Ok);
        Assert.Equal(0, kiln.GameFunctions.SubscriberCount("combat.offline"));
        Assert.Equal(state, kiln.As(mod, () => GameFunctions.Find("combat.offline"))!.State);

        // a resolved function beside it hooks as before
        var online = kiln.As(mod, () => GameFunctions.Before("combat.online", (ref GameFunctionCall _) => { }));
        Assert.True(online.Ok, online.Reason);
    }

    // As kiln.gate.functions: a cancelled call runs only the After handlers it reached (a mod whose Before ran gets all
    // its Afters; a mod with no Before here only those above the cancelling Before), and IsResolved reads state().
    [Fact]
    public void CancelledCallRunsOnlyTheAftersItReachedAndIsResolvedReadsState()
    {
        using var kiln = new KilnHarness();
        var modA = kiln.Load<GfModA>(new ModManifest("gf-reach-a"));
        var modB = kiln.Load<GfModB>(new ModManifest("gf-reach-b"));
        kiln.Step();
        kiln.GameFunctions
            .Add("combat.reach", displayName: "Reach")
            .Add("combat.gone", displayName: "Gone", state: GameFunctionState.Unresolved);

        var log = new List<string>();
        var subs = new[]
        {
            kiln.As(modA, () => GameFunctions.Before("combat.reach", (ref GameFunctionCall c) => { log.Add("A.before"); c.Cancel(); }, 100)),
            kiln.As(modA, () => GameFunctions.After("combat.reach", (ref GameFunctionCall c) => log.Add(c.Cancelled ? "A.after-cancelled" : "A.after"), -50)),
            kiln.As(modB, () => GameFunctions.After("combat.reach", (ref GameFunctionCall _) => log.Add("B.after200"), 200)),
            kiln.As(modB, () => GameFunctions.After("combat.reach", (ref GameFunctionCall _) => log.Add("B.after0"), 0)),
        };
        Assert.All(subs, r => Assert.True(r.Ok, r.Reason));
        kiln.GameFunctions.Invoke("combat.reach", _ => { log.Add("original"); return 0; });
        Assert.Equal(["A.before", "A.after-cancelled", "B.after200"], log);

        Assert.True(kiln.As(modA, () => GameFunctions.IsResolved("combat.reach")));
        Assert.False(kiln.As(modA, () => GameFunctions.IsResolved("combat.gone")));
        var gone = kiln.As(modA, () => GameFunctions.Find("combat.gone"))!;
        Assert.False(kiln.As(modA, () => GameFunctions.IsResolved(new GameFunctionDescriptor(gone.Id, gone.StableId, gone.Symbol,
            GameFunctionSide.Both, GameFunctionThread.Any, GameFunctionStability.Advanced, GameFunctionModes.Before))));
    }

    [Fact]
    public void WriteMaskCoversHighBitsAndDisposeRestoresSeamsAfterException()
    {
        try
        {
            using var kiln = new KilnHarness();
            var mod = kiln.Load<GfModA>(new ModManifest("gf-mask"));
            kiln.Step();

            // Bits: XMM0 (0), XMM15 (15), RAX (16), R15 (31), RFLAGS (32), TRAMPOLINE_RSP (33), RIP (34)
            const ulong allowedMask = (1UL << 0) | (1UL << 15) | (1UL << 16) | (1UL << 31) | (1UL << 32) | (1UL << 33) | (1UL << 34);
            kiln.GameFunctions
                .Add("combat.highMask", stability: GameFunctionStability.Advanced, displayName: "High Mask")
                .AddTap("combat.highMask", "allBits", mode: GameFunctionTapMode.Modify, readMask: ulong.MaxValue, writeMask: allowedMask)
                .SetCallHandler("combat.highMask", _ => throw new InvalidOperationException("simulated native fault"));

            var sub = kiln.As(mod, () => GameFunctions.TapModify("combat.highMask", "allBits", (ref Registers regs, nuint _) =>
            {
                regs.Xmm(0)[0] = 0xAA;
                regs.Xmm(1)[0] = 0xBB;   // bit 1: NOT writable
                regs.Xmm(15)[15] = 0xCC;
                regs.Rax = 10;
                regs.Rbx = 20;           // bit 17: NOT writable
                regs.R15 = 30;
                regs.Rflags = 40;
                regs.TrampolineRsp = 50;
                regs.Rip = 60;
            }));
            Assert.True(sub.Ok, sub.Reason);

            var initial = new Registers { Rax = 1, Rbx = 2, R15 = 3, Rflags = 4, TrampolineRsp = 5, Rip = 6 };
            initial.Xmm(0)[0] = 0x01;
            initial.Xmm(1)[0] = 0x02;
            initial.Xmm(15)[15] = 0x03;

            var after = kiln.GameFunctions.TriggerTap("combat.highMask", "allBits", initial);
            Assert.Equal((byte)0xAA, after.Xmm(0)[0]);
            Assert.Equal((byte)0x02, after.Xmm(1)[0]);
            Assert.Equal((byte)0xCC, after.Xmm(15)[15]);
            Assert.Equal((nuint)10, after.Rax);
            Assert.Equal((nuint)2, after.Rbx);
            Assert.Equal((nuint)30, after.R15);
            Assert.Equal((nuint)40, after.Rflags);
            Assert.Equal((nuint)50, after.TrampolineRsp);
            Assert.Equal((nuint)60, after.Rip);

            throw new InvalidOperationException("abort test body");
        }
        catch (InvalidOperationException ex) when (ex.Message == "abort test body")
        {
        }

        // Even when the test threw inside using, both seams must be restored cleanly.
        Assert.False(GameFunctions.Available);
        Assert.False(Registries.GameFunctions.Available);
    }
}
