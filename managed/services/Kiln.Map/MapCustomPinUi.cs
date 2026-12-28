// SPDX-License-Identifier: MIT
// Overlay drawing of custom PNG map pin icons, hit-testing, MapMenu entries, and Kiln's small place/edit/remove window
// for MapCustomPins (since 1.0).
using System.Globalization;
using System.Numerics;

namespace Kiln;

internal static class MapCustomPinUi
{
    private const float IconSizeUnits = 24f;

    // The game's 8 pin colour presets (matching docs/kiln/services/markers.md "Map colours")
    internal static readonly (string Key, Color Color)[] Palette =
    [
        ("white", Color.FromRgba(0xffffffff)),
        ("pink", Color.FromRgba(0xf2c4c4ff)),
        ("green", Color.FromRgba(0x99d999ff)),
        ("lavender", Color.FromRgba(0xc4c4f2ff)),
        ("gold", Color.FromRgba(0x9a732bff)),
        ("purple", Color.FromRgba(0x9966ccff)),
        ("teal", Color.FromRgba(0x66ccccff)),
        ("grey", Color.FromRgba(0x666666ff)),
    ];

    private sealed class EditorState
    {
        public bool IsEdit;
        public string? PinId;
        public MapCustomPinKind? Kind;
        public string KindDisplayName = "";
        public bool ModLoaded = true;
        public WorldPosition Position;
        public string Note = "";
        public Color Color = Color.White;
        public bool ShowOnCompass;
        public bool ShowInWorld;
        public volatile bool Closing;
    }

    private static readonly object Lock = new();
    private static UiWindow? _window;
    private static EditorState? _editor;

    internal static bool IsEditorOpen
    {
        get { lock (Lock) return _editor is { Closing: false }; }
    }

    /// <summary>Finds the nearest custom pin under <paramref name="pixel"/> on the open map, or null. Lock-free snapshot
    /// read safe on the window and render threads (never triggers disk I/O).</summary>
    internal static MapCustomPin? HitTest(MapView view, Vector2 pixel)
    {
        var pins = MapCustomPinStore.SnapshotPins();
        if (pins.Length == 0) return null;
        var radius = MapRuntime.HitRadiusUnits * view.PixelsPerUnit;
        MapCustomPin? best = null;
        var bestDist = float.MaxValue;
        foreach (var pin in pins)
        {
            if (!view.IsVisible(pin.Position)) continue;
            var at = view.WorldToScreen(pin.Position);
            var d = Vector2.Distance(at, pixel);
            if (float.IsFinite(d) && d <= radius && d < bestDist)
            {
                best = pin;
                bestDist = d;
            }
        }
        return best;
    }

    /// <summary>Builds Kiln's automatic MapMenu rows for custom pins (empty when no kinds and no hit pin).</summary>
    internal static IEnumerable<MapMenuItem> BuildMenuItems(MapClick click)
    {
        var hit = HitTest(click.View, click.Pixel);
        if (hit is not null)
        {
            var editEntry = new MapMenuEntry(KilnText.T("map_pins.edit_menu", ("name", hit.DisplayName)),
                _ => MapCustomPins.OpenEditWindow(hit.Id));
            var removeEntry = new MapMenuEntry(KilnText.T("map_pins.remove_menu", ("name", hit.DisplayName)),
                _ => MapCustomPins.Remove(hit.Id));
            return
            [
                new MapMenuItem(KilnText.T("map_pins.heading"), false, null, null, null, "", [], IsHeading: true),
                new MapMenuItem(editEntry.Label, true, null, editEntry, null, MapCustomPins.MarkerNamespace, []),
                new MapMenuItem(removeEntry.Label, true, null, removeEntry, null, MapCustomPins.MarkerNamespace, []),
            ];
        }
        var kinds = MapCustomPinStore.GetKinds();
        if (!click.OnGround || kinds.Count == 0) return [];
        var children = new List<MapMenuItem>(kinds.Count);
        foreach (var k in kinds)
        {
            var kind = k;
            var entry = new MapMenuEntry(kind.DisplayName, c => MapCustomPins.OpenCreateWindow(kind, c.Position));
            children.Add(new MapMenuItem(kind.DisplayName, true, null, entry, null, kind.ModId, []));
        }
        var placeLabel = KilnText.T("map_pins.place_menu");
        var parent = new MapMenuEntry(placeLabel);
        return
        [
            new MapMenuItem(KilnText.T("map_pins.heading"), false, null, null, null, "", [], IsHeading: true),
            new MapMenuItem(placeLabel, true, null, parent, null, MapCustomPins.MarkerNamespace, children),
        ];
    }

    internal static void OpenCreate(MapCustomPinKind kind, WorldPosition position)
    {
        var st = new EditorState
        {
            IsEdit = false,
            Kind = kind,
            KindDisplayName = kind.DisplayName,
            ModLoaded = true,
            Position = position,
            Note = "",
            Color = kind.DefaultColor,
            ShowOnCompass = kind.ShowOnCompass,
            ShowInWorld = kind.ShowInWorld,
        };
        OpenWindow(st);
    }

