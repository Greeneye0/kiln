// SPDX-License-Identifier: MIT
// SkillTreeCanvas (Kiln.Skills, since 0.2.0-dev.32.14) without a game: the binding is kiln_skills_canvas.h's sizes; the
// page's numbers to client pixels and back (the native host test's page: a node at uiPosition (200, -100) shows at UI
// units (1056, 482)); the refusals (server, off, closed, unknown id or name, empty name); the glide's point and owner;
// highlights end with their mod and with the client world; what a frame draws (inside the view, the fade). The page's
// numbers come from SkillTreeCanvas.SourceOverride; the native producer is host-tested (native/services/skills/tests).
using System.Numerics;
using Xunit;

namespace Kiln.PlayerTests;

[Collection("skill-tree-canvas")]
public sealed class SkillTreeCanvasTests : IDisposable
{
    private readonly IKilnBackend _previousBackend = Backend.Current;
    private readonly ModContext? _previousMod = ModContext.CurrentMod;
    private readonly ModContext _mod;
    private bool _on = true, _open = true, _client = true;
    private uint _session = 7;
    private readonly List<(ulong Owner, float X, float Y)> _glides = [];
    private int _glideRc;

    private sealed class FakeBackend : IKilnBackend
    {
        public string Version => "0.2.0-dev.32.13";
        public bool IsTickThread => false;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => 0;
    }

    // the native host test's page (test_canvas.cpp): zoom 0.5, the view at (160, 90) UI units, 1600 x 900
    private static SkillTreeCanvasNative.State Page() => new()
    {
        Zoom = 0.5f, CentreX = 10, CentreY = 20, ScaledX = 5, ScaledY = 10, PivotX = 1, PivotY = 2, MiddleX = 800, MiddleY = 450,
        ViewX = 160, ViewY = 90, ViewW = 1600, ViewH = 900, Nodes = 3, AgeMs = 12,
    };

    private static readonly SkillTreeCanvasNative.Node[] PageNodes =
    [
        new() { Id = 0xa000, Type = 1, X = 0, Y = 0 },
        new() { Id = 0xa002, Type = 2, X = 200, Y = -100 },
        new() { Id = 0xa003, Type = 3, X = 5000, Y = 0 },  // far right: outside the view
    ];

    public SkillTreeCanvasTests()
    {
        Backend.Current = new FakeBackend();
        Capabilities.Reset();
        SkillTreeCanvas.ResetForTests();
        SkillTreeCanvas.ClientOverride = () => _client;
        SkillTreeCanvas.SessionOverride = () => _session;
        SkillTreeCanvas.SourceOverride = () => new SkillTreeCanvas.Snapshot(_on, _open, _on && _open, Page(), _on && _open ? PageNodes : [],
            _on ? "" : "skills.canvas is not qualified for this game build");
        // the game's UI on a 1920 x 1080 viewport at 1 pixel per unit, the client twice that size
        SkillTreeCanvas.ScaleOverride = () => (new SkillTreeCanvasMath.Scale(0, 0, 1920, 1080, 1), new Vector2(3840, 2160));
        SkillTreeCanvas.GlideOverride = (owner, x, y) =>
        {
            _glides.Add((owner, x, y));
            return _glideRc;
        };
        _mod = HostAccess.CreateContext(new ModInfo("finder", "Finder", "1", Path.GetTempPath()), 4343, Path.GetTempPath());
        ModContext.CurrentMod = _mod;
    }

    public void Dispose()
    {
        _mod.Retire();
        SkillTreeCanvas.ResetForTests();
        ModContext.CurrentMod = _previousMod;
        Backend.Current = _previousBackend;
        Capabilities.Reset();
    }

    [Fact]
    public void TheBindingHasTheHeadersSizes() => Assert.True(SkillTreeCanvasNative.LayoutOk);

