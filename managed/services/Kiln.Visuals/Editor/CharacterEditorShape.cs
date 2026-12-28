// SPDX-License-Identifier: MIT
// The body shape of the figure in the game's own character preview (1.0; capability visuals.body_preview): the creator, the
// barber, the inventory and character pages. Native lays one shape over the figure while the game updates that preview
// (preview_shape.cpp); which one it is right now is decided here, and native hears of it only when it changes:
//   1. what a mod shows with CharacterEditor.SetPreviewShape (the one set last)
//   2. in an editor: the look a mod shows with SetPreview(CharacterLook) (the one set last), with the size it has
//   3. in an editor: the shape the staged draft names
//   4. at the barber and on the pages with the player's own figure: the shape the character has in the world
// Nothing of it applies: native is given none, and then nothing of Kiln's runs in the game for it.
using System.Reflection;

namespace Kiln;

/// <summary>A shape as native draws it: the height, and every bone that isn't the game's size.</summary>
internal readonly record struct DrawnShape(float Height, BoneSizeRow[] Bones)
{
    internal static readonly DrawnShape Game = new(1f, []);
    internal bool Unusual => Out(Height) || Bones.Any(static b => Out(b.Length) || Out(b.Thickness));
    private static bool Out(float factor) => factor is < 0.5f or > 2f;
    internal bool IsGame => Height == 1f && Bones.Length == 0;
    internal static DrawnShape Of(BodyShape? shape) => shape is null || shape.IsNormal ? Game : new(shape.Height, BodyProportions.Rows(shape));
    public bool Equals(DrawnShape o) => Height == o.Height && Bones.AsSpan().SequenceEqual(o.Bones);
    public override int GetHashCode() => HashCode.Combine(Height, Bones.Length);
}

internal static class CharacterEditorShape
{
    // Around a whole decision and the call into native, so an older decision never overwrites a newer one. Taken before
    // CharacterEditorRuntime.Gate and the look layer's locks, never inside them.
    private static readonly object Deciding = new();
    private static readonly object Gate = new();
    private static readonly List<(ulong Owner, BodyShape Shape)> Given = [];  // the last one shows
    private static DrawnShape _sent = DrawnShape.Game;
    private static volatile HudScreen _hud;
    private static long _screen;
    private static (CharacterEditorMode Mode, HudScreen Hud, uint Session, EntityId Player, bool SameEditor) _seen;
    private static volatile bool _watch;
    private static int _changed, _wanted;
    private static bool _warned;

    /// <summary>The HUD pages whose figure is the player's own character. Others can show somebody else.</summary>
    internal static bool ShowsOwnFigure(HudScreen hud) => hud is HudScreen.InGameMenu or HudScreen.Character or HudScreen.Backpack or
        HudScreen.ItemTinting;

    internal static BodyShape? Current
    {
        get { lock (Gate) return Given.Count == 0 ? null : Given[^1].Shape; }
    }

    internal static void Set(BodyShape? shape, Assembly callerAssembly)
    {
        const string api = "CharacterEditor.SetPreviewShape";
        if (!ModContext.TryCaller(api, callerAssembly, out _)) return;
        CharacterEditorRuntime.RequireClientSide(api);
        CharacterEditorRuntime.EnsureStarted();
        long screen;
        lock (Gate) screen = _screen;
        if (shape is not null && CharacterEditorRuntime.CurrentMode() == CharacterEditorMode.None && !ShowsOwnFigure(_hud)) return;
        var owner = CharacterEditorRuntime.RequireOwner(api, callerAssembly, out var mod);
        if (shape is not null && !CharacterEditorRuntime.Host.PreviewShapeAvailable)
            throw ServiceCaps.Unavailable(CharacterEditor.PreviewShapeCapability, "the game's character preview can't show a body shape here");
        if (CharacterEditorRuntime.Unloaded(api, mod) || !CharacterEditorRuntime.WatchMod(mod)) return;
        lock (Gate)
        {
            if (mod is { Gone: true } || screen != _screen) return;
            Given.RemoveAll(g => g.Owner == owner);
            if (shape is not null) Given.Add((owner, shape));
        }
        Refresh();
    }

