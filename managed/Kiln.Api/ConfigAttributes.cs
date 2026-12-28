// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>Where a config applies (Forge's <c>ModConfig.Type</c>). The kind picks the file name:
/// Common <c>&lt;configDir&gt;/&lt;modid&gt;.json</c> (configDir: kiln/config or the profile's), Server <c>&lt;modid&gt;-server.json</c>, Client
/// <c>&lt;modid&gt;-client.json</c>.</summary>
public enum ConfigKind
{
    /// <summary>Read by the mod wherever it runs.</summary>
    Common = 0,
    /// <summary>Server rules; entries marked <see cref="SyncedAttribute"/> are meant to be sent to clients.</summary>
    Server = 1,
    /// <summary>A player's own preferences (written on a server too, unused there).</summary>
    Client = 2,
}

/// <summary>Text written above a config entry or section (several lines: use \n). Also the description of a
/// command argument.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Class | AttributeTargets.Parameter)]
public sealed class CommentAttribute(string text) : Attribute
{
    /// <summary>The text; several lines separated by <c>\n</c>.</summary>
    public string Text { get; } = text;
}

/// <summary>What <see cref="CommentAttribute"/> said on this entry of one of Kiln's own configs in an earlier release, as it
/// was: a file that still holds it gets the current text instead of keeping it as an admin's comment (also where there is no
/// schema snapshot to tell by).</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field, AllowMultiple = true)]
internal sealed class EarlierCommentAttribute(string text) : Attribute
{
    public string Text { get; } = text;
}

/// <summary>The default this entry of one of Kiln's own configs had in an earlier release, and what
/// <see cref="CommentAttribute"/> said above it then. A file in which the entry still stands exactly as that release wrote it
/// (that comment and that value, nothing of an admin's) gets today's default, once: from then on today's comment stands there,
/// so the same value set by hand stays. For an entry without a <see cref="RangeAttribute"/> or options that changed since.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field, AllowMultiple = true)]
internal sealed class EarlierDefaultAttribute(object value, string comment) : Attribute
{
    public object Value { get; } = value;
    public string Comment { get; } = comment;
}

/// <summary>Allowed range of a number (config entry, command argument). Config values outside are clamped with a
/// warning; command arguments outside are refused. For <see cref="TimeSpan"/> the bounds are seconds. A side marked
/// soft (<see cref="SoftMin"/>, <see cref="SoftMax"/>) only ends the config slider: values past it are allowed.</summary>
/// <example>A cost multiplier whose slider runs from 0 to 1 in steps of 0.1, where a player may still type 2 or 3 (or
/// write it in the file); below 0 stays refused:
/// <code>
/// [Range(0, 1, 0.1, SoftMax = true)] public double CostMultiplier { get; set; } = 1;
/// </code></example>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Parameter)]
public sealed class RangeAttribute(double min, double max) : Attribute
{
    /// <summary>A range whose config slider moves in steps of <paramref name="step"/> from <paramref name="min"/>
    /// (<c>min</c>, <c>min + step</c>, <c>min + 2 * step</c>, ... up to <c>max</c>). The step is editor metadata only:
    /// typed values, values in the file, server values and command arguments keep the plain bounds check, and a saved
    /// value off the grid is never rounded. A step that is not a positive finite number, is larger than
    /// <c>max - min</c>, or is not whole for a whole-number entry is ignored (the slider moves as without one).</summary>
    public RangeAttribute(double min, double max, double step) : this(min, max) => Step = step;

    /// <summary>The lowest allowed value (for a <see cref="TimeSpan"/>, in seconds).</summary>
    public double Min { get; } = min;
    /// <summary>The highest allowed value (for a <see cref="TimeSpan"/>, in seconds).</summary>
    public double Max { get; } = max;
    /// <summary>The slider step given to the three-argument constructor, as given; null for <c>[Range(min, max)]</c>.
    /// Config entries carry it on as <see cref="ConfigEntry.Step"/> only when it suits the entry.</summary>
    public double? Step { get; }

    /// <summary>The low end is soft (mod API 0.2.26): the config slider stops at <see cref="Min"/>, but a value below
    /// it, typed into the number field, read from the file, set with <see cref="ConfigFile.TrySet"/> or sent by a
    /// server, is kept as it is (no refusal, no clamp, no warning). Only the number's own type still bounds it (an
    /// <c>int</c> entry stays an int). A command argument has no low bound then. Default false: the bound is
    /// enforced.</summary>
    public bool SoftMin { get; set; }

