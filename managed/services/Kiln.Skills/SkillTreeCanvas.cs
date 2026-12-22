// SPDX-License-Identifier: MIT
// SkillTreeCanvas (since 0.2.0-dev.32.14): the game's own skill-tree page on this client: its nodes on the screen, highlights
// a mod puts on them (drawn on Kiln's overlay), and the game's own glide of its view. Native: kiln.skills.canvas
// (native/core/abi/services/kiln_skills_canvas.h, in kiln-skills.dll); guide: docs/kiln/services/skills.md ("The game's
// skill-tree page"). How the game keeps the page comes from GreeneyeDS' Find mod (find-enshrouded src/skills.cpp, MIT).
// Testable: SkillTreeCanvas.SourceOverride (the native numbers), SkillTreeCanvasMath (pure).
using System.Numerics;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>The blittable mirror of kiln.skills.canvas v2: a node 16 bytes, the state 224, a label 120, the table 40 (v1) or 48
/// (v2: labels, 0.2.0-dev.33.4) on x64.</summary>
internal static unsafe class SkillTreeCanvasNative
{
    public const string Service = "kiln.skills.canvas";
    public const uint Version = 1;
    public const int Ok = 0, InvalidArgument = 1, NotFound = 2, Unavailable = 3, BufferTooSmall = 5;

    [StructLayout(LayoutKind.Sequential)]
    public struct Node
    {
        public uint Id, Type;
        public float X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct State
    {
        public uint Size;
        public byte On, Open, Reading, GlideWaiting;
        public float Zoom, CentreX, CentreY, ScaledX, ScaledY, PivotX, PivotY, MiddleX, MiddleY, ViewX, ViewY, ViewW, ViewH;
        public uint Nodes;
        public ulong Draws, Copies;
        public long AgeMs;
        public uint GlidesDone, GlidesDropped;
        public fixed byte Detail[128];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<State*, int> GetState;
        public delegate* unmanaged[Cdecl]<Node*, uint, uint*, int> Nodes;
        public delegate* unmanaged[Cdecl]<ulong, float, float, int> Glide;
        public delegate* unmanaged[Cdecl]<ulong, int> Cancel;
    }

    /// <summary>v2 (kiln#283): a spec label of the page as drawn (KilnSkillsCanvasLabel).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Label
    {
        public uint Tag, GameTag;
        public fixed byte Guid[16];
        public float X, Y;
        public int Direction;
        public float Distance;
        public uint Color;
        public float Intensity;
        public byte Primary, Source, Reserved0, Reserved1;
        public fixed byte Mod[68];
    }

    /// <summary>v2: the v1 table and the labels.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct TableV2
    {
        public Table V1;
        public delegate* unmanaged[Cdecl]<Label*, uint, uint*, int> Labels;
    }

    internal static bool LayoutOk => sizeof(Node) == 16 && sizeof(State) == 224 && sizeof(Table) == 40 && sizeof(Label) == 120 &&
                                     sizeof(TableV2) == 48;

    /// <summary>The v2 table (labels), or null when kiln-skills.dll serves v1 only or none.</summary>
    public static TableV2* T2
    {
        get
        {
            var t = T;
            return t != null && t->Header.Size >= (uint)sizeof(TableV2) && ((TableV2*)t)->Labels != null ? (TableV2*)t : null;
        }
    }

    private static Table* _table;
    private static readonly object Lock = new();

    /// <summary>The table, or null when kiln-skills.dll does not serve it. Looked up until found.</summary>
    public static Table* T
    {
        get
        {
            if (_table != null) return _table;
            if (!LayoutOk) return null;
            lock (Lock)
            {
                if (_table != null) return _table;
                var t = (Table*)SkillsInternals.Service(Service, Version);
                return _table = t != null && t->Header.Size >= (uint)sizeof(Table) && t->Cancel != null ? t : null;
            }
        }
    }

    public static string Text(byte* p, int cap)
    {
        var n = 0;
        while (n < cap && p[n] != 0) n++;
        return System.Text.Encoding.UTF8.GetString(p, n);
    }
}

/// <summary>Why a <see cref="SkillTreeCanvas"/> call did nothing. Since 0.2.0-dev.32.14.</summary>
public enum SkillTreeCanvasRefusal
{
    /// <summary>Not refused: it was done.</summary>
    None = 0,

    /// <summary><see cref="SkillTreeCanvas.Capability"/> is off here (<see cref="SkillTreeCanvasResult.Reason"/> says why): a
    /// game build Kiln has not measured the page on, kiln-skills.dll missing, or a fault.</summary>
    Unavailable = 1,

    /// <summary>The game's skill-tree page is not open (or has not been drawn since Kiln started reading it: try again on
    /// the next frame).</summary>
    NotOpen = 2,

    /// <summary>A node id or name is not on the open page.</summary>
    UnknownNode = 3,

    /// <summary>Called on a dedicated server: the page is a game client's.</summary>
    NotOnClient = 4,

    /// <summary>An argument is not usable (no nodes, an empty name, a point that is not finite).</summary>
    InvalidArgument = 5,

    /// <summary>The calling mod has unloaded: a late call (code of the mod that outlived it, from its own thread, a timer or
    /// an await) highlights and moves nothing. Since 1.0.</summary>
    ModUnloaded = 6,
}

/// <summary>What a <see cref="SkillTreeCanvas"/> call did. Since 0.2.0-dev.32.14.</summary>
/// <param name="Refusal">Why it did nothing; <see cref="SkillTreeCanvasRefusal.None"/> when it was done.</param>
/// <param name="Reason">Why it did nothing, in words for logs and players; null when it was done.</param>
/// <param name="Highlight">The highlight a <c>Highlight</c> call made; null otherwise and on a refusal.</param>
public sealed record SkillTreeCanvasResult(SkillTreeCanvasRefusal Refusal, string? Reason, SkillTreeHighlight? Highlight = null)
    : IKilnResult
{
    /// <summary>It was done.</summary>
    public bool Ok => Refusal == SkillTreeCanvasRefusal.None;

    internal static SkillTreeCanvasResult Done(SkillTreeHighlight? h = null) => new(SkillTreeCanvasRefusal.None, null, h);
    internal static SkillTreeCanvasResult No(SkillTreeCanvasRefusal r, string why) => new(r, why);
}

/// <summary>How a highlight looks. Since 0.2.0-dev.32.14.</summary>
public enum SkillTreeHighlightShape
{
    /// <summary>A ring around the node (its icon stays visible).</summary>
    Ring = 0,

    /// <summary>A filled disc over the node (use a see-through colour).</summary>
    Disc = 1,

