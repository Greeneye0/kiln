// SPDX-License-Identifier: MIT
// Client floating damage numbers (kiln#217, kiln#243): per-number and hit-label text/colour/hide interception,
// global hide toggles, and per-frame live snapshot tracking (screen position, age, alpha, scale, metadata). Backed by
// kiln-core's kiln.ui.damagenumbers v2 (native/core/abi/services/kiln_ui_damagenumbers.h).
using System.Collections.Concurrent;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

/// <summary>Floating hit-modifier label drawn alongside a damage number or above a target's health bar.</summary>
public enum DamageLabel
{
    /// <summary>"Critical" label (shown when <see cref="HitFlags.Crit"/> is set).</summary>
    Critical = 0,

    /// <summary>"Effective" label (shown when <see cref="HitFlags.Weakspot"/> is set).</summary>
    Effective = 1,

    /// <summary>"Backstab Damage" label (shown when <see cref="HitFlags.Backstab"/> is set).</summary>
    Backstab = 2,

    /// <summary>"Skillshot" label (shown when <see cref="HitFlags.SkillShot"/> is set).</summary>
    SkillShot = 3,

    /// <summary>"Resisted" label (shown when <see cref="HitFlags.Resistance"/> is set).</summary>
    Resisted = 4,
}

/// <summary>One floating damage number (or health resource-change number) about to be laid out and drawn on this
/// client (<see cref="Ui.DamageNumbers.Subscribe"/>). Edit <see cref="Text"/>, <see cref="Color"/>, <see cref="Hide"/>,
/// <see cref="HideLabels"/>, or individual labels via <see cref="HideLabel"/>, <see cref="SetLabelText"/> and
/// <see cref="SetLabelColor"/> inside the handler before it returns. Since 0.2.0-dev.32.29.</summary>
public sealed class DamageNumberEvent
{
    private string _text;
    internal bool TextEdited { get; private set; }
    internal bool ColorEdited { get; private set; }
    internal bool HideEdited { get; private set; }
    internal bool HideLabelsEdited { get; private set; }
    internal uint LabelHideEditedMask { get; private set; }
    internal uint LabelHideMask { get; private set; }
    internal uint LabelTextEditedMask { get; private set; }
    internal uint LabelTextMask { get; private set; }
    internal uint LabelColorEditedMask { get; private set; }
    internal uint LabelColorMask { get; private set; }
    private Color? _color;
    private bool _hide;
    private bool _hideLabels;
    private readonly string?[] _labelTexts = new string?[DamageNumbersNative.LabelCount];
    private readonly Color?[] _labelColors = new Color?[DamageNumbersNative.LabelCount];

    internal DamageNumberEvent(
        ulong id,
        ulong gameInstanceId,
        EntityId target,
        EntityId part,
        EntityId attacker,
        EntityId source,
        uint impactId,
        uint amount,
        int healthChange,
        HitFlags flags,
        ushort damageTypes,
        uint weaponCategory,
        byte attackCategory,
        HitReaction reaction,
        WorldPosition worldPosition,
        string originalText,
        bool isImmune,
        bool isResourceChange)
    {
        Id = id;
        GameInstanceId = gameInstanceId;
        Target = target;
        Part = part;
        Attacker = attacker;
        Source = source;
        ImpactId = impactId;
        Amount = amount;
        HealthChange = healthChange;
        Flags = flags;
        DamageTypes = damageTypes;
        WeaponCategory = weaponCategory;
        AttackCategory = attackCategory;
        Reaction = reaction;
        WorldPosition = worldPosition;
        OriginalText = originalText ?? "";
        _text = OriginalText;
        IsImmune = isImmune;
        IsResourceChange = isResourceChange;
    }

    /// <summary>Stable per-number identifier across frames of this number's lifetime (never 0).</summary>
    public ulong Id { get; }

    /// <summary>The game's monotonic hit-number identifier, or 0 when <see cref="IsResourceChange"/> is true.</summary>
    public ulong GameInstanceId { get; }

    /// <summary>Root target entity whose health changed (or hit target when no root target exists).</summary>
    public EntityId Target { get; }

    /// <summary>Entity hit directly (weakspot or body part; equals <see cref="Target"/> otherwise).</summary>
    public EntityId Part { get; }

    /// <summary>Root attacker entity (<see cref="EntityId.None"/> if unknown or resource change).</summary>
    public EntityId Attacker { get; }

    /// <summary>Direct source entity: weapon, projectile, spell or attacker.</summary>
    public EntityId Source { get; }

    /// <summary>The engine's <c>keen::impact::ImpactId</c> (0 when unknown or resource change).</summary>
    public uint ImpactId { get; }

    /// <summary>Absolute displayed magnitude (<c>|HealthChange|</c>).</summary>
    public uint Amount { get; }

    /// <summary>Signed health delta from the game's hit event (negative for damage, positive for healing).</summary>
    public int HealthChange { get; }

    /// <summary>Hit flags (<c>keen::ecs::HitEventFlags</c>).</summary>
    public HitFlags Flags { get; }

    /// <summary>Bitmask of <see cref="DamageType"/> bits (<c>1 &lt;&lt; (int)type</c>).</summary>
    public ushort DamageTypes { get; }

    /// <summary>Whether <paramref name="type"/> is set in <see cref="DamageTypes"/>.</summary>
    public bool HasDamageType(DamageType type) => (uint)type < 16u && (DamageTypes & (1u << (int)type)) != 0;

    /// <summary>The engine's <c>keen::WeaponCategoryId</c> (0 when unknown or resource change).</summary>
    public uint WeaponCategory { get; }

    /// <summary>The engine's <c>keen::impact::AttackCategoryMask</c>.</summary>
    public byte AttackCategory { get; }

    /// <summary>Hit reaction strength from the hit event.</summary>
    public HitReaction Reaction { get; }

    /// <summary>World position of the hit in metres (<c>default</c> when <see cref="IsResourceChange"/> is true).</summary>
    public WorldPosition WorldPosition { get; }

    /// <summary>Text formatted by the game before any handler edited it (for example <c>"142"</c> or <c>"Immune"</c>).</summary>
    public string OriginalText { get; }

