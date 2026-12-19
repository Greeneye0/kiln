// SPDX-License-Identifier: MIT
// Public types and events for CharacterEditor (KILNX037, 0.2.0-dev.33.18).
using System.Diagnostics.CodeAnalysis;

namespace Kiln;

/// <summary>Which customization screen is open on this client (<see cref="CharacterEditor.CurrentMode"/>). Since
/// 0.2.0-dev.33.18 (experimental).</summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public enum CharacterEditorMode
{
    /// <summary>Neither the character creator nor the barber is open.</summary>
    None = 0,

    /// <summary>The in-game barber (ingame customization menu) is open.</summary>
    Barber = 1,

    /// <summary>The main-menu character creator is open.</summary>
    Creation = 2,
}

/// <summary>Which editor screens show a mod's native tab (<see cref="EditorTab.Modes"/>). Since 0.2.0-dev.33.18
/// (experimental).</summary>
[Flags]
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public enum CharacterEditorShow
{
    /// <summary>Show in the main-menu character creator.</summary>
    Creation = 1,

    /// <summary>Show in the in-game barber.</summary>
    Barber = 2,

    /// <summary>Show in both the character creator and the in-game barber.</summary>
    Both = Creation | Barber,
}

/// <summary>Camera framing the preview uses when the player switches to a mod's native tab. Since 0.2.0-dev.33.18
/// (experimental).</summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public enum CharacterEditorCamera
{
    /// <summary>Keep the game's default framing (full body).</summary>
    Default = 0,

    /// <summary>Frame the full character body.</summary>
    FullBody = 1,

    /// <summary>Frame the head (hair and beard view).</summary>
    Head = 2,

    /// <summary>Close-up on the face and eyes.</summary>
    Eyes = 3,
}

/// <summary>Built-in tab bar icon reused from one of the game's customization tabs (also used as fallback while a custom
/// <see cref="EditorTab.IconImage"/> uploads). Since 0.2.0-dev.33.18 (experimental).</summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public enum CharacterEditorTabIcon
{
    /// <summary>Body / preset tab icon.</summary>
    Body = 0,
    /// <summary>Skin colour tab icon.</summary>
    Skin = 1,
    /// <summary>Hairstyle tab icon.</summary>
    Hair = 2,
    /// <summary>Hair colour tab icon.</summary>
    HairColor = 3,
    /// <summary>Beard style tab icon.</summary>
    Beard = 4,
    /// <summary>Beard colour tab icon.</summary>
    BeardColor = 5,
    /// <summary>Eye colour tab icon.</summary>
    Eyes = 6,
    /// <summary>Eyebrow colour tab icon.</summary>
    EyeBrows = 7,
    /// <summary>Voice pack tab icon.</summary>
    Voice = 8,
    /// <summary>Name tab icon.</summary>
    Name = 9,
}

/// <summary>An RGBA8 bitmap drawn on a tile (<see cref="EditorTile.Image"/>) or custom tab button
/// (<see cref="EditorTab.IconImage"/>) inside the native character editor. Immutable. Since 0.2.0-dev.33.18
/// (experimental).</summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public sealed class EditorImage
{
    private readonly byte[] _rgba8;

    private EditorImage(int width, int height, byte[] rgba8, ulong contentKey)
    {
        Width = width;
        Height = height;
        _rgba8 = rgba8;
        ContentKey = contentKey;
    }

    /// <summary>Image width in pixels (1..1024).</summary>
    public int Width { get; }

    /// <summary>Image height in pixels (1..1024).</summary>
    public int Height { get; }

    /// <summary>Tightly packed RGBA8 pixel bytes (<c>Width * Height * 4</c> bytes).</summary>
    public ReadOnlyMemory<byte> Rgba8 => _rgba8;

    /// <summary>Deterministic 64-bit content hash used as the native image upload key.</summary>
    internal ulong ContentKey { get; }

    /// <summary>Short description, never empty.</summary>
    public string DisplayName => $"EditorImage {Width}x{Height}";

    /// <summary>Creates an <see cref="EditorImage"/> by copying tightly packed RGBA8 pixels.</summary>
    public static EditorImage FromRgba(int width, int height, ReadOnlySpan<byte> rgba8)
    {
        if (width <= 0 || width > 1024) throw new ArgumentOutOfRangeException(nameof(width), "width must be 1..1024");
        if (height <= 0 || height > 1024) throw new ArgumentOutOfRangeException(nameof(height), "height must be 1..1024");
        var need = checked(width * height * 4);
        if (rgba8.Length < need)
            throw new ArgumentException($"rgba8 must be at least {need} bytes for {width}x{height}", nameof(rgba8));
        var copy = rgba8[..need].ToArray();
        return new EditorImage(width, height, copy, HashPixels(width, height, copy));
    }

    /// <summary>Creates a solid-colour <see cref="EditorImage"/>.</summary>
    public static EditorImage FromSolid(int width, int height, Color color)
    {
        if (width <= 0 || width > 1024) throw new ArgumentOutOfRangeException(nameof(width), "width must be 1..1024");
        if (height <= 0 || height > 1024) throw new ArgumentOutOfRangeException(nameof(height), "height must be 1..1024");
        var bytes = new byte[checked(width * height * 4)];
        var rgba = color.Rgba;
        var r = (byte)((rgba >> 24) & 0xff);
        var g = (byte)((rgba >> 16) & 0xff);
        var b = (byte)((rgba >> 8) & 0xff);
        var a = (byte)(rgba & 0xff);
        for (var i = 0; i < bytes.Length; i += 4)
        {
            bytes[i] = r;
            bytes[i + 1] = g;
            bytes[i + 2] = b;
            bytes[i + 3] = a;
        }
        return new EditorImage(width, height, bytes, HashPixels(width, height, bytes));
    }

    private static ulong HashPixels(int w, int h, byte[] px)
    {
        var hash = 0xcbf29ce484222325ul;
        hash = (hash ^ (uint)w) * 0x100000001b3ul;
        hash = (hash ^ (uint)h) * 0x100000001b3ul;
        for (var i = 0; i < px.Length; i++)
            hash = (hash ^ px[i]) * 0x100000001b3ul;
        return hash == 0 ? 1ul : hash;
    }

    /// <summary>Returns <see cref="DisplayName"/>.</summary>
    public override string ToString() => DisplayName;
}