    /// <summary>The high end is soft (mod API 0.2.26): the config slider stops at <see cref="Max"/>, but a value above
    /// it is kept as it is, wherever it comes from; see <see cref="SoftMin"/>. <c>[Range(0, 1, 0.1, SoftMax = true)]</c>:
    /// a slider from 0 to 1 in steps of 0.1, a typed 2 or 3 allowed, a typed -1 still refused.</summary>
    public bool SoftMax { get; set; }

    /// <summary>The unit of a number entry, written after its value wherever Kiln's settings form shows it ("m" shows
    /// 180 m, "%" shows 85%): the slider, the value, the default, the range and the step (<see cref="ConfigEntry.Unit"/>).
    /// Display only: the file keeps the plain number and its comment lines do not change. Only "int" and "float" config
    /// entries carry it; a blank unit, one longer than 12 characters or one with a control character is ignored (a warning
    /// in the mod's log names the entry). Command arguments ignore it. Since 0.2.0-dev.32.2 (mod API 0.2.35).</summary>
    /// <example><c>[Range(40, 240, 10, Unit = "m")] public int TrackingRadius { get; set; } = 160;</c></example>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX033", UrlFormat = "https://github.com/Kiln-Team/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx033")]
    public string? Unit { get; set; }
}

/// <summary>Kiln's settings form shows this option of an enum config entry as a colour swatch. When every option of the
/// enum has one, the setting is a row of swatches (the chosen option's name under the setting's name) instead of a
/// drop-down. Display only: the file keeps the option's name. A colour that is not <c>#RRGGBB</c> is ignored (a warning in
/// the mod's log names the entry and the option), and the setting stays a drop-down. Since 0.2.0-dev.32.2 (mod API
/// 0.2.35).</summary>
/// <example><code>
/// public enum CompassColour { [Swatch("#F5C558")] Gold, [Swatch("#93CDDB")] Frost, [Swatch("#BE9CDB")] Heather }
/// </code></example>
/// <param name="color">The colour, <c>#RRGGBB</c> (hex digits in either case).</param>
[AttributeUsage(AttributeTargets.Field)]
[System.Diagnostics.CodeAnalysis.Experimental("KILNX033", UrlFormat = "https://github.com/Kiln-Team/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx033")]
public sealed class SwatchAttribute(string color) : Attribute
{
    /// <summary>The colour as given (<c>#RRGGBB</c>).</summary>
    public string Color { get; } = color;
}

/// <summary>Kiln's settings form shows this option of an enum config entry as a game item in an item slot (the game's
/// icon, tinted by the item's rarity when Kiln knows it). When every option of the enum names an item Kiln knows, the
/// setting is a row of item slots (the chosen option's name under the setting's name) instead of a drop-down. Display only:
/// the file keeps the option's name. The form names such an option by its item, in the player's language (an item without a
/// known name: the option's name in words). An item Kiln does not know keeps the setting a drop-down (a warning in the log
/// names the mod, the entry and the item). Since 0.2.0-dev.32.2 (mod API 0.2.35).</summary>
/// <example><code>
/// public enum Offering { [ItemIcon("Material_T1_Flame_Essence_Spark")] Spark, [ItemIcon(GameItems.Material_T1_Resin)] Resin }
/// </code></example>
/// <param name="item">The item: its debug name in any case (<c>"Material_T1_Resin"</c>, or the <c>Kiln.GameIds</c> constant
/// <c>GameItems.Material_T1_Resin</c>) or its id (<c>"0xf4f57bb1"</c>). A display name ("Resin") is not an item here. An item a
/// mod adds is known by its debug name only where the world's item list is loaded; name it by its id (known wherever Kiln
/// knows the item's name).</param>
[AttributeUsage(AttributeTargets.Field)]
[System.Diagnostics.CodeAnalysis.Experimental("KILNX033", UrlFormat = "https://github.com/Kiln-Team/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx033")]
public sealed class ItemIconAttribute(string item) : Attribute
{
    /// <summary>The item as given: a debug name or an id.</summary>
    public string Item { get; } = item;
}

