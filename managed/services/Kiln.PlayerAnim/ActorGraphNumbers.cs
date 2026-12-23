// SPDX-License-Identifier: MIT
// The numbers a creature's animation graph reads, held and read by mods (docs/kiln/modding/animations.md, "Numbers from
// code"). kiln.creatures writes them after the game's own numbers, in the same stage as a held state; a hold is a request of
// ActorAnimations like the others: a lease, a priority, ended with its mod.
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;

namespace Kiln;

public static unsafe partial class ActorAnimations
{
    private const string GraphView = "animationGraphResource20", GraphFloats = "floatParameters.parameterIds";
    private const string NoNumbers = "graph numbers are not available here";

    // The game's own float inputs. Their ids are FNV-1a of GUIDs the game defines, not of these names: the same table as
    // tools/animcook's graphgen (ENGINE_FLOATS), so "leanYaw" means one thing in a graph file and in code.
    private static readonly Dictionary<string, uint> GameInputs = new(StringComparer.Ordinal)
    {
        ["moveDirection"] = 0x28BB2FF6u, ["hitDirection"] = 0x232A4502u, ["leanYaw"] = 0x399D81A5u, ["leanPitch"] = 0xA6A829B0u,
        ["lookYaw"] = 0x6728F981u, ["lookPitch"] = 0x3C857884u, ["targetLookYaw"] = 0x8A0FF150u,
        ["targetLookPitch"] = 0xE8AAD2A8u, ["headYaw"] = 0x198E319Eu, ["headPitch"] = 0x85218118u,
        ["groundSpeed"] = 0x251EA4F4u,
    };

    private static readonly Dictionary<AnimationLease, GraphHold> GraphHolds = new();

    private sealed class GraphHold(ModContext owner, ulong id)
    {
        public readonly ModContext Owner = owner;
        public readonly ulong Id = id;
        public readonly AnimationLease Lease = new();
    }

    /// <summary>The id of a number in an animation graph, for <see cref="HoldGraphInput"/> and <see cref="GraphInputOf"/>,
    /// written as a graph file writes a blend's <c>input</c>: the calling mod's own (<c>"turn"</c>), another mod's
    /// (<c>"other-mod:turn"</c>), one of the game's (<c>moveDirection</c>, <c>hitDirection</c>, <c>leanYaw</c>,
    /// <c>leanPitch</c>, <c>lookYaw</c>, <c>lookPitch</c>, <c>targetLookYaw</c>, <c>targetLookPitch</c>, <c>headYaw</c>,
    /// <c>headPitch</c>, <c>groundSpeed</c>) or a literal id (<c>"0x1A2B3C4D"</c>). Any thread. A late call of a mod's own name (code of a mod
    /// that already unloaded) answers 0, which no hold takes. Since 0.2.0-dev.33.28.</summary>
    /// <param name="name">The input's name.</param>
    /// <exception cref="ArgumentException"><paramref name="name"/> is null or empty, half of <c>mod:name</c>, or a literal
    /// that is no 32-bit id above 0.</exception>
    /// <exception cref="InvalidOperationException">A mod's own name from code no mod owns.</exception>
    [AnyThread]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static uint GraphInputId(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (GameInputs.TryGetValue(name, out var game)) return game;
        if (name.StartsWith("0x", StringComparison.Ordinal))
            return uint.TryParse(name.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var id) && id != 0
                ? id : throw new ArgumentException($"\"{name}\" is not a 32-bit id above 0", nameof(name));
        var colon = name.IndexOf(':', StringComparison.Ordinal);
        if (colon == 0 || colon == name.Length - 1)
            throw new ArgumentException($"\"{name}\": write \"name\" or \"mod-id:name\"", nameof(name));
        if (colon > 0) return InputId(name[..colon], name[(colon + 1)..]);
        if (!ModContext.TryReader("ActorAnimations.GraphInputId", Assembly.GetCallingAssembly(), out var caller)) return 0;
        return caller is not null ? InputId(caller.Info.Id, name)
            : throw new InvalidOperationException($"\"{name}\" is a mod's own number, and no mod is calling: write \"mod-id:{name}\"");
    }

