// Made by tools/docs-site/snippets.py from docs/kiln/services/creature-control.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_creature_control_3
{
    public sealed partial class Snippet : Mod
    {
#line 179 "docs/kiln/services/creature-control.md"
static GroundDriveResult TurnOnTheSpot(ControlLeaseSnapshot authority, Vector2 facing)
{
    var turn = new GroundDriveCommand(Vector2.Zero, facing, GroundGait.Walk) { Pivot = -0.8f };
    var answer = CreatureControl.DriveGround(authority, turn);
    return answer == GroundDriveResult.PivotUnavailable
        ? CreatureControl.DriveGround(authority, turn with { Pivot = 0 })
        : answer;
}
#line default
    }
}