/// <summary>The entry holds one of the game's items, or a list of them, and Kiln's settings form picks it from the game's
/// items instead of having the player type a name: the setting shows the chosen items' icons, and a press opens a page with
/// what is chosen, a search over every item and the item categories. For a <c>string</c> or <c>uint</c> entry (one item) or a
/// list or array of them (any number). A text holds the item's debug name (<c>"Material_T1_Resin"</c>; an item a mod adds: its
/// id, <c>"0x5b9329b8"</c>), a number its id (<c>ItemId.Value</c>). An empty text or 0 is no item, and the player can go back to
/// it when that is the entry's default. Texts no item has stay in a list until the player removes them. Display only: the
/// file, its comments and the schema snapshot are the same as without it, and it checks no value your mod reads. On an entry
/// of another type, or a <c>uint</c> with a <see cref="RangeAttribute"/>, it is ignored (a warning in the mod's log names the
/// entry). Since 0.2.0-dev.33.42 (mod API 0.2.82).</summary>
/// <example><code>
/// [Comment("Never picked up."), ItemPicker]
/// public List&lt;string&gt; Skip { get; set; } = ["Material_T1_Twigs"];
///
/// [Comment("The bait the trap uses."), ItemPicker("Materials", "Consumables")]
/// public uint Bait { get; set; }                     // 0: none
/// </code></example>
/// <param name="categories">The item categories the picker offers, by <c>Kiln.ItemCategory</c>'s names in any case
/// (<c>"Materials"</c>); none: every item. A name Kiln does not know is ignored (a warning in the log names the entry).</param>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
public sealed class ItemPickerAttribute(params string[] categories) : Attribute
{
    /// <summary>The item categories the picker offers, as given; empty: every item.</summary>
    public IReadOnlyList<string> Categories { get; } = categories is { Length: > 0 } ? [.. categories] : [];
}

/// <summary>The setting appears while another setting of the same class has a certain value. Otherwise the form hides it.
/// <see cref="Greyed"/> keeps the row visible with a short hint ("Only with Motion: Fountain / Cascade").
/// On a member that is a section it counts for every setting in the section. It follows the
/// value the player sees, so it changes while they move the other setting; and it chains: a setting that needs one that is
/// itself not used is not used either. The launcher's and Kilnwarden's forms do the same.
/// <para>Display only: the file, its comments, the saved value, what your mod reads, the sync and the checks are the same as
/// without it, so your mod still decides what it does with the value. Something wrong (no such member, a list or a section, a
/// value the other setting cannot have, settings that need each other in a circle) is one warning in the mod's log, and the
/// setting shows as it would without it. A class used for several sections works in each of them. Since 0.2.0-dev.33.42 (mod API 0.2.82).</para></summary>
/// <example><code>
/// [ShowWhen(nameof(Motion), Motion.Fountain, Motion.Cascade)] public float Height { get; set; } = 3;
/// [ShowWhen(nameof(OwnLook))] public string Look { get; set; } = "";        // while OwnLook is on
/// [ShowWhen(nameof(OwnLook), Greyed = true)] public int Seed { get; set; }    // greyed while OwnLook is off
/// </code></example>
/// <param name="setting">The other setting: a member of the same class, by its C# name (<c>nameof</c>). A bool, an enum, a
/// number, a text or a duration.</param>
/// <param name="values">The values it needs, any one of them; none: <c>true</c>. A duration is written as text
/// (<c>"5m"</c>).</param>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
public sealed class ShowWhenAttribute(string setting, params object[] values) : Attribute
{
    // An explicit null as the last argument can bind to the whole params array. It is not an omitted value.
    internal bool MissingValues { get; } = values is null;

    /// <summary>The other setting's C# name, as given.</summary>
    public string Setting { get; } = setting;

    /// <summary>The values the other setting needs, any one of them, as given; empty: <c>true</c>.</summary>
    public IReadOnlyList<object> Values { get; } = values is { Length: > 0 } ? [.. values] : [];

    /// <summary>Keep an unused row visible and grey it out. Default false. A matching search, an error or a pending restart
    /// also shows a hidden row greyed out.</summary>
    public bool Greyed { get; set; }
}

/// <summary>The settings of this section start closed in Kiln's settings form: only the section's caption shows until the
/// player opens it. On a section member or the section's class; it counts for the sections inside it too. What the player
/// opened and closed stays that way until the game closes. A closed section says when it holds changed settings, a refused
/// value or a change that needs a restart, and a search opens the sections it finds something in. A form with a single section shows
/// it open. The launcher's and Kilnwarden's forms do the same. Display only. Since 0.2.0-dev.33.42 (mod API 0.2.82).</summary>
/// <example><c>[Collapsed] public FountainSettings Fountain { get; set; } = new();</c></example>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Class)]
public sealed class CollapsedAttribute : Attribute;

