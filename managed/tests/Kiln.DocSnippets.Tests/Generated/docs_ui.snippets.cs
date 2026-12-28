// Made by tools/docs-site/snippets.py from docs/kiln/ui.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_ui_5
{
    public sealed partial class Snippet { private UiWindow _window = null!; private void DrawPalette(UiDraw ui) { } }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 342 "docs/kiln/ui.md"
_window = Ui.Window("Build palette", DrawPalette, new UiWindowOptions { Width = 320, Height = 600, Movable = false, Resizable = false });
_window.MoveTo(1, 0.5f, pivotX: 1);  // your own calls still place it: here, its right edge on the screen's
#line default
        }
    }
}

namespace DocSnippets.docs_ui_6
{
    public sealed partial class Snippet { private UiWindow _window = null!; private void Draw(UiDraw ui) { } }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 383 "docs/kiln/ui.md"
_window = Ui.Window("Perennial Crops", Draw, new UiWindowOptions { RememberPlacement = true });
// ... when a change waits for the next game start:
_window.TitleNote = "restart needed";   // "PERENNIAL CROPS  RESTART NEEDED" in the title row, the note muted
// ... and when it is applied:
_window.TitleNote = null;
_window.Title = "Perennial Crops 2";    // a new title, the same window, the same place
#line default
        }
    }
}

namespace DocSnippets.docs_ui_7
{
    using static DocSnippets.docs_ui_7.Stubs;
    internal static class Stubs
    {
        public static UiDraw ui => default!;
    }
    public sealed class Cat { public int Id; public bool Shown; public string Name = ""; public int Cost; }
    public sealed partial class Snippet { private readonly Cat[] _cats = []; }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 407 "docs/kiln/ui.md"
if (ui.BeginTableWith("cats",
        new UiTableColumn("Shown", 56, UiColumnSizing.Fixed, TextAlign.Center, NoResize: true),
        new UiTableColumn("Name"),                                   // takes what the others leave
        new UiTableColumn("Cost", 90, UiColumnSizing.Fixed, TextAlign.Right)))
{
    foreach (var c in _cats)
    {
        ui.NextRow();
        ui.NextColumn();
        ui.CellAlign(TextAlign.Center, ui.Cursor.FontSize + 8);     // a check box, about a line high, in the middle
        ui.Checkbox("##shown" + c.Id, ref c.Shown);
        ui.NextColumn();
        ui.Text(c.Name);
        ui.NextColumn();
        var cost = c.Cost.ToString();
        ui.CellAlign(TextAlign.Right, ui.MeasureText(cost).Width);
        ui.Text(cost);
    }
    ui.EndTable();
}
#line default
        }
    }
}

namespace DocSnippets.docs_ui_8
{
    using static DocSnippets.docs_ui_8.Stubs;
    internal static class Stubs
    {
        public static UiDraw ui => default!;
    }
    public sealed class Cat { public int Id; public bool Shown; public string Name = ""; public int Cost; }
    public sealed partial class Snippet { private readonly Cat[] _cats = []; private Cat[]? _sorted; }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 461 "docs/kiln/ui.md"
if (ui.BeginTableWith("cats", new UiTableOptions { Sortable = true },
        new UiTableColumn("Name"),
        new UiTableColumn("Cost", 60, UiColumnSizing.Fixed)))
{
    if (ui.TableSort() is { } s && (s.Changed || _sorted == null))   // a new sort, or new rows
    {
        var up = s.Direction == UiSortDirection.Ascending;
        _sorted = s.Column == 0
            ? (up ? _cats.OrderBy(c => c.Name) : _cats.OrderByDescending(c => c.Name)).ToArray()
            : (up ? _cats.OrderBy(c => c.Cost) : _cats.OrderByDescending(c => c.Cost)).ToArray();
    }
    foreach (var c in _sorted ?? _cats)                              // null: no sort headers (an older kiln.ui)
    {
        ui.NextRow();
        ui.NextColumn();
        ui.Text(c.Name);
        ui.NextColumn();
        ui.Text(c.Cost.ToString());
    }
    ui.EndTable();
}
#line default
        }
    }
}