    [Fact]
    public void ANodeShowsWhereThePageDrawsIt()
    {
        var view = SkillTreeCanvas.View!;
        Assert.Equal(0.5f, view.Zoom);
        Assert.Equal(new Vector2(10, 20), view.Center);
        Assert.Equal(new UiRect(320, 180, 3200, 1800), view.Visible);  // the view's UI units, twice for the client
        Assert.Equal(1f, view.PixelsPerCanvasUnit);
        // 160 + 800 + 1 - 5 + 200 * 0.5 = 1056 and 90 + 450 + 2 - 10 - 100 * 0.5 = 482 UI units, then 2 pixels a unit
        Assert.Equal(new Vector2(2112, 964), view.CanvasToScreen(new Vector2(200, -100)));
        Assert.Equal(new Vector2(200, -100), view.ScreenToCanvas(new Vector2(2112, 964)));
        var nodes = SkillTreeCanvas.Nodes;
        Assert.Equal(new uint[] { 0xa000, 0xa002, 0xa003 }, nodes.Select(n => n.Id));
        Assert.Equal(SkillNodeType.ActiveSkill, nodes[1].Type);
        Assert.Equal(new Vector2(2112, 964), nodes[1].Screen);
        Assert.True(nodes[0].Visible && nodes[1].Visible && !nodes[2].Visible);
        Assert.All(nodes, n => Assert.False(string.IsNullOrEmpty(n.DisplayName)));
        // a viewport with side bars: the game's picture keeps its place inside the client
        SkillTreeCanvas.ScaleOverride = () => (new SkillTreeCanvasMath.Scale(100, 0, 1720, 1080, 1), new Vector2(1920, 1080));
        Assert.Equal(new Vector2(1156, 482), SkillTreeCanvas.View!.CanvasToScreen(new Vector2(200, -100)));
        // the game's UI scale not known yet: no pixels
        SkillTreeCanvas.ScaleOverride = () => (default, new Vector2(1920, 1080));
        Assert.True(float.IsNaN(SkillTreeCanvas.Nodes[0].Screen.X));
    }

    [Fact]
    public void EveryRefusalSaysWhy()
    {
        Assert.Equal(SkillTreeCanvasRefusal.UnknownNode, SkillTreeCanvas.Highlight(0xbeefu).Refusal);
        Assert.Equal(SkillTreeCanvasRefusal.UnknownNode, SkillTreeCanvas.Highlight("No Such Node Here").Refusal);
        Assert.Equal(SkillTreeCanvasRefusal.InvalidArgument, SkillTreeCanvas.Highlight("  ").Refusal);
        Assert.Equal(SkillTreeCanvasRefusal.InvalidArgument, SkillTreeCanvas.Highlight(Array.Empty<uint>()).Refusal);
        Assert.Equal(SkillTreeCanvasRefusal.InvalidArgument, SkillTreeCanvas.CenterOn(new Vector2(float.NaN, 0)).Refusal);
        _open = false;
        var closed = SkillTreeCanvas.Highlight(0xa000u);
        Assert.Equal(SkillTreeCanvasRefusal.NotOpen, closed.Refusal);
        Assert.Contains("not open", closed.Reason);
        Assert.Null(SkillTreeCanvas.View);
        Assert.Empty(SkillTreeCanvas.Nodes);
        Assert.True(SkillTreeCanvas.Available && !SkillTreeCanvas.IsOpen);
        _on = false;
        var off = SkillTreeCanvas.CenterOn(0xa000u);
        Assert.Equal(SkillTreeCanvasRefusal.Unavailable, off.Refusal);
        Assert.Contains("not qualified", off.Reason);
        Assert.False(SkillTreeCanvas.Available);
        var e = Assert.Throws<KilnUnavailableException>(() => SkillTreeCanvas.Nodes);
        Assert.Equal(SkillTreeCanvas.Capability, e.Capability);
        _client = false;
        Assert.Equal(SkillTreeCanvasRefusal.NotOnClient, SkillTreeCanvas.Highlight(0xa000u).Refusal);
        Assert.False(SkillTreeCanvas.IsOpen);
        Assert.Empty(_glides);
    }

    [Fact]
    public void TheViewGlidesToANodeForTheCallingMod()
    {
        Assert.True(SkillTreeCanvas.CenterOn(0xa002u).Ok);
        Assert.Equal((4343ul, 200f, -100f), _glides[^1]);
        var name = SkillTreeCanvas.Nodes[0].DisplayName;
        Assert.True(SkillTreeCanvas.CenterOn(name.ToUpperInvariant()).Ok);  // by name, case ignored
        Assert.Equal((4343ul, 0f, 0f), _glides[^1]);
        // 100 pixels right at 1 pixel per canvas unit: 100 canvas units right of the centre
        Assert.True(SkillTreeCanvas.PanBy(new Vector2(100, -40)).Ok);
        Assert.Equal((4343ul, 110f, -20f), _glides[^1]);
        _glideRc = SkillTreeCanvasNative.NotFound;  // the page closed between the read and the glide
        Assert.Equal(SkillTreeCanvasRefusal.NotOpen, SkillTreeCanvas.CenterOn(0xa002u).Refusal);
    }