/// <summary>What a setting needs to be used (<see cref="ShowWhenAttribute"/>): another setting of the same config and the values
/// it may have. <see cref="ConfigEntry.ShowWhen"/> lists an entry's; <see cref="ConfigFile.IsUsed"/> answers for all of them.</summary>
/// <param name="Path">The other setting's key path in the config ("fountain.motion").</param>
/// <param name="Values">The values it needs, any one of them, of the type its <see cref="ConfigEntry.Value"/> has.</param>
/// <param name="Greyed">Keep the setting visible and grey it out while it is unused. False hides it.</param>
public sealed record ConfigCondition(string Path, IReadOnlyList<object> Values, bool Greyed)
{
    /// <summary>Whether <paramref name="value"/> is one of <see cref="Values"/>. It may be of the entry's own type or as a form
    /// holds it: an enum's option by name (any case), a number of another type or as text, a duration as text.</summary>
    public bool Holds(object? value)
    {
        for (var i = 0; i < Values.Count; i++)
            if (ConfigSchema.SameValue(Values[i], value)) return true;
        return false;
    }
}

/// <summary>Kiln's Settings inspector shows a local PNG image (or an animated frame from a PNG sprite sheet) under this
/// setting's description in Setting details. Place on a config property or field for the setting's own preview, or on an
/// enum option for a per-choice preview (an option without one inherits the setting's preview when present). Display only:
/// never written into the config file, its comments or the schema snapshot. Paths are relative to the declaring mod's content
/// folder (using <c>/</c>, ending in <c>.png</c>, no leading separator or <c>..</c>). Sprite-sheet frames are ordered
/// left-to-right, top-to-bottom (row-major) starting at <c>(0, 0)</c> with frame size in pixels and playback rate in frames
/// per second; unused cells after <see cref="FrameCount"/> on an incomplete final row are skipped. Reduced motion always
/// shows frame 0. Invalid metadata or files are ignored with a warning in the mod's log and leave the normal layout.</summary>
/// <example><code>
/// [PreviewImage("previews/region-names.png")]
/// public bool RegionNames { get; set; } = true;
///
/// [PreviewImage("previews/stacked-pins.png", 480, 270, 24, 12)]
/// public bool StackedPins { get; set; } = true;
///
/// public enum BorderStyle
/// {
///     [PreviewImage("previews/border-solid.png")] Solid,
///     [PreviewImage("previews/border-dotted.png")] Dotted,
///     None,
/// }
/// </code></example>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
[System.Diagnostics.CodeAnalysis.Experimental("KILNX033", UrlFormat = "https://github.com/Kiln-Team/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx033")]
public sealed class PreviewImageAttribute : Attribute
{
    private int _frameWidth, _frameHeight, _frameCount;
    private double _framesPerSecond;

    /// <summary>A static PNG preview image, relative to the declaring mod's folder.</summary>
    /// <param name="path">Mod-relative path to a <c>.png</c> file (for example <c>"previews/region-names.png"</c>).</param>
    public PreviewImageAttribute(string path) => Path = path;

    /// <summary>An animated PNG sprite-sheet preview, relative to the declaring mod's folder. Frames are read row-major
    /// (left-to-right, top-to-bottom) starting at <c>(0, 0)</c>.</summary>
    /// <param name="path">Mod-relative path to a <c>.png</c> sprite sheet (up to 4096×4096 px).</param>
    /// <param name="frameWidth">Width of one frame in pixels (positive).</param>
    /// <param name="frameHeight">Height of one frame in pixels (positive).</param>
    /// <param name="frameCount">Number of frames to play (positive, at most <c>columns * rows</c> available in the sheet).</param>
    /// <param name="framesPerSecond">Playback rate in frames per second (finite and positive).</param>
    public PreviewImageAttribute(string path, int frameWidth, int frameHeight, int frameCount, double framesPerSecond) : this(path)
    {
        _frameWidth = frameWidth;
        _frameHeight = frameHeight;
        _frameCount = frameCount;
        _framesPerSecond = framesPerSecond;
        HasSheet = true;
    }

    /// <summary>The mod-relative PNG path as given.</summary>
    public string Path { get; }

    /// <summary>Width of one sprite-sheet frame in pixels; 0 for a static image.</summary>
    public int FrameWidth { get => _frameWidth; set { _frameWidth = value; HasSheet = true; } }

    /// <summary>Height of one sprite-sheet frame in pixels; 0 for a static image.</summary>
    public int FrameHeight { get => _frameHeight; set { _frameHeight = value; HasSheet = true; } }

    /// <summary>Total frames in the sprite sheet; 0 for a static image.</summary>
    public int FrameCount { get => _frameCount; set { _frameCount = value; HasSheet = true; } }

    /// <summary>Playback rate in frames per second; 0 for a static image.</summary>
    public double FramesPerSecond { get => _framesPerSecond; set { _framesPerSecond = value; HasSheet = true; } }

    /// <summary>True when sprite-sheet arguments or properties were supplied.</summary>
    internal bool HasSheet { get; private set; }
}