namespace DocSnippets.docs_ui_9
{
    using static DocSnippets.docs_ui_9.Stubs;
    internal static class Stubs
    {
        public static bool compact => default!;
    }
    public sealed partial class Snippet { private void Draw(UiDraw ui) { } }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 504 "docs/kiln/ui.md"
var card = Ui.Window("Shaper", Draw, new UiWindowOptions { ContentScale = 0.8f });  // 20 % smaller from its first frame
// later, when the player picks the compact card in the mod's settings (applied on the next frame):
card.ContentScale = compact ? 0.7f : 0.8f;
// inside Draw: kit.U(48) and 48 * ui.Scale are both 48 units at the player's scale times that
#line default
        }
    }
}

namespace DocSnippets.docs_ui_18
{
    using static DocSnippets.docs_ui_18.Stubs;
    internal static class Stubs
    {
        public static UiDraw ui => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 1337 "docs/kiln/ui.md"
using (ui.Strikethrough()) ui.TextWrapped("Gather 20 wood for the smith");   // done: crossed out
ui.Text("Light the beacon");
#line default
        }
    }
}

namespace DocSnippets.docs_ui_21
{
    using static DocSnippets.docs_ui_21.Stubs;
    internal static class Stubs
    {
        public static void Preview(Color c) { }
    }
    public sealed partial class Snippet : Mod
    {
#line 1428 "docs/kiln/ui.md"
private Color _cloak = new(176, 32, 32);
private static readonly Color[] Dyes = [new(176, 32, 32), new(32, 96, 176), new(212, 175, 55), new(40, 40, 40)];

public override void OnLoad() => Ui.Window("Cloak colour", ui =>
{
    ui.Text("Cloak");
    if (ui.ColorPicker("cloak", ref _cloak, Dyes)) Client.Post(() => Preview(_cloak));   // true in the frames it changed
});
#line default
    }
}

namespace DocSnippets.docs_ui_22
{
    public sealed partial class Snippet : Mod
    {
#line 1465 "docs/kiln/ui.md"
private Color _glow = new(30, 144, 255, 128);

public override void OnLoad() => Ui.Window("Glow", ui =>
{
    if (ui.ColorPickerWithAlpha("glow", ref _glow)) Log.Info($"The glow is {_glow} now");
});
#line default
    }
}

namespace DocSnippets.docs_ui_29
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 1880 "docs/kiln/ui.md"
UiWheelEntry[] entries =
[
    new() { Label = "Pets", Children = [new() { Label = "Wolf" }, new() { Label = "Bear (level 3)" }] },
    new() { Label = "Orders", Children = [new() { Label = "Attack" }, new() { Label = "Come back" }] },
    new() { Label = "Dismiss all" },
];
var wheel = Ui.OpenWheelTree(entries, pick => Log.Info(pick.DisplayName),   // "Pets / Wolf", or "Cancelled"
    new UiWheelOptions { Title = "Summons", HoldKey = 'G' });
#line default
        }
    }
}

namespace DocSnippets.docs_ui_36
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 2366 "docs/kiln/ui.md"
// a short thump on the controller the player is using, fading out
PadRumble.Play(PadRumble.ActiveController, low: 0.8f, high: 0.3f, TimeSpan.FromMilliseconds(250), fade: true);

// a hum until it is stopped
RumbleHandle hum = PadRumble.Play(0, low: 0.2f, high: 0f, TimeSpan.Zero);
PadRumble.Stop(hum);
PadRumble.StopAll();                              // every effect this mod plays

PadRumbleState m = PadRumble.State(0);           // the motors as Kiln last set them
#line default
        }
    }
}

namespace DocSnippets.docs_ui_37
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 2424 "docs/kiln/ui.md"
var done = false;
var supplies = Ui.Window("Building supplies", ui =>
{
    ui.Checkbox("Gather wood", ref done);
    if (Hud.MouseActive) ui.Text("Click to update");
}, new UiWindowOptions { Interactive = false, HudMouse = true, AutoResize = true });
Hud.MouseChanged += active => Log.Info($"HUD mouse active = {active}");
foreach (var panel in Hud.MousePanels) Log.Info($"{panel.ModId} · {panel.DisplayName}");
#line default
        }
    }
}

