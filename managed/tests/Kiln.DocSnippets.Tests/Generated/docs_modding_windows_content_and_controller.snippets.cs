// Made by tools/docs-site/snippets.py from docs/kiln/modding/windows-content-and-controller.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_windows_content_and_controller_4
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 106 "docs/kiln/modding/windows-content-and-controller.md"
// R2 pushes back from zone 2 on, until you stop it
TriggerHandle held = PadTriggers.Set(PadRumble.ActiveController, PadTrigger.R2,
    PadTriggerEffect.Resistance(start: 2, strength: 5), TimeSpan.Zero);
if (PadTriggers.TryGet(held, out var slot, out var side, out var effect, out var duration))
    Log.Info($"Controller {slot}, {side} requested {effect} for {duration} (zero means held)");
PadTriggers.Stop(held);

// L2 vibrates for a quarter of a second
PadTriggers.Set(0, PadTrigger.L2, PadTriggerEffect.Vibration(start: 0, strength: 4, hz: 25), TimeSpan.FromMilliseconds(250));
#line default
        }
    }
}

namespace DocSnippets.docs_modding_windows_content_and_controller_5
{
    using Kiln;
#line 138 "docs/kiln/modding/windows-content-and-controller.md"


public sealed class BowTrigger : Mod
{
    private IDisposable? _game;
    private TriggerHandle _held;

    public override void OnLoad()
    {
        try
        {
            _game = PadTriggers.OnGameEffect(c =>
            {
                var old = _held;
                _held = c is { Enabled: true, Effect: GameTriggerEffect.BowCharging or GameTriggerEffect.BowChargingComplete }
                    ? PadTriggers.Set(PadRumble.ActiveController, PadTrigger.R2, PadTriggerEffect.Resistance(2, 5), TimeSpan.Zero)
                    : default;
                PadTriggers.Stop(old);  // after Set: the trigger does not go loose in between
            });
        }
        catch (KilnUnavailableException e)
        {
            Log.Info($"The game's trigger effects can't be read this start ({e.Message})");
        }
    }

    public override void OnUnload() => _game?.Dispose();
}
#line default
}

namespace DocSnippets.docs_modding_windows_content_and_controller_8
{
    using Kiln.TestKit;
    using Xunit;
    public sealed partial class SnippetTest
    {
        public void Run()
        {
            using var kiln = new KilnHarness();
            kiln.Step();
#line 206 "docs/kiln/modding/windows-content-and-controller.md"
var effects = new List<GameTriggerChange>();
using var game = kiln.Run(() => PadTriggers.OnGameEffect(effects.Add));
kiln.Input.SetGameTrigger(GameTriggerEffect.BowFire);   // effects[^1].Effect
#line default
        }
    }
}
