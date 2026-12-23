// SPDX-License-Identifier: MIT
// GameModelRef (since 33.x, api-geometry): the one typed name of a game model shared by Kiln.Build (prop extents),
// Kiln.Visuals (creature attachments), Kiln.Vfx (model particles) and Kiln.Ui (previews, model surfaces). Native mirror:
// native/core/abi/services/kiln_model_ref.h (kiln.internal.model_ref). Docs: docs/kiln/services/prop-geometry-and-attachments.md.
using System.Text;

namespace Kiln;

/// <summary>What a <see cref="GameModelRef"/> names. The numbers match the native <c>KILN_MODEL_REF_*</c> kinds.</summary>
public enum GameModelRefKind
{
    /// <summary>No model (<c>default(GameModelRef)</c>).</summary>
    None = 0,
    /// <summary>The item's icon model. Held and dropped models can differ. Portable.</summary>
    Item = 1,
    /// <summary>A template's model, by the template's name (a "prop key" such as <c>Prop_Lantern_01</c>). Portable.</summary>
    Prop = 2,
    /// <summary>The model of one live visual entity, borrowed from it (for example a creature's hand attachment). Only a
    /// Kiln service creates one; it is valid while that exact entity lives in the world session it came from. Not
    /// portable: never store or send one.</summary>
    LiveVisual = 3,
    /// <summary>A model by its own GUID (a <c>keen::RenderModel</c> resource, for example a mod's cooked model). Portable.
    /// Since 0.2.0-dev.33.28.</summary>
    Model = 5,
}

/// <summary>Display names of <see cref="GameModelRefKind"/> values.</summary>
public static class GameModelRefKinds
{
    /// <summary>A readable name of <paramref name="kind"/>, never null or empty.</summary>
    /// <param name="kind">The kind; an unknown number gives "Unknown model reference".</param>
    public static string DisplayName(GameModelRefKind kind) => kind switch
    {
        GameModelRefKind.None => "No model",
        GameModelRefKind.Item => "Item model",
        GameModelRefKind.Prop => "Prop model",
        GameModelRefKind.LiveVisual => "Live visual",
        GameModelRefKind.Model => "Model",
        _ => "Unknown model reference",
    };
}