/// <summary>Validated display metadata for a setting or choice preview image in Kiln's Settings inspector
/// (<see cref="PreviewImageAttribute"/>): a normalized mod-relative PNG path and, for sprite sheets, positive frame
/// dimensions in pixels, frame count and finite positive rate in frames per second. Display only; never persisted.</summary>
/// <param name="Path">Normalized mod-relative path to the PNG asset using <c>/</c> separators.</param>
[System.Diagnostics.CodeAnalysis.Experimental("KILNX033", UrlFormat = "https://github.com/Kiln-Team/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx033")]
public sealed record ConfigPreview(string Path)
{
    /// <summary>Width of one sprite-sheet frame in pixels; 0 for a static image.</summary>
    public int FrameWidth { get; init; }

    /// <summary>Height of one sprite-sheet frame in pixels; 0 for a static image.</summary>
    public int FrameHeight { get; init; }

    /// <summary>Number of frames in the sprite sheet (row-major, left-to-right, top-to-bottom); 0 for a static image.</summary>
    public int FrameCount { get; init; }

    /// <summary>Playback rate in frames per second; 0 for a static image.</summary>
    public double FramesPerSecond { get; init; }

    /// <summary>True when this preview describes a sprite sheet rather than a static image.</summary>
    public bool IsSpriteSheet => FrameWidth > 0 && FrameHeight > 0 && FrameCount > 0 && double.IsFinite(FramesPerSecond) && FramesPerSecond > 0;

    /// <summary>A never-null human-readable description of this preview asset, suitable for diagnostics.</summary>
    public string DisplayName
    {
        get
        {
            var file = string.IsNullOrEmpty(Path) ? "" : System.IO.Path.GetFileName(Path);
            var label = file.Length > 0 ? file : Path is { Length: > 0 } p ? p : "Preview image";
            return IsSpriteSheet
                ? $"{label} ({FrameWidth}x{FrameHeight}, {FrameCount} frames @ {FramesPerSecond.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)} fps)"
                : label;
        }
    }
}

/// <summary>A change of this entry only applies after the mod reloads (or the server restarts): a live edit is
/// written to the file and reported as pending, and the running value stays.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
public sealed class RequiresRestartAttribute : Attribute;

/// <summary>Marks an entry (or a whole section) of a server or common config that clients must know (Forge: a server
/// config synced at login). Kiln.Network's config sync sends these values to Kiln clients when they join and whenever
/// they change; on the client they replace the mod's local values while connected (read-only there) and the local
/// values come back on leave (<see cref="ConfigFile.ServerValues"/>, <see cref="ConfigChangeSource.Server"/>).
/// <see cref="ConfigFile.SyncedValuesJson"/> is what is sent. Entries of client configs are never synced.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Class)]
public sealed class SyncedAttribute : Attribute;

/// <summary>The author's hint that an entry (or a whole section or config class) is the player's own choice, such as
/// something that only changes what that player sees. Kiln shows it to a server's admin beside the entry in the
/// locked-settings pickers; it is a hint only: a server that locks settings (<c>kiln/config/locked-settings.json</c>,
/// docs/kiln/server-locked-settings.md) can still send and lock the entry. <see cref="ConfigEntry.Personal"/> and the
/// schemas' <c>personal</c> carry it. Mod API 0.2.56.</summary>
/// <param name="why">Why the entry is the player's own, in a few plain words ("only changes what you see"); null or
/// empty for none.</param>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Class)]
public sealed class PersonalAttribute(string? why = null) : Attribute
{
    /// <summary>The reason as given, trimmed; "" when there is none.</summary>
    public string Why { get; } = why?.Trim() ?? "";

    /// <summary>The server this player joins may read the entry (<see cref="ConfigFile.PlayerValue"/>): the player's game
    /// sends its value there when they join and when it changes. Nothing else leaves their PC; without this nothing does.
    /// A text entry carries what the player typed, so mark single entries, not a whole class. What arrives is the player's
    /// word: for their comfort, not for a rule.
    /// The innermost <c>[Personal]</c> counts (entry, then section, then config class). docs/kiln/config.md. Since
    /// 0.2.0-dev.33.28.</summary>
    public bool ServerReads { get; set; }
}

/// <summary>Not part of the config file.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
public sealed class ConfigIgnoreAttribute : Attribute;

/// <summary>The JSON key of an entry (default: the member name in camelCase).</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
public sealed class ConfigKeyAttribute(string key) : Attribute
{
    /// <summary>The JSON key.</summary>
    public string Key { get; } = key;
}
