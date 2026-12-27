// SPDX-License-Identifier: MIT
namespace LabBotTest;

/// <summary>A button of the game's keyboard and mouse setting, as a player presses it.</summary>
internal enum Button
{
    /// <summary>Left mouse: a light blow (tapped), a heavy one (held), a shot.</summary>
    Attack,
    /// <summary>The held weapon's own skill.</summary>
    Special,
    /// <summary>Right mouse: the guard, or the aim of a bow, staff or wand in hand.</summary>
    Guard,
    /// <summary>The aim of the bow or staff in the ranged slot, whatever is in hand.</summary>
    AimRangedSlot,
}

/// <summary>
/// What a player's own game makes of its buttons, for a bot, which has no game: the bits of
/// <c>PlayerInput.fromClient.digitalInput</c> over time. The server's programs read a blow from them, and from nothing
/// else. The rules are the ones of the game's input mapper (docs/re/game-input.md, "Holds, taps and releases"):
/// <list type="bullet">
/// <item>the button's own bits while it is down;</item>
/// <item>its hold bits once it has been down longer than the button's time;</item>
/// <item>after it goes up, for 0.25 s, its release bits, and its tap bits when it was down no longer than that time.</item>
/// </list>
/// A weapon with a heavy blow gives its light one for the tap alone, never for the press: a bot that only sets the
/// button's own bit swings nothing with a sword.
/// </summary>
/// <remarks>Time is the bot's own game's: it goes by the server's clock, but one step never counts for more than
/// <see cref="LongestStep"/>. So a server that stands still for a second makes no hold out of a tap, and no press falls
/// between two steps. No game type is used here: Kiln.Network.Tests compiles this file.</remarks>
internal sealed class Buttons
{
    /// <summary>How long the tap and release bits stay after the button went up, in seconds.</summary>
    internal const double Tail = 0.25;

    /// <summary>The most one server step counts for, in seconds.</summary>
    internal const double LongestStep = 0.1;

    private sealed record Rule(string[] Down, string[] Hold, string[] Release, string[] Tap, double HoldAfter);

    private static readonly Dictionary<Button, Rule> Rules = new()
    {
        [Button.Attack] = new(["MainhandAction", "RangedCombatShoot"], ["MainhandAction_Hold"], ["MainhandAction_Release"],
            ["MainhandAction_Tap", "RangedCombatShoot_Tap"], 0.25),
        [Button.Special] = new(["SpecialAbility"], ["SpecialAbility_Hold"], [], ["SpecialAbility_Tap"], 0.6),
        [Button.Guard] = new(["Block"], [], [], [], 0),
        [Button.AimRangedSlot] = new(["RangedCombatArm"], [], [], [], 0),
    };

    private sealed class State(ulong down, ulong hold, ulong release, ulong tap, double holdAfter)
    {
        public readonly ulong Down = down, Hold = hold, Release = release, Tap = tap;
        public readonly double HoldAfter = holdAfter;
        public readonly Queue<bool> Edges = new();  // what the player did since the last step: down (true), up (false)
        public bool Last;  // the last edge asked for
        public bool IsDown, Tapped;
        public double Since = double.NegativeInfinity;  // when it went down, or up
    }

    private readonly Dictionary<Button, State> _states = [];
    private double _now;

    /// <param name="bitOf">The bit of a <c>PlayerInputType</c> name on this game build; null when it has none.</param>
    /// <exception cref="InvalidOperationException">The build lacks a name: which ones.</exception>
    internal Buttons(Func<string, int?> bitOf)
    {
        var missing = new List<string>();
        foreach (var (button, r) in Rules)
            _states[button] = new State(Mask(r.Down), Mask(r.Hold), Mask(r.Release), Mask(r.Tap), r.HoldAfter);
        if (missing.Count > 0)
            throw new InvalidOperationException($"this game build's PlayerInputType has no {string.Join(", ", missing)}: a bot cannot press these " +
                                                "buttons (compare the names in Buttons.cs with the enum)");
        All = _states.Values.Aggregate(0UL, (all, s) => all | s.Down | s.Hold | s.Release | s.Tap);

        ulong Mask(string[] names)
        {
            var mask = 0UL;
            foreach (var name in names)
            {
                if (bitOf(name) is { } bit and >= 0 and < 64) mask |= 1UL << bit;
                else missing.Add(name);
            }
            return mask;
        }
    }

    /// <summary>Every bit these buttons ever set: the rest of the word belongs to others (a bot's drive).</summary>
    internal ulong All { get; }

    /// <summary>The button goes down with the next step.</summary>
    internal void Press(Button button) => Edge(button, true);

    /// <summary>The button goes up again, at the earliest one step after it went down.</summary>
    internal void Release(Button button) => Edge(button, false);

    internal void ReleaseAll()
    {
        foreach (var button in _states.Keys) Release(button);
    }

    private void Edge(Button button, bool down)
    {
        var s = _states[button];
        if (s.Last == down) return;
        s.Last = down;
        s.Edges.Enqueue(down);
    }

    /// <summary>How long the button has been down, in seconds; 0 while it is up.</summary>
    internal double HeldFor(Button button) => _states[button] is { IsDown: true } s ? _now - s.Since : 0;

    /// <summary>Nothing is down, nothing waits and no tail is left: the bits are and stay 0.</summary>
    internal bool Quiet => _states.Values.All(s => !s.IsDown && s.Edges.Count == 0 && _now - s.Since >= Tail);

    /// <summary>The next step, <paramref name="seconds"/> after the last one: the bits it reads.</summary>
    internal ulong Next(double seconds)
    {
        _now += Math.Clamp(seconds, 0, LongestStep);
        var bits = 0UL;
        foreach (var s in _states.Values)
        {
            if (s.Edges.TryDequeue(out var down))
            {
                s.Tapped = !down && _now - s.Since <= s.HoldAfter;
                s.IsDown = down;
                s.Since = _now;
            }
            if (s.IsDown) bits |= s.Down | (_now - s.Since > s.HoldAfter ? s.Hold : 0);
            else if (_now - s.Since < Tail) bits |= s.Release | (s.Tapped ? s.Tap : 0);
        }
        return bits;
    }
}
