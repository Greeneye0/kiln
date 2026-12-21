// SPDX-License-Identifier: MIT
// 1.0 late calls (DECISIONS "the retired instance keeps its 33.23 throw everywhere", 12-21; R3b review 2 G1): a mod built for
// the Gate (GateGeneration 1) on a server sends Gems.AllowSockets to its layer of kiln:gemSockets (GemSocketRegistry.Allow ->
// Registries.ChangeDeclared). Its retired instance's own call (Kiln running its code as it unloads) gets what it got in 33.23:
// Registries' RegistryContextException(Unloaded, "the mod retired"), on the tick and on a worker. Code that outlived the mod
// (no mod on the thread) allows nothing and answers "the mod has unloaded". Neither allows a kind or subscribes a cleanup.
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.Contract.Tests;
using Kiln.TestKit;
using Xunit;

namespace Kiln.ContractTests;

public sealed unsafe class GemsRetiredGateModTests : ContractTest
{
    // kiln.items v7 with feature gems.sockets on: it refuses the probe's invalid roll as InvalidArgument (ItemSockets.WhyOff)
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int RollOf(ulong owner, ItemsNative.SocketRoll* roll) => ItemsNative.InvalidArgument;

    [Fact]
    public void A_retired_gate_mods_own_AllowSockets_on_a_server_throws_the_mod_retired_as_in_33_23()
    {
        // ItemSockets keeps the first v7 table it finds for good, so the test sets its own and puts back what was there
        var v7 = typeof(ItemSockets).GetField("_v7", BindingFlags.Static | BindingFlags.NonPublic)!;
        var table = (ItemsNative.TableV7*)NativeMemory.AllocZeroed((nuint)sizeof(ItemsNative.TableV7));
        table->SocketRollOf = &RollOf;
        var was = v7.GetValue(null);
        v7.SetValue(null, Pointer.Box(table, typeof(ItemsNative.TableV7*)));
        try
        {
            Assert.Null(ItemSockets.WhyOff);  // the server part is on: a Gate mod's call goes to the registry
            var mod = HostAccess.CreateContext(new ModInfo("gate-retired", "gate-retired", "1.0.0", "."), 86, ".");
            mod.GateGeneration = 1;
            Assert.True(Gems.UsesRegistry(mod));
            var answers = new ConcurrentQueue<string>();
            void Call() => answers.Enqueue(Answer(() => Gems.AllowSockets(GemSocketKinds.Rings, 0.5)));
            // the retired instance on the tick (T) and on a worker (Tw): 33.23's exact throw
            LateCalls.LateCall(mod, Call, () => Gems.SocketKinds, LateCallShapes.OnTick | LateCallShapes.DeadOnWorker);
            Assert.Equal(["RegistryContextException Unloaded: the mod retired", "RegistryContextException Unloaded: the mod retired"], answers);
            // no mod on a worker under its flow (W): late, nothing allowed
            answers.Clear();
            LateCalls.LateCall(mod, Call, () => Gems.SocketKinds, LateCallShapes.NullUnderFlow);
            Assert.Equal(["Rings False the mod has unloaded False the mod has unloaded"], answers);
        }
        finally
        {
            v7.SetValue(null, was);
            NativeMemory.Free(table);
        }
    }

    private static string Answer(Func<GemSocketsSetup> call)
    {
        try
        {
            var r = call();
            return $"{r.Kinds} {r.Server} {r.ServerReason} {r.ForgeLists} {r.ForgeReason}";
        }
#pragma warning disable KILNX031  // RegistryContextException: Registries' refusal of a retired mod, as before 1.0
        catch (RegistryContextException e) { return $"{e.GetType().Name} {e.Code}: {e.Message}"; }
#pragma warning restore KILNX031
        catch (Exception e) { return $"{e.GetType().Name}: {e.Message}"; }
    }
}