    /// <summary>A square frame around the node.</summary>
    Square = 2,
}

/// <summary>A highlight's look and life. Since 0.2.0-dev.32.14.</summary>
/// <param name="Color">Its colour (the alpha is its strongest opacity).</param>
/// <param name="Shape">Its shape.</param>
/// <param name="Size">Its size as a factor of Kiln's node size (1: a little larger than a node at the page's zoom).</param>
/// <param name="Pulse">It pulses (1.2 seconds a beat) instead of staying even.</param>
/// <param name="Thickness">The line's width of a ring or square, in client pixels at the game's UI scale 1.</param>
/// <param name="Duration">It ends by itself after this long (fading out in its last 0.6 seconds); null: it stays until
/// removed, its mod unloads or the world is left.</param>
public sealed record SkillTreeHighlightStyle(Color Color, SkillTreeHighlightShape Shape = SkillTreeHighlightShape.Ring, float Size = 1f,
    bool Pulse = true, float Thickness = 3f, TimeSpan? Duration = null)
{
    /// <summary>A gold pulsing ring (the colour of the game's own highlights).</summary>
    public static SkillTreeHighlightStyle Default { get; } = new(new Color(0xff, 0xc8, 0x3c));
}

/// <summary>One node of the game's skill-tree page as the page shows it (<see cref="SkillTreeCanvas.Nodes"/>). Since
/// 0.2.0-dev.32.14.</summary>
/// <param name="Id">The node's id (the game's SkillNodeId, as <see cref="ClientSkillNode.Id"/>).</param>
/// <param name="Type">What kind of node it is.</param>
/// <param name="Position">Its place on the page's canvas (the node's uiPosition: canvas units, the space of
/// <see cref="SkillTreeView.Center"/> and <see cref="SkillTreeCanvas.CenterOn(Vector2)"/>).</param>
/// <param name="Screen">Where it shows, client pixels (the space of Kiln's overlay); NaN where the game's UI scale is not
/// known yet.</param>
/// <param name="Visible">Its centre is inside the page's view.</param>
public readonly record struct SkillTreeCanvasNode(uint Id, SkillNodeType Type, Vector2 Position, Vector2 Screen, bool Visible)
{
    /// <summary>The name players see for the node: the game's text in the game's text language, else the text a mod gave it (a node
    /// it added or renamed), else one made from its id. Never null or empty.</summary>
    public string DisplayName => DisplayNames.SkillNode(Id).Name;

    /// <summary>Where <see cref="DisplayName"/> comes from.</summary>
    public DisplayNameSource DisplayNameSource => DisplayNames.SkillNode(Id).Source;
}

/// <summary>Where a <see cref="SkillTreeCanvasLabel"/> comes from. Since 0.2.0-dev.33.4.</summary>
public enum SkillTreeLabelSource
{
    /// <summary>One of the game's own labels, as the game has it.</summary>
    Game = 0,

    /// <summary>One of the game's labels that a mod moved, recoloured, retexted or made non-primary.</summary>
    ChangedByMod = 1,

    /// <summary>A label a mod added (<c>"gameTree": {"labels"}</c> without <c>"label"</c>).</summary>
    Mod = 2,
}

/// <summary>A spec label of the game's skill-tree page (Survivor, Ranger, Wizard, ...: the class names around the tree) as
/// the page draws it (<see cref="SkillTreeCanvas.Labels"/>). The game draws it at <see cref="Position"/>, in its label font
/// at the page's zoom, in <see cref="Color"/>. Since 0.2.0-dev.33.4 (kiln#283).</summary>
/// <param name="TagId">The text's loca tag id (FNV-1a-32 of <see cref="Label"/>): <c>Texts.Of(TagId)</c> is its text.</param>
/// <param name="GameTagId">A game label's own tag id (how a mod names it in <c>"label": "0x..."</c>, also after a mod gave it
/// other text); 0 for a mod's label.</param>
/// <param name="Label">The LocaTagReference GUID the page draws.</param>
/// <param name="Position">Its place on the page's canvas (canvas units, the space of <see cref="SkillTreeCanvasNode.Position"/>).</param>
/// <param name="Direction">The game's direction: whole degrees around the tree's centre.</param>
/// <param name="Distance">The game's distance from the tree's centre ring (canvas units).</param>
/// <param name="Color">The colour it is drawn in (the alpha as the game's data has it).</param>
/// <param name="Intensity">The colour's intensity (the game's labels use 0.7 and 1).</param>
/// <param name="Primary">The game's primary flag: which of the page's two opening fades it follows.</param>
/// <param name="Source">The game's, changed by a mod, or a mod's.</param>
/// <param name="Mod">The mod that added it or changed it last; null for the game's own.</param>
public readonly record struct SkillTreeCanvasLabel(uint TagId, uint GameTagId, Guid Label, Vector2 Position, int Direction, float Distance,
    Color Color, float Intensity, bool Primary, SkillTreeLabelSource Source, string? Mod)
{
    /// <summary>The text players see: the game's text in the game's text language, a mod's text, else one made from its tag id.
    /// Never null or empty.</summary>
    public string DisplayName => Name().Name;

    /// <summary>Where <see cref="DisplayName"/> comes from.</summary>
    public DisplayNameSource DisplayNameSource => Name().Source;

    private (string Name, DisplayNameSource Source) Name() =>
        DisplayNames.Pick(DisplayNames.GameText(TagId), null, SkillTreeCanvas.OwnText(TagId), null, $"skill_label_{TagId:x8}");
}

/// <summary>The game's skill-tree page's view as one frame showed it (<see cref="SkillTreeCanvas.View"/>). A value: it
/// does not follow the page after it was read. Since 0.2.0-dev.32.14.</summary>
/// <param name="Zoom">The page's zoom: game UI units per canvas unit (larger is closer).</param>
/// <param name="Center">The canvas point at the view's middle, canvas units.</param>
/// <param name="Visible">Where the view shows, client pixels (empty where the game's UI scale is not known yet).</param>
/// <param name="PixelsPerCanvasUnit">Client pixels per canvas unit at this zoom (0 where the scale is not known).</param>
/// <param name="AgeMilliseconds">How old the copy was when it was read.</param>
public sealed record SkillTreeView(float Zoom, Vector2 Center, UiRect Visible, float PixelsPerCanvasUnit, long AgeMilliseconds)
{
    internal SkillTreeCanvasMath.Frame Frame { get; init; }

    /// <summary>The client pixel where a canvas point shows (it may be outside <see cref="Visible"/>); NaN where the
    /// game's UI scale is not known yet.</summary>
    public Vector2 CanvasToScreen(Vector2 canvas) => SkillTreeCanvasMath.ToScreen(Frame, canvas);