    [Fact]
    public void HighlightsEndWithTheirModAndTheirWorld()
    {
        var a = SkillTreeCanvas.Highlight([0xa000u, 0xa002u, 0xa000u]);
        Assert.True(a.Ok);
        Assert.Equal(new uint[] { 0xa000, 0xa002 }, a.Highlight!.Nodes);
        Assert.True(a.Highlight.IsActive);
        Assert.Single(SkillTreeCanvas.Highlights);
        // another mod's highlight is not this mod's
        var other = HostAccess.CreateContext(new ModInfo("guide", "Guide", "1", Path.GetTempPath()), 4444, Path.GetTempPath());
        ModContext.CurrentMod = other;
        var b = SkillTreeCanvas.Highlight(0xa002u).Highlight!;
        Assert.Single(SkillTreeCanvas.Highlights);
        Assert.Equal(1, SkillTreeCanvas.ClearHighlights());  // its own one
        Assert.False(b.IsActive);
        var c = SkillTreeCanvas.Highlight(0xa002u).Highlight!;
        ModContext.CurrentMod = _mod;
        // the other mod unloads: its highlight ends, this mod's stays
        other.Retire();
        Assert.False(c.IsActive);
        Assert.True(a.Highlight.IsActive);
        Assert.Single(SkillTreeCanvas.Current(Environment.TickCount64));
        // Remove is idempotent
        SkillTreeCanvas.Unhighlight(a.Highlight);
        a.Highlight.Dispose();
        Assert.False(a.Highlight.IsActive);
        // the world is left: every highlight of it ends
        var d = SkillTreeCanvas.Highlight(0xa000u).Highlight!;
        _session = 0;
        Assert.False(d.IsActive);
        Assert.Empty(SkillTreeCanvas.Current(Environment.TickCount64));
        _session = 7;
        Assert.Empty(SkillTreeCanvas.Highlights);
        // this mod unloads
        var e = SkillTreeCanvas.Highlight(0xa000u).Highlight!;
        _mod.Retire();
        Assert.False(e.IsActive);
    }

    [Fact]
    public void AFrameDrawsTheNodesInsideTheViewAndFades()
    {
        var frame = new SkillTreeCanvasMath.Frame(0.5f, new Vector2(10, 20), new Vector2(5, 10), new Vector2(1, 2), new Vector2(800, 450),
            new Vector2(160, 90), new Vector2(1600, 900), new SkillTreeCanvasMath.Scale(0, 0, 1920, 1080, 1), new Vector2(1920, 1080));
        var style = new SkillTreeHighlightStyle(new Color(10, 20, 30, 200), SkillTreeHighlightShape.Disc, Pulse: false,
            Duration: TimeSpan.FromSeconds(1));
        var h = new SkillTreeHighlight([0xa000u, 0xa003u, 0x1234u], style, null, 7, 0);
        var marks = SkillTreeCanvasMath.Marks(frame, PageNodes, [h], 100).ToList();
        var m = Assert.Single(marks);  // 0xa003 is outside the view, 0x1234 is not on the page
        Assert.Equal(SkillTreeHighlightShape.Disc, m.Kind);
        Assert.Equal(new Vector2(956, 532), m.Center);
        Assert.Equal(200, m.Color.A);
        Assert.Equal(SkillTreeCanvasMath.NodeUnits * 0.5f * 0.5f * 1.2f, m.Radius, 3);
        Assert.Equal(100, Assert.Single(SkillTreeCanvasMath.Marks(frame, PageNodes, [h], 700)).Color.A);  // half faded
        Assert.Empty(SkillTreeCanvasMath.Marks(frame, PageNodes, [h], 1000));  // ended
        Assert.Empty(SkillTreeCanvasMath.Marks(frame with { Scale = default }, PageNodes, [h], 100));  // no scale, no pixels
    }

