// SPDX-License-Identifier: MIT
// kiln#353: Kiln.Abilities' native listener (kiln.abilities' Pre) can run before Kiln's tick-thread identity names the
// thread it runs on: on a client hosting its world, the hosted world's first step runs the native services' Pre before
// Kiln.Host's own Pre marks that thread as the one driving the mods (the main menu's UI frame held it until then). The
// service tick (AbilitiesDispatch.Tick: sequence polling, cast timers, impact notes, hit causes, spell catalog) needs
// the tick thread: SequenceWatch threw "World.Find must be called on the tick thread" there once per hosted world.
// These call the real listener off the tick thread with a SequenceStartedEvent subscriber, then step the harness: the
// skipped call still counts its step (AbilitiesDispatch.Step, SpellEvents' per-step key), the next one runs the tick.
using System.Reflection;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.AbilitiesTests;

// The listener and its Tick are process-wide: no other test's harness may step them meanwhile.
[CollectionDefinition("abilities service tick", DisableParallelization = true)]
public sealed class AbilitiesServiceTickCollection;

[Collection("abilities service tick")]
public sealed unsafe class ServiceTickThreadTests
{
    // Kiln.Abilities' listener as the native service calls it (no events: the first step of a world has none)
    private static void CallListener()
    {
        var m = typeof(AbilitiesDispatch).GetMethod("Listener", BindingFlags.NonPublic | BindingFlags.Static)!;
        var fn = (delegate* unmanaged[Cdecl]<AbilitiesNative.Event*, uint, void*, uint>)m.MethodHandle.GetFunctionPointer();
        fn(null, 0, null);
    }

    private static void OffTickThread(Action a)
    {
        Exception? error = null;
        var t = new Thread(() =>
        {
            try
            {
                a();
            }
            catch (Exception e)
            {
                error = e;
            }
        });
        t.Start();
        t.Join();
        if (error is not null) throw new AggregateException(error);
    }

    [Fact]
    public void TheServiceTickWaitsForTheTickThreadAndThenRunsOnce()
    {
        using var kiln = new KilnHarness();
        kiln.Step();
        var calls = new List<(ulong Step, bool OnTick)>();
        Action<ulong> probe = s =>
        {
            lock (calls) calls.Add((s, Game.IsTickThread));
        };
        var sub = kiln.Run(() => Events.On<SequenceStartedEvent>(_ => { }));  // SequenceWatch polls from here on
        AbilitiesDispatch.Tick += probe;
        try
        {
            kiln.Step();  // the subscription's first poll, on the tick thread
            Assert.True(kiln.Run(() => World.Available));
            lock (calls) calls.Clear();
            var before = AbilitiesDispatch.Step;

            OffTickThread(() =>
            {
                Assert.False(Game.IsTickThread);
                CallListener();
            });

            Assert.Empty(kiln.FindLogs("service tick threw"));
            lock (calls) Assert.Empty(calls);                // no Tick subscriber ran off the tick thread
            Assert.Equal(before + 1, AbilitiesDispatch.Step);  // but the step counts: SpellEvents' per-step checks key on it

            kiln.Step();  // the next real step runs the service tick, once, at a step of its own
            lock (calls) Assert.Equal(new[] { (before + 2, true) }, calls.ToArray());
            Assert.Empty(kiln.FindLogs("service tick threw"));
        }
        finally
        {
            AbilitiesDispatch.Tick -= probe;
            sub.Dispose();
        }
    }
}
