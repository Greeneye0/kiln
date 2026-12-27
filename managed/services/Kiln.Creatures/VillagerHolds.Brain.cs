// SPDX-License-Identifier: MIT
// Since 1.0: a mod's own brain drives a villager without a combat body (NpcBlock.Behaviour; Kiln.Blocks' VillagerMinds runs it). His
// villager worker would write the same movement and state, so his hold rests it (kiln.routines' KILN_ROUTINES_HOLD_REST_WORKER) while the
// brain has him. Who goes before the brain, in every order they come and go:
//   a Follow, a Stay, a HoldAt, a WalkTo, a fight    while one runs his hold is that one's, without resting: the brain waits
//   a routine that is not suspended                  kiln.routines runs his worker for it and says so (HoldsNative.Rests)
//   a GoTo, a Teleport, the game's own commands      he is the brain's no more from that step on; his worker takes it and does it to its
//   (a player's summon), a talk with a player        end (a player's summon too, which managed code never sees); he stands in Idle again:
//                                                    the brain's
// The game doesn't call his worker at all while a brain drives him (the worker needs the SteeringAgent the movement lease takes away), so
// kiln.routines watches him itself then, and keeps the commands sent to him until his worker runs again (docs/kiln/services/routines.md).
// The brain may act in a step only while BrainHas says so. A villager the game left in a seat, at work, in a bed or on the way there is
// got up once the brain is to have him, as a Follow's first look does: the game's GoTo to where he stands; from a bed his hold's GET_UP.
// One in Start (no player near him since he loaded) stays the game's until a player comes near: it takes no command there.
// The game teleports a villager home from beyond his leash whenever his worker runs, so a brain that walks him far gets the leash
// widened for him alone, as a HoldAt does, in a layer of its own; it goes with the hold.
// Nothing of it is saved. It ends with the brain's mod, his despawn and the world.
namespace Kiln;

internal sealed partial class VillagerHolds
{
    /// <summary>A command Kiln sent him reaches his worker a step or two later: the brain waits this long for it to wake.</summary>
    public const long CommandMs = 250;

    private static readonly GameVillagers BrainLeash = new("kiln.villagers:brain");

    /// <summary>The brain's layer on his private copy: bedRadius = the value. False when refused.</summary>
    internal Func<Villager, double, bool> WidenBrain = static (v, r) => BrainLeash.Widen(v, r);
    internal Func<Villager, bool> NarrowBrain = static v => BrainLeash.Narrow(v);
    /// <summary>kiln.routines says his worker rested when it last ran and nothing since wants him (worker_rests).</summary>
    internal Func<uint, bool> NativeRests = static npc => HoldsNative.Rests(npc);
    /// <summary>A routine decides for him now: what he is doing is his routine's.</summary>
    internal Func<uint, bool> RoutineDecides = static npc => HoldsNative.RoutineDecides(npc);
    /// <summary>A player talks to him: he turns to them, greets them or plays a conversation.</summary>
    internal Func<EntityId, bool> TalksNow = static e => VillagerTalk.Now(e);
    internal Func<string, string> WhyOff = static row => Capabilities.Why(row);

    private sealed class Brain : Reached
    {
        public ModContext? Mod;
        public long NextMs, GetUpAtMs, ActsAtMs;
    }

    /// <summary>Why a brain cannot have a villager here: null when it can.</summary>
    public string? BrainOff()
    {
        if (!Available()) return $"Kiln cannot hold villagers here: {WhyOff(Villagers.HoldCapability)}";
        return (NativeFlags() & RestWorker) != 0 ? null : $"kiln.routines cannot rest his villager worker here: {WhyOff("routines.rest_worker")}";
    }

    /// <summary>The villager is a brain's from now on, whenever nothing before it wants him, until <see cref="EndBrain"/>. Null, or why
    /// not. Again for the same villager: nothing changes but <paramref name="mod"/>.</summary>
    public string? StartBrain(Villager v, ModContext? mod)
    {
        Game.AssertTickThread();
        if (BrainOff() is { } why) return why;
        if (mod != null && !mod.TryWatchRetirement(_hooked, EndHolds)) return "the mod has unloaded";
        // the entity id was another villager's, whose brain nobody ended yet
        if (_held.TryGetValue(v.Entity, out var was) && was.NpcId != v.NpcId) Drop(v.Entity, ForBrain);
        Retain(v.Entity, v.NpcId, ForBrain);
        var h = _held[v.Entity];
        if (h.Reasons == ForBrain && !h.Native)
        {
            Drop(v.Entity, ForBrain);
            return "kiln.routines refused his hold";
        }
        h.Brain ??= new Brain { V = v };
        h.Brain.Mod = mod;
        return null;
    }

