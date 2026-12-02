// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Text.Json.Nodes;

namespace Kiln;

/// <summary>Case-sensitive state names in an authored creature's animation graph.</summary>
public sealed record FlightRolesBlock
{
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

/// <summary>The five declared flight animation state IDs from the body's cooked graph.</summary>
/// <param name="Grounded">The stationary state on the ground.</param>
/// <param name="Takeoff">The one-shot state for leaving the ground.</param>
/// <param name="Hover">The looping state for stationary flight.</param>
/// <param name="Forward">The looping state for forward flight.</param>
/// <param name="Touchdown">The one-shot state for making contact at the end of a landing.</param>
public readonly record struct CreatureFlightStates(uint Grounded, uint Takeoff, uint Hover, uint Forward, uint Touchdown);

internal sealed record NpcFlightRoles(CreatureFlightStates States, Guid Takeoff, Guid Hover, Guid Forward, Guid Touchdown)
{
    internal static NpcFlightRoles? Read(BlockContext ctx, FlightRolesBlock? roles, NpcCompiler.Graph graph, string mod)
    {
        if (roles == null) return null;
        var used = new HashSet<uint>();

        (uint Hash, Guid Sequence) Load(string role, string? state)
        {
            var path = $"animation.flightRoles.{role}";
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
            takeoff.Sequence, hover.Sequence, forward.Sequence, touchdown.Sequence);
    }

    private static string? Text(JsonObject row, string key) =>
        row[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    internal void Apply(JsonObject fields)
    {
        fields["Flying.startFlyingSequence"] = Takeoff.ToString();
        fields["Flying.hoverSequence"] = Hover.ToString();
        fields["Flying.flyingSequence"] = Forward.ToString();
        fields["Flying.stopFlyingSequence"] = Touchdown.ToString();
        fields["Flying.useFlyAnimationHandling"] = true;
    }
}