/// <summary>One colour swatch inside an <see cref="EditorSwatchesRow"/>. Since 0.2.0-dev.33.18 (experimental).</summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public sealed record EditorSwatch(Color Color, string? Label = null)
{
    /// <summary>Short description, never empty.</summary>
    public string DisplayName => string.IsNullOrWhiteSpace(Label) ? Color.ToString() : Label;
}

/// <summary>One visual tile inside an <see cref="EditorTilesRow"/>. Draws <see cref="Image"/> when supplied and ready,
/// otherwise fills with <see cref="Color"/> (or a neutral tile plate), with optional <see cref="Label"/>. Since
/// 0.2.0-dev.33.18 (experimental).</summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public sealed record EditorTile(string Label, Color? Color = null, EditorImage? Image = null)
{
    /// <summary>Short description, never empty.</summary>
    public string DisplayName => string.IsNullOrWhiteSpace(Label) ? (Image?.DisplayName ?? Color?.ToString() ?? "Tile") : Label;
}

/// <summary>Base class for native rows drawn inside an <see cref="EditorTab"/>. Since 0.2.0-dev.33.18 (experimental).</summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public abstract record EditorRow(string Id, string Label, bool Disabled = false)
{
    /// <summary>Short description, never empty.</summary>
    public string DisplayName => string.IsNullOrWhiteSpace(Label) ? (string.IsNullOrWhiteSpace(Id) ? GetType().Name : Id) : Label;
}

/// <summary>A native text header or informational label row. Since 0.2.0-dev.33.18 (experimental).</summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public sealed record EditorLabelRow(string Id, string Text, Color? Color = null, bool Small = false)
    : EditorRow(Id, Text, Disabled: false);

/// <summary>A grid of clickable colour swatches drawn with native UI rectangles; <c>Columns</c> is clamped to 1..16. Since
/// 0.2.0-dev.33.18 (experimental).</summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public sealed record EditorSwatchesRow(
    string Id,
    string Label,
    IReadOnlyList<EditorSwatch> Swatches,
    int SelectedIndex = -1,
    int Columns = 8,
    Action<int>? OnSelect = null,
    bool Disabled = false) : EditorRow(Id, Label, Disabled);

/// <summary>A grid of clickable visual tiles (optional RGBA image, colour fallback, and caption); <c>Columns</c> is
/// clamped to 1..10 and <c>TileAspect</c> (tile height, 1 = 72 px) to 0.4..2.5. Since 0.2.0-dev.33.18 (experimental).</summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public sealed record EditorTilesRow(
    string Id,
    string Label,
    IReadOnlyList<EditorTile> Tiles,
    int SelectedIndex = -1,
    int Columns = 4,
    float TileAspect = 1.0f,
    Action<int>? OnSelect = null,
    bool Disabled = false) : EditorRow(Id, Label, Disabled);

/// <summary>A native stepped/segmented slider row with decrement/increment buttons and clickable track segments. Since
/// 0.2.0-dev.33.18 (experimental).</summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public sealed record EditorSliderRow(
    string Id,
    string Label,
    float Min,
    float Max,
    float Value,
    float Step = 0f,
    Color? Color = null,
    Action<float>? OnChange = null,
    bool Disabled = false) : EditorRow(Id, Label, Disabled);

/// <summary>A native boolean toggle row (ON/OFF button beside its label). Since 0.2.0-dev.33.18 (experimental).</summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public sealed record EditorToggleRow(
    string Id,
    string Label,
    bool Checked,
    Action<bool>? OnToggle = null,
    bool Disabled = false) : EditorRow(Id, Label, Disabled);

