// SPDX-License-Identifier: MIT
// Lab servers only: a map action as if a connected player had chosen it on their map, for mods/tests/map-actions-test (the
// lab bot renders no map and speaks no kiln:map). It runs the server's one entry point (MapActionServer.Serve: rate,
// action, permission, handler) with the identity the server knows for that player (their connection), exactly as a
// request from kiln:map would. On only on a lab server (Kiln's rule for lab-only entries, as kiln.labbot's: kiln.json's
// policy "any" and kiln.net's lab port, which the row labbot.join reports) that also has the file kiln/control/map.lab.
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;

namespace Kiln;

/// <summary>Lab only: serves a map action for a connected player as kiln:map would (identity from the player's connection,
/// then the action's permission and handler). Works only on a lab server (kiln.json's policy <c>"any"</c> and kiln.net's
/// lab port, the capability <c>labbot.join</c>) with the file <c>kiln/control/map.lab</c>; elsewhere every call answers
/// failed. Not part of the mod API.</summary>
[Experimental("KILNX001", UrlFormat = "https://github.com/Kiln-Team/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx001")]
[EditorBrowsable(EditorBrowsableState.Never)]
public static class MapActionsLab
{
    /// <summary>A lab server with the lab switch (<c>kiln/control/map.lab</c>): the file alone never turns it on.</summary>
    public static bool Enabled => LabOverride ?? (LabServer && File.Exists(Path.Combine(KilnPaths.Control, "map.lab")));

    internal static bool? LabOverride;

    /// <summary>Kiln's lab-server rule (kiln.labbot's: policy "any" and kiln.net's lab port), from its row.</summary>
    private static bool LabServer => Capabilities.Is(LabRow);

    internal const string LabRow = "labbot.join";

    /// <summary>Serves <paramref name="mod"/>'s action <paramref name="action"/> for <paramref name="player"/> at
    /// <paramref name="at"/> (tick thread). The player's name and account come from their connection.</summary>
    [Experimental("KILNX001", UrlFormat = "https://github.com/Kiln-Team/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx001")]
    public static Task<MapActionResult> Submit(EntityId player, string mod, string action, WorldPosition at,
        MapMarkerRef? marker = null, string? argument = null)
    {
        if (!Enabled)
            return Task.FromResult(MapActionResult.Fail("map actions' lab entry is off (a lab server with kiln/control/map.lab only)"));
        ArgumentException.ThrowIfNullOrWhiteSpace(mod);
        MapActions.ValidateId(action, nameof(action));
        var peer = Network.PeerOf(player);
        var from = new MapSender(player, peer?.Name ?? "", peer?.AccountId ?? 0, peer, false);
        var w = new MapActionWire(0, mod, action, at.X, at.Z, null, (byte)MapButton.Right, 0, marker, argument);
        return MapActionServer.Serve(w, from, MapRuntime.Transport.NowMs);
    }
}