    /// <summary>True on the game's Immune / Ineffective draw path.</summary>
    public bool IsImmune { get; }

    /// <summary>True when this number came from a passive <c>ResourceChangeEvent</c> rather than a <c>HitEvent</c>.</summary>
    public bool IsResourceChange { get; }

    /// <summary>Whether <see cref="Flags"/> includes <see cref="HitFlags.Crit"/>.</summary>
    public bool IsCritical => (Flags & HitFlags.Crit) != 0;

    /// <summary>Whether <see cref="Flags"/> includes <see cref="HitFlags.Weakspot"/>.</summary>
    public bool IsWeakspot => (Flags & HitFlags.Weakspot) != 0;

    /// <summary>Whether <see cref="Flags"/> includes <see cref="HitFlags.Backstab"/>.</summary>
    public bool IsBackstab => (Flags & HitFlags.Backstab) != 0;

    /// <summary>Whether <see cref="Flags"/> includes <see cref="HitFlags.SkillShot"/>.</summary>
    public bool IsSkillShot => (Flags & HitFlags.SkillShot) != 0;

    /// <summary>Whether <see cref="Flags"/> includes <see cref="HitFlags.Resistance"/>.</summary>
    public bool IsResisted => (Flags & HitFlags.Resistance) != 0;

    /// <summary>Whether <see cref="Flags"/> enables the given hit-modifier <paramref name="label"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="label"/> is not a valid <see cref="DamageLabel"/>.</exception>
    public bool HasLabel(DamageLabel label) => (Flags & FlagFor(label)) != 0;

    private static int ValidateLabel(DamageLabel label)
    {
        var idx = (int)label;
        if ((uint)idx >= DamageNumbersNative.LabelCount)
            throw new ArgumentOutOfRangeException(nameof(label), label, "Unknown DamageLabel");
        return idx;
    }

    private static HitFlags FlagFor(DamageLabel label) => label switch
    {
        DamageLabel.Critical => HitFlags.Crit,
        DamageLabel.Effective => HitFlags.Weakspot,
        DamageLabel.Backstab => HitFlags.Backstab,
        DamageLabel.SkillShot => HitFlags.SkillShot,
        DamageLabel.Resisted => HitFlags.Resistance,
        _ => throw new ArgumentOutOfRangeException(nameof(label), label, "Unknown DamageLabel"),
    };

    /// <summary>Whether <see cref="Flags"/> includes <see cref="HitFlags.Blocked"/>.</summary>
    public bool IsBlocked => (Flags & HitFlags.Blocked) != 0;

    /// <summary>Whether <see cref="Flags"/> includes <see cref="HitFlags.Parried"/>.</summary>
    public bool IsParried => (Flags & HitFlags.Parried) != 0;

    /// <summary>Whether <see cref="Flags"/> includes <see cref="HitFlags.Ineffective"/>.</summary>
    public bool IsIneffective => (Flags & HitFlags.Ineffective) != 0;

    /// <summary>Whether <see cref="Flags"/> includes <see cref="HitFlags.Healing"/>.</summary>
    public bool IsHealing => (Flags & HitFlags.Healing) != 0;

    /// <summary>Whether <see cref="Flags"/> includes <see cref="HitFlags.KillingBlow"/>.</summary>
    public bool IsKillingBlow => (Flags & HitFlags.KillingBlow) != 0;

    /// <summary>Text to display (starts as <see cref="OriginalText"/>; at most 128 UTF-8 bytes, no NUL).</summary>
    public string Text
    {
        get => _text;
        set
        {
            _text = value ?? "";
            TextEdited = true;
        }
    }

    internal void SetNativeInitialText(string text)
    {
        _text = text;
        TextEdited = true;
    }

    /// <summary>Replacement RGBA colour (<c>null</c> keeps the game's own colour). Alpha scales the game's fade alpha.</summary>
    public Color? Color
    {
        get => _color;
        set
        {
            _color = value;
            ColorEdited = true;
        }
    }

    internal void SetNativeInitialColor(Color color)
    {
        _color = color;
        ColorEdited = true;
    }

    /// <summary>Set to <c>true</c> to suppress drawing the game's floating damage number itself; use
    /// <see cref="HideLabels"/> or <see cref="HideLabel"/> to suppress hit-modifier labels.</summary>
    public bool Hide
    {
        get => _hide;
        set
        {
            _hide = value;
            HideEdited = true;
        }
    }

    internal void SetNativeInitialHide(bool hide)
    {
        _hide = hide;
        HideEdited = true;
    }

    /// <summary>Set to <c>true</c> to suppress all floating hit-modifier labels (<see cref="DamageLabel"/>) for this hit
    /// without altering the damage number itself (unless <see cref="Hide"/> is also set).</summary>
    public bool HideLabels
    {
        get => _hideLabels;
        set
        {
            _hideLabels = value;
            HideLabelsEdited = true;
        }
    }

    internal void SetNativeInitialHideLabels(bool hide)
    {
        _hideLabels = hide;
        HideLabelsEdited = true;
    }

    /// <summary>Hides or shows a specific hit-modifier <paramref name="label"/> for this hit.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="label"/> is not a valid <see cref="DamageLabel"/>.</exception>
    public void HideLabel(DamageLabel label, bool hide = true)
    {
        var bit = 1u << ValidateLabel(label);
        if (hide) LabelHideMask |= bit;
        else LabelHideMask &= ~bit;
        LabelHideEditedMask |= bit;
    }

    internal void SetNativeInitialLabelHide(int idx, bool hide)
    {
        var bit = 1u << idx;
        if (hide) LabelHideMask |= bit;
        else LabelHideMask &= ~bit;
        LabelHideEditedMask |= bit;
    }

    /// <summary>Whether a handler has hidden <paramref name="label"/> on this hit.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="label"/> is not a valid <see cref="DamageLabel"/>.</exception>
    public bool IsLabelHidden(DamageLabel label) => (LabelHideMask & (1u << ValidateLabel(label))) != 0;

