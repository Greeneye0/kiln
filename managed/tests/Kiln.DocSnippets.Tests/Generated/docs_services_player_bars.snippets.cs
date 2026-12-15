// Made by tools/docs-site/snippets.py from docs/kiln/services/player-bars.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_player_bars_1
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 43 "docs/kiln/services/player-bars.md"
if (Ui.PlayerBars.TryGet(PlayerBar.Focus, out var focus) && focus.IsVisible && focus.HasScreenRect)
{
    var topLeft = focus.ScreenPosition;
    var size = focus.ScreenSize;
    Log.Info($"{focus.DisplayName} {focus.Value}/{focus.Max} at {topLeft.X},{topLeft.Y} size {size.X}x{size.Y}");
}
#line default
        }
    }
}

namespace DocSnippets.docs_services_player_bars_2
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 57 "docs/kiln/services/player-bars.md"
Span<PlayerBarAnchor> bars = stackalloc PlayerBarAnchor[4];
ulong frame = Ui.PlayerBars.CopyAll(bars);
var mana = bars[(int)PlayerBar.Mana];
Log.Info($"frame {frame}: mana ticks every {mana.GameTickSpacing} (the selected spell's cost)");
#line default
        }
    }
}

namespace DocSnippets.docs_services_player_bars_3
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 72 "docs/kiln/services/player-bars.md"
// one segment per special when a special costs 25 focus
if (Ui.PlayerBars.Available)
    Ui.PlayerBars.SetTickSpacing(PlayerBar.Focus, 25);
// back to the game's own
Ui.PlayerBars.ClearTickSpacing(PlayerBar.Focus);
#line default
        }
    }
}

namespace DocSnippets.docs_services_player_bars_4
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 100 "docs/kiln/services/player-bars.md"
if (Capabilities.Is(Ui.PlayerBars.CueCapability))
    Ui.PlayerBars.PlayFocusFullCue();
#line default
        }
    }
}

namespace DocSnippets.docs_services_player_bars_5
{
    public sealed partial class Snippet : Mod
    {
#line 111 "docs/kiln/services/player-bars.md"
const int Cost = 50;  // what a special costs with your mod
int _lastFocus;

public override void OnLoad()
{
    if (Ui.PlayerBars.Available)
        Ui.PlayerBars.SetTickSpacing(PlayerBar.Focus, Cost);
}

// call from your per-frame overlay or a client tick handler
void CheckReady()
{
    if (!Ui.PlayerBars.TryGet(PlayerBar.Focus, out var focus)) return;
    bool crossed = focus.Value / Cost > _lastFocus / Cost && focus.Value < focus.Max;  // at max the game does its own
    _lastFocus = focus.Value;
    if (!crossed) return;
    if (Abilities.SpecialAbility.Available)
        Abilities.SpecialAbility.FireLocal();  // the weapon's glow and its sound
    if (Capabilities.Is(Ui.PlayerBars.CueCapability))
        Ui.PlayerBars.PlayFocusFullCue();      // the HUD's focus-full sound
}
#line default
    }
}

namespace DocSnippets.docs_services_player_bars_6
{
    public sealed partial class Snippet : Mod
    {
#line 156 "docs/kiln/services/player-bars.md"
// a ward the mod keeps itself, shown in gold on whoever has it
void ShowWard(EntityId who, int wardLeft) =>
    Ui.ShieldBars.Set(who, wardLeft, new Color(255, 200, 90));

void WardEnded(EntityId who) => Ui.ShieldBars.Clear(who);
#line default
    }
}

namespace DocSnippets.docs_services_player_bars_7
{
    using Kiln.TestKit;
    using Xunit;
    public sealed partial class SnippetTest
    {
        public void Run()
        {
#pragma warning disable KILN121
#line 298 "docs/kiln/services/player-bars.md"
using var h = new KilnHarness();
h.Step();
h.Run(() => Ui.PlayerBars.SetTickSpacing(PlayerBar.Focus, 25));
h.UiPlayerBars.Frame(new FakePlayerBar
{
    Bar = PlayerBar.Focus,
    CanvasPosition = new System.Numerics.Vector2(40, 630),
    Value = 40,
    Max = 100,
});
var focus = h.Run(() => Ui.PlayerBars.TryGet(PlayerBar.Focus, out var a) ? a : default);
Assert.Equal(25f, focus.TickSpacing);
#line default
#pragma warning restore KILN121
        }
    }
}
