// SPDX-License-Identifier: MIT
// The mind of a villager without a combat body at run time (NpcBlock.AI and NpcBlock.Behaviour, lowered in NpcCompiler.Civilian.cs): the
// server world's tick thread only.
//   at once         his values go on as layers of the NPC's own owner, his side with them, for as long as his mind has him
//   behaviour.brain drives him whenever nothing before it wants him. Who that is, and when, is VillagerHolds' to say (BrainHas; its
//                   VillagerHolds.Brain.cs has the order): asked in every step, never kept. While it says yes the brain has the movement
//                   lease; with the first no it stops and the lease ends, so the game's own steering walks him again. Each time he is the
//                   brain's again a new brain starts.
// A lease that is refused or fails: his worker goes on with his day, and the brain is tried again after RetryMs. A brain that ends soon after it
// began, whatever ended it: he goes on with his day too, and it is tried again after AskMs, then after twice as long each time, up to MostMs; one
// that drove him for SoonMs starts that over. So nothing that keeps ending his brains makes him start and stop all the time. A brain that throws
// is not started again on him: he lives his day until the NPC is defined anew or the world is loaded again.
using System.Globalization;

namespace Kiln;

internal static partial class VillagerMinds
{
    // kiln-game-value: not a game value: Kiln's own timing, in milliseconds: how often a hold, or layers that are not on, are asked for
    // again (AskMs), when a lease that was refused or failed is tried again (RetryMs), under what age a brain that ended is one that ended soon
    // (SoonMs: more than the 5 s its lease may wait for his body), and the longest wait after such a one (MostMs)
    internal const long AskMs = 1000, RetryMs = 5000, SoonMs = 10_000, MostMs = 60_000;

    private sealed class Civil
    {
        public Villager? Held;  // his worker rests for the brain whenever it can: until EndHold
        public object? Run;     // the brain that drives him now
        public long NextAskMs, NextApplyMs;
        public long BeganMs, WaitMs;  // when the brain that drives him began, and how long he was left alone after the last that ended soon
        public bool Threw;
    }

    private static void StepCivilian(Live l, EntityId v, long now)
    {
        var m = l.Mind;
        if (!Current(l, v)) return;
        var c = l.Civil ??= new Civil();
        if (!l.Applied && now >= c.NextApplyMs)
        {
            c.NextApplyMs = now + AskMs;
            if (m.Values.Count > 0 || m.Wanders != null || m.Faction != null) Game.ApplyCivilian(m, v);
            l.Applied = true;
            if (!Current(l, v)) return;
            if (m.Wanders is { } far && Game.SavedRange(v) is { } saved)
                Warn(l, "range", LogLevel.Info, string.Create(CultureInfo.InvariantCulture, $"blocks: {m.Mod}: npc {m.Name}: ai.roam.fromHome ({far:0.##} m) has no effect on {v}: a roaming range of {saved:0.##} m is saved with him, chosen by a player or given by the mod that placed him, and the game takes that one"));
        }
        if (m.Info.Brain == null) return;
        if (c.Threw)
        {
            // NpcRuntime let him go when it threw: from here his worker rests for it no longer
            StopCivilian(l, v);
            EndHold(c);
            return;
        }
        var has = c.Held != null && Game.BrainHas(v);
        if (l.Driven)
        {
            if (has && Game.Drives(m, v)) return;
            StopCivilian(l, v);
            c.WaitMs = now - c.BeganMs >= SoonMs ? 0 : Math.Clamp(2 * c.WaitMs, AskMs, MostMs);
            if (has) NoLease(l, c, now, "its movement lease ended");  // he is the brain's, and it has him no more
            else if (c.WaitMs > 0)
            {
                EndHold(c);
                c.NextAskMs = now + c.WaitMs;
                // one that ends soon is nothing to speak of (somebody talked to him), a second right after it is
                if (c.WaitMs > AskMs)
                    Warn(l, "soon", LogLevel.Warn, $"blocks: {m.Mod}: npc {m.Name}: his brains keep ending early: something else wanted {v} less than {SoonMs / 1000} s after each of the last two began. He goes on with his day, and while that is so Kiln waits longer before each new start, up to {MostMs / 1000} s");
            }
            return;
        }
        if (!has)
        {
            if (now < c.NextAskMs) return;
            c.NextAskMs = now + AskMs;
            if (Game.Of(v) is not { } him) return;
            if (Game.Hold(m, him) is { } why)
            {
                c.Held = null;
                Warn(l, "hold:" + why, LogLevel.Warn, $"blocks: {m.Mod}: npc {m.Name}: his brain cannot drive him, and he goes on with his day: {why}");
                return;
            }
            c.Held = him;
            return;
        }
        var run = c.Run = new object();
        var life = l.Incarnation;
        l.Driven = true;
        c.BeganMs = now;
        var started = Game.Drive(m, v, () => ReferenceEquals(c.Run, run) && Current(l, v) && Game.BrainHas(v), () => life == l.Incarnation && SameBody(l, v), () => c.Threw = true);
        if (started && !c.Threw) return;
        StopCivilian(l, v);
        if (!c.Threw) NoLease(l, c, now, "it got no movement lease");
        else EndHold(c);
    }