namespace DocSnippets.docs_ui_38
{
    using static DocSnippets.docs_ui_38.Stubs;
    internal static class Stubs
    {
        public static System.Numerics.Vector2 Heading() => default;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 2466 "docs/kiln/ui.md"
var steering = GameInput.Share(new()
{
    Take = GameInputChannels.Movement,
    DisplayName = "Autopilot",
    Update = _ => new() { Movement = Heading() },   // x right, y forward, from where the camera looks
});
if (!steering.Ok) Log.Info(steering.Reason!);        // no world in play, a server, a Kiln before 1.0
// steering.Dispose() when the player takes over
#line default
        }
    }
}

namespace DocSnippets.docs_ui_39
{
    using static DocSnippets.docs_ui_39.Stubs;
    internal static class Stubs
    {
        public static void DrawSearch(UiDraw ui) { }
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 2478 "docs/kiln/ui.md"
var window = Ui.Window("Search", ui => DrawSearch(ui), new UiWindowOptions { Interactive = false });
var panel = GameInput.Share(new()
{
    Take = GameInputChannels.Mouse | GameInputChannels.Controller,
    Window = window,                                 // closes with the share: Escape, Start held, a game screen
    DisplayName = "Search",
});
if (!panel.Ok) Log.Info(panel.Reason!);
#line default
        }
    }
}

namespace DocSnippets.docs_ui_40
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 2490 "docs/kiln/ui.md"
var casting = GameInput.Share(new()
{
    Take = GameInputChannels.Movement | GameInputChannels.MouseLook | GameInputChannels.RightStick,
    DisplayName = "Casting",
});
var watch = GameInput.OnSample((ref GameInputSample s) =>
{
    if (s.IsHeld(GameAction.Jump)) casting.Dispose();
});
#line default
        }
    }
}

namespace DocSnippets.docs_ui_41
{
    using static DocSnippets.docs_ui_41.Stubs;
    internal static class Stubs
    {
        public static void OnWandKey(KeyPress p) { }
        public static void Resize(int by) { }
        public static void PutAway(ToolInputEnd why) { }
        public static void Warn(string? why) { }
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 2548 "docs/kiln/ui.md"
if (!ToolInput.Available) return;
var session = ToolInput.Begin(new ToolInputOptions
{
    Keys = [0x52, 0x09, 0x0D, 0x2E, 0x51],               // R, Tab, Enter, Delete, Q: with any modifiers
    Chords = [new KeyChord(0x5A, KeyMods.Ctrl)],          // Ctrl+Z only (Z alone stays the game's)
    Wheel = true,                                         // the wheel's notches: OnWheel
    Hotbar = ToolInput.HotbarAvailable,                   // the hotbar keeps its slot, whatever the binding
    Pointer = true,                                       // left and right buttons over the game's view: OnKey
    HoldActions = [GameAction.PrimaryAttack, GameAction.SecondaryAttack],  // no swing, no bow draw
    OnKey = p => OnWandKey(p),                            // press, repeats, release (p.Owned), p.Position for buttons
    OnWheel = w => Resize(w.Delta * (w.Mods.HasFlag(KeyMods.Shift) ? 10 : 1)),
    OnEnd = why => PutAway(why),                          // Closed, GameMenu, Death, World (not at an unload)
});
if (!session.Ok) Warn(session.Reason);
// ... session.Dispose() when the tool is put away
#line default
        }
    }
}

namespace DocSnippets.docs_ui_45
{
    using static DocSnippets.docs_ui_45.Stubs;
    internal static class Stubs
    {
        public static void BurnLetter() { }
        public static void AskInKilnsOwnWindow(string? why) { }
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 3634 "docs/kiln/ui.md"
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
try
{
    if (await Ui.Confirm("Burn the letter?", "It is gone for good.", "Burn", "Keep", timeout.Token))
        Client.Post(BurnLetter);
}
catch (OperationCanceledException)
{
    // no answer in 30 seconds: the question is off the screen
}
catch (KilnUnavailableException e)
{
    AskInKilnsOwnWindow(e.Reason);  // another game build, a dedicated server, ...
}
#line default
        }
    }
}