    [Fact]
    public void ExpandedPageExposesNodesPast256()
    {
        // kiln#274: 243 game + 21 mod = 264 nodes on an expanded SKILLS page; node #264 projects, highlights, and glides.
        var many = Enumerable.Range(0, 264)
            .Select(i => new SkillTreeCanvasNative.Node { Id = 0x50000u + (uint)i, Type = i == 0 ? 0u : 1u, X = i == 263 ? 200f : -1000f - i, Y = i == 263 ? -100f : 0f })
            .ToArray();
        var state = Page() with { Nodes = (uint)many.Length };
        SkillTreeCanvas.SourceOverride = () => new SkillTreeCanvas.Snapshot(true, true, true, state, many, "");

        var nodes = SkillTreeCanvas.Nodes;
        Assert.Equal(264, nodes.Count);
        var last = nodes[^1];
        Assert.Equal(0x50000u + 263u, last.Id);
        Assert.Equal(new Vector2(2112, 964), last.Screen);
        Assert.True(last.Visible);
        Assert.True(SkillTreeCanvas.Highlight(last.Id).Ok);
        Assert.True(SkillTreeCanvas.CenterOn(last.Id).Ok);
        Assert.Equal((4343ul, 200f, -100f), _glides[^1]);
    }
    // kiln#283: the page's spec labels as kiln.skills.canvas v2 answers them (KilnSkillsCanvasLabel rows)
    private static unsafe SkillTreeCanvasNative.Label Row(uint tag, uint gameTag, string guid, float x, float y, int dir, float dist, uint abgr,
        float intensity, bool primary, byte source, string mod)
    {
        var r = new SkillTreeCanvasNative.Label
        {
            Tag = tag, GameTag = gameTag, X = x, Y = y, Direction = dir, Distance = dist, Color = abgr, Intensity = intensity,
            Primary = (byte)(primary ? 1 : 0), Source = source,
        };
        var g = new Guid(guid).ToByteArray();
        for (var i = 0; i < 16; i++) r.Guid[i] = g[i];
        var m = System.Text.Encoding.UTF8.GetBytes(mod);
        for (var i = 0; i < m.Length && i < 67; i++) r.Mod[i] = m[i];
        return r;
    }

    [Fact]
    public void TheLabelsReadAsThePageDrawsThem()
    {
        // Ranger as a mod moved it, Survivor as the game has it, and a mod's Necromancer (its text the mod's)
        var rows = new[]
        {
            Row(0x1b1c2cd3, 0x1b1c2cd3, "5e71966e-c9ea-40a0-aa94-6fce6b40aa1e", 2179.0f, 2179.0f, 225, 1800, 0xff2cb667, 0.7f, true, 0, ""),
            Row(0x8fb8af89, 0x8fb8af89, "05989a1e-f028-40b4-87c5-475577b34332", 4000, 1200, 270, 1963, 0xff2cb667, 1, true, 1, "mod.b"),
            Row(0x51ab77e0, 0, "8d1c3a5e-77aa-4c1b-9e0f-1234567890ab", 6000, 6000, 45, 1991.4f, 0xffd58840, 1, false, 2, "mod.b"),
        };
        SkillTreeCanvas.LabelsOverride = () => (0, rows);
        SkillTreeCanvas.LabelTextOverride = tag => tag == 0x51ab77e0 ? "Necromancer" : null;
        var labels = SkillTreeCanvas.Labels;
        Assert.Equal(3, labels.Count);
        var survivor = labels[0];
        Assert.Equal((SkillTreeLabelSource.Game, (string?)null, 225, 0x1b1c2cd3u), (survivor.Source, survivor.Mod, survivor.Direction, survivor.GameTagId));
        Assert.Equal(new Color(0x67, 0xb6, 0x2c), survivor.Color);  // 0xAABBGGRR -> RGBA
        Assert.Equal(new Guid("5e71966e-c9ea-40a0-aa94-6fce6b40aa1e"), survivor.Label);
        var ranger = labels[1];
        Assert.Equal((SkillTreeLabelSource.ChangedByMod, "mod.b", new Vector2(4000, 1200)), (ranger.Source, ranger.Mod, ranger.Position));
        var necro = labels[2];
        Assert.Equal((SkillTreeLabelSource.Mod, 0u, false), (necro.Source, necro.GameTagId, necro.Primary));
        Assert.Equal(("Necromancer", DisplayNameSource.Mod), (necro.DisplayName, necro.DisplayNameSource));
        // never null: a label whose text nothing has is named from its tag id
        Assert.False(string.IsNullOrEmpty(survivor.DisplayName));
        Assert.False(string.IsNullOrEmpty(default(SkillTreeCanvasLabel).DisplayName));
    }