    // As animcook writes a graph's own input: FNV-1a of the UUIDv5 of <mod>:input:<name>.
    private static uint InputId(string mod, string input) => PlayerAnimStates.IdOf(PlayerAnimStates.Derive(mod, "input", input));

    /// <summary>Holds a number of a creature's animation graph from the next server step on, until it is released, the mod
    /// unloads or the creature is gone: what a blend on that input then plays by (<c>docs/kiln/modding/animations.md</c>).
    /// The number is sent to every player, also those without Kiln. A number the game writes itself (<c>leanYaw</c>) is the
    /// mod's while held and the game's again after. Holds of one number on one creature: the higher priority wins, equal
    /// priority keeps the first. A creature's graph holds 16 numbers at once, the game's included (a creature that moves
    /// takes about 12). Bodies the game moves by itself only (not a prop or a puppet).
    /// <see cref="AnimationRequest.Reason"/> says why in words: no such creature, no graph or locomotion on this body, the
    /// graph reads no number with that id, no place free, the value is not finite, or not available here (capability
    /// <c>creatures.animation</c>). The lease's <see cref="AnimationLease.Status"/> is Playing once the number was written,
    /// Waiting before that, while another hold of it wins and while the graph has no place for it, and Unavailable once the
    /// creature is gone; <see cref="AnimationLease.Reason"/> says which. A number of the game's never gives way to a held one of
    /// another id: with no place left, the hold waits. A late call (code of a mod
    /// that already unloaded: its own thread, a timer or an await that resumed after it) holds nothing and is refused (the mod
    /// has unloaded). Since 0.2.0-dev.33.28.</summary>
    /// <param name="actor">The creature.</param>
    /// <param name="input">The number's id (<see cref="GraphInputId"/>).</param>
    /// <param name="value">A finite number.</param>
    /// <param name="priority">Higher wins.</param>
    [ServerOnly]
    [TickThreadOnly]
    public static AnimationRequest HoldGraphInput(EntityId actor, uint input, float value, int priority = 0)
    {
        if (LiveCaller("ActorAnimations.HoldGraphInput") is not { } owner) return new(null, LateReason);
        if (input == 0) return new(null, "0 is no number's id");
        if (!float.IsFinite(value)) return new(null, "the value must be a finite number");
        var table = GraphNumbersNative.Get();
        if (table == null) return new(null, NoNumbers);
        if (Unread(table, actor, input) is { } unread) return new(null, unread);
        ulong id;
        NativeStr why;
        var rc = table->Hold(owner.Owner, actor.Value, input, value, priority, &id, &why);
        if (rc != 0) return new(null, why.ToString() is { Length: > 0 } reason ? reason : $"the number was refused ({rc})");
        var hold = new GraphHold(owner, id);
        GraphHolds.Add(hold.Lease, hold);
        Watch(owner);
        return new(hold.Lease, null);
    }

    /// <summary>A new value for a held number, from the next server step on. Cheap enough to call every step. False, with
    /// the number as it was: the lease is not the calling mod's live graph number (released, or its creature is gone), or
    /// <paramref name="value"/> is not finite. A late call (code of a mod that already unloaded: its own thread, a timer or
    /// an await that resumed after it) changes nothing and returns false. Since 0.2.0-dev.33.28.</summary>
    /// <param name="lease">The lease <see cref="HoldGraphInput"/> gave.</param>
    /// <param name="value">A finite number.</param>
    [ServerOnly]
    [TickThreadOnly]
    public static bool SetGraphInput(AnimationLease lease, float value)
    {
        if (LiveCaller("ActorAnimations.SetGraphInput") is not { } owner) return false;
        ArgumentNullException.ThrowIfNull(lease);
        if (!float.IsFinite(value) || !GraphHolds.TryGetValue(lease, out var hold) || hold.Owner != owner) return false;
        var table = GraphNumbersNative.Get();
        return table != null && table->Set(owner.Owner, hold.Id, value) == 0;
    }

