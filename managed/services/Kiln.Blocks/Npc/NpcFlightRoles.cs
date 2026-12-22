// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Text.Json.Nodes;

namespace Kiln;

/// <summary>Who picks what a flying creature looks like (<see cref="FlightRolesBlock.Looks"/>).</summary>
[System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
public enum FlightLooks
{
    /// <summary>The game picks: it plays the hover or the forward state by itself, and it sets no walking states, on the ground either.</summary>
    Game = 0,
    /// <summary>The mod picks. The graph's idle and moving states play on the ground and in the air, and the mod swaps them with
    /// <c>ActorAnimations.OverrideLocomotionStates</c> and <c>SetLocomotionStates</c>. Only <see cref="FlightRolesBlock.Grounded"/> is needed.</summary>
    Mod = 1,
}

/// <summary>Case-sensitive state names in an authored creature's animation graph.</summary>
public sealed record FlightRolesBlock
{
    /// <summary>Who picks the looks. With <see cref="FlightLooks.Game"/> (the default) every role is needed; with <see cref="FlightLooks.Mod"/>
    /// only <see cref="Grounded"/> is.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
    public FlightLooks Looks { get; init; }
    /// <summary>The graph's engine Idle state, used on the ground.</summary>
    public string? Grounded { get; init; }
    /// <summary>A one-shot takeoff state.</summary>
    public string? Takeoff { get; init; }
    /// <summary>A looping stationary flight state.</summary>
    public string? Hover { get; init; }
    /// <summary>A looping forward flight state.</summary>
    public string? Forward { get; init; }
    /// <summary>A one-shot touchdown state.</summary>
    public string? Touchdown { get; init; }
}

/// <summary>The declared flight animation state IDs from the body's cooked graph. A role left out reads 0.</summary>
/// <param name="Grounded">The stationary state on the ground.</param>
/// <param name="Takeoff">The one-shot state for leaving the ground.</param>
/// <param name="Hover">The looping state for stationary flight.</param>
/// <param name="Forward">The looping state for forward flight.</param>
/// <param name="Touchdown">The one-shot state for making contact at the end of a landing.</param>
public readonly record struct CreatureFlightStates(uint Grounded, uint Takeoff, uint Hover, uint Forward, uint Touchdown);

internal sealed record NpcFlightRoles(CreatureFlightStates States, FlightLooks Looks, Guid? Takeoff, Guid? Hover, Guid? Forward, Guid? Touchdown)
{
    internal static NpcFlightRoles? Read(BlockContext ctx, FlightRolesBlock? roles, NpcCompiler.Graph graph, string mod)
    {
        if (roles == null) return null;
        if (!Enum.IsDefined(roles.Looks)) throw new BlockError(ctx.Block, "animation.flightRoles.looks", $"{(int)roles.Looks} is not a choice: game or mod");
        var used = new HashSet<uint>();

        (uint Hash, Guid? Sequence) Load(string role, string? state)
        {
            var path = $"animation.flightRoles.{role}";
            // the mod picks the looks itself: only the state it stands in on the ground is needed
            if (state == null && role != "grounded" && roles.Looks == FlightLooks.Mod) return (0, null);
            if (string.IsNullOrWhiteSpace(state)) throw new BlockError(ctx.Block, path, "required state name");
            if (!graph.States.TryGetValue(state, out var identity) || identity.Hash == 0 ||
                identity.Guid == null || identity.Guid == Guid.Empty)
                throw new BlockError(ctx.Block, path, $"{state} is not a GUID-backed state in cooked graph {graph.Name}");
            if (!used.Add(identity.Hash)) throw new BlockError(ctx.Block, path, $"{state} already serves another flight role");
            if (role == "grounded" && identity.Engine != "Idle")
                throw new BlockError(ctx.Block, path, "the engine's grounded Idle state is required");

            var row = graph.FlightRoles?[role] as JsonObject;
            var expected = role == "grounded" ? Guid.Empty : BlockIds.Derive(mod, "flight-sequence", $"{graph.Name}.{role}");
            if (row is null || Text(row, "state") != state || Text(row, "id") is not { } hash ||
                !hash.StartsWith("0x", StringComparison.Ordinal) ||
                !uint.TryParse(hash.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var numeric) || numeric != identity.Hash ||
                !Guid.TryParse(Text(row, "guid"), out var guid) || guid != identity.Guid ||
                (expected != Guid.Empty && (!Guid.TryParse(Text(row, "sequence"), out var sequence) || sequence != expected)))
                throw new BlockError(ctx.Block, path, $"cooked metadata for {graph.Name} is missing or stale; cook the mod again");
            return (identity.Hash, expected);
        }

        var idle = Load("grounded", roles.Grounded);
        var takeoff = Load("takeoff", roles.Takeoff);
        var hover = Load("hover", roles.Hover);
        var forward = Load("forward", roles.Forward);
        var touchdown = Load("touchdown", roles.Touchdown);
        return new(new(idle.Hash, takeoff.Hash, hover.Hash, forward.Hash, touchdown.Hash),
            roles.Looks, takeoff.Sequence, hover.Sequence, forward.Sequence, touchdown.Sequence);
    }

    private static string? Text(JsonObject row, string key) =>
        row[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    /// <param name="fields">The template's fields.</param>
    /// <param name="added">The template gets the flight component from Kiln, so what nothing writes there is empty.</param>
    internal void Apply(JsonObject fields, bool added)
    {
        // A role left out on a flying creature takes the base's own sequence off: it names a state this graph doesn't have, and the body
        // would be held while it runs.
        void Sequence(string field, Guid? sequence)
        {
            if (sequence is { } own) fields[field] = own.ToString();
            else if (!added && !fields.ContainsKey(field)) fields[field] = Guid.Empty.ToString();
        }
        Sequence("Flying.startFlyingSequence", Takeoff);
        Sequence("Flying.hoverSequence", Hover);
        Sequence("Flying.flyingSequence", Forward);
        Sequence("Flying.stopFlyingSequence", Touchdown);
        // off: the game plays its walking states, on the ground and in the air
        fields["Flying.useFlyAnimationHandling"] = Looks == FlightLooks.Game;
    }
}