    /// <summary>The canvas point under a client pixel; NaN where the game's UI scale is not known yet.</summary>
    public Vector2 ScreenToCanvas(Vector2 pixel) => SkillTreeCanvasMath.ToCanvas(Frame, pixel);
}

/// <summary>A highlight on nodes of the game's skill-tree page, made by <see cref="SkillTreeCanvas.Highlight(uint, SkillTreeHighlightStyle?)"/>.
/// It belongs to the mod that made it: it ends when that mod unloads or the world is left, by <see cref="Remove"/>, or
/// after its <see cref="SkillTreeHighlightStyle.Duration"/>. Since 0.2.0-dev.32.14.</summary>
public sealed class SkillTreeHighlight : IDisposable
{
    internal SkillTreeHighlight(IReadOnlyList<uint> nodes, SkillTreeHighlightStyle style, ModContext? owner, uint session, long startMs)
    {
        Nodes = nodes;
        _style = style;
        Owner = owner;
        Session = session;
        StartMs = startMs;
    }

    private volatile SkillTreeHighlightStyle _style;
    private volatile bool _removed;
    internal ModContext? Owner { get; }
    internal uint Session { get; }
    internal long StartMs { get; }

    /// <summary>The node ids it is on.</summary>
    public IReadOnlyList<uint> Nodes { get; }

    /// <summary>Its look; set it to change the look in place.</summary>
    public SkillTreeHighlightStyle Style
    {
        get => _style;
        set => _style = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>It still shows whenever the page is open (not removed, not ended).</summary>
    public bool IsActive => !_removed && SkillTreeCanvas.Showing(this, Environment.TickCount64);

    /// <summary>Takes it off the page. Idempotent.</summary>
    public void Remove()
    {
        _removed = true;
        SkillTreeCanvas.Forget(this);
    }

    /// <summary>The same as <see cref="Remove"/>.</summary>
    public void Dispose() => Remove();

    internal bool Removed => _removed;
    internal void MarkRemoved() => _removed = true;
}

/// <summary>
/// The game's own skill-tree page on this client: the nodes it shows and where, highlights on them, and the game's own
/// glide of its view. For search mods (the GreeneyeDS Find way: type a skill's name, its nodes light up and the view
/// glides to it) and guides. Since 0.2.0-dev.32.14.
/// </summary>
/// <remarks>
/// <para><b>Where it comes from.</b> The page the game draws (the Skills page, the Skills tab of the tabbed menu and the
/// backpack, Reskill): Kiln links the page's draw function and copies its view (zoom, centre, the view's rectangle) and
/// its nodes before each draw while a mod reads it. How the game keeps the page comes from GreeneyeDS' Find mod
/// (find-enshrouded, MIT); Kiln's names for it are sigdb's, per game build.</para>
/// <para><b>Highlights</b> are drawn by Kiln on its overlay, over the page, at the nodes' places each frame (they follow the
/// zoom and the glide). They are client-side only: nothing is sent and the game's page is not changed.</para>
/// <para><b>Moving the view</b> (<see cref="CenterOn(uint)"/>, <see cref="PanBy"/>) asks the game's own glide (0.65
/// seconds) at the page's next draw: the only write Kiln makes to the page.</para>
/// <para><b>Owner.</b> Highlights and a waiting glide belong to the calling mod: they end when it unloads, and every
/// highlight ends when the client world changes (another world, the main menu).</para>
/// <para><b>Off.</b> <see cref="Capability"/> (<c>skills.canvas</c>) is off on a dedicated server, on a game build Kiln has
/// not measured the page on, and after a fault; then <see cref="View"/> and <see cref="Nodes"/> throw
/// <see cref="KilnUnavailableException"/> and the other calls refuse with <see cref="SkillTreeCanvasRefusal.Unavailable"/>.
/// <see cref="Available"/> and <see cref="IsOpen"/> never throw.</para>
/// <para><b>Threads.</b> Any thread: the reads answer from Kiln's copy of the page's last draw.</para>
/// </remarks>
/// <example>
/// <code>
/// if (SkillTreeCanvas.IsOpen)
/// {
///     var r = SkillTreeCanvas.Highlight("Backstab");          // every node of that name
///     if (r.Ok) SkillTreeCanvas.CenterOn("Backstab");         // the view glides to it
///     else Log.Info($"not shown: {r.Refusal}: {r.Reason}");
/// }
/// </code>
/// </example>
public static unsafe class SkillTreeCanvas
{
    /// <summary>The capability row: the game's skill-tree page can be read and its view moved here (sigdb feature).</summary>
    public const string Capability = "skills.canvas";

    /// <summary>The capability row of <see cref="Labels"/> and of the labels mods define (<c>"gameTree": {"labels"}</c>): the
    /// page's spec labels can be read, moved, recoloured, retexted, hidden and added here (sigdb feature, kiln#283). Since
    /// 0.2.0-dev.33.4.</summary>
    public const string LabelsCapability = "skills.labels";

    /// <summary>The capability row of a node's <c>"color"</c> (<see cref="GameNodeDefinition.Color"/>,
    /// <see cref="GameNodeEdit.Color"/>): the page draws a node's glow and hover card in a colour of its own (sigdb feature,
    /// kiln#283). Since 0.2.0-dev.33.4.</summary>
    public const string NodeColorsCapability = "skills.node_colors";

    /// <summary>The client can tint incoming links with <see cref="GameNodeDefinition.LinkColor"/>
    /// or <see cref="GameNodeEdit.LinkColor"/>. The game still chooses the link state.</summary>
    public const string LinkColorsCapability = "skills.link_colors";

    /// <summary>The SKILLS page can show <see cref="GameNodeDefinition.TooltipValues"/> at the node's current level.</summary>
    public const string TooltipValuesCapability = "skills.tooltip_values";

    internal static readonly ServiceCapRows Rows = new(SkillTreeCanvasNative.Service, LowerWithoutService);

    static SkillTreeCanvas() => Rows.Ensure();

    private static void LowerWithoutService()
    {
        if (SkillTreeCanvasNative.T == null)
            ServiceCaps.LowerFeatures(SkillTreeCanvasNative.Service, Capability, LabelsCapability, NodeColorsCapability,
                LinkColorsCapability, TooltipValuesCapability);
        else if (SkillTreeCanvasNative.T2 == null) ServiceCaps.LowerFeatures(SkillTreeCanvasNative.Service, LabelsCapability);
    }

    // ---- the numbers (native, or a test's) ----

    /// <summary>The page's numbers and nodes of the last copy, as the native table answers them.</summary>
    internal sealed record Snapshot(bool On, bool Open, bool HaveCopy, SkillTreeCanvasNative.State State, SkillTreeCanvasNative.Node[] Nodes, string Detail);

