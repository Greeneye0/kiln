// Made by tools/docs-site/snippets.py from docs/kiln/render.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_render_6
{
#line 346 "docs/kiln/render.md"
public sealed class HuntersEye : Mod
{
    private static readonly Color Amber = Color.FromRgba(0xFFB020FF), Red = Color.FromRgba(0xFF2A1AFF);
    private WorldOutline? _mark;

    // on the client, for the creature your mod picked
    public void Mark(EntityId creature)
    {
        _mark?.Dispose();
        _mark = null;
        if (!Ui.World.OutlinesAvailable) return;          // a server, an older Kiln, a game build without it
        _mark = Ui.World.Outline(creature, new OutlineOptions
        {
            Color = Amber,
            ThroughWalls = Ui.World.ThroughWallsAvailable,
            Silhouette = SilhouetteShape.Live,            // it walks behind the wall as it does in front of it
        });
    }

    // whenever its health changes, or every frame: 1 = unhurt, 0 = nearly dead
    public void Health(float share)
    {
        var t = Math.Clamp(share, 0f, 1f);
        _mark?.SetColor(new Color(Mix(Red.R, Amber.R, t), Mix(Red.G, Amber.G, t), Mix(Red.B, Amber.B, t)), pulse: share < 0.25f);
    }

    private static byte Mix(byte low, byte high, float t) => (byte)(low + (high - low) * t);
}
#line default
}

namespace DocSnippets.docs_render_7
{
    using static DocSnippets.docs_render_7.Stubs;
    internal static class Stubs
    {
        public static ItemId chest => default!;
        public static WorldPosition place => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 400 "docs/kiln/render.md"
if (Ui.World.ShapeOutlinesAvailable)
{
    var ghost = Ui.World.ShapeOutline(GameModelRef.Item(chest), place, new ShapeOutlineOptions
    {
        Color = Color.Green, Pulse = true, Duration = TimeSpan.FromMinutes(1),
    });
    ghost.MoveTo(place with { Y = place.Y + 1 }, scale: 1.5f);    // every frame if you like; SetColor too
    if (ghost.State == ShapeOutlineState.NoModel) Log.Info("this item has no model");
}
#line default
        }
    }
}

namespace DocSnippets.docs_render_8
{
#line 431 "docs/kiln/render.md"
public sealed class SeekMod : Mod
{
    private static readonly Color[] Colors = [new(255, 176, 32), new(70, 255, 110), new(60, 140, 255), new(220, 90, 255)];
    private readonly List<(EntityId Creature, Color Color, WorldOutline Mark)> _marks = [];

    public override void OnLoad() => Context.Tick.Pre += OnTick;

    [Command("seek", Description = "marks the creatures around you through walls (/seek ghost: a shape where you stand)")]
    private void Seek(CommandContext c)
    {
        if (!Game.IsHostPlayer(c.Source.Player)) throw new CommandException("only the player who hosts this world can use /seek");
        if (!Ui.World.OutlinesAvailable) throw new CommandException(Capabilities.Why(Ui.World.OutlineCapability));
        if (!World.Available || World.Position(c.Source.Player) is not { } at) throw new CommandException("your position is unknown");
        var near = Creatures.Near(at, 60);
        if (near.Count == 0) throw new CommandException("no creature within 60 metres");

        if (c.Count > 0 && c.Args[0] == "ghost")
        {
            if (!Ui.World.ShapeOutlinesAvailable) throw new CommandException(Capabilities.Why(Ui.World.ShapeOutlineCapability));
            if (Creatures.Of(near[0]).Template is not { } template) throw new CommandException("its template is unknown");
            Ui.World.ShapeOutline(GameModelRef.Prop(template.Name), at,
                new ShapeOutlineOptions { Color = Color.Cyan, Pulse = true, Duration = TimeSpan.FromSeconds(30) });
            return;
        }

        Ui.World.ClearOutlines();
        _marks.Clear();
        foreach (var creature in near.Take(Colors.Length))
        {
            var color = Colors[_marks.Count];
            _marks.Add((creature, color, Ui.World.Outline(creature, new OutlineOptions
            {
                Color = color, Duration = TimeSpan.FromMinutes(2),
                ThroughWalls = Ui.World.ThroughWallsAvailable, Silhouette = SilhouetteShape.Live,
            })));
        }
        var colors = Ui.World.OutlineColors;
        c.Reply($"{_marks.Count} marked; {colors.Room} colours can show at once {colors.Reason}");
    }

    private void OnTick(in TickInfo tick)
    {
        if (_marks.Count == 0 || !Combat.Available) return;
        foreach (var (creature, color, mark) in _marks)
        {
            if (!mark.Active || !Combat.TryGetHealth(creature, out var health) || health.Max <= 0) continue;
            var t = Math.Clamp((float)health.Current / health.Max, 0f, 1f);
            mark.SetColor(new Color(Mix(255, color.R, t), Mix(40, color.G, t), Mix(30, color.B, t)), pulse: t < 0.25f);
        }
    }

    private static byte Mix(byte low, byte high, float t) => (byte)(low + (high - low) * t);
}
#line default
}

namespace DocSnippets.docs_render_10
{
    using static DocSnippets.docs_render_10.Stubs;
    internal static class Stubs
    {
        public static WorldPosition eye => default!;
        public static System.Numerics.Quaternion look => default!;
        public static SceneMesh pane => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 761 "docs/kiln/render.md"
// a view from `eye` along `look`, 1024 x 768, drawn in every third frame of the game
RenderView view = Render.CreateView(eye, look, new() { Width = 1024, Height = 768, Every = 3 });
pane.SetTexture(view.Texture);
#line default
        }
    }
}

namespace DocSnippets.docs_render_11
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 854 "docs/kiln/render.md"
// once a second or in every frame, while you look at the numbers
var cost = Render.ReadFrameCost();
if (cost.Ready)
    Log.Info($"frame {cost.Frame}: graphics {cost.Graphics?.TotalMilliseconds:F2} ms, Kiln {cost.KilnTotal.TotalMilliseconds:F3} ms");
else
    Log.Info(cost.Detail);
#line default
        }
    }
}