/// <summary>
/// A typed reference to a game model (since 0.2.0-dev.33.3). A <em>portable</em> reference (<see cref="Item(ItemId)"/>,
/// <see cref="Prop(string)"/>, <see cref="Model(Guid)"/>) names a model by a stable Kiln key, never by memory: store it, put it in a definition or
/// send it to another player, and each game resolves it against its own copy of the same build. A
/// <see cref="GameModelRefKind.LiveVisual"/> reference is borrowed from one live visual entity (Kiln's services hand them
/// out, for example <c>CreatureAttachment.Model</c>): it carries that entity's exact incarnation and world session
/// privately, so it cannot be made for another entity and stops resolving once that entity is gone or the world changed.
/// <c>default</c> is <see cref="None"/>.
/// </summary>
/// <remarks>Immutable; any thread. Resolving a reference (its model's bounds, whether it has geometry) is the job of the
/// services that take one; a reference itself never touches the game. Two references are equal when they name the same
/// thing the same way: an item and the template it places are different references.</remarks>
public readonly struct GameModelRef : IEquatable<GameModelRef>
{
    /// <summary>The longest prop key in UTF-8 bytes (the native record keeps 127 and a terminator).</summary>
    public const int MaxPropKeyBytes = 127;

    private readonly string? _key;        // Prop: the template name; LiveVisual: the display name it was captured with
    private readonly uint _item;          // Item
    private readonly EntityRef _instance; // LiveVisual
    private readonly ulong _session;      // LiveVisual
    private readonly byte _world;         // LiveVisual: the native world kind, 0 server world, 2 client world
    private readonly Guid _model;         // Model

    private GameModelRef(Guid model) : this(GameModelRefKind.Model, 0, null, default, 0, 0) => _model = model;

    private GameModelRef(GameModelRefKind kind, uint item, string? key, EntityRef instance, ulong session, byte world)
    {
        Kind = kind;
        _item = item;
        _key = key;
        _instance = instance;
        _session = session;
        _world = world;
    }

    /// <summary>No model.</summary>
    public static GameModelRef None => default;

    /// <summary>What this reference names.</summary>
    public GameModelRefKind Kind { get; }

    /// <summary>True for <see cref="None"/>.</summary>
    public bool IsNone => Kind == GameModelRefKind.None;

    /// <summary>True for an item, prop or model reference: safe to store, serialize and send to another player.
    /// False for <see cref="None"/> and a live visual.</summary>
    public bool IsPortable => Kind is GameModelRefKind.Item or GameModelRefKind.Prop or GameModelRefKind.Model;

    /// <summary>The model's GUID of a <see cref="GameModelRefKind.Model"/> reference; <see cref="Guid.Empty"/> otherwise.
    /// Since 0.2.0-dev.33.28.</summary>
    public Guid ModelId => Kind == GameModelRefKind.Model ? _model : Guid.Empty;

    /// <summary>The item of an <see cref="GameModelRefKind.Item"/> reference; <see cref="Kiln.ItemId.None"/> otherwise.</summary>
    public ItemId ItemId => Kind == GameModelRefKind.Item ? new ItemId(_item) : default;

    /// <summary>The template name of a <see cref="GameModelRefKind.Prop"/> reference; null otherwise.</summary>
    public string? PropKey => Kind == GameModelRefKind.Prop ? _key : null;

    /// <summary>The stable text form of a portable reference: <c>item:0x&lt;8 hex digits&gt;</c>,
    /// <c>prop:&lt;template name&gt;</c> or <c>model:&lt;GUID&gt;</c>. <c>none</c> for <see cref="None"/> and <c>live</c> for a
    /// live visual (which has no portable form). <see cref="TryParse"/> reads all but <c>live</c> back.</summary>
    public string Key => Kind switch
    {
        GameModelRefKind.Item => $"item:0x{_item:x8}",
        GameModelRefKind.Prop => "prop:" + _key,
        GameModelRefKind.LiveVisual => "live",
        GameModelRefKind.Model => "model:" + _model.ToString("D"),
        _ => "none",
    };

    /// <summary>A name to show for the model, never null or empty: the item's name, a readable name made from the
    /// template name, the name the live visual was captured with, or "No model".</summary>
    public string DisplayName => Kind switch
    {
        GameModelRefKind.Item => NameOrFallback(DisplayNames.Item(_item, null).Name, $"Item model 0x{_item:x8}"),
        GameModelRefKind.Prop => NameOrFallback(DisplayNames.FromDebugName(_key), "Prop model"),
        GameModelRefKind.LiveVisual => NameOrFallback(_key, "Live visual"),
        GameModelRefKind.Model => "Model " + _model.ToString("N")[..8],
        _ => GameModelRefKinds.DisplayName(Kind),
    };

    /// <summary>The icon model of <paramref name="item"/>. The game may use a different model for held or dropped items.</summary>
    /// <param name="item">A real item id.</param>
    /// <exception cref="ArgumentException"><paramref name="item"/> is <see cref="Kiln.ItemId.None"/>.</exception>
    public static GameModelRef Item(ItemId item)
    {
        if (item.IsNone) throw new ArgumentException("an item model needs an item id", nameof(item));
        return new(GameModelRefKind.Item, item.Value, null, default, 0, 0);
    }

    /// <summary>The model of the template named <paramref name="propKey"/> (exact, case-sensitive), for example
    /// <c>Prop_Lantern_01</c>. The name is checked when a service resolves the reference, not here.</summary>
    /// <param name="propKey">The template name: 1 to <see cref="MaxPropKeyBytes"/> UTF-8 bytes, no control characters
    /// and no surrounding spaces.</param>
    /// <exception cref="ArgumentException">The key is null, empty, too long, padded, malformed Unicode or holds a control character.</exception>
    public static GameModelRef Prop(string propKey)
    {
        if (!ValidPropKey(propKey, out var why)) throw new ArgumentException(why, nameof(propKey));
        return new(GameModelRefKind.Prop, 0, propKey, default, 0, 0);
    }

    /// <summary>The model with this GUID (a <c>keen::RenderModel</c>: one of the game's, or a mod's cooked model). The
    /// GUID is checked when a service resolves the reference, not here. Since 0.2.0-dev.33.28.</summary>
    /// <param name="model">The model's GUID, not <see cref="Guid.Empty"/>.</param>
    /// <exception cref="ArgumentException"><paramref name="model"/> is <see cref="Guid.Empty"/>.</exception>
    public static GameModelRef Model(Guid model)
    {
        if (model == Guid.Empty) throw new ArgumentException("a model reference needs a model GUID", nameof(model));
        return new(model);
    }

    /// <summary>Reads the text form <see cref="Key"/> gives for a portable reference (<c>item:0x1234abcd</c>,
    /// <c>item:305441741</c>, <c>prop:Prop_Lantern_01</c>, <c>model:c6e8e512-...</c>) and <c>none</c>. False for anything else, including
    /// <c>live</c>.</summary>
    /// <param name="text">The text.</param>
    /// <param name="value">The reference; <see cref="None"/> when false is returned.</param>
    public static bool TryParse(string? text, out GameModelRef value)
    {
        value = default;
        if (text is null) return false;
        if (text == "none") return true;
        if (text.StartsWith("item:", StringComparison.Ordinal))
        {
            var s = text.AsSpan(5);
            uint id = 0;
            var ok = s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? s.Length is > 2 and <= 10 && uint.TryParse(s[2..], System.Globalization.NumberStyles.AllowHexSpecifier,
                    System.Globalization.CultureInfo.InvariantCulture, out id)
                : uint.TryParse(s, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out id);
            if (!ok || id == 0 || s.Contains('\0')) return false;
            value = new(GameModelRefKind.Item, id, null, default, 0, 0);
            return true;
        }
        if (text.StartsWith("model:", StringComparison.Ordinal))
        {
            if (!Guid.TryParseExact(text.AsSpan(6), "D", out var id) || id == Guid.Empty || text.Length != 42) return false;
            value = new(id);
            return true;
        }
        if (text.StartsWith("prop:", StringComparison.Ordinal) && ValidPropKey(text[5..], out _))
        {
            value = new(GameModelRefKind.Prop, 0, text[5..], default, 0, 0);
            return true;
        }
        return false;
    }

    /// <inheritdoc/>
    public bool Equals(GameModelRef other) => Kind == other.Kind && _item == other._item && _session == other._session &&
        _world == other._world && _instance == other._instance && _model == other._model &&
        (Kind == GameModelRefKind.LiveVisual || string.Equals(_key, other._key, StringComparison.Ordinal));

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is GameModelRef r && Equals(r);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Kind, _item, Kind == GameModelRefKind.LiveVisual ? null : _key,
        _instance, _session, HashCode.Combine(_world, _model));

    /// <summary>Equality (<see cref="Equals(GameModelRef)"/>).</summary>
    public static bool operator ==(GameModelRef a, GameModelRef b) => a.Equals(b);

    /// <summary>Inequality.</summary>
    public static bool operator !=(GameModelRef a, GameModelRef b) => !a.Equals(b);

    /// <summary>The <see cref="Key"/>.</summary>
    public override string ToString() => Key;

    // ---- Kiln-internal: live references and the native record ----

    /// <summary>A live visual reference for one verified incarnation (Kiln services only).</summary>
    internal static GameModelRef Live(EntityRef instance, ulong session, bool clientWorld, string? displayName)
    {
        if (session == 0) throw new ArgumentException("a live model needs a world session", nameof(session));
        if (instance.IsNone || instance.Serial is 0 or > uint.MaxValue) throw new ArgumentException("a live model needs a verified incarnation", nameof(instance));
        return new(GameModelRefKind.LiveVisual, 0, displayName, instance, session, clientWorld ? (byte)2 : (byte)0);
    }

    /// <summary>The live entity this reference was borrowed from (LiveVisual only; <see cref="EntityRef.None"/> otherwise).</summary>
    internal EntityRef Instance => Kind == GameModelRefKind.LiveVisual ? _instance : EntityRef.None;

    /// <summary>The world session a live reference was captured in.</summary>
    internal ulong Session => Kind == GameModelRefKind.LiveVisual ? _session : 0;

    /// <summary>True when a live reference was captured in a client world.</summary>
    internal bool ClientWorld => Kind == GameModelRefKind.LiveVisual && _world == 2;

    /// <summary>The native world kind of a live reference (KILN_WORLD_SERVER 0, KILN_WORLD_CLIENT 2).</summary>
    internal uint WorldKind => _world;

    /// <summary>The template name as UTF-8 for the native record (Prop only).</summary>
    internal byte[]? PropKeyUtf8 => Kind == GameModelRefKind.Prop && _key is not null ? Encoding.UTF8.GetBytes(_key) : null;

    internal static bool ValidPropKey(string? key, out string why)
    {
        why = "";
        if (string.IsNullOrEmpty(key)) return Fail(out why, "a prop key (template name) is required");
        if (key.Trim().Length != key.Length) return Fail(out why, "a prop key has no surrounding spaces");
        for (var i = 0; i < key.Length; i++)
        {
            if (char.IsControl(key[i])) return Fail(out why, "a prop key has no control characters");
            if (!char.IsSurrogate(key[i])) continue;
            if (!char.IsSurrogatePair(key, i)) return Fail(out why, "a prop key must be valid Unicode");
            i++;
        }
        if (Encoding.UTF8.GetByteCount(key) > MaxPropKeyBytes) return Fail(out why, $"a prop key has at most {MaxPropKeyBytes} UTF-8 bytes");
        return true;
    }

    private static bool Fail(out string why, string text)
    {
        why = text;
        return false;
    }

    private static string NameOrFallback(string? name, string fallback) => string.IsNullOrWhiteSpace(name) ? fallback : name;
}