    /// <summary>Tests: the page's numbers instead of the native table's.</summary>
    internal static Func<Snapshot>? SourceOverride;
    /// <summary>Tests: the glide instead of the native table's (owner, x, y) -> native result.</summary>
    internal static Func<ulong, float, float, int>? GlideOverride;
    /// <summary>Tests: the game's UI scale (viewport x, y, w, h, pixels per unit) and the client size.</summary>
    internal static Func<(SkillTreeCanvasMath.Scale Scale, Vector2 Client)>? ScaleOverride;
    /// <summary>Tests: the client world session.</summary>
    internal static Func<uint>? SessionOverride;
    /// <summary>Tests: this is a game client.</summary>
    internal static Func<bool>? ClientOverride;
    /// <summary>Tests: the labels instead of the native table's (native result, rows).</summary>
    internal static Func<(int Rc, SkillTreeCanvasNative.Label[] Rows)>? LabelsOverride;

    private static Snapshot Read()
    {
        if (SourceOverride is { } o) return o();
        var t = SkillTreeCanvasNative.T;
        var s = new SkillTreeCanvasNative.State { Size = (uint)sizeof(SkillTreeCanvasNative.State) };
        if (t == null) return new Snapshot(false, false, false, s, [], "kiln.skills.canvas is not loaded");
        var rc = t->GetState(&s);
        var detail = SkillTreeCanvasNative.Text(s.Detail, 128);
        if (rc != SkillTreeCanvasNative.Ok) return new Snapshot(s.On != 0, s.Open != 0, false, s, [], detail);
        var rows = new SkillTreeCanvasNative.Node[Math.Max(16, (int)s.Nodes)];
        uint n = 0;
        while (true)
        {
            int r;
            fixed (SkillTreeCanvasNative.Node* p = rows) r = t->Nodes(p, (uint)rows.Length, &n);
            if (r == SkillTreeCanvasNative.BufferTooSmall && n > rows.Length && n <= 1 << 16)
            {
                rows = new SkillTreeCanvasNative.Node[n];
                continue;
            }
            if (r != SkillTreeCanvasNative.Ok && r != SkillTreeCanvasNative.BufferTooSmall) n = 0;
            break;
        }
        return new Snapshot(s.On != 0, s.Open != 0, true, s, rows.AsSpan(0, (int)Math.Min(n, (uint)rows.Length)).ToArray(), detail);
    }

    // on and open only, without copying the nodes (Available, IsOpen)
    private static (bool On, bool Open) ReadFlags()
    {
        if (SourceOverride is { } o)
        {
            var snap = o();
            return (snap.On, snap.Open);
        }
        var t = SkillTreeCanvasNative.T;
        if (t == null) return (false, false);
        var s = new SkillTreeCanvasNative.State { Size = (uint)sizeof(SkillTreeCanvasNative.State) };
        t->GetState(&s);
        return (s.On != 0, s.Open != 0);
    }

    private static bool OnClient => ClientOverride?.Invoke() ?? Client.IsClient;

    // the client world now: its session while in game (hosting or joined), 0 in the main menu and while loading
    private static uint Session => SessionOverride?.Invoke() ?? (Client.InGame ? Client.ClientWorldSession : 0);

    // the game's UI scale (kiln.ui.theme, the game's own numbers only) and the overlay's size: a render frame's, else the
    // overlay's status
    private static (SkillTreeCanvasMath.Scale Scale, Vector2 Client) ScaleNow(Vector2? frame)
    {
        if (ScaleOverride is { } o) return o();
        var table = ThemeNative.T;
        var s = new ThemeNative.Scale { Size = (uint)sizeof(ThemeNative.Scale) };
        Vector2 client;
        if (frame is { } f) client = f;
        else
        {
            var st = Ui.Status;
            client = new Vector2(st.Width, st.Height);
        }
        if (table == null || table->GetScale(&s) != 0 || s.Source != 1) return (default, client);
        return (new SkillTreeCanvasMath.Scale(s.ViewportX, s.ViewportY, s.ViewportWidth, s.ViewportHeight, s.PixelsPerUnit), client);
    }

    private static SkillTreeCanvasMath.Frame FrameOf(in SkillTreeCanvasNative.State s, Vector2? frame = null)
    {
        var (scale, client) = ScaleNow(frame);
        return new SkillTreeCanvasMath.Frame(s.Zoom, new Vector2(s.CentreX, s.CentreY), new Vector2(s.ScaledX, s.ScaledY),
            new Vector2(s.PivotX, s.PivotY), new Vector2(s.MiddleX, s.MiddleY), new Vector2(s.ViewX, s.ViewY), new Vector2(s.ViewW, s.ViewH),
            scale, client);
    }

    // ---- reads ----

    /// <summary>The page can be read and its view moved here now (a game client whose build Kiln measured the page on,
    /// kiln-skills.dll loaded, nothing faulted): row <see cref="Capability"/> is on. Never throws.</summary>
    [AnyThread, CapabilityGuard(Capability)]
    public static bool Available => OnClient && ReadFlags().On;

    /// <summary>The game's skill-tree page is open now (it drew in the last quarter second). Never throws.</summary>
    [AnyThread]
    public static bool IsOpen
    {
        get
        {
            if (!OnClient) return false;
            var (on, open) = ReadFlags();
            return on && open;
        }
    }

    /// <summary>The page's view of its last draw, or null when the page is not open (or not drawn since the first read).</summary>
    /// <exception cref="KilnUnavailableException"><see cref="Capability"/> is off.</exception>
    [AnyThread, ClientOnly, RequiresCapability(Capability)]
    public static SkillTreeView? View
    {
        get
        {
            var s = Require("SkillTreeCanvas.View");
            return s.Open && s.HaveCopy ? ViewOf(s) : null;
        }
    }

    /// <summary>The nodes the open page shows, with their places on the screen; empty when the page is not open.</summary>
    /// <exception cref="KilnUnavailableException"><see cref="Capability"/> is off.</exception>
    [AnyThread, ClientOnly, RequiresCapability(Capability)]
    public static IReadOnlyList<SkillTreeCanvasNode> Nodes
    {
        get
        {
            var s = Require("SkillTreeCanvas.Nodes");
            return s.Open && s.HaveCopy ? NodesOf(s, FrameOf(s.State)) : [];
        }
    }

    /// <summary>The nodes of the open page whose <see cref="SkillTreeCanvasNode.DisplayName"/> contains
    /// <paramref name="text"/> (case ignored, surrounding spaces trimmed); empty when none, for an empty text, or while the
    /// page is not open.</summary>
    /// <exception cref="KilnUnavailableException"><see cref="Capability"/> is off.</exception>
    [AnyThread, ClientOnly, RequiresCapability(Capability)]
    public static IReadOnlyList<SkillTreeCanvasNode> FindNodes(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var t = text.Trim();
        if (t.Length == 0) return [];
        return Nodes.Where(n => n.DisplayName.Contains(t, StringComparison.CurrentCultureIgnoreCase)).ToList();
    }

