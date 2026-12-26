// Made by tools/docs-site/snippets.py from docs/kiln/modding/blast-and-grapple.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_blast_and_grapple_7
{
#line 120 "docs/kiln/modding/blast-and-grapple.md"
public static class FlyingSeat
{
    public static GrappleAnchor Open(EntityRef creature, RideSeat seat) =>
        GrappleAnchors.Attach(creature, change =>
        {
            if (change.Kind == GrappleChangeKind.Arrived)
                _ = RideSeats.Board(seat, change.Player);
        }, new GrappleAnchorOptions
        {
            Slot = seat.Slot,
            Offset = seat.Offset.Position,
            Lifetime = TimeSpan.FromSeconds(8)
        });
}
#line default
}

namespace DocSnippets.docs_modding_blast_and_grapple_8
{
#line 145 "docs/kiln/modding/blast-and-grapple.md"
public static class Ropes
{
    public static void Draw(Action<EntityId, WorldPosition> rope)   // in every frame, on a player's game
    {
        foreach (var line in GrappleLines.All) rope(line.Player, line.Point);
    }
}
#line default
}
