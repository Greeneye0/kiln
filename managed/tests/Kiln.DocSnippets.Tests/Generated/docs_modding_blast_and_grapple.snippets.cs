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
            From = OfferOrigin.Joint("Belly"),
            Offset = new(0, -.4f, 0),
            Lifetime = TimeSpan.FromSeconds(6)
        });
}
#line default
}