    /// <summary>The page's spec labels as it draws them (Survivor, Beastmaster, ..., Athlete and the mods' own): the game's
    /// labels in the game's order (as mods moved, recoloured, retexted or hid them), then the labels mods added. Read from
    /// the game's UI data, so the page need not be open. Their place on the screen while the page is open:
    /// <c>SkillTreeCanvas.View?.CanvasToScreen(label.Position)</c>. Empty while the game's UI is not loaded yet. Since
    /// 0.2.0-dev.33.4 (kiln#283).</summary>
    /// <exception cref="KilnUnavailableException"><see cref="LabelsCapability"/> is off (a dedicated server, a game build Kiln
    /// has not measured the labels on, a fault).</exception>
    [AnyThread, ClientOnly, RequiresCapability(LabelsCapability)]
    public static IReadOnlyList<SkillTreeCanvasLabel> Labels
    {
        get
        {
            if (!OnClient) throw ServiceCaps.Unavailable(LabelsCapability, "SkillTreeCanvas.Labels: a dedicated server has no skill-tree page");
            var (rc, rows) = ReadLabels();
            if (rc == SkillTreeCanvasNative.NotFound) return [];
            if (rc != SkillTreeCanvasNative.Ok)
                throw ServiceCaps.Unavailable(LabelsCapability, "SkillTreeCanvas.Labels: the page's labels are off here (skills.labels)");
            var list = new List<SkillTreeCanvasLabel>(rows.Length);
            foreach (var r in rows) list.Add(LabelOf(r));
            return list;
        }
    }

    private static (int Rc, SkillTreeCanvasNative.Label[] Rows) ReadLabels()
    {
        if (LabelsOverride is { } o) return o();
        var t = SkillTreeCanvasNative.T2;
        if (t == null) return (SkillTreeCanvasNative.Unavailable, []);
        var rows = new SkillTreeCanvasNative.Label[32];
        uint n = 0;
        while (true)
        {
            int r;
            fixed (SkillTreeCanvasNative.Label* p = rows) r = t->Labels(p, (uint)rows.Length, &n);
            // more labels than room: read again with room for all of them (no Kiln-side cap: every label the page draws)
            if (r == SkillTreeCanvasNative.BufferTooSmall && n > rows.Length)
            {
                rows = new SkillTreeCanvasNative.Label[n];
                continue;
            }
            if (r == SkillTreeCanvasNative.BufferTooSmall) r = SkillTreeCanvasNative.Ok;
            return (r, r == SkillTreeCanvasNative.Ok ? rows.AsSpan(0, (int)Math.Min(n, (uint)rows.Length)).ToArray() : []);
        }
    }

    private static SkillTreeCanvasLabel LabelOf(in SkillTreeCanvasNative.Label r)
    {
        Guid guid;
        string mod;
        fixed (byte* g = r.Guid) guid = new Guid(new ReadOnlySpan<byte>(g, 16));
        fixed (byte* m = r.Mod) mod = SkillTreeCanvasNative.Text(m, 68);
        // 0xAABBGGRR, as the game keeps a UiColor
        var color = new Color((byte)r.Color, (byte)(r.Color >> 8), (byte)(r.Color >> 16), (byte)(r.Color >> 24));
        var source = r.Source switch { 1 => SkillTreeLabelSource.ChangedByMod, 2 => SkillTreeLabelSource.Mod, _ => SkillTreeLabelSource.Game };
        return new SkillTreeCanvasLabel(r.Tag, r.GameTag, guid, new Vector2(r.X, r.Y), r.Direction, r.Distance, color, r.Intensity,
            r.Primary != 0, source, mod.Length > 0 ? mod : null);
    }

    /// <summary>Tests: a label text's own (Kiln) text instead of kiln.content's.</summary>
    internal static Func<uint, string?>? LabelTextOverride;