namespace DocSnippets.docs_ui_46
{
    using static DocSnippets.docs_ui_46.Stubs;
    internal static class Stubs
    {
        public static EntityId villager => default!;
        public static void TellPlayer(string? text) { }
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 3707 "docs/kiln/ui.md"
try
{
    var result = await Ui.OpenEntityScreen(villager, EntityScreenKind.NpcCrafting);
    if (!result.Opened)
        TellPlayer(result.Reason);  // TargetGone: not in this client's world; NoWorkshop: not a crafter; ...
}
catch (KilnUnavailableException e)
{
    TellPlayer(e.Reason);  // a dedicated server, another game build, ...
}
#line default
        }
    }
}

namespace DocSnippets.docs_ui_47
{
    using static DocSnippets.docs_ui_47.Stubs;
    internal static class Stubs
    {
        public static EntityId[] CraftingSurvivors() => System.Array.Empty<EntityId>();
        public static string SurvivorName(EntityId survivor) => "";
        public static void TellPlayer(string? text) { }
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 3944 "docs/kiln/ui.md"
// One entry per survivor; picking one shows that survivor's crafting screen, in the same session.
EntityId[] survivors = CraftingSurvivors();   // the mod's own list: 1 to 10
var entries = survivors.Select(s => new EntityScreenNavEntry(SurvivorName(s))).ToArray();  // a string or a UiText.Of(...)

if (!Ui.EntityScreenNavAvailable)
{
    TellPlayer(Ui.EntityScreenNavUnavailableReason);  // a dedicated server, another game build, ...
    return;
}
var result = await Ui.OpenEntityScreenSession(survivors[0], EntityScreenKind.NpcCrafting, entries, selected: 0);
if (!result.Ok)
{
    TellPlayer(result.Reason);  // TargetGone, NoWorkshop, Busy (another session is open), ...
    return;
}
var session = result.Session!;
session.SelectionChanged += s => _ = ShowSurvivor(s, survivors[s.Selected]);
session.Ended += s => Log.Info($"{s.DisplayName}: {s.EndReason}");  // Closed: the player's back, death, a teleport, ...

async Task ShowSurvivor(EntityScreenSession s, EntityId survivor)
{
    try
    {
        var open = await s.SwitchTo(survivor, EntityScreenKind.NpcCrafting);
        if (!open.Opened)
            TellPlayer(open.Reason);  // the session stays on the screen the game shows
    }
    catch (InvalidOperationException)
    {
        // the session ended meanwhile
    }
}
#line default
        }
    }
}

namespace DocSnippets.docs_ui_48
{
    using Kiln;
#line 4075 "docs/kiln/ui.md"


public sealed class FrameRateHud : Mod
{
    private HudPanel? _panel;

    public override void OnLoad()
    {
        if (!Hud.Available) return;
        _panel = Hud.Panel("fps", new HudPanelOptions
        {
            Title = "Frame rate", Width = 120, Height = 32,
            Units = HudPanelUnits.Canvas1080, Anchor = HudAnchor.Center,
            PivotX = 0, OffsetX = 360, OffsetY = 180,
            PlayHudOnly = true, Preview = Preview
        });

        Events.On<RenderFrameEvent>(frame =>
        {
            if (_panel is not { } panel) return;
            panel.Visible = !frame.MenuOpen && !frame.Capturing;
            if (!panel.IsVisible) return;
            var r = panel.Rect;
            frame.Draw.Text(r.X, r.Y, $"{frame.Fps:F0} fps", size: 24 * panel.Scale);
        });
    }

    private void Preview(UiDraw ui)
    {
        if (_panel is not { } panel) return;
        var r = panel.Rect;
        ui.DrawText(UiLayer.Background, r.X, r.Y, "60 fps", Color.White, 24 * panel.Scale);
    }
}
#line default
}