    // His worker walks him through his day meanwhile: at rest without a brain he would only stand there.
    private static void NoLease(Live l, Civil c, long now, string what)
    {
        EndHold(c);
        c.NextAskMs = now + Math.Max(RetryMs, c.WaitMs);  // with no hold he is asked for again only then
        Warn(l, "lease", LogLevel.Warn, $"blocks: {l.Mind.Mod}: npc {l.Mind.Name}: his brain does not drive {l.Villager}: {what}. He goes on with his day, and Kiln tries again after {RetryMs / 1000} s, later each time his brain ends soon");
    }

    private static void StopCivilian(Live l, EntityId v)
    {
        if (l.Civil is { } c) c.Run = null;
        if (!l.Driven) return;
        l.Driven = false;
        Game.StopBrain(l.Mind, v);
    }

    private static void EndHold(Civil c)
    {
        if (c.Held is not { } him) return;
        c.Held = null;
        Game.EndHold(him);
    }

    // Undo: the brain is stopped by now. A hold of an older world went with it (VillagerHolds), and its id may be another villager's.
    private static void EndCivilian(Live l)
    {
        if (l.Civil is not { } c) return;
        c.Run = null;
        if (l.Session == Game.Session) EndHold(c);
    }
}

internal sealed partial class GameVillagerMinds
{
    public void ApplyCivilian(VillagerMind m, EntityId e)
    {
        var c = Of(m, e);
        foreach (var (path, value) in m.Values)
            try { c.Ai.Set(path, value); }
            catch (Exception x) when (x is ArgumentException or NotSupportedException || x is KeyNotFoundException && World.Exists(e))
            {
                BlocksBridge.Log(LogLevel.Warn, $"blocks: {m.Mod}: npc {m.Name}: ai: {path} = {value} is not a field he has, or not a value it takes ({x.Message}): it stays as his body has it");
            }
        if (m.Wanders is { } far && Villagers.Of(e)?.Ranges is { } now && far + WanderMargin > Math.Max(now.Bed, now.Work))
            c.Ai.Set(Villager.BedPath, far + WanderMargin);
        Villagers.RangesChanged(e);
        if (m.Faction is { } side) c.Faction = side;
    }

    public double? SavedRange(EntityId e)
    {
        try { return NpcCopies.Layout.Current()?.ReadRadius(World.ReadBytes(e, "ActiveNpcStateSaved")); }
        catch (KilnUnavailableException) { return null; }
    }

    // The game takes a villager home (a teleport) from beyond the larger of his bed and work radius + 1 m, his walk's overshoot included.
    // kiln-game-value: not a game value: Kiln's room above the range he wanders, more than that 1 m and the overshoot, so that the game's
    // teleport never takes him home from within it (docs/re/creatures.md, "The leash teleports a villager home")
    internal const double WanderMargin = 4;

    public string? Hold(VillagerMind m, Villager v) => Villagers.Holds.StartBrain(v, m.Info.Context ?? m.Definition);
    public void EndHold(Villager v) => Villagers.Holds.EndBrain(v);
    public bool BrainHas(EntityId e) => Villagers.Holds.BrainHas(e);

    public bool Drive(VillagerMind m, EntityId e, Func<bool> current, Func<bool> sameBody, Action threw)
    {
        NpcRuntime.Spawned(m.Info, e, current, sameBody, threw);
        return NpcRuntime.Driving(m.Info, e);
    }

    public bool Drives(VillagerMind m, EntityId e) => NpcRuntime.Driving(m.Info, e);
}