    internal static void Drop(ulong owner)
    {
        lock (Gate)
            if (Given.RemoveAll(g => g.Owner == owner) == 0) return;
        Refresh();
    }

    /// <summary>The creator or the barber closed: what mods showed in it goes.</summary>
    internal static void OnClosed()
    {
        lock (Gate)
        {
            _screen++;
            Given.Clear();
        }
        Refresh();
    }

    /// <summary>Any thread, any lock held: the shape of a character in the world changed. Looked at with the next UI frame.
    /// The first one there is (<paramref name="any"/>) starts looking: until then nobody's figure needs one.</summary>
    internal static void OwnMayHaveChanged(bool any)
    {
        Volatile.Write(ref _changed, 1);
        if (any) Volatile.Write(ref _wanted, 1);
    }

    /// <summary>Each client tick, no lock held (the start takes the editor's, a shape can change inside the look layer's).</summary>
    internal static void StartIfWanted()
    {
        if (Volatile.Read(ref _wanted) == 0 || Interlocked.Exchange(ref _wanted, 0) == 0) return;
        if (CharacterEditorRuntime.Host.PreviewShapeAvailable) CharacterEditorRuntime.EnsureStarted();
    }

    /// <summary>Each UI frame: another page, another world, another shape of the character's own.</summary>
    internal static void OnUiFrame(HudScreen hud, CharacterEditorMode mode)
    {
        if (!_watch && Volatile.Read(ref _changed) == 0 && hud == _hud && mode == _seen.Mode) return;
        lock (Deciding)
        {
            var host = CharacterEditorRuntime.Host;
            var same = mode == CharacterEditorMode.None || CharacterEditorRuntime.SameEditor();
            var now = (mode, hud, host.ClientWorldSession, host.LocalPlayer, same);
            if (Interlocked.Exchange(ref _changed, 0) == 0 && now == _seen && (_sent.IsGame || host.PreviewShapeAvailable)) return;
            lock (Gate)
            {
                if (!same || (_seen.Session != 0 && (_seen.Session != now.ClientWorldSession || _seen.Player != now.LocalPlayer)) ||
                    ShowsOwnFigure(_hud) && !ShowsOwnFigure(hud) && mode == CharacterEditorMode.None)
                {
                    _screen++;
                    Given.Clear();
                }
                _seen = now;
                _hud = hud;
            }
            Refresh();
        }
    }

    internal static void Refresh()
    {
        lock (Deciding)
        {
            var host = CharacterEditorRuntime.Host;
            var now = Decide(host);
            // A temporary request for the default size still belongs to one screen.
            _watch = !now.IsGame || Current is not null;
            if (now.Equals(_sent)) return;
            if (!_warned && now.Unusual)
            {
                _warned = true;
                host.Log(LogLevel.Warn, "the character preview shows a size outside 0.5 to 2 times the game's, the sizes Kiln is tested " +
                    "with: it is drawn as asked, but the figure may leave the picture and joints may look wrong");
            }
            if (host.ShowPreviewShape(now)) _sent = now;
            else if (!_sent.IsGame && host.ShowPreviewShape(DrawnShape.Game)) _sent = DrawnShape.Game;
            if (!_sent.IsGame) _watch = true;
        }
    }

    private static DrawnShape Decide(ICharacterEditorHost host)
    {
        if (!host.PreviewShapeAvailable) return DrawnShape.Game;
        var mode = CharacterEditorRuntime.CurrentMode();
        if (mode == CharacterEditorMode.None && !ShowsOwnFigure(_hud)) return DrawnShape.Game;
        if (Current is { } given) return DrawnShape.Of(given);
        if (mode != CharacterEditorMode.None && CharacterEditorRuntime.PreviewedShape() is { } drafted) return DrawnShape.Of(drafted);
        return mode == CharacterEditorMode.Creation ? DrawnShape.Game : host.OwnDrawnShape;
    }

    internal static void ResetForTests()
    {
        lock (Gate) Given.Clear();
        _sent = DrawnShape.Game;
        _hud = default;
        _seen = default;
        _watch = false;
        _changed = 0;
        _wanted = 0;
        _warned = false;
    }
}