    [Fact]
    public void TheLabelsRefuseWhereThereAreNone()
    {
        SkillTreeCanvas.LabelsOverride = () => (SkillTreeCanvasNative.NotFound, []);
        Assert.Empty(SkillTreeCanvas.Labels);  // the game's UI not loaded yet
        SkillTreeCanvas.LabelsOverride = () => (SkillTreeCanvasNative.Unavailable, []);
        Assert.Throws<KilnUnavailableException>(() => SkillTreeCanvas.Labels);  // skills.labels off
        _client = false;
        Assert.Throws<KilnUnavailableException>(() => SkillTreeCanvas.Labels);  // a dedicated server
    }

    [Fact]
    public void TooltipValuesKeepPlaceholderOrderAndNeedNoEffect()
    {
        static GameNodeDefinition Make(params (double, GameNodeTooltipFormat)[] values) => new()
        {
            Guid = Guid.NewGuid(), Name = "rune_edge", Entry = true, Position = (7000, 4300), MaxLevel = 3,
            Texts = new Dictionary<string, (string, string, string?)>
                { ["*"] = ("Rune Edge", "<b>%k</b> damage and %k mana.", "%k damage and %k mana per level") },
            TooltipValues = values,
        };
        var j = Make((.04, GameNodeTooltipFormat.Percent), (1, GameNodeTooltipFormat.Integer)).ToJson();
        Assert.Equal("percent", (string?)j["tooltipValues"]![0]!["format"]);
        Assert.Equal(.04, (double)j["tooltipValues"]![0]!["perLevel"]!);
        Assert.Equal("integer", (string?)j["tooltipValues"]![1]!["format"]);
        Assert.Equal("%k damage and %k mana per level", (string?)j["texts"]!["*"]!["perLevel"]);
        Assert.Null(j["program"]);
        Assert.Null(j["like"]);
        Assert.Null(j["configs"]);
        Assert.Equal("skills.tooltip_values", SkillTreeCanvas.TooltipValuesCapability);
        SkillTreeCanvas.Rows.Ensure();
        Assert.False(Capabilities.Is(SkillTreeCanvas.TooltipValuesCapability));
        var perLevelOnly = new GameNodeDefinition
        {
            Guid = Guid.NewGuid(), Name = "rune_per_level", Entry = true, Position = (7000, 4300), MaxLevel = 3,
            Texts = new Dictionary<string, (string, string, string?)>
                { ["*"] = ("Rune Edge", "Static text.", "%k damage per level") },
            TooltipValues = [(0.04, GameNodeTooltipFormat.Percent)],
        }.ToJson();
        Assert.Equal("percent", (string?)perLevelOnly["tooltipValues"]![0]!["format"]);
        Assert.Throws<ArgumentException>(() => Make().ToJson());
        Assert.Throws<ArgumentException>(() => Make((1, GameNodeTooltipFormat.Integer)).ToJson());
        Assert.Throws<ArgumentException>(() => Make((1.5, GameNodeTooltipFormat.Integer)).ToJson());
        Assert.Throws<ArgumentException>(() => Make((double.NaN, GameNodeTooltipFormat.Percent)).ToJson());
        Assert.Throws<ArgumentException>(() => Make((1e307, GameNodeTooltipFormat.Percent), (1, GameNodeTooltipFormat.Integer)).ToJson());
        Assert.Throws<ArgumentException>(() => Make((0.04, GameNodeTooltipFormat.Percent), (double.PositiveInfinity, GameNodeTooltipFormat.Integer)).ToJson());
        Assert.Throws<ArgumentException>(() => Make((1, (GameNodeTooltipFormat)123)).ToJson());
        Assert.Throws<ArgumentException>(() => new GameNodeDefinition
        {
            Guid = Guid.NewGuid(), Name = "no_texts", Entry = true, Position = (7000, 4300), MaxLevel = 3,
            TooltipValues = [(0.04, GameNodeTooltipFormat.Percent)],
        }.ToJson());
        Assert.Throws<ArgumentException>(() => new GameNodeDefinition
        {
            Guid = Guid.NewGuid(), Name = "no_placeholder", Entry = true, Position = (7000, 4300), MaxLevel = 3,
            Texts = new Dictionary<string, (string, string, string?)> { ["*"] = ("Plain", "No placeholder.", null) },
            TooltipValues = [(0.04, GameNodeTooltipFormat.Percent)],
        }.ToJson());
    }

