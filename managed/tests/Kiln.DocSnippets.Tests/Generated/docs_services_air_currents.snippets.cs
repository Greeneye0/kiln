// Made by tools/docs-site/snippets.py from docs/kiln/services/air-currents.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_air_currents_1
{
    public sealed partial class Snippet : Mod
    {
#line 15 "docs/kiln/services/air-currents.md"
private static AirCurrent? AboveFire(WorldPosition fire)
{
    if (!Capabilities.Is(AirCurrents.Capability)) return null;
    var air = new AirColumn(fire, fire.Y + 60, 5, 18, 10)
    {
        SoftEdge = 2, SoftTop = 7, RampIn = 0.5, RampOut = 1
    };
    return AirCurrents.Create(air);
}
#line default
    }
}

namespace DocSnippets.docs_services_air_currents_2
{
    public sealed partial class Snippet : Mod
    {
#line 90 "docs/kiln/services/air-currents.md"
private static void DrawAir(Action<AirCurrentInfo, double> embers)
{
    var clock = AirCurrents.Clock;
    foreach (var air in AirCurrents.AnnouncedTo(Client.LocalPlayer))
    {
        if (clock < air.StartClock) continue;                 // told, but not blowing yet
        var strength = Math.Min(1, (clock - air.StartClock) / 60.0 / Math.Max(air.Column.RampIn, 0.01));
        embers(air, strength);
    }
}
#line default
    }
}