    public void EndBrain(Villager v)
    {
        if (_held.TryGetValue(v.Entity, out var h) && h.NpcId == v.NpcId) Drop(v.Entity, ForBrain);
    }

    /// <summary>The brain may act on him in this step: nothing before it holds him, his worker rests, and no command of Kiln's is on its
    /// way to it. Ask in every step; the answer is never kept.</summary>
    public bool BrainHas(EntityId e) =>
        _held.TryGetValue(e, out var h) && h.Session == Session() && h is { Native: true, Brain: { } b } &&
        (h.Flags & RestWorker) != 0 /* only a hold that is the brain's alone */ && Clock() >= b.ActsAtMs && NativeRests(h.NpcId);

    /// <summary>In the step a brain lost him: somebody Kiln can name wanted him. Another hold (a Follow, a fight), a command of Kiln's, a
    /// routine, a player who talks to him, a neighbour's chat, a command his worker is on. A command only the game's code saw (a player's
    /// summon) shows a few steps later, once his worker has it: <see cref="TookCommand"/>.</summary>
    public bool Wanted(EntityId e) =>
        _held.TryGetValue(e, out var h) && h.Session == Session() &&
        ((h.Reasons & ~ForBrain) != 0 || h.Brain is { } b && Clock() < b.ActsAtMs || RoutineDecides(h.NpcId) || TalksNow(e) ||
         StateOf(e) == VillagerState.NpcSocializing || TookCommand(e));

    /// <summary>He is on a command: a GoTo's walk, or what a Reset starts with. Held for a brain he comes into these states by nothing
    /// else: his worker only stands him in Idle.</summary>
    public bool TookCommand(EntityId e) => StateOf(e) is VillagerState.Roam or VillagerState.Start or VillagerState.FindBed;

    /// <summary>Tests: the bed radius the brain's layer writes for him now; null without one.</summary>
    internal double? BrainWidened(EntityId e) => _held.TryGetValue(e, out var h) && h.Brain is { Widened: true } b ? b.Radius : null;

    /// <summary>Kiln sends him a command of the game's (a GoTo, a Reset).</summary>
    public void Sent(uint npcId)
    {
        foreach (var h in _held.Values)
            if (h.NpcId == npcId && h.Brain is { } b) b.ActsAtMs = Clock() + CommandMs;
    }

    // Once a second, whoever has him: gone, the leash, and getting him up.
    private void PumpBrain(EntityId e, Held h, Brain b, long now)
    {
        if (now < b.NextMs) return;
        b.NextMs = now + PumpMs;
        if (PositionOf(e) is not { } at)
        {
            Drop(e, ForBrain);
            return;
        }
        Reach(b, at, WidenBrain, "its brain took it");
        if (h.Reasons != ForBrain) return;
        if (!h.Native) Retain(e, h.NpcId, ForBrain);  // a reason that needed no native hold (a Stay, on some builds) is over
        if (now < b.GetUpAtMs || NativeRests(h.NpcId)) return;
        var state = StateOf(e);
        if (!WantsWaking(state, first: true) || state == VillagerState.Sleep && GetsUp(e) || RoutineDecides(h.NpcId)) return;
        b.GetUpAtMs = now + ResendMs;
        SendGoTo(h.NpcId, at);
    }
}

/// <summary>The bits of NpcCommon.interactionStates that are a talk with a player, by the names the running game has for them (the same
/// three kiln.routines wakes his worker for).</summary>
internal static class VillagerTalk
{
    private enum Bit { IsTurning, IsGreeting, IsPlayingSequence }

    private static readonly ReflectedShape Common = new("keen::ecs::NpcCommon", ("interactionStates", sizeof(byte)));
    private static readonly ReflectedEnum<Bit> Bits = new("keen::ecs::NpcInteractionState", sizeof(byte));

    /// <summary>False too when this build's game does not name them.</summary>
    internal static bool Now(EntityId e)
    {
        var at = Common.Get();
        Span<byte> states = stackalloc byte[1];
        if (at.Why != null || !World.TryReadAt(e, "NpcCommon", at.Offsets[0], states)) return false;
        foreach (var bit in Enum.GetValues<Bit>())
            if (Bits.TryTo(bit, out var n, out _) && n < 8 && (states[0] & 1 << (int)n) != 0) return true;
        return false;
    }
}
