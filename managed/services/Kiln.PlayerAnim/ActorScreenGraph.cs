// SPDX-License-Identifier: MIT
// What a game client's own copy of a creature's animation graph is doing, and numbers a mod gives it there
// (docs/kiln/modding/animations.md, "Numbers on one screen"). kiln.creatures reads and writes the client's graph input;
// nothing is sent, and what it holds here ends with the mod, the creature or the world (native: anim_screen.cpp).
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

/// <summary>A creature's animation graph as this screen plays it (<see cref="ActorAnimations.ScreenGraphOf"/>). Since
/// 0.2.0-dev.33.28.</summary>
public readonly record struct ActorScreenGraph
{
    /// <summary>The id of the state the graph is asked for here: the server's choice, sent to this screen (a state's id:
    /// <see cref="PlayerAnimStates.IdOf"/> of its GUID). A layer or a fade may still be showing part of another.</summary>
    public uint State { get; init; }

    /// <summary>Seconds since that state was asked for here, or began again (<see cref="ActorAnimations.Restart"/>): how
    /// far a clip that plays once is in. A repeating clip is at this modulo its length; a blend by a number plays its
    /// clips at one shared pace of its own. Null when the state began before a mod first asked about the creature: ask
    /// from when you know of it.</summary>
    public double? Seconds { get; init; }

    /// <summary>What the graph is given here for the number asked about. Null when nothing gives it (the graph reads 0), or
    /// no number was asked about.</summary>
    public float? Value { get; init; }

    /// <summary><see cref="Value"/> is a mod's, shown on this screen (<see cref="ActorAnimations.ShowGraphInput"/>); else it
    /// is the game's, or what the server holds.</summary>
    public bool ShownByMod { get; init; }

    /// <summary>This screen has the creature, but Kiln has watched its graph only since this call, or the graph has not run
    /// since: nothing else here says anything yet (<see cref="State"/> is 0). Ask again on the next frame. It stays true for
    /// something that has no animation graph.</summary>
    public bool Waiting { get; init; }
}

public static unsafe partial class ActorAnimations
{
    /// <summary>Gives a number to a creature's animation graph on this screen only: nothing is sent, and the other players
    /// see what the server holds. For what only this screen needs, such as a lean that follows the camera. It stays from
    /// the next frame on until <see cref="HideGraphInput"/>, the mod unloads, or the creature or its world is gone on this
    /// screen; call it again with a new value as often as you like. Where the server holds the same number
    /// (<see cref="HoldGraphInput"/>), this screen shows yours, and the server's again once you hide it. It also wins over a
    /// <c>Systems.Wrap</c> of a mod on the client's graph program that writes the same number. Among mods that show one
    /// number on one creature, the one that began last wins. A creature's graph holds 16 numbers at once, the game's
    /// included: with no place left it is not shown (<see cref="ScreenGraphOf"/> tells). A late call (code of a mod that already
    /// unloaded: its own thread, a timer or an await that resumed after it) shows nothing and returns false. Since
    /// 0.2.0-dev.33.28.</summary>
    /// <param name="actor">The creature, by the id this client knows it by.</param>
    /// <param name="input">The number's id (<see cref="GraphInputId"/>).</param>
    /// <param name="value">A finite number.</param>
    /// <returns>False when nothing was taken: not a game client, no such creature on this screen, the id 0, a value that is
    /// not finite, the mod is unloading, or this game build or Kiln has no way to (kiln.log says why).</returns>
    /// <exception cref="InvalidOperationException">Called by code no loaded mod owns.</exception>
    [ClientOnly]
    [AnyThread]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static bool ShowGraphInput(EntityId actor, uint input, float value)
    {
        if (ScreenCaller("ActorAnimations.ShowGraphInput", Assembly.GetCallingAssembly()) is not { } owner) return false;
        var table = GraphNumbersNative.Get();
        if (owner.Unloading || input == 0 || !float.IsFinite(value) || table == null || table->Show == null) return false;
        NativeStr why;
        return table->Show(owner.Owner, actor.Value, input, value, &why) == 0;
    }

    /// <summary>Takes back what the calling mod shows on a creature with <see cref="ShowGraphInput"/>: from the next frame
    /// on the graph has the game's or the server's number again. A late call (code of a mod that already unloaded) returns
    /// false: what the mod showed went with it. Since 0.2.0-dev.33.28.</summary>
    /// <param name="actor">The creature.</param>
    /// <param name="input">The number's id; 0 takes back every number the mod shows on it.</param>
    /// <returns>False when the mod showed no such number there.</returns>
    /// <exception cref="InvalidOperationException">Called by code no loaded mod owns.</exception>
    [ClientOnly]
    [AnyThread]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static bool HideGraphInput(EntityId actor, uint input = 0)
    {
        if (ScreenCaller("ActorAnimations.HideGraphInput", Assembly.GetCallingAssembly()) is not { } owner) return false;
        var table = GraphNumbersNative.Get();
        return table != null && table->Hide != null && table->Hide(owner.Owner, actor.Value, input) == 0;
    }

    /// <summary>What this screen's copy of a creature's animation graph is doing: the state it is asked for, for how long,
    /// and, for <paramref name="input"/>, the number it is given and whether that is a mod's, all as of the last frame. Kiln
    /// watches a creature from the first call for it on: that call answers with <see cref="ActorScreenGraph.Waiting"/>, the
    /// next frame's has the rest. So call it once when you first know of the creature (its rider gets on, it comes near),
    /// not only when you need the answer; <see cref="ActorScreenGraph.Seconds"/> too counts only what began after that.
    /// A creature nobody asked about for 256 frames is no longer watched, and begins with <c>Waiting</c> again. A late call
    /// (code of a mod that already unloaded) reads null and watches nothing. Since 0.2.0-dev.33.28.</summary>
    /// <param name="actor">The creature, by the id this client knows it by.</param>
    /// <param name="input">A number's id (<see cref="GraphInputId"/>) to read as well, or 0 for none.</param>
    /// <returns>Null when this screen has no such creature, or here is no game client.</returns>
    [ClientOnly]
    [AnyThread]
    public static ActorScreenGraph? ScreenGraphOf(EntityId actor, uint input = 0)
    {
        if (!ModContext.TryCaller("ActorAnimations.ScreenGraphOf", out _)) return null;
        var table = GraphNumbersNative.Get();
        if (table == null || table->ScreenGet == null) return null;
        GraphNumbersNative.Screen s = new() { Size = (uint)sizeof(GraphNumbersNative.Screen) };
        if (table->ScreenGet(actor.Value, input, &s) != 0) return null;
        return new ActorScreenGraph
        {
            State = s.State,
            Seconds = s.Seconds < 0 ? null : s.Seconds,
            Value = s.Source == GraphNumbersNative.NumberNone ? null : s.Value,
            ShownByMod = s.Source == GraphNumbersNative.NumberShown,
            Waiting = s.Waiting != 0,
        };
    }

    // The mod whose callback or work this is, else the one whose code asks; null: a late call, logged once. Client work has no
    // server tick to go by.
    private static ModContext? ScreenCaller(string api, Assembly calling) =>
        !ModContext.TryCaller(api, calling, out var mod) ? null
            : mod ?? throw new InvalidOperationException("ActorAnimations requests belong to a loaded mod");
}