    /// <summary>Replaces the text of <paramref name="label"/> for this hit (at most 128 UTF-8 bytes, no NUL). Passing
    /// <c>null</c> reverts to the game's default label text.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="label"/> is not a valid <see cref="DamageLabel"/>.</exception>
    public void SetLabelText(DamageLabel label, string? text)
    {
        var idx = ValidateLabel(label);
        var bit = 1u << idx;
        _labelTexts[idx] = text;
        if (text != null) LabelTextMask |= bit;
        else LabelTextMask &= ~bit;
        LabelTextEditedMask |= bit;
    }

    internal void SetNativeInitialLabelText(int idx, string text)
    {
        var bit = 1u << idx;
        _labelTexts[idx] = text;
        LabelTextMask |= bit;
        LabelTextEditedMask |= bit;
    }

    /// <summary>Gets the replacement text set for <paramref name="label"/> on this hit, or <c>null</c> if the game's
    /// default text is used.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="label"/> is not a valid <see cref="DamageLabel"/>.</exception>
    public string? GetLabelText(DamageLabel label) => _labelTexts[ValidateLabel(label)];

    /// <summary>Overrides the RGBA colour of <paramref name="label"/> for this hit (<c>null</c> keeps the game's colour).</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="label"/> is not a valid <see cref="DamageLabel"/>.</exception>
    public void SetLabelColor(DamageLabel label, Color? color)
    {
        var idx = ValidateLabel(label);
        var bit = 1u << idx;
        _labelColors[idx] = color;
        if (color.HasValue) LabelColorMask |= bit;
        else LabelColorMask &= ~bit;
        LabelColorEditedMask |= bit;
    }

    internal void SetNativeInitialLabelColor(int idx, Color color)
    {
        var bit = 1u << idx;
        _labelColors[idx] = color;
        LabelColorMask |= bit;
        LabelColorEditedMask |= bit;
    }

    /// <summary>Gets the custom colour set for <paramref name="label"/> on this hit, or <c>null</c> if unchanged.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="label"/> is not a valid <see cref="DamageLabel"/>.</exception>
    public Color? GetLabelColor(DamageLabel label) => _labelColors[ValidateLabel(label)];

    /// <summary>The current text (or formatted <see cref="Amount"/> if empty); never null.</summary>
    public string DisplayName => _text.Length > 0 ? _text : Amount.ToString(CultureInfo.InvariantCulture);
}

/// <summary>One live floating damage number from the last completed UI frame (<see cref="Ui.DamageNumbers.Live"/>).
/// Since 0.2.0-dev.32.29.</summary>
public sealed class DamageNumberSnapshot
{
    internal DamageNumberSnapshot(
        ulong id,
        ulong gameInstanceId,
        EntityId target,
        EntityId part,
        EntityId attacker,
        EntityId source,
        uint impactId,
        uint amount,
        int healthChange,
        HitFlags flags,
        ushort damageTypes,
        uint weaponCategory,
        byte attackCategory,
        HitReaction reaction,
        WorldPosition worldPosition,
        Vector2 screenPosition,
        Vector2 canvasPosition,
        float ageSeconds,
        float durationSeconds,
        float alpha,
        float scale,
        string text,
        Color? color,
        bool hidden,
        bool isImmune,
        bool isResourceChange)
    {
        Id = id;
        GameInstanceId = gameInstanceId;
        Target = target;
        Part = part;
        Attacker = attacker;
        Source = source;
        ImpactId = impactId;
        Amount = amount;
        HealthChange = healthChange;
        Flags = flags;
        DamageTypes = damageTypes;
        WeaponCategory = weaponCategory;
        AttackCategory = attackCategory;
        Reaction = reaction;
        WorldPosition = worldPosition;
        ScreenPosition = screenPosition;
        CanvasPosition = canvasPosition;
        AgeSeconds = ageSeconds;
        DurationSeconds = durationSeconds;
        Alpha = alpha;
        Scale = scale;
        Text = text ?? "";
        Color = color;
        Hidden = hidden;
        IsImmune = isImmune;
        IsResourceChange = isResourceChange;
    }

    /// <summary>Stable per-number identifier matching <see cref="DamageNumberEvent.Id"/>.</summary>
    public ulong Id { get; }

    /// <summary>The game's monotonic hit-number identifier, or 0 for <see cref="IsResourceChange"/>.</summary>
    public ulong GameInstanceId { get; }

    /// <summary>Root target entity.</summary>
    public EntityId Target { get; }

    /// <summary>Entity hit directly (weakspot or body part).</summary>
    public EntityId Part { get; }

    /// <summary>Root attacker entity.</summary>
    public EntityId Attacker { get; }

    /// <summary>Direct source entity.</summary>
    public EntityId Source { get; }

    /// <summary>The engine's <c>keen::impact::ImpactId</c>.</summary>
    public uint ImpactId { get; }

    /// <summary>Absolute displayed magnitude (<c>|HealthChange|</c>).</summary>
    public uint Amount { get; }

    /// <summary>Signed health delta.</summary>
    public int HealthChange { get; }

    /// <summary>Hit flags (<c>keen::ecs::HitEventFlags</c>).</summary>
    public HitFlags Flags { get; }

    /// <summary>Bitmask of <see cref="DamageType"/> bits.</summary>
    public ushort DamageTypes { get; }

    /// <summary>Whether <paramref name="type"/> is set in <see cref="DamageTypes"/>.</summary>
    public bool HasDamageType(DamageType type) => (uint)type < 16u && (DamageTypes & (1u << (int)type)) != 0;

    /// <summary>The engine's <c>keen::WeaponCategoryId</c>.</summary>
    public uint WeaponCategory { get; }

    /// <summary>The engine's <c>keen::impact::AttackCategoryMask</c>.</summary>
    public byte AttackCategory { get; }

    /// <summary>Hit reaction strength.</summary>
    public HitReaction Reaction { get; }

    /// <summary>World position of the hit in metres.</summary>
    public WorldPosition WorldPosition { get; }

    /// <summary>Current centre position in swapchain pixels (<c>0,0</c> if UI metrics were unavailable).</summary>
    public Vector2 ScreenPosition { get; }