    internal static string? OwnText(uint tag)
    {
        if (LabelTextOverride is { } o) return o(tag);
        try
        {
            return Texts.Own(tag);
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    private static Snapshot Require(string api)
    {
        if (!OnClient) throw ServiceCaps.Unavailable(Capability, $"{api}: a dedicated server has no skill-tree page");
        var s = Read();
        if (!s.On) throw ServiceCaps.Unavailable(Capability, $"{api}: {(s.Detail.Length > 0 ? s.Detail : "the skill-tree page is off here")}");
        return s;
    }

    private static SkillTreeView ViewOf(Snapshot s)
    {
        var f = FrameOf(s.State);
        return new SkillTreeView(s.State.Zoom, f.Centre, SkillTreeCanvasMath.VisibleRect(f), SkillTreeCanvasMath.PixelsPerCanvasUnit(f),
            Math.Max(0, s.State.AgeMs)) { Frame = f };
    }

    private static List<SkillTreeCanvasNode> NodesOf(Snapshot s, SkillTreeCanvasMath.Frame f)
    {
        var view = SkillTreeCanvasMath.ViewUnits(f);
        var list = new List<SkillTreeCanvasNode>(s.Nodes.Length);
        foreach (var n in s.Nodes)
        {
            var pos = new Vector2(n.X, n.Y);
            var units = SkillTreeCanvasMath.ToUnits(f, pos);
            list.Add(new SkillTreeCanvasNode(n.Id, (SkillNodeType)n.Type, pos, SkillTreeCanvasMath.ToScreen(f, pos), view.Contains(units)));
        }
        return list;
    }

    // ---- refusals ----

    private static SkillTreeCanvasResult? Gate(string api, out Snapshot s)
    {
        s = null!;
        if (!SkillsInternals.TryCaller(api, out var gone))
            return SkillTreeCanvasResult.No(SkillTreeCanvasRefusal.ModUnloaded, gone is null ? "the mod has unloaded" : $"mod '{gone.Info.Id}' has unloaded");
        if (!OnClient) return SkillTreeCanvasResult.No(SkillTreeCanvasRefusal.NotOnClient, "a dedicated server has no skill-tree page");
        s = Read();
        if (!s.On)
            return SkillTreeCanvasResult.No(SkillTreeCanvasRefusal.Unavailable, s.Detail.Length > 0 ? s.Detail : "skills.canvas is off here");
        if (!s.Open || !s.HaveCopy)
            return SkillTreeCanvasResult.No(SkillTreeCanvasRefusal.NotOpen,
                s.Open ? "the skill-tree page has not been read yet: try again next frame" : "the skill-tree page is not open");
        return null;
    }

    private static SkillTreeCanvasResult? Resolve(Snapshot s, IEnumerable<uint> ids, out List<uint> found)
    {
        found = [];
        var on = new HashSet<uint>(s.Nodes.Select(n => n.Id));
        foreach (var id in ids)
        {
            if (!on.Contains(id))
                return SkillTreeCanvasResult.No(SkillTreeCanvasRefusal.UnknownNode, $"node 0x{id:x8} is not on the open skill-tree page");
            if (!found.Contains(id)) found.Add(id);
        }
        return found.Count == 0 ? SkillTreeCanvasResult.No(SkillTreeCanvasRefusal.InvalidArgument, "no nodes given") : null;
    }

    private static SkillTreeCanvasResult? ByName(Snapshot s, string displayName, out List<uint> found)
    {
        ArgumentNullException.ThrowIfNull(displayName);
        found = [];
        var name = displayName.Trim();
        if (name.Length == 0) return SkillTreeCanvasResult.No(SkillTreeCanvasRefusal.InvalidArgument, "an empty node name");
        foreach (var n in s.Nodes)
            if (string.Equals(DisplayNames.SkillNode(n.Id).Name, name, StringComparison.CurrentCultureIgnoreCase) && !found.Contains(n.Id))
                found.Add(n.Id);
        return found.Count == 0
            ? SkillTreeCanvasResult.No(SkillTreeCanvasRefusal.UnknownNode, $"no node named \"{name}\" is on the open skill-tree page")
            : null;
    }

    // ---- highlights ----

    private static readonly object HLock = new();
    private static readonly List<SkillTreeHighlight> Live = [];
    private static readonly HashSet<ModContext> Watched = [];
    private static int _drawing;

    /// <summary>Highlights one node of the open page for the calling mod.</summary>
    /// <param name="nodeId">The node's id (<see cref="SkillTreeCanvasNode.Id"/>).</param>
    /// <param name="style">Its look; null: <see cref="SkillTreeHighlightStyle.Default"/>.</param>
    /// <returns>Done with <see cref="SkillTreeCanvasResult.Highlight"/>, or why not: NotOpen, UnknownNode, Unavailable,
    /// NotOnClient, ModUnloaded (a late call: code of a mod that already unloaded, from its own thread, a timer or an await,
    /// highlights nothing).</returns>
    [AnyThread, ClientOnly]
    public static SkillTreeCanvasResult Highlight(uint nodeId, SkillTreeHighlightStyle? style = null) => Highlight([nodeId], style);

    /// <summary>Highlights nodes of the open page for the calling mod, all in one highlight. Every id must be on the page. A late call (code of a mod that already
    /// unloaded: its own thread, a timer or an await that resumed after it) does nothing and answers ModUnloaded.</summary>
    [AnyThread, ClientOnly]
    public static SkillTreeCanvasResult Highlight(IEnumerable<uint> nodeIds, SkillTreeHighlightStyle? style = null)
    {
        ArgumentNullException.ThrowIfNull(nodeIds);
        if (Gate("SkillTreeCanvas.Highlight", out var s) is { } no) return no;
        return Resolve(s, nodeIds, out var ids) ?? Add(ids, style);
    }

    /// <summary>Highlights every node of the open page whose <see cref="SkillTreeCanvasNode.DisplayName"/> is
    /// <paramref name="displayName"/> (case ignored; attribute nodes share a name, so it can be many), for the calling mod. A late call (code of a mod that already
    /// unloaded: its own thread, a timer or an await that resumed after it) does nothing and answers ModUnloaded.</summary>
    [AnyThread, ClientOnly]
    public static SkillTreeCanvasResult Highlight(string displayName, SkillTreeHighlightStyle? style = null)
    {
        if (Gate("SkillTreeCanvas.Highlight", out var s) is { } no) return no;
        return ByName(s, displayName, out var ids) ?? Add(ids, style);
    }

    /// <summary>Removes a highlight (the same as <see cref="SkillTreeHighlight.Remove"/>).</summary>
    [AnyThread]
    public static void Unhighlight(SkillTreeHighlight highlight)
    {
        ArgumentNullException.ThrowIfNull(highlight);
        highlight.Remove();
    }

    /// <summary>Removes every highlight of the calling mod; returns how many. A late call (code of a mod that already
    /// unloaded: its own thread, a timer or an await that resumed after it) removes nothing and returns 0 (Kiln took the
    /// mod's highlights away when it unloaded).</summary>
    [AnyThread]
    public static int ClearHighlights()
    {
        if (!SkillsInternals.TryCaller("SkillTreeCanvas.ClearHighlights", out var mod)) return 0;
        lock (HLock)
        {
            var mine = Live.Where(h => h.Owner == mod).ToList();
            foreach (var h in mine) h.MarkRemoved();
            Live.RemoveAll(h => h.Removed);
            return mine.Count;
        }
    }

    /// <summary>The calling mod's active highlights. Empty for a late call (code of a mod that already unloaded: its own
    /// thread, a timer or an await that resumed after it).</summary>
    [AnyThread]
    public static IReadOnlyList<SkillTreeHighlight> Highlights
    {
        get
        {
            if (!SkillsInternals.TryCaller("SkillTreeCanvas.Highlights", out var mod)) return [];
            lock (HLock) return Live.Where(h => h.Owner == mod && h.IsActive).ToList();
        }
    }

    private static SkillTreeCanvasResult Add(List<uint> ids, SkillTreeHighlightStyle? style)
    {
        var mod = SkillsInternals.CurrentMod;
        var h = new SkillTreeHighlight(ids, style ?? SkillTreeHighlightStyle.Default, mod, Session, Environment.TickCount64);
        lock (HLock)
        {
            if (mod is not null && Watched.Add(mod) && !SkillsInternals.TryOnRetiring(mod, () => Retire(mod)))
            {
                // went gone after the call's late check: no highlight its unload would never take away
                Watched.Remove(mod);
                return SkillTreeCanvasResult.No(SkillTreeCanvasRefusal.ModUnloaded, $"mod '{mod.Info.Id}' has unloaded");
            }
            Live.Add(h);
        }
        EnsureDrawing();
        return SkillTreeCanvasResult.Done(h);
    }

    internal static void Forget(SkillTreeHighlight h)
    {
        lock (HLock) Live.Remove(h);
    }

    internal static bool Expired(SkillTreeHighlight h, long nowMs) =>
        h.Style.Duration is { } d && nowMs - h.StartMs >= (long)d.TotalMilliseconds;

    /// <summary>Not ended by its duration, and of the client world it was made in.</summary>
    internal static bool Showing(SkillTreeHighlight h, long nowMs) => !Expired(h, nowMs) && h.Session == Session;

    /// <summary>A mod unloads: its highlights and its waiting glide end.</summary>
    internal static void Retire(ModContext mod)
    {
        int n;
        lock (HLock)
        {
            foreach (var h in Live)
                if (h.Owner == mod) h.MarkRemoved();
            n = Live.RemoveAll(h => h.Removed);
            Watched.Remove(mod);
        }
        var t = SkillTreeCanvasNative.T;
        if (t != null) t->Cancel(SkillsInternals.OwnerOf(mod));
        if (n > 0) SkillsInternals.Info($"{mod.Info.Id} unloaded: {n} skill-tree highlight(s) removed");
    }

    /// <summary>The highlights to draw now (the session's, not removed or ended); ended and stale ones are dropped.</summary>
    internal static List<SkillTreeHighlight> Current(long nowMs)
    {
        var session = Session;
        lock (HLock)
        {
            foreach (var h in Live)
                if (h.Session != session) h.MarkRemoved();  // the world was left: every highlight of it ends
            Live.RemoveAll(h => h.Removed || Expired(h, nowMs));
            return [.. Live];
        }
    }

    private static void EnsureDrawing()
    {
        if (Interlocked.Exchange(ref _drawing, 1) != 0 || SourceOverride is not null) return;
        // Kiln's own handler (not the calling mod's: it draws every mod's highlights and must outlive the first one)
        try { SkillsInternals.RunAs(null, () => Events.On<RenderFrameEvent>(Draw)); }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException)
        {
            SkillsInternals.Warn($"skill-tree highlights cannot be drawn here: {e.Message}");
        }
    }

    // render thread: the highlights of the page's last copy at their nodes' places
    internal static void Draw(RenderFrameEvent f)
    {
        var now = Environment.TickCount64;
        var hs = Current(now);
        if (hs.Count == 0) return;
        var s = Read();
        if (!s.On || !s.Open || !s.HaveCopy) return;
        var frame = FrameOf(s.State, new Vector2(f.Width, f.Height));
        foreach (var shape in SkillTreeCanvasMath.Marks(frame, s.Nodes, hs, now))
        {
            var c = shape.Color;
            switch (shape.Kind)
            {
                case SkillTreeHighlightShape.Disc:
                    f.Draw.FillCircle(shape.Center.X, shape.Center.Y, shape.Radius, c);
                    break;
                case SkillTreeHighlightShape.Square:
                    f.Draw.Rect(shape.Center.X - shape.Radius, shape.Center.Y - shape.Radius, shape.Center.X + shape.Radius,
                        shape.Center.Y + shape.Radius, c, shape.Thickness);
                    break;
                default:
                    f.Draw.Circle(shape.Center.X, shape.Center.Y, shape.Radius, c, shape.Thickness);
                    break;
            }
        }
    }

    // ---- the view ----

    /// <summary>Glides the open page's view to a node (the game's own glide, at the page's next draw).</summary>
    /// <returns>Done (the glide waits for the page's next draw), or why not: NotOpen, UnknownNode, Unavailable,
    /// NotOnClient, ModUnloaded (a late call: code of a mod that already unloaded, from its own thread, a timer or an await,
    /// moves nothing).</returns>
    [AnyThread, ClientOnly]
    public static SkillTreeCanvasResult CenterOn(uint nodeId)
    {
        if (Gate("SkillTreeCanvas.CenterOn", out var s) is { } no) return no;
        if (Resolve(s, [nodeId], out var ids) is { } bad) return bad;
        return GlideTo(SkillTreeCanvasMath.Middle(s.Nodes, ids));
    }

    /// <summary>Glides the open page's view to the node named <paramref name="displayName"/> (case ignored), or to the
    /// middle of every node of that name. A late call (code of a mod that already
    /// unloaded: its own thread, a timer or an await that resumed after it) does nothing and answers ModUnloaded.</summary>
    [AnyThread, ClientOnly]
    public static SkillTreeCanvasResult CenterOn(string displayName)
    {
        if (Gate("SkillTreeCanvas.CenterOn", out var s) is { } no) return no;
        return ByName(s, displayName, out var ids) ?? GlideTo(SkillTreeCanvasMath.Middle(s.Nodes, ids));
    }

    /// <summary>Glides the open page's view to a canvas point (canvas units, the space of
    /// <see cref="SkillTreeCanvasNode.Position"/>). A late call (code of a mod that already
    /// unloaded: its own thread, a timer or an await that resumed after it) does nothing and answers ModUnloaded.</summary>
    [AnyThread, ClientOnly]
    public static SkillTreeCanvasResult CenterOn(Vector2 canvasPoint)
    {
        if (Gate("SkillTreeCanvas.CenterOn", out _) is { } no) return no;
        return GlideTo(canvasPoint);
    }

    /// <summary>Moves the open page's view by client pixels (positive X shows more of the right, positive Y more of the
    /// bottom), with the game's glide. A late call (code of a mod that already
    /// unloaded: its own thread, a timer or an await that resumed after it) does nothing and answers ModUnloaded.</summary>
    [AnyThread, ClientOnly]
    public static SkillTreeCanvasResult PanBy(Vector2 pixels)
    {
        if (Gate("SkillTreeCanvas.PanBy", out var s) is { } no) return no;
        var f = FrameOf(s.State);
        var ppc = SkillTreeCanvasMath.PixelsPerCanvasUnit(f);
        if (!(ppc > 0))
            return SkillTreeCanvasResult.No(SkillTreeCanvasRefusal.NotOpen, "the game's UI scale is not known yet: try again next frame");
        return GlideTo(f.Centre + pixels / ppc);
    }

    private static SkillTreeCanvasResult GlideTo(Vector2 p)
    {
        if (!float.IsFinite(p.X) || !float.IsFinite(p.Y))
            return SkillTreeCanvasResult.No(SkillTreeCanvasRefusal.InvalidArgument, "the point is not finite");
        var mod = SkillsInternals.CurrentMod;
        var owner = mod is null ? 0 : SkillsInternals.OwnerOf(mod);
        if (mod is not null)
            lock (HLock)
                if (Watched.Add(mod) && !SkillsInternals.TryOnRetiring(mod, () => Retire(mod)))
                {
                    Watched.Remove(mod);  // went gone after the call's late check
                    return SkillTreeCanvasResult.No(SkillTreeCanvasRefusal.ModUnloaded, $"mod '{mod.Info.Id}' has unloaded");
                }
        int rc;
        if (GlideOverride is { } g) rc = g(owner, p.X, p.Y);
        else
        {
            var t = SkillTreeCanvasNative.T;
            rc = t == null ? SkillTreeCanvasNative.Unavailable : t->Glide(owner, p.X, p.Y);
        }
        return rc switch
        {
            SkillTreeCanvasNative.Ok => SkillTreeCanvasResult.Done(),
            SkillTreeCanvasNative.NotFound => SkillTreeCanvasResult.No(SkillTreeCanvasRefusal.NotOpen, "the skill-tree page is not open"),
            SkillTreeCanvasNative.InvalidArgument => SkillTreeCanvasResult.No(SkillTreeCanvasRefusal.InvalidArgument, "the point is not finite"),
            _ => SkillTreeCanvasResult.No(SkillTreeCanvasRefusal.Unavailable, "skills.canvas is off here"),
        };
    }

    internal static void ResetForTests()
    {
        lock (HLock)
        {
            Live.Clear();
            Watched.Clear();
        }
        SourceOverride = null;
        GlideOverride = null;
        ScaleOverride = null;
        SessionOverride = null;
        ClientOverride = null;
        LabelsOverride = null;
        LabelTextOverride = null;
    }
}

/// <summary>The page's numbers to the screen and back, and the shapes a frame draws. Pure: tested on numbers alone.</summary>
internal static class SkillTreeCanvasMath
{
    /// <summary>The game's UI on the window: the viewport (pixels) and pixels per UI unit, as kiln.ui.theme has them.</summary>
    internal readonly record struct Scale(float ViewportX, float ViewportY, float ViewportW, float ViewportH, float PixelsPerUnit)
    {
        public bool Known => PixelsPerUnit > 0 && ViewportW > 0 && ViewportH > 0;
    }