namespace DocSnippets.docs_ui_49
{
    using Kiln;
#line 4165 "docs/kiln/ui.md"


public sealed class PanelAdjuster : Mod
{
    public override void OnLoad()
    {
        if (!Hud.Available) return;
        HudArrangement? edit = null;
        var screen = Ui.Screen("HUD layout", ui =>
        {
            if (edit is not { IsActive: true } session) return;
            foreach (var p in Hud.Panels)
            {
                using var owner = ui.Id(p.ModId);
                using var item = ui.Id(p.Id);
                ui.Text($"{p.ModName} / {p.Title}");
                var r = p.Rect;
                if (r.Width > 0 && r.Height > 0)
                {
                    ui.DrawRect(UiLayer.Foreground, r.X, r.Y, r.X + r.Width, r.Y + r.Height,
                        Color.Orange, thickness: 2);
                    if (ui.Button("Move right") && !session.MoveTo(p, r.X + 16, r.Y))
                        ui.Text("Panel unavailable");
                    ui.SameLine();
                }
                if (ui.Button("Reset") && !session.Reset(p)) ui.Text("Panel unavailable");
            }
            if (ui.Button("Apply") && session.Apply()) ui.CloseScreen();
            if (ui.Button("Cancel")) ui.CloseScreen();
        }, new UiScreenOptions { DimBackground = false, Width = 360, Height = 300 });

        screen.Opened += () =>
        {
            edit = Hud.BeginArrangement();
            if (edit is null) screen.Close();
        };
        screen.Closed += () => { edit?.Dispose(); edit = null; };
        KeyBindings.Register("panel-adjuster.open", "None", screen.Open, "Adjust HUD panels");
    }
}
#line default
}

namespace DocSnippets.docs_ui_50
{
    public sealed partial class Snippet : Mod
    {
#line 4309 "docs/kiln/ui.md"
void PlaceBesideHotbar()
{
    if (!Ui.GameHud.PartsAvailable) return;  // a check only; the read below hooks the HUD, so the first is empty
    if (!Ui.GameHud.TryGetPart(GameHudPart.Hotbar, out var hotbar) || hotbar.ScreenRect is not { } r) return;
    var x = r.X + r.Width + 8;  // eight pixels to its right, where it is now
    var y = r.Y;
    Log.Info($"hotbar at {r.X:0},{r.Y:0}, my panel at {x:0},{y:0}");
}
#line default
    }
}

namespace DocSnippets.docs_ui_51
{
    public sealed partial class Snippet : Mod
    {
#line 4326 "docs/kiln/ui.md"
private IDisposable? _compassHidden;

public override void OnLoad()
{
    if (Ui.GameHud.PartsAvailable) _compassHidden = Ui.GameHud.Hide(GameHudPart.Compass);
}

public override void OnUnload() => _compassHidden?.Dispose();
#line default
    }
}

namespace DocSnippets.docs_ui_52
{
    public sealed partial class Snippet : Mod
    {
#line 4603 "docs/kiln/ui.md"
// a button of your mod: the layout "Building" while the player builds, and back
void Toggle()
{
    if (Ui.Layouts.LastUsed?.DisplayName == "Building" && Ui.Layouts.CanUndo) Ui.Layouts.Undo();
    else if (Ui.Layouts.Use("Building") == UiLayoutResult.NotFound)
        Hud.Toast("Save a layout called Building first: Kiln's menu > HUD > Layouts.");
}
#line default
    }
}

namespace DocSnippets.docs_ui_53
{
    public sealed partial class Snippet : Mod
    {
#line 4613 "docs/kiln/ui.md"
// your mod comes with a layout: say what it holds, and save it when the player wants it
void Offer(string code)
{
    if (!Ui.Layouts.TryReadCode(code, out var layout, out var reason))
    {
        Hud.Toast(reason);
        return;
    }
    if (Ui.Layouts.Find(layout.DisplayName) is null) Ui.Layouts.SaveCode(code);
    Hud.Toast($"{layout.DisplayName} is under Kiln's menu > HUD > Layouts. It places {layout.Windows} windows and hides {layout.Hidden.Count} HUD pieces.");
}
#line default
    }
}