    /// <summary>Current centre position in game UI canvas units (<c>1920x1080</c> baseline).</summary>
    public Vector2 CanvasPosition { get; }

    /// <summary>Elapsed animation age in seconds, clamped to <c>[0, DurationSeconds]</c>.</summary>
    public float AgeSeconds { get; }

    /// <summary>Total animation lifetime in seconds (normally <c>1.1</c> s, or <c>0.65</c> s on Immune/Ineffective).</summary>
    public float DurationSeconds { get; }

    /// <summary>Game animation opacity in <c>[0, 1]</c> (before any custom <see cref="Color"/> alpha scaling).</summary>
    public float Alpha { get; }

    /// <summary>Game animation scale multiplier.</summary>
    public float Scale { get; }

    /// <summary>Displayed text (custom text if edited by a handler, else the game's formatted text).</summary>
    public string Text { get; }

    /// <summary>Custom colour set by a handler, or <c>null</c> when using the game's colour.</summary>
    public Color? Color { get; }

    /// <summary>True when suppressed by <see cref="Ui.DamageNumbers.Hidden"/> or a handler's <c>Hide</c>.</summary>
    public bool Hidden { get; }

    /// <summary>True on the game's Immune / Ineffective draw path.</summary>
    public bool IsImmune { get; }

    /// <summary>True when from a passive <c>ResourceChangeEvent</c>.</summary>
    public bool IsResourceChange { get; }

    /// <summary>Displayed text, or <see cref="Amount"/> formatted as decimal if empty; never null.</summary>
    public string DisplayName => Text.Length > 0 ? Text : Amount.ToString(CultureInfo.InvariantCulture);
}

public static partial class Ui
{
    /// <summary>Intercept, recolour, reword or hide the game client's floating damage numbers, or read live floating
    /// numbers each frame (screen position, age, metadata). Client only. Since 0.2.0-dev.32.29.</summary>
    [ClientOnly]
    public static class DamageNumbers
    {
        /// <summary>The sigdb / capability row name (<c>ui.damage_numbers</c>).</summary>
        public const string Capability = "ui.damage_numbers";

        /// <summary>Maximum UTF-8 bytes of a damage number's text.</summary>
        public const int MaxTextBytes = DamageNumbersNative.TextMax;

        /// <summary>Maximum UTF-8 bytes of a custom hit-modifier label's text.</summary>
        public const int MaxLabelTextBytes = DamageNumbersNative.LabelTextMax;

        /// <summary>True when this client build supports intercepting and reading floating damage numbers.
        /// <see cref="UnavailableReason"/> explains when false. Any thread.</summary>
        [AnyThread, CapabilityGuard(Capability)]
        public static bool Available => DamageNumbersRuntime.Available(out _);

        /// <summary>True when this runtime supports hiding and editing floating hit-modifier labels
        /// (<see cref="LabelsHidden"/>, <see cref="DamageNumberEvent.HideLabels"/>,
        /// <see cref="DamageNumberEvent.HideLabel"/>, <see cref="DamageNumberEvent.SetLabelText"/>,
        /// <see cref="DamageNumberEvent.SetLabelColor"/>). Any thread.</summary>
        [AnyThread, CapabilityGuard(Capability)]
        public static bool LabelsAvailable => DamageNumbersRuntime.LabelsAvailable();

        /// <summary>Why <see cref="Available"/> is false, or empty string when true. Any thread.</summary>
        [AnyThread]
        public static string UnavailableReason => DamageNumbersRuntime.Available(out var why) ? "" : why;

        /// <summary>Gets or sets whether the game's own floating damage numbers are hidden globally while still
        /// firing <see cref="Subscribe"/> handlers and tracking <see cref="Live"/> snapshots. Setting throws
        /// <see cref="KilnUnavailableException"/> when <see cref="Available"/> is false. Unloading the mod that
        /// enabled hiding reverts it. A late set (your mod has unloaded: its own thread, a timer or an await that resumes after the unload)
        /// changes nothing (since 1.0). Any thread.</summary>
        [ClientOnly, AnyThread]
        public static bool Hidden
        {
            get => DamageNumbersRuntime.GetHidden();
            set
            {
                if (UiModCalls.TryCaller("Ui.DamageNumbers.Hidden", out var mod)) DamageNumbersRuntime.SetHidden(mod, value);
            }
        }

        /// <summary>Gets or sets whether the game's floating hit-modifier labels (<see cref="DamageLabel"/>: Critical,
        /// Effective, Backstab Damage, Skillshot, Resisted) are hidden globally. Setting throws
        /// <see cref="KilnUnavailableException"/> when <see cref="LabelsAvailable"/> is false. Unloading the mod that
        /// enabled hiding reverts it. A late set (your mod has unloaded: its own thread, a timer or an await that resumes after the unload)
        /// changes nothing (since 1.0). Any thread.</summary>
        [ClientOnly, AnyThread]
        public static bool LabelsHidden
        {
            get => DamageNumbersRuntime.GetLabelsHidden();
            set
            {
                if (UiModCalls.TryCaller("Ui.DamageNumbers.LabelsHidden", out var mod)) DamageNumbersRuntime.SetLabelsHidden(mod, value);
            }
        }

        /// <summary>Registers a per-number handler invoked once on the UI thread when each floating damage number
        /// first draws, in ascending <paramref name="order"/> (ties by registration order). Mutate <c>Text</c>,
        /// <c>Color</c> or <c>Hide</c> on the event. Dispose or unload your mod to unregister; five consecutive
        /// exceptions stop the handler. A late call (your mod has unloaded: its own thread, a timer or an await that resumes after the unload)
        /// registers nothing and returns a handle that does nothing (since 1.0). Any thread.</summary>
        [ClientOnly, AnyThread, RequiresCapability(Capability)]
        public static IDisposable Subscribe(Action<DamageNumberEvent> handler, int order = 0)
        {
            ArgumentNullException.ThrowIfNull(handler);
            return UiModCalls.TryCaller("Ui.DamageNumbers.Subscribe", handler, out var mod)
                ? DamageNumbersRuntime.Subscribe(mod, handler, order)
                : UiModCalls.Nothing();
        }

