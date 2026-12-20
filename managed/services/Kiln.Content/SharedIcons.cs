// SPDX-License-Identifier: MIT
// The icons of the item definitions a server sends (ContentSync's "@definitions"). A PNG stays where it is: its path names nothing on a player's game,
// and nothing of it is sent. A player without the mod sees the icon the item has without the PNG: that of the item its look is like, else its base's.
// That item can be a mod's too. A Kiln before 0.2.0-dev.33.22 looks an icon up one item further and no more, and the game stops on a key its UI cache has never
// heard of, as a mod item's own is wherever its PNG isn't served. So the icon that goes out is the one at the end of the line, a game item's: past
// items that aren't sent too, and past a PNG a player has from their own copy of a mod, as the server can't know that their game serves it (on a
// start where the game keeps its own file loading, none is).
using System.Globalization;
using System.Text.Json.Nodes;

namespace Kiln;

internal sealed class SharedIcons
{
    private const int MaxHops = 16;

    private readonly Dictionary<uint, JsonObject> _byId = [];
    private readonly Dictionary<string, JsonObject> _byName = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>An item definition this server has, as kiln.content lists it, sent or not, in a world or not: the oldest of a name has it,
    /// as there.</summary>
    public void Add(Guid guid, JsonObject definition)
    {
        _byId.TryAdd(NewContent.IdOf(guid), definition);
        if (Text(definition, "name") is { } name) _byName.TryAdd(name, definition);
    }

    /// <summary>The icon a definition has where its PNG isn't: the one kept with it for that. Any other icon is as written. Null: its base's.</summary>
    public static string? WithoutFile(JsonObject definition)
    {
        var icon = Text(definition, "icon");
        return NewContent.IsPng(icon) ? Text(definition, NewContent.FallbackKey) : icon;
    }

    /// <summary>The <c>icon</c> a definition goes out with. Null: none, which is its base's.</summary>
    public string? Of(JsonObject definition)
    {
        var icon = WithoutFile(definition);
        var at = definition;
        for (var hop = 0; hop < MaxHops; hop++)
        {
            var shown = Shown(at);
            if (Find(shown) is { } next) at = next;
            else return hop == 0 ? icon : shown is null ? null : "item:" + shown;
        }
        // icons that lead round in a loop: the item under it all
        at = definition;
        for (var hop = 0; hop < MaxHops; hop++)
        {
            var under = Text(at, "base");
            if (Find(under) is { } next) at = next;
            else return under is null ? null : "item:" + under;
        }
        return null;
    }

    /// <summary>Gives <paramref name="sent"/>, a copy of <paramref name="definition"/>, the icon it goes out with and nothing about the file.</summary>
    public void Apply(JsonObject definition, JsonObject sent)
    {
        sent.Remove(NewContent.FallbackKey);
        if (Of(definition) is { } icon) sent["icon"] = icon;
        else sent.Remove("icon");
    }

    // the item whose icon a definition shows without its file: its icon's where kiln.content takes it ("item:<name>", or an item's GUID:
    // refs.cpp kitbash), else its base. "none", "item:" with no name (item_spec), an empty GUID or any other text leaves the base's icon on every
    // Kiln, so the line goes on through the base: a client looks the base's key up there, which is a mod item's own when the base is one.
    private static string? Shown(JsonObject definition) => WithoutFile(definition) switch
    {
        { Length: > 5 } icon when icon.StartsWith("item:", StringComparison.Ordinal) => icon[5..],
        { Length: 36 } icon when Guid.TryParse(icon, out var guid) && guid != Guid.Empty => icon,
        _ => Text(definition, "base"),
    };

    private JsonObject? Find(string? item)
    {
        if (item is null) return null;
        if (Named(item) is { } whole) return whole;
        // "item:<name>.<field>": kiln.content takes the item before a dot (refs.cpp item_spec), and so its icon
        for (var dot = item.IndexOf('.'); dot > 0; dot = item.IndexOf('.', dot + 1))
            if (Named(item[..dot]) is { } part) return part;
        return null;
    }

    private JsonObject? Named(string item)
    {
        if (_byName.TryGetValue(item, out var named)) return named;
        if (Guid.TryParse(item, out var guid)) return _byId.GetValueOrDefault(NewContent.IdOf(guid));
        return item.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && uint.TryParse(item.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var id)
            ? _byId.GetValueOrDefault(id) : null;
    }

    private static string? Text(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;
}