/// <summary>A clickable native action button row. Since 0.2.0-dev.33.18 (experimental).</summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public sealed record EditorButtonRow(
    string Id,
    string Label,
    Action? OnClick = null,
    Color? Color = null,
    bool Disabled = false) : EditorRow(Id, Label, Disabled);

/// <summary>A native customization tab added to the game's character creator and/or barber tab bar. Since 0.2.0-dev.33.18
/// (experimental).</summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public sealed record EditorTab(
    string Id,
    string Title,
    IReadOnlyList<EditorRow> Rows,
    CharacterEditorShow Modes = CharacterEditorShow.Both,
    int Order = 0,
    CharacterEditorTabIcon Icon = CharacterEditorTabIcon.Body,
    EditorImage? IconImage = null,
    CharacterEditorCamera Camera = CharacterEditorCamera.Default)
{
    /// <summary>Short description, never empty.</summary>
    public string DisplayName => string.IsNullOrWhiteSpace(Title) ? (string.IsNullOrWhiteSpace(Id) ? "Tab" : Id) : Title;
}

/// <summary>Raised on the client when the character creator or the in-game barber opens. Since 0.2.0-dev.33.18
/// (experimental).</summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public sealed class CharacterEditorOpenedEvent : KilnEvent
{
    internal CharacterEditorOpenedEvent(CharacterEditorMode mode, CharacterKey character, string name, CharacterLook look)
    {
        Mode = mode;
        Character = character;
        Name = name;
        Look = look;
    }

    /// <summary>Which customization screen opened (<see cref="CharacterEditorMode.Creation"/> or
    /// <see cref="CharacterEditorMode.Barber"/>).</summary>
    public CharacterEditorMode Mode { get; }

    /// <summary>The new character's identity in <see cref="CharacterEditorMode.Creation"/>, or
    /// <see cref="CharacterKey.None"/> in the barber.</summary>
    public CharacterKey Character { get; }

    /// <summary>The initial name in <see cref="CharacterEditorMode.Creation"/>, or empty in the barber.</summary>
    public string Name { get; }

    /// <summary>The initial character look when the editor opened.</summary>
    public CharacterLook Look { get; }

    /// <summary>Short description, never empty.</summary>
    public string DisplayName => $"{Mode} opened: {Look.DisplayName}";
}

/// <summary>Raised on the client when the character creator or the in-game barber closes (either finished/applied or
/// cancelled). Any draft preview set via <see cref="CharacterEditor.SetPreview(CharacterLook?)"/> is already cleared when
/// this event runs. Does not duplicate <see cref="CharacterLookChangingEvent"/> or <see cref="CharacterLookChangedEvent"/>.
/// Since 0.2.0-dev.33.18 (experimental).</summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public sealed class CharacterEditorFinishedEvent : KilnEvent
{
    internal CharacterEditorFinishedEvent(CharacterEditorMode mode, bool applied, CharacterKey character, string name, CharacterLook look)
    {
        Mode = mode;
        Applied = applied;
        Character = character;
        Name = name;
        Look = look;
    }

    /// <summary>Which customization screen closed.</summary>
    public CharacterEditorMode Mode { get; }

    /// <summary>True when the player created the character (Creator) or clicked Apply (Barber); false when cancelled or
    /// closed without applying.</summary>
    public bool Applied { get; }

    /// <summary>The created/cancelled character's identity in <see cref="CharacterEditorMode.Creation"/>, or
    /// <see cref="CharacterKey.None"/> in the barber.</summary>
    public CharacterKey Character { get; }

    /// <summary>The chosen character name in <see cref="CharacterEditorMode.Creation"/>, or empty in the barber.</summary>
    public string Name { get; }

    /// <summary>The character's look at the moment the screen closed (including any staged mod look overlay).</summary>
    public CharacterLook Look { get; }

    /// <summary>Short description, never empty.</summary>
    public string DisplayName => $"{Mode} {(Applied ? "finished" : "cancelled")}: {Look.DisplayName}";
}

/// <summary>Raised on the client when the player switches tabs inside the character creator or barber. Since 0.2.0-dev.33.18
/// (experimental).</summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public sealed class CharacterEditorTabChangedEvent : KilnEvent
{
    internal CharacterEditorTabChangedEvent(CharacterEditorMode mode, int tabIndex, string? tabId)
    {
        Mode = mode;
        TabIndex = tabIndex;
        TabId = tabId;
    }

    /// <summary>Which customization screen is open.</summary>
    public CharacterEditorMode Mode { get; }

    /// <summary>Zero-based tab index (0..9 for vanilla tabs, 10+ for mod tabs).</summary>
    public int TabIndex { get; }

    /// <summary>The mod's <see cref="EditorTab.Id"/> when a custom tab is active; null for vanilla tabs.</summary>
    public string? TabId { get; }

    /// <summary>Short description, never empty.</summary>
    public string DisplayName => TabId is not null ? $"{Mode} tab '{TabId}'" : $"{Mode} tab #{TabIndex}";
}