    internal static void OpenEdit(MapCustomPin pin)
    {
        var kind = MapCustomPinStore.FindKind(pin.ModId, pin.KindId);
        var st = new EditorState
        {
            IsEdit = true,
            PinId = pin.Id,
            Kind = kind,
            KindDisplayName = kind?.DisplayName ?? pin.KindDisplayName,
            ModLoaded = kind is not null,
            Position = pin.Position,
            Note = pin.Note,
            Color = pin.Color,
            ShowOnCompass = pin.ShowOnCompass,
            ShowInWorld = pin.ShowInWorld,
        };
        OpenWindow(st);
    }

    private static void OpenWindow(EditorState st)
    {
        CloseWindow();
        lock (Lock) _editor = st;
        if (!Ui.Available) return;
        using var kiln = MapRuntime.AsKiln();
        using var noModFlow = ModAttribution.WithoutModFlow();
#pragma warning disable KILNX033 // Kiln's own overlay window over the map
        var title = st.IsEdit ? KilnText.T("map_pins.title_edit") : KilnText.T("map_pins.title_place");
        var w = Ui.Window(title + "###kiln-custom-pin",
            ui => DrawEditor(ui, st), new UiWindowOptions
            {
                TitleBar = true,
                AutoResize = true,
                Interactive = true,
                StartOpen = true,
                Backdrop = false,
            });
#pragma warning restore KILNX033
        lock (Lock)
        {
            if (!ReferenceEquals(_editor, st))
            {
                w.Dispose();
                return;
            }
            _window = w;
        }
    }

    internal static void CloseWindow()
    {
        UiWindow? w;
        lock (Lock)
        {
            if (_editor is { } e) e.Closing = true;
            _editor = null;
            w = _window;
            _window = null;
        }
        if (w is null) return;
        try { w.Dispose(); } catch { /* overlay down */ }
    }

    internal static void Step()
    {
        bool close;
        lock (Lock) close = _editor is { } e && (e.Closing || (_window is { } w && !w.Open));
        if (close || (IsEditorOpen && (!Map.IsOpen || !MapCustomPinStore.HasActiveCharacter))) CloseWindow();
    }

    // ---- Overlay render pass: draw custom PNG pin icons on the open map ----

    internal static void Draw(RenderFrameEvent frame)
    {
        var pins = MapCustomPinStore.SnapshotPins();
        if (pins.Length == 0 || !MapCustomPinStore.HasActiveCharacter) return;
        var view = MapRuntime.CurrentView();
        if (view is null) return;

        var rawSize = IconSizeUnits * view.PixelsPerUnit;
        var size = float.IsFinite(rawSize) ? Math.Clamp(rawSize, 4f, 256f) : IconSizeUnits;
        var cursor = ClientArea.Cursor();
        MapCustomPin? hovered = null;
        var hoveredHasNativeTooltip = false;
        var bestHover = MapRuntime.HitRadiusUnits * view.PixelsPerUnit;

        foreach (var pin in pins)
        {
            if (!view.IsVisible(pin.Position)) continue;
            var at = view.WorldToScreen(pin.Position);
            if (!float.IsFinite(at.X) || !float.IsFinite(at.Y)) continue;

            var kindEntry = MapCustomPinStore.FindKindEntrySnapshot(pin.ModId, pin.KindId);
            var drawsCustomPng = kindEntry is { PngBytes: not null, ImageFailed: false };
            if (drawsCustomPng)
            {
                var img = EnsureImage(kindEntry!);
                if (img is not null)
                {
                    var tint = pin.Color;
                    frame.Draw.ImageCentered(img, at.X, at.Y, size, size, tint);
                }
                else
                {
                    DrawFallbackDot(frame, at, size * 0.35f, pin.Color);
                }
            }

            if (cursor is { } ptr)
            {
                var d = Vector2.Distance(at, ptr);
                if (float.IsFinite(d) && d <= bestHover)
                {
                    bestHover = d;
                    hovered = pin;
                    hoveredHasNativeTooltip = !drawsCustomPng && kindEntry is not null && Capabilities.Is("markers.map_text");
                }
            }
        }

        if (hovered is not null && !hoveredHasNativeTooltip && cursor is { } tipAt)
        {
            var kindLoaded = MapCustomPinStore.FindKindEntrySnapshot(hovered.ModId, hovered.KindId) is not null;
            var label = string.IsNullOrWhiteSpace(hovered.Note)
                ? hovered.KindDisplayName
                : $"{hovered.KindDisplayName}: {hovered.Note}";
            if (!kindLoaded) label += " " + KilnText.T("map_pins.mod_missing_short");
            frame.Draw.Text(tipAt.X + 14 * frame.Scale, tipAt.Y - 12 * frame.Scale, label, Color.White, 15 * frame.Scale);
        }
    }

    /// <summary>Tests: loads an icon instead of kiln.ui.</summary>
    internal static Func<byte[], UiImage?>? LoadOverride;