    [Fact]
    public void IncomingLinkColourIsIndependentOfTheNodeGlow()
    {
        var d = new GameNodeDefinition
        {
            Guid = Guid.NewGuid(), Name = "purple", From = ["0x0000a000"],
            Color = new Color(0xff, 0x80, 0), LinkColor = new Color(0x80, 0, 0xff),
        };
        Assert.Equal("#ff8000", (string?)d.ToJson()["color"]);
        Assert.Equal("#8000ff", (string?)d.ToJson()["linkColor"]);
        var alphaDef = new GameNodeDefinition
        {
            Guid = Guid.NewGuid(), Name = "translucent", From = ["0x0000a000"],
            LinkColor = new Color(0x80, 0, 0xff, 0x40),
        };
        Assert.Equal("#8000ff40", (string?)alphaDef.ToJson()["linkColor"]);
        Assert.False(new GameNodeDefinition { Guid = Guid.NewGuid(), Name = "plain", From = ["0x0000a000"] }.ToJson().ContainsKey("linkColor"));
        var edit = new GameNodeEdit(0xa002) { LinkColor = new Color(0x22, 0x44, 0x66, 0x88) };
        Assert.Equal("#22446688", (string?)edit.ToJson()["linkColor"]);
        Assert.Null(edit.ToJson()["color"]);
        edit.LinkColor = null;
        Assert.False(edit.ToJson().ContainsKey("linkColor"));
        Assert.Throws<ArgumentException>(() => GameTree.Edit(new GameNodeEdit(0) { LinkColor = d.LinkColor }));
        Assert.Equal("skills.link_colors", SkillTreeCanvas.LinkColorsCapability);
        SkillTreeCanvas.Rows.Ensure();
        Assert.False(Capabilities.Is(SkillTreeCanvas.LinkColorsCapability));
    }

    [Fact]
    public void ANodesColourGoesToKilnSkillsAsTheJsonRoute()
    {
        var d = new GameNodeDefinition { Guid = Guid.NewGuid(), Name = "x", Entry = true, Position = (1, 2), Color = new Color(0xff, 0x80, 0x00) };
        Assert.Equal("#ff8000", (string?)d.ToJson()["color"]);  // alpha 255: the game's own alpha stays
        var e = new GameNodeEdit(0x5c030681) { Color = new Color(0x10, 0x20, 0x30, 0x40) };
        Assert.Equal("#10203040", (string?)e.ToJson()["color"]);
        Assert.Null(new GameNodeEdit(0x5c030681) { Cost = 1 }.ToJson()["color"]);
    }

    // 1.0: a late call (code of a mod that already unloaded: its own thread, a timer or an await that resumed after it)
    // highlights and glides nothing, neither as the gone mod nor as Kiln's own, and clears or reads none of Kiln's own
    [Fact]
    public void A_late_call_of_an_unloaded_mod_highlights_and_moves_nothing_and_answers_ModUnloaded()
    {
        ModContext.CurrentMod = null;
        Assert.Equal(SkillTreeCanvasRefusal.None, SkillTreeCanvas.Highlight(0xa000).Refusal);  // Kiln's own
        ModContext.CurrentMod = _mod;
        var old = HostAccess.CreateContext(new ModInfo("late-finder", "Late", "1", Path.GetTempPath()), 4344, Path.GetTempPath());
        var answers = new System.Collections.Concurrent.ConcurrentQueue<SkillTreeCanvasRefusal>();
        var counts = new System.Collections.Concurrent.ConcurrentQueue<int>();
        var state = () => (_glides.Count, SkillTreeCanvas.Current(Environment.TickCount64).Count);
        Assert.Equal((0, 1), state());
        foreach (var call in new Func<SkillTreeCanvasResult>[]
                 {
                     () => SkillTreeCanvas.Highlight(0xa002),
                     () => SkillTreeCanvas.Highlight("Some node"),
                     () => SkillTreeCanvas.CenterOn(0xa002),
                     () => SkillTreeCanvas.CenterOn(new Vector2(1, 2)),
                     () => SkillTreeCanvas.PanBy(new Vector2(10, 0)),
                 })
            Kiln.TestKit.LateCalls.LateCall(old, () => answers.Enqueue(call().Refusal), state);
        Kiln.TestKit.LateCalls.LateCall(old, () => counts.Enqueue(SkillTreeCanvas.ClearHighlights()), state);
        Kiln.TestKit.LateCalls.LateCall(old, () => counts.Enqueue(SkillTreeCanvas.Highlights.Count), state);
        Assert.Equal(15, answers.Count);
        Assert.All(answers, a => Assert.Equal(SkillTreeCanvasRefusal.ModUnloaded, a));
        Assert.Equal([0, 0, 0, 0, 0, 0], counts);
        Assert.Equal((0, 1), state());
    }
}