    /// <summary>One copy of the page with the UI scale and the client size.</summary>
    internal readonly record struct Frame(float Zoom, Vector2 Centre, Vector2 Scaled, Vector2 Pivot, Vector2 Middle, Vector2 ViewOrigin,
        Vector2 ViewSize, Scale Scale, Vector2 Client);

    // Kiln's own node size, game UI units across at zoom 1 (not read from the game: the page's node widths are in the UI
    // bundle, which Kiln does not read for this)
    internal const float NodeUnits = 72f;
    internal const float BeatSeconds = 1.2f, FadeMs = 600f;

    /// <summary>A canvas point in game UI units: view origin + middle + pivot - scaled centre + zoom * point.</summary>
    public static Vector2 ToUnits(in Frame f, Vector2 canvas) => f.ViewOrigin + f.Middle + f.Pivot - f.Scaled + canvas * f.Zoom;

    public static Vector2 ToCanvas(in Frame f, Vector2 pixel)
    {
        var (sx, sy, ox, oy) = Map(f);
        if (!(sx > 0) || !(f.Zoom > 0)) return new Vector2(float.NaN, float.NaN);
        var units = new Vector2((pixel.X - ox) / sx, (pixel.Y - oy) / sy);
        return (units - (f.ViewOrigin + f.Middle + f.Pivot - f.Scaled)) / f.Zoom;
    }