        /// <summary>Live floating damage numbers from the last completed game UI frame (screen position, age, scale,
        /// alpha, text, colour, hidden flag, metadata). Empty when none are active or <see cref="Available"/> is false.
        /// Any thread.</summary>
        [ClientOnly, AnyThread]
        public static IReadOnlyList<DamageNumberSnapshot> Live => DamageNumbersRuntime.GetLive(out _);

        /// <summary>Copies the live floating damage numbers from the last completed game UI frame into
        /// <paramref name="destination"/> (clearing it first) and returns the native UI frame counter. Any thread.</summary>
        /// <exception cref="ArgumentNullException"><paramref name="destination"/> is null.</exception>
        [ClientOnly, AnyThread]
        public static ulong CopyLive(List<DamageNumberSnapshot> destination) =>
            DamageNumbersRuntime.CopyLive(destination);
    }
}

internal static unsafe class DamageNumbersNative
{
    internal const string Service = "kiln.ui.damagenumbers";
    internal const int TextMax = 128;
    internal const int ReasonMax = 160;
    internal const int LiveMax = 128;
    internal const int LabelCount = 5;
    internal const int LabelTextMax = 128;

    internal const uint EventImmunePath = 1;
    internal const uint EventResourceChange = 2;
    internal const uint EventHasText = 4;

    internal const uint EditText = 1;
    internal const uint EditColor = 2;
    internal const uint EditHide = 4;
    internal const uint EditHideLabels = 8;

    internal const int EditV1Size = 144;
    internal const int EditV2Size = 840;

    internal const uint SnapHidden = 1;
    internal const uint SnapCustomText = 2;
    internal const uint SnapCustomColor = 4;

    internal const int Ok = 0;
    internal const int InvalidArgument = 1;
    internal const int NotFound = 2;
    internal const int Unavailable = 3;
    internal const int Revoked = 6;