    /// <summary>What the creature's graph was given as <paramref name="input"/> in the last server step, whoever wrote it:
    /// the game or a mod's hold. Null when nothing gave it that number (the graph then reads 0), or there is no such creature
    /// or graph here. A held number shows from the step after the hold. A late call (code of a mod that already unloaded)
    /// reads null. Since 0.2.0-dev.33.28.</summary>
    /// <param name="actor">The creature.</param>
    /// <param name="input">The number's id (<see cref="GraphInputId"/>).</param>
    [ServerOnly]
    [TickThreadOnly]
    public static float? GraphInputOf(EntityId actor, uint input)
    {
        if (!ModContext.TryCaller("ActorAnimations.GraphInputOf", out _)) return null;
        Game.AssertTickThread();
        var table = GraphNumbersNative.Get();
        float value;
        return table != null && table->Get(actor.Value, input, &value) == 0 ? value : null;
    }

    /// <summary>The id of the state the creature's graph was asked for in the last server step: the game's choice, or what a
    /// hold made of it (a state's id: <see cref="PlayerAnimStates.IdOf"/> of its GUID). Null when there is no such creature
    /// or graph here. A late call (code of a mod that already unloaded) reads null. Since 0.2.0-dev.33.28.</summary>
    /// <param name="actor">The creature.</param>
    [ServerOnly]
    [TickThreadOnly]
    public static uint? GraphStateOf(EntityId actor)
    {
        if (!ModContext.TryCaller("ActorAnimations.GraphStateOf", out _)) return null;
        Game.AssertTickThread();
        var table = GraphNumbersNative.Get();
        uint state;
        return table != null && table->State(actor.Value, &state) == 0 ? state : null;
    }

    // Why nothing on this creature reads `input`: null when its graph does, when the game gives the creature that number
    // (something reads it, if not a graph node), and when Kiln cannot tell (no view of the graph).
    private static string? Unread(GraphNumbersNative.Table* table, EntityId actor, uint input)
    {
        Guid graph;
        float now;
        if (table->GraphOf(actor.Value, &graph) != 0 || table->Get(actor.Value, input, &now) == 0) return null;
        if (RegistryReads.Select(GraphView, "guid:" + graph.ToString("D"), out _) is not { Count: > 0 } ids ||
            RegistryReads.Advanced(GraphView, ids[0], GraphFloats, out var list, out _) != RegistryReads.Ok || list is not JsonArray floats)
            return null;
        foreach (var item in floats)
        {
            if (RegistryReads.Number(item) is not { } id) return null;
            if (unchecked((uint)(long)id) == input) return null;
        }
        return "this creature's graph reads no number with that id";
    }

    private static bool ReleaseGraphInput(AnimationLease lease, ModContext owner)
    {
        if (!GraphHolds.TryGetValue(lease, out var hold) || hold.Owner != owner) return false;
        End(hold, AnimationPlaybackStatus.Released);
        return true;
    }

    private static void End(GraphHold hold, AnimationPlaybackStatus status, string? reason = null)
    {
        hold.Lease.Status = status;
        hold.Lease.Reason = reason;
        GraphHolds.Remove(hold.Lease);
        var table = GraphNumbersNative.Get();
        if (table != null) table->Release(hold.Owner.Owner, hold.Id);
    }

    private static void EndGraphInputs(ModContext owner)
    {
        foreach (var hold in GraphHolds.Values)
            if (hold.Owner == owner) End(hold, AnimationPlaybackStatus.Released);  // Remove keeps a Dictionary's enumerator
    }

    // Each step: what became of every held number. The native hold goes with its creature and with the server world.
    private static void StepGraphInputs()
    {
        if (GraphHolds.Count == 0) return;
        var table = GraphNumbersNative.Get();
        foreach (var hold in GraphHolds.Values)
        {
            uint state = 0;
            var rc = table == null ? GraphNumbersNative.Unavailable : table->HoldState(hold.Owner.Owner, hold.Id, &state);
            if (rc != 0)
            {
                End(hold, AnimationPlaybackStatus.Unavailable, rc == GraphNumbersNative.NotFound
                    ? "the creature or its world is gone" : "graph numbers stopped working here (kiln.log)");
                continue;
            }
            hold.Lease.Status = state == GraphNumbersNative.Applied ? AnimationPlaybackStatus.Playing : AnimationPlaybackStatus.Waiting;
            hold.Lease.Reason = state switch
            {
                GraphNumbersNative.NoPlace => "no place free: the numbers of the game and of mods fill every place of this creature's graph",
                GraphNumbersNative.Outranked => "another hold of this number wins",
                _ => null,
            };
        }
    }
}