    public static Vector2 ToScreen(in Frame f, Vector2 canvas)
    {
        var (sx, sy, ox, oy) = Map(f);
        if (!(sx > 0)) return new Vector2(float.NaN, float.NaN);
        var u = ToUnits(f, canvas);
        return new Vector2(ox + u.X * sx, oy + u.Y * sy);
    }

    // kiln.ui.inventory's and MapView's mapping: the game draws its UI on its viewport; a client of another size scales it
    private static (float Sx, float Sy, float Ox, float Oy) Map(in Frame f)
    {
        var s = f.Scale;
        if (!s.Known) return (0, 0, 0, 0);
        var pw = s.ViewportW + 2 * s.ViewportX;
        var ph = s.ViewportH + 2 * s.ViewportY;
        var kx = f.Client.X > 0 && pw > 0 ? f.Client.X / pw : 1f;
        var ky = f.Client.Y > 0 && ph > 0 ? f.Client.Y / ph : 1f;
        return (s.PixelsPerUnit * kx, s.PixelsPerUnit * ky, s.ViewportX * kx, s.ViewportY * ky);
    }

    /// <summary>The view's rectangle in game UI units.</summary>
    public static UiRect ViewUnits(in Frame f) => new(f.ViewOrigin.X, f.ViewOrigin.Y, f.ViewSize.X, f.ViewSize.Y);

    public static bool Contains(this UiRect r, Vector2 p) => r.Width > 0 && r.Height > 0 && p.X >= r.X && p.X < r.X + r.Width && p.Y >= r.Y && p.Y < r.Y + r.Height;

    public static UiRect VisibleRect(in Frame f)
    {
        var (sx, sy, ox, oy) = Map(f);
        if (!(sx > 0)) return default;
        return new UiRect(ox + f.ViewOrigin.X * sx, oy + f.ViewOrigin.Y * sy, f.ViewSize.X * sx, f.ViewSize.Y * sy);
    }

    public static float PixelsPerCanvasUnit(in Frame f) => Map(f).Sx * f.Zoom;

    /// <summary>The middle of these nodes' canvas positions.</summary>
    public static Vector2 Middle(IReadOnlyList<SkillTreeCanvasNative.Node> nodes, IReadOnlyCollection<uint> ids)
    {
        var sum = Vector2.Zero;
        var n = 0;
        foreach (var node in nodes)
            if (ids.Contains(node.Id))
            {
                sum += new Vector2(node.X, node.Y);
                n++;
            }
        return n == 0 ? new Vector2(float.NaN, float.NaN) : sum / n;
    }

    /// <summary>One shape a frame draws, client pixels.</summary>
    internal readonly record struct Mark(SkillTreeHighlightShape Kind, Vector2 Center, float Radius, float Thickness, Color Color);

    /// <summary>What one frame draws: each highlight's nodes that show inside the view, at their places, with the pulse
    /// and the fade of a highlight's last 0.6 seconds.</summary>
    public static IEnumerable<Mark> Marks(Frame f, IReadOnlyList<SkillTreeCanvasNative.Node> nodes, IEnumerable<SkillTreeHighlight> hs, long nowMs)
    {
        var (sx, _, _, _) = Map(f);
        if (!(sx > 0)) yield break;
        var view = ViewUnits(f);
        var at = new Dictionary<uint, Vector2>();
        foreach (var n in nodes) at[n.Id] = new Vector2(n.X, n.Y);
        foreach (var h in hs)
        {
            var st = h.Style;
            var t = (nowMs - h.StartMs) / 1000f;
            var pulse = st.Pulse ? 0.5f + 0.5f * MathF.Sin(t * 2 * MathF.PI / BeatSeconds) : 1f;
            var fade = 1f;
            if (st.Duration is { } d)
            {
                var left = (float)d.TotalMilliseconds - (nowMs - h.StartMs);
                if (left <= 0) continue;
                if (left < FadeMs) fade = left / FadeMs;
            }
            var alpha = st.Pulse ? 0.55f + 0.45f * pulse : 1f;
            var c = st.Color with { A = (byte)Math.Clamp(st.Color.A * alpha * fade, 0, 255) };
            var radius = NodeUnits * f.Zoom * sx * 0.5f * Math.Max(0.1f, st.Size) * (st.Pulse ? 1.15f + 0.1f * pulse : 1.2f);
            var thick = Math.Max(1f, st.Thickness * sx);
            foreach (var id in h.Nodes)
            {
                if (!at.TryGetValue(id, out var p)) continue;
                if (!view.Contains(ToUnits(f, p))) continue;
                yield return new Mark(st.Shape, ToScreen(f, p), radius, thick, c);
            }
        }
    }
}