    internal static UiImage? EnsureImage(MapCustomPinStore.KindEntry entry)
    {
        if (entry.LoadedImage is { Handle: not 0 } img) return img;
        if (entry.ImageFailed || entry.PngBytes is null || (LoadOverride is null && !Ui.Available)) return null;
        using var kiln = MapRuntime.AsKiln();
        using var noModFlow = ModAttribution.WithoutModFlow();
        var loaded = LoadOverride is { } load ? load(entry.PngBytes) : Ui.LoadImage(entry.PngBytes);
        if (loaded is null)
        {
            entry.ImageFailed = true;
            MapCalls.Log(LogLevel.Warn, $"custom pins: icon PNG for '{entry.Info.FullId}' could not be loaded; falling back to game icon");
            MapCustomPinStore.MarkMarkersDirty();
        }
        else
        {
            // the kind went while it loaded (its removal sets Live before it frees the image, under the entry's lock): free it
            lock (entry)
            {
                if (entry.Live)
                {
                    entry.LoadedImage = loaded;
                    return loaded;
                }
            }
            try { loaded.Dispose(); } catch { /* overlay already down */ }
            return null;
        }
        return loaded;
    }

    private static void DrawFallbackDot(RenderFrameEvent frame, Vector2 at, float r, Color color)
    {
        frame.Draw.FillCircle(at.X, at.Y, r + 1.5f, new Color(0, 0, 0, 190));
        frame.Draw.FillCircle(at.X, at.Y, r, color);
    }

    // ---- Small Kiln edit/remove window (render thread) ----

    private static void DrawEditor(UiDraw ui, EditorState st)
    {
        if (st.Closing || !MapCustomPinStore.HasActiveCharacter)
        {
            st.Closing = true;
            return;
        }
        var kindEntry = st.Kind is { } k ? MapCustomPinStore.FindKindEntrySnapshot(k.ModId, k.Id) : null;
        if (kindEntry is not null && EnsureImage(kindEntry) is { } img)
        {
            ui.Image(img, 24 * ui.Scale, 24 * ui.Scale);
            ui.SameLine();
        }
        ui.Text(st.KindDisplayName);
        if (!st.ModLoaded) ui.TextDisabled(KilnText.T("map_pins.mod_missing"));
        ui.TextDisabled(KilnText.T("map_pins.position",
            ("x", st.Position.X.ToString("F0", CultureInfo.InvariantCulture)),
            ("z", st.Position.Z.ToString("F0", CultureInfo.InvariantCulture))));
        ui.Separator();

        var note = st.Note;
        if (ui.InputText(KilnText.T("map_pins.note") + "##kiln-pin-note", ref note, MapCustomPins.MaxNoteBytes)) st.Note = note;

        ui.Text(KilnText.T("map_pins.colour"));
        for (var i = 0; i < Palette.Length; i++)
        {
            if (i > 0 && i != 4) ui.SameLine();
            var (key, color) = Palette[i];
            var name = KilnText.T("map_pins.color." + key);
            var selected = st.Color == color;
            if (ui.Button((selected ? $"[{name}]" : name) + $"##kiln-pin-c{i}")) st.Color = color;
        }

        var compass = st.ShowOnCompass;
        if (ui.Checkbox(KilnText.T("map_pins.compass") + "##kiln-pin-compass", ref compass)) st.ShowOnCompass = compass;
        var world = st.ShowInWorld;
        if (ui.Checkbox(KilnText.T("map_pins.world") + "##kiln-pin-world", ref world)) st.ShowInWorld = world;

        ui.Separator();
        if (ui.Button(KilnText.T("map_pins.save") + "##kiln-pin-save"))
        {
            st.Closing = true;
            var snap = (st.IsEdit, st.PinId, st.Kind, st.Position, st.Note, st.Color, st.ShowOnCompass, st.ShowInWorld);
            MapRuntime.Transport.PostClient(() =>
            {
                CloseWindow();
                if (MapCustomPinStore.EnsureActiveCharacter() is null) return;
                if (snap.IsEdit && snap.PinId is not null)
                    MapCustomPins.Update(snap.PinId, snap.Note, snap.Color, null, snap.ShowOnCompass, snap.ShowInWorld);
                else if (snap.Kind is not null)
                    MapCustomPins.Place(snap.Kind, snap.Position, snap.Note, snap.Color, snap.ShowOnCompass, snap.ShowInWorld);
            });
            return;
        }
        if (st.IsEdit && st.PinId is { } removeId)
        {
            ui.SameLine();
            if (ui.Button(KilnText.T("map_pins.remove") + "##kiln-pin-remove"))
            {
                st.Closing = true;
                MapRuntime.Transport.PostClient(() =>
                {
                    CloseWindow();
                    if (MapCustomPinStore.EnsureActiveCharacter() is null) return;
                    MapCustomPins.Remove(removeId);
                });
                return;
            }
        }
        ui.SameLine();
        if (ui.Button(KilnText.T("map_pins.cancel") + "##kiln-pin-cancel"))
        {
            st.Closing = true;
            MapRuntime.Transport.PostClient(CloseWindow);
        }
    }

    internal static void ResetForTests()
    {
        lock (Lock)
        {
            _editor = null;
            _window = null;
        }
    }
}