    internal const string NoService =
        "kiln.ui.damagenumbers is not available (a dedicated server, or a kiln-core older than 0.2.0-dev.32.29)";

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeVec3 { public double X, Y, Z; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeEvent
    {
        public uint Size;
        public uint EventFlags;
        public ulong Id;
        public ulong GameInstanceId;
        public uint Target;
        public uint Part;
        public uint Attacker;
        public uint Source;
        public uint ImpactId;
        public uint Amount;
        public int HealthChange;
        public uint HitFlags;
        public uint WeaponCategory;
        public ushort DamageTypes;
        public ushort HitReaction;
        public byte AttackCategory;
        public byte IsImmune;
        public byte IsResourceChange;
        public byte Reserved0;
        public uint OriginalTextLen;
        public NativeVec3 WorldPos;
        public fixed byte OriginalText[TextMax];
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeEdit
    {
        public uint Size;
        public uint EditFlags;
        public uint Rgba;
        public uint TextLen;
        public fixed byte Text[TextMax];
        public uint LabelHideMask;
        public uint LabelTextMask;
        public uint LabelColorMask;
        public uint Reserved0;
        public fixed uint LabelRgba[LabelCount];
        public fixed uint LabelTextLen[LabelCount];
        public fixed byte LabelText[LabelCount * LabelTextMax];
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeSnapshot
    {
        public uint Size;
        public uint SnapshotFlags;
        public ulong Id;
        public ulong GameInstanceId;
        public uint Target;
        public uint Part;
        public uint Attacker;
        public uint Source;
        public uint ImpactId;
        public uint Amount;
        public int HealthChange;
        public uint HitFlags;
        public uint WeaponCategory;
        public ushort DamageTypes;
        public ushort HitReaction;
        public byte AttackCategory;
        public byte IsImmune;
        public byte IsResourceChange;
        public byte Reserved0;
        public uint Rgba;
        public NativeVec3 WorldPos;
        public float ScreenX;
        public float ScreenY;
        public float CanvasX;
        public float CanvasY;
        public float AgeSeconds;
        public float DurationSeconds;
        public float Alpha;
        public float Scale;
        public uint TextLen;
        public uint Reserved1;
        public fixed byte Text[TextMax];
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeStatus
    {
        public uint Size;
        public uint Ready;
        public uint Hidden;
        public uint SubscriberCount;
        public uint LiveCount;
        public uint LabelsHidden;
        public ulong Frame;
        public fixed byte Reason[ReasonMax];
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<NativeStatus*, int> Prepare;
        public delegate* unmanaged[Cdecl]<ulong, uint, int> SetHidden;
        public delegate* unmanaged[Cdecl]<uint*, int> GetHidden;
        public delegate* unmanaged[Cdecl]<ulong, int, delegate* unmanaged[Cdecl]<NativeEvent*, NativeEdit*, void*, void>, void*, ulong*, int> Subscribe;
        public delegate* unmanaged[Cdecl]<ulong, int> Unsubscribe;
        public delegate* unmanaged[Cdecl]<NativeSnapshot*, uint, uint*, ulong*, int> CopyLive;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct TableV2
    {
        public Table V1;
        public delegate* unmanaged[Cdecl]<ulong, uint, int> SetLabelsHidden;
        public delegate* unmanaged[Cdecl]<uint*, int> GetLabelsHidden;
    }

    internal static Table* T
    {
        get
        {
            var t = Services.Get<Table>(Service, 1);
            return t != null && t->Header.Size >= (uint)sizeof(Table) && t->Prepare != null && t->SetHidden != null &&
                   t->GetHidden != null && t->Subscribe != null && t->Unsubscribe != null && t->CopyLive != null
                ? t
                : null;
        }
    }

    internal static TableV2* T2
    {
        get
        {
            var t = T;
            if (t == null || t->Header.Size < (uint)sizeof(TableV2)) return null;
            var t2 = (TableV2*)t;
            return t2->SetLabelsHidden != null && t2->GetLabelsHidden != null ? t2 : null;
        }
    }

    internal static int BindingEpoch => Volatile.Read(ref _bindingEpoch);
    private static int _bindingEpoch;

    internal static void ReportRows()
    {
        Interlocked.Increment(ref _bindingEpoch);
        if (T == null) ServiceCaps.LowerOff(Ui.DamageNumbers.Capability, CapabilityReason.ServiceOlder, NoService);
        else ServiceCaps.TakeBackOff(Ui.DamageNumbers.Capability);
    }

    internal static uint WriteUtf8(string text, Span<byte> dest)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var clean = text.IndexOf('\0') >= 0 ? text.Replace("\0", "") : text;
        if (clean.Length == 0) return 0;
        var bytes = Encoding.UTF8.GetBytes(clean);
        var len = Math.Min(bytes.Length, dest.Length);
        while (len > 0 && len < bytes.Length && (bytes[len] & 0xC0) == 0x80) len--;
        bytes.AsSpan(0, len).CopyTo(dest);
        return (uint)len;
    }

    internal static string ReadUtf8(byte* ptr, uint len)
    {
        if (ptr == null || len == 0) return "";
        var take = (int)Math.Min(len, TextMax);
        return Encoding.UTF8.GetString(ptr, take);
    }

    internal static string ReadReason(byte* ptr)
    {
        if (ptr == null) return "";
        var n = 0;
        while (n < ReasonMax && ptr[n] != 0) n++;
        return n == 0 ? "" : Encoding.UTF8.GetString(ptr, n);
    }
}

internal static unsafe class DamageNumbersRuntime
{
    private sealed class Entry(long id, ModContext? mod, Action<DamageNumberEvent> handler)
    {
        public readonly long Id = id;
        public readonly ModContext? Mod = mod;
        public readonly Action<DamageNumberEvent> Handler = handler;
        public ulong Handle;
        public int Faults;
        public Registration? Registration;
    }

    private sealed class Registration(long id, ModContext? mod, Entry entry) : IDisposable
    {
        private int _done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) != 0) return;
            if (mod is not null) mod.Retiring -= Dispose;
            Entries.TryRemove(id, out _);
            var t = DamageNumbersNative.T;
            if (entry.Handle != 0 && t != null) t->Unsubscribe(entry.Handle);
        }
    }

    private static readonly ConcurrentDictionary<long, Entry> Entries = new();
    private static readonly object PrepareLock = new();
    private static nint _preparedTable;
    private static int _preparedEpoch;
    private static bool _preparedOk;
    private static long _nextId;

    internal static bool Available(out string why)
    {
        if (DamageNumbersNative.T == null)
        {
            why = DamageNumbersNative.NoService;
            return false;
        }
        if (!Capabilities.Is(Ui.DamageNumbers.Capability))
        {
            why = Capabilities.Why(Ui.DamageNumbers.Capability);
            return false;
        }
        why = "";
        return true;
    }

    private static bool EnsurePreparedFast(DamageNumbersNative.Table* t)
    {
        var epoch = DamageNumbersNative.BindingEpoch;
        if (Volatile.Read(ref _preparedOk)
            && Volatile.Read(ref _preparedEpoch) == epoch
            && Volatile.Read(ref _preparedTable) == (nint)t)
            return true;
        return EnsurePrepared(t, out _);
    }

    private static bool EnsurePrepared(DamageNumbersNative.Table* t, out string why)
    {
        lock (PrepareLock)
        {
            var epoch = DamageNumbersNative.BindingEpoch;
            var st = new DamageNumbersNative.NativeStatus { Size = (uint)sizeof(DamageNumbersNative.NativeStatus) };
            var rc = t->Prepare(&st);
            if (rc == DamageNumbersNative.Ok && st.Ready != 0)
            {
                Volatile.Write(ref _preparedOk, false);
                Volatile.Write(ref _preparedTable, (nint)t);
                Volatile.Write(ref _preparedEpoch, epoch);
                Volatile.Write(ref _preparedOk, true);
                why = "";
                return true;
            }
            Volatile.Write(ref _preparedOk, false);
            Volatile.Write(ref _preparedTable, 0);
            why = DamageNumbersNative.ReadReason(st.Reason);
            if (why.Length == 0) why = "kiln.ui.damagenumbers could not hook floating damage numbers (see kiln.log)";
            ServiceCaps.LowerOff(Ui.DamageNumbers.Capability, CapabilityReason.Faulted, why);
            return false;
        }
    }

    internal static bool LabelsAvailable() => Available(out _) && DamageNumbersNative.T2 != null;

    internal static bool GetHidden()
    {
        var t = DamageNumbersNative.T;
        if (t == null || !Capabilities.Is(Ui.DamageNumbers.Capability)) return false;
        uint h = 0;
        return t->GetHidden(&h) == DamageNumbersNative.Ok && h != 0;
    }

    internal static void SetHidden(ModContext? mod, bool hidden)
    {
        UiModCalls.RequireAlive(mod);
        if (!Available(out var why)) throw new KilnUnavailableException(Ui.DamageNumbers.Capability, why);
        var t = DamageNumbersNative.T;
        if (t == null) throw new KilnUnavailableException(Ui.DamageNumbers.Capability, DamageNumbersNative.NoService);
        if (mod != null) UiModCalls.Watch(mod);
        var rc = t->SetHidden(UiValueBridge.OwnerOf(mod), hidden ? 1u : 0u);
        if (rc == DamageNumbersNative.Ok) return;
        if (rc == DamageNumbersNative.Unavailable)
        {
            EnsurePrepared(t, out var detail);
            throw new KilnUnavailableException(Ui.DamageNumbers.Capability,
                detail.Length > 0 ? detail : Capabilities.Why(Ui.DamageNumbers.Capability));
        }
        if (rc == DamageNumbersNative.Revoked) { UiModCalls.Refuse(mod, "mod is unloading"); return; }
        throw new InvalidOperationException($"Ui.DamageNumbers.Hidden refused ({rc})");
    }

    internal static bool GetLabelsHidden()
    {
        var t2 = DamageNumbersNative.T2;
        if (t2 == null || !Capabilities.Is(Ui.DamageNumbers.Capability)) return false;
        uint h = 0;
        return t2->GetLabelsHidden(&h) == DamageNumbersNative.Ok && h != 0;
    }

    internal static void SetLabelsHidden(ModContext? mod, bool hidden)
    {
        UiModCalls.RequireAlive(mod);
        if (!Available(out var why)) throw new KilnUnavailableException(Ui.DamageNumbers.Capability, why);
        var t2 = DamageNumbersNative.T2;
        if (t2 == null)
            throw new KilnUnavailableException(Ui.DamageNumbers.Capability,
                "kiln.ui.damagenumbers does not support LabelsHidden on this Kiln runtime (update Kiln)");
        if (mod != null) UiModCalls.Watch(mod);
        var rc = t2->SetLabelsHidden(UiValueBridge.OwnerOf(mod), hidden ? 1u : 0u);
        if (rc == DamageNumbersNative.Ok) return;
        if (rc == DamageNumbersNative.Unavailable)
        {
            EnsurePrepared(&t2->V1, out var detail);
            throw new KilnUnavailableException(Ui.DamageNumbers.Capability,
                detail.Length > 0 ? detail : Capabilities.Why(Ui.DamageNumbers.Capability));
        }
        if (rc == DamageNumbersNative.Revoked) { UiModCalls.Refuse(mod, "mod is unloading"); return; }
        throw new InvalidOperationException($"Ui.DamageNumbers.LabelsHidden refused ({rc})");
    }

    internal static IDisposable Subscribe(ModContext? mod, Action<DamageNumberEvent> handler, int order)
    {
        ArgumentNullException.ThrowIfNull(handler);
        UiModCalls.RequireAlive(mod);
        if (!Available(out var why)) throw new KilnUnavailableException(Ui.DamageNumbers.Capability, why);
        var t = DamageNumbersNative.T;
        if (t == null) throw new KilnUnavailableException(Ui.DamageNumbers.Capability, DamageNumbersNative.NoService);
        if (mod != null) UiModCalls.Watch(mod);

        var id = Interlocked.Increment(ref _nextId);
        var entry = new Entry(id, mod, handler);
        Entries[id] = entry;

        ulong handle = 0;
        var rc = t->Subscribe(UiValueBridge.OwnerOf(mod), order, &OnNativeNumber, (void*)id, &handle);
        if (rc != DamageNumbersNative.Ok || handle == 0)
        {
            Entries.TryRemove(id, out _);
            if (rc == DamageNumbersNative.Unavailable)
            {
                EnsurePrepared(t, out var detail);
                throw new KilnUnavailableException(Ui.DamageNumbers.Capability,
                    detail.Length > 0 ? detail : Capabilities.Why(Ui.DamageNumbers.Capability));
            }
            if (rc == DamageNumbersNative.Revoked) { UiModCalls.Refuse(mod, "mod is unloading"); return UiModCalls.Nothing(); }
            throw new InvalidOperationException($"Ui.DamageNumbers.Subscribe refused ({rc})");
        }

        entry.Handle = handle;
        var reg = new Registration(id, mod, entry);
        entry.Registration = reg;
        if (mod is not null && !mod.TryOnRetiring(reg.Dispose)) reg.Dispose();  // it unloaded meanwhile: nothing stays
        if (!Entries.ContainsKey(id)) reg.Dispose();
        return reg;
    }

    internal static void RemoveOwnedBy(ModContext? mod)
    {
        foreach (var kv in Entries.ToArray())
        {
            if (ReferenceEquals(kv.Value.Mod, mod))
                kv.Value.Registration?.Dispose();
        }
    }

    internal static IReadOnlyList<DamageNumberSnapshot> GetLive(out ulong frame)
    {
        frame = 0;
        var t = DamageNumbersNative.T;
        if (t == null || !Capabilities.Is(Ui.DamageNumbers.Capability)) return [];
        if (!EnsurePreparedFast(t)) return [];
        uint count = 0;
        var buf = stackalloc DamageNumbersNative.NativeSnapshot[DamageNumbersNative.LiveMax];
        ulong fr = 0;
        if (t->CopyLive(buf, DamageNumbersNative.LiveMax, &count, &fr) != DamageNumbersNative.Ok) return [];
        frame = fr;
        if (count == 0) return [];
        var take = (int)Math.Min(count, DamageNumbersNative.LiveMax);
        var result = new DamageNumberSnapshot[take];
        for (var i = 0; i < take; i++) result[i] = ToSnapshot(in buf[i]);
        return result;
    }

    internal static ulong CopyLive(List<DamageNumberSnapshot> destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        destination.Clear();
        var t = DamageNumbersNative.T;
        if (t == null || !Capabilities.Is(Ui.DamageNumbers.Capability)) return 0;
        if (!EnsurePreparedFast(t)) return 0;
        uint count = 0;
        var buf = stackalloc DamageNumbersNative.NativeSnapshot[DamageNumbersNative.LiveMax];
        ulong fr = 0;
        if (t->CopyLive(buf, DamageNumbersNative.LiveMax, &count, &fr) != DamageNumbersNative.Ok) return 0;
        var take = (int)Math.Min(count, DamageNumbersNative.LiveMax);
        for (var i = 0; i < take; i++) destination.Add(ToSnapshot(in buf[i]));
        return fr;
    }

    private static DamageNumberSnapshot ToSnapshot(in DamageNumbersNative.NativeSnapshot s)
    {
        fixed (byte* txt = s.Text)
        {
            var text = DamageNumbersNative.ReadUtf8(txt, s.TextLen);
            Color? color = (s.SnapshotFlags & DamageNumbersNative.SnapCustomColor) != 0 ? Color.FromRgba(s.Rgba) : null;
            return new DamageNumberSnapshot(
                s.Id, s.GameInstanceId,
                new EntityId(s.Target), new EntityId(s.Part), new EntityId(s.Attacker), new EntityId(s.Source),
                s.ImpactId, s.Amount, s.HealthChange,
                (HitFlags)s.HitFlags, s.DamageTypes, s.WeaponCategory, s.AttackCategory, (HitReaction)s.HitReaction,
                new WorldPosition(s.WorldPos.X, s.WorldPos.Y, s.WorldPos.Z),
                new Vector2(s.ScreenX, s.ScreenY),
                new Vector2(s.CanvasX, s.CanvasY),
                s.AgeSeconds, s.DurationSeconds, s.Alpha, s.Scale,
                text, color,
                (s.SnapshotFlags & DamageNumbersNative.SnapHidden) != 0,
                s.IsImmune != 0,
                s.IsResourceChange != 0);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNativeNumber(DamageNumbersNative.NativeEvent* ev, DamageNumbersNative.NativeEdit* edit, void* user)
    {
        try
        {
            if (ev == null || edit == null) return;
            if (ev->Size < sizeof(DamageNumbersNative.NativeEvent) || edit->Size < DamageNumbersNative.EditV1Size)
                return;
            if (!Entries.TryGetValue((long)user, out var entry) || entry.Faults >= 5 || entry.Mod is { Alive: false })
                return;

            var orig = DamageNumbersNative.ReadUtf8(ev->OriginalText, ev->OriginalTextLen);
            var managed = new DamageNumberEvent(
                ev->Id, ev->GameInstanceId,
                new EntityId(ev->Target), new EntityId(ev->Part), new EntityId(ev->Attacker), new EntityId(ev->Source),
                ev->ImpactId, ev->Amount, ev->HealthChange,
                (HitFlags)ev->HitFlags, ev->DamageTypes, ev->WeaponCategory, ev->AttackCategory,
                (HitReaction)ev->HitReaction,
                new WorldPosition(ev->WorldPos.X, ev->WorldPos.Y, ev->WorldPos.Z),
                orig, ev->IsImmune != 0, ev->IsResourceChange != 0);

            if ((edit->EditFlags & DamageNumbersNative.EditText) != 0)
                managed.SetNativeInitialText(DamageNumbersNative.ReadUtf8(edit->Text, edit->TextLen));
            if ((edit->EditFlags & DamageNumbersNative.EditColor) != 0)
                managed.SetNativeInitialColor(Color.FromRgba(edit->Rgba));
            if ((edit->EditFlags & DamageNumbersNative.EditHide) != 0)
                managed.SetNativeInitialHide(true);

            var hasV2 = edit->Size >= (uint)sizeof(DamageNumbersNative.NativeEdit);
            if (hasV2)
            {
                if ((edit->EditFlags & DamageNumbersNative.EditHideLabels) != 0)
                    managed.SetNativeInitialHideLabels(true);
                for (var i = 0; i < DamageNumbersNative.LabelCount; i++)
                {
                    var bit = 1u << i;
                    if ((edit->LabelHideMask & bit) != 0)
                        managed.SetNativeInitialLabelHide(i, true);
                    if ((edit->LabelTextMask & bit) != 0)
                        managed.SetNativeInitialLabelText(i,
                            DamageNumbersNative.ReadUtf8(edit->LabelText + i * DamageNumbersNative.LabelTextMax,
                                edit->LabelTextLen[i]));
                    if ((edit->LabelColorMask & bit) != 0)
                        managed.SetNativeInitialLabelColor(i, Color.FromRgba(edit->LabelRgba[i]));
                }
            }

            if (!UiModCalls.Invoke(entry.Mod, e => entry.Handler(e), managed, "Ui.DamageNumbers.Subscribe"))
            {
                if (Interlocked.Increment(ref entry.Faults) >= 5)
                {
                    Entries.TryRemove((long)user, out _);
                    entry.Registration?.Dispose();
                }
                return;
            }
            entry.Faults = 0;

            if (managed.TextEdited)
            {
                if ((edit->EditFlags & DamageNumbersNative.EditText) != 0 || managed.Text != managed.OriginalText)
                {
                    edit->EditFlags |= DamageNumbersNative.EditText;
                    edit->TextLen = DamageNumbersNative.WriteUtf8(managed.Text, new Span<byte>(edit->Text, DamageNumbersNative.TextMax));
                }
            }
            if (managed.ColorEdited)
            {
                if (managed.Color is { } c)
                {
                    edit->EditFlags |= DamageNumbersNative.EditColor;
                    edit->Rgba = c.Rgba;
                }
                else
                {
                    edit->EditFlags &= ~DamageNumbersNative.EditColor;
                    edit->Rgba = 0;
                }
            }
            if (managed.HideEdited)
            {
                if (managed.Hide) edit->EditFlags |= DamageNumbersNative.EditHide;
                else edit->EditFlags &= ~DamageNumbersNative.EditHide;
            }

            if (hasV2)
            {
                if (managed.HideLabelsEdited)
                {
                    if (managed.HideLabels) edit->EditFlags |= DamageNumbersNative.EditHideLabels;
                    else edit->EditFlags &= ~DamageNumbersNative.EditHideLabels;
                }
                for (var i = 0; i < DamageNumbersNative.LabelCount; i++)
                {
                    var bit = 1u << i;
                    if ((managed.LabelHideEditedMask & bit) != 0)
                    {
                        if ((managed.LabelHideMask & bit) != 0) edit->LabelHideMask |= bit;
                        else edit->LabelHideMask &= ~bit;
                    }
                    if ((managed.LabelTextEditedMask & bit) != 0)
                    {
                        var txt = managed.GetLabelText((DamageLabel)i);
                        if (txt != null)
                        {
                            edit->LabelTextMask |= bit;
                            edit->LabelTextLen[i] = DamageNumbersNative.WriteUtf8(txt,
                                new Span<byte>(edit->LabelText + i * DamageNumbersNative.LabelTextMax,
                                    DamageNumbersNative.LabelTextMax));
                        }
                        else
                        {
                            edit->LabelTextMask &= ~bit;
                            edit->LabelTextLen[i] = 0;
                        }
                    }
                    if ((managed.LabelColorEditedMask & bit) != 0)
                    {
                        var lc = managed.GetLabelColor((DamageLabel)i);
                        if (lc is { } col)
                        {
                            edit->LabelColorMask |= bit;
                            edit->LabelRgba[i] = col.Rgba;
                        }
                        else
                        {
                            edit->LabelColorMask &= ~bit;
                            edit->LabelRgba[i] = 0;
                        }
                    }
                }
            }
        }
        catch { /* isolated */ }
    }
}
