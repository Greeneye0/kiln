// SPDX-License-Identifier: MIT
// Display names: the name players see for a game thing, on every Kiln API type that names one (since 0.2.0-dev.31.35).
// The rules (docs/kiln/modding/display-names.md):
//  - a DisplayName is never null and never a debug name as it stands ("Material_T2_Ore_Copper");
//  - it is the first of: the game's own text (Game) -> the English names Kiln ships (Catalog) -> the texts of the mod that
//    added the thing (Mod) -> a readable name made from its debug name (Derived, FromDebugName below);
//  - the game's text is in the game's text language on a game client (GameTextStore: the client's loca tables), English on
//    a dedicated server when it has a Kiln catalog of the owner's game (Kiln.Content's Texts; a server's own data has no
//    texts: docs/re/world-status.md section 12).
// This file holds the pieces every service shares: the derived name, the choice between the sources, the game's text of a
// loca tag, and the name tags of the game's buffs and skill nodes (read from its resources, as Kiln.Items' GameNames reads
// workshops and recipes), and (since 0.2.0-dev.32, displayname-reg) the table of resolvers that name registry entries and
// view entries by their Kiln ids (Entry: the services that know the things register at their start). Nothing here waits on
// the caller's thread or throws: a table not read yet answers null (the next source answers) and starts the read in the
// background.
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Kiln;

/// <summary>Where a <c>DisplayName</c> came from. Since 0.2.0-dev.31.35 (docs/kiln/modding/display-names.md).</summary>
public enum DisplayNameSource
{
    /// <summary>Made from the thing's debug name by <see cref="DisplayNames.FromDebugName"/> ("Material_T2_Ore_Copper" is
    /// "Copper Ore (T2)"): no source had a name for it. Readable, but not a name the game uses.</summary>
    Derived = 0,
    /// <summary>The game's own text: on a game client in the game's text language (or the language asked for), from the
    /// game's data; on a dedicated server in English, from a Kiln catalog of the owner's game when the server has one
    /// (docs/kiln/modding/texts.md).</summary>
    Game = 1,
    /// <summary>The English names Kiln ships with itself (its item and creature catalogs).</summary>
    Catalog = 2,
    /// <summary>A mod's name for its own entry, for a game skill node it renamed, or an active per-entry registry translation (item,
    /// perk or buff). Kiln uses the player's language when the mod supplies it.</summary>
    Mod = 3,
}

/// <summary>
/// Display names: what Kiln's types answer as <c>DisplayName</c> (since 0.2.0-dev.31.35). <see cref="FromDebugName"/> is
/// the last step of every one of them: the readable name made from a debug name when nothing better is known.
/// </summary>
/// <remarks>Any thread.</remarks>
public static class DisplayNames
{
    /// <summary>The name shown when there is nothing at all to make one from (no debug name, no id).</summary>
    internal const string Unnamed = "Unnamed";

    /// <summary>The name of an inventory slot without an item (InventorySlot.DisplayName: never empty, owner 11-29).</summary>
    internal const string EmptySlot = "Empty";

    /// <summary>The name of a stack or a player item that is no item (StationStack, PlayerItem).</summary>
    internal const string NoItem = "Nothing";

    /// <summary>
    /// A readable name made from a game debug name: <c>"Material_T2_Ore_Copper"</c> is <c>"Copper Ore (T2)"</c>,
    /// <c>"Consumable_Potion_Mana_T5"</c> is <c>"Mana Potion (T5)"</c>, <c>"Enemy_Vukah_Melee"</c> is <c>"Vukah Melee"</c>,
    /// <c>"NPC_Workshop_Bard01"</c> is <c>"Workshop Bard"</c>. The rules: the parts between underscores, dashes, dots,
    /// colons and spaces lose designer markers (<c>AG2</c>, <c>hook</c>, <c>WIP</c>, <c>OLD</c>, <c>BossHealthBar</c>,
    /// <c>_DEPRECATED_</c>, <c>8k</c>); the first tier tag <c>T1</c>..<c>T9</c> moves to the end in brackets; leading kind
    /// words (<c>Material</c>, <c>Weapon</c>, <c>Armor</c>, <c>Prop</c>, <c>Enemy</c>, <c>NPC</c>, <c>Base</c>, <c>Perk</c>,
    /// ...) go as whole parts while another part follows (<c>WeaponStandWall</c> keeps its "Weapon"); the parts are split
    /// inside CamelCase; handedness (<c>1H</c>, <c>2Hander</c>), level tags (<c>lvl47</c>), <c>Loot</c>/<c>CRAFTING</c>-style
    /// markers and a trailing variant (<c>_01</c>, <c>_01_a</c>) go; a leading kind noun moves behind its qualifier (<c>Ore_Copper</c>: "Copper Ore", <c>Potion_Mana</c>: "Mana Potion"); words are capitalised, short
    /// acronyms (<c>DPS</c>), roman numerals (<c>III</c>), sizes (<c>4m</c>, <c>2x2</c>) and hexadecimal ids
    /// (<c>buff_1a2b3c4d</c>: "Buff 1a2b3c4d") stay as they are. A character's looks (the game's customization items,
    /// <c>VC_...</c>: hair, beards, body parts, which have no text of their own) are named by the part and the style:
    /// <c>"VC_Beard02_chincurtain"</c> is <c>"Beard: Chin Curtain"</c>, <c>"VC_Hair_01_02_pony_bun"</c> is
    /// <c>"Hair: Pony Bun"</c>, <c>"VC_Body_LowerArms_Female_05_elder"</c> is <c>"Lower Arms: Female Elder"</c> (since
    /// 0.2.0-dev.32.9). It is not the game's name ("Rusty Sword" is <c>Weapon_T1_1H_Sword_01</c>, made "Sword (T1)"), only a
    /// readable one.
    /// </summary>
    /// <param name="debugName">The debug name; null or blank gives "".</param>
    /// <returns>The readable name; "" only for a null or blank <paramref name="debugName"/>. A GUID is returned as it is.</returns>
    public static string FromDebugName(string? debugName)
    {
        if (string.IsNullOrWhiteSpace(debugName)) return "";
        var s = debugName.Trim();
        if (s.Length > MaxDebugName) s = s[..MaxDebugName];
        if (Guid.TryParse(s, out _)) return s;
        if (Looks(s) is { } looks) return looks;

        // the parts between separators: designer markers out, the first tier tag aside, leading kind words off (whole parts
        // only: "WeaponStandWall" keeps its "Weapon")
        string? tier = null;
        var parts = new List<string>();
        foreach (var part in Split.Split(s))
        {
            if (part.Length == 0 || NoisePart.IsMatch(part)) continue;
            if (tier is null && part.Length == 2 && part[0] is 'T' or 't' && part[1] is >= '1' and <= '9') tier = part.ToUpperInvariant();
            else parts.Add(part);
        }
        if (parts.Count == 0)
        {
            // nothing but markers (or a tier tag alone): the parts as they are
            parts = [.. Split.Split(s).Where(p => p.Length > 0)];
            tier = null;
        }
        while (parts.Count > 1 && Prefixes.Contains(parts[0]))
        {
            var kind = parts[0];
            parts.RemoveAt(0);
            if (kind.Equals("Perk", StringComparison.OrdinalIgnoreCase)) break;  // a perk's subject is no kind word: "Armor Cut"
        }

        var rest = Tokens(parts);
        if (rest.Count == 0) return s;
        var kept = new List<string>(rest.Count);
        for (var i = 0; i < rest.Count; i++)
        {
            var t = rest[i];
            if (t.Equals("lvl", StringComparison.OrdinalIgnoreCase) && i + 1 < rest.Count && IsNumber(rest[i + 1]))
            {
                i++;
                continue;
            }
            if (IsHandedness(t) || Noise.Contains(t)) continue;
            kept.Add(t);
        }
        // a trailing variant: "_01", "_01_a" (a letter only behind a number)
        while (kept.Count > 1)
        {
            if (IsNumber(kept[^1]) && !IsHexId(kept[^1])) kept.RemoveAt(kept.Count - 1);
            else if (kept.Count > 2 && kept[^1].Length == 1 && char.IsAsciiLetter(kept[^1][0]) && IsNumber(kept[^2]) && !IsHexId(kept[^2]))
                kept.RemoveAt(kept.Count - 1);
            else break;
        }
        if (kept.Count == 0) kept = rest;
        // a kind noun the game puts first: "Ore_Copper" is "Copper Ore"
        if (kept.Count > 1 && HeadNouns.Contains(kept[0]))
        {
            var head = kept[0];
            kept.RemoveAt(0);
            kept.Add(head);
        }

        var sb = new StringBuilder(s.Length + 6);
        foreach (var t in kept)
        {
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(Word(t));
        }
        if (tier is not null) sb.Append(" (").Append(tier).Append(')');
        return sb.ToString();
    }

    // ---- the derived name's pieces --------------------------------------------------------------------------------

    private const int MaxDebugName = 256;

    // Kind words the game's debug names start with (items.tsv's names, the template and roster names, a client
    // catalog's perks and templates): dropped from the front, as whole parts, while another part follows.
    private static readonly HashSet<string> Prefixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Material", "Weapon", "Armor", "Armour", "Consumable", "Food", "Ammo", "Prop", "Vanity", "Craft", "Tool", "Shield",
        "Blueprint", "Build", "BuildTool", "Block", "Collection", "Color", "Palette", "ColorPalette", "Enemy", "NPC", "Icon",
        "Ability", "Seedling", "Instrument", "VC", "Decoration", "Deco", "Animal", "Base", "Perk", "Wildlife", "Wildbeast",
    };

    // Kind nouns the game's names put first and its texts last ("Ore_Copper": "Copper Ore"; items.tsv: every name whose
    // second word ends the text more often than it starts it).
    private static readonly HashSet<string> HeadNouns = new(StringComparer.OrdinalIgnoreCase)
    {
        "Ore", "Potion", "Arrow", "Arrows", "Scroll", "Door", "Hair", "Eye", "Fabric", "Pickaxe", "Torch", "Drum", "Harp",
        "Lute", "Flute", "Sign", "Pot", "Glider", "Elixir",
    };

    // Markers for designers, not players (words inside a part too: "LootChest").
    private static readonly HashSet<string> Noise = new(StringComparer.OrdinalIgnoreCase)
    {
        "Loot", "Crafting", "Dummy", "Unused", "Placeholder",
    };

    // Whole parts that mark a designer's variant, not a name: animation graph versions (AG2), hook templates (hook, hookPtE),
    // WIP and OLD, boss health bar variants, generations (Gen0), deprecated copies, map sizes (8k), "REWARD"
    private static readonly Regex NoisePart = new(
        @"^(AG\d+|hook[A-Za-z]*|WIP|OLD|(?i:(boss)?healthbar)|Gen\d+|(?i:deprecated|backup)|\d+k|REWARD)$",
        RegexOptions.CultureInvariant);

    private static readonly Regex Split = new(@"[_\-\s.:/\\]+", RegexOptions.CultureInvariant);
    private static readonly Regex Camel = new(@"[A-Z]{2,}(?=[A-Z][a-z]|\d|$)|[A-Z]?[a-z]+|[A-Z]+|\d+", RegexOptions.CultureInvariant);
    private static readonly Regex Roman = new(@"^(?=[IVXLC]+$)C{0,3}(XC|XL|L?X{0,3})(IX|IV|V?I{0,3})$", RegexOptions.CultureInvariant);
    // a size: 4m, 50cm, 2x2
    private static readonly Regex Size = new(@"^\d+(m|cm|x\d+)$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    // A character's looks: VC_<part><variant>_<style words> ("VC_Beard02_chincurtain", "VC_Hair_04_02_frenchcrop"), or
    // VC_Body_<body part>_<words> ("VC_Body_Head_Female_04_mid_mixed"). "<Part>: <Style>"; the part alone when no style is
    // left ("VC_Body_Chest_01" is "Body: Chest"). Null for any other name.
    private static string? Looks(string s)
    {
        if (s.Length < 4 || !s.StartsWith("VC_", StringComparison.OrdinalIgnoreCase)) return null;
        var parts = Split.Split(s[3..]).Where(p => p.Length > 0).ToList();
        if (parts.Count == 0) return null;
        // the part is the first word of the first part ("Beard01": Beard); a body names its part next ("Body_LowerArms")
        var first = parts[0].TrimEnd("0123456789".ToCharArray());
        if (first.Length == 0) return null;
        var body = first.Equals("Body", StringComparison.OrdinalIgnoreCase) && parts.Count > 1;
        var part = string.Join(' ', StyleWords(body ? parts[1] : first));
        var style = new List<string>();
        foreach (var p in parts.Skip(body ? 2 : 1))
            if (!IsNumber(p) && !NoisePart.IsMatch(p))
                foreach (var w in StyleWords(p))
                    if (!Noise.Contains(w)) style.Add(w);
        if (part.Length == 0) return null;
        if (style.Count == 0) return body ? "Body: " + part : part;
        return part + ": " + string.Join(' ', style);
    }

    // A looks part's words: CamelCase split, digits out, the run-together words of the game's style names apart
    // ("chincurtain": Chin Curtain), each capitalised.
    private static IEnumerable<string> StyleWords(string part)
    {
        foreach (Match m in Camel.Matches(part))
        {
            if (IsNumber(m.Value)) continue;
            if (Compounds.TryGetValue(m.Value, out var words))
                foreach (var w in words.Split(' ')) yield return w;
            else yield return Word(m.Value.ToLowerInvariant());
        }
    }

    // The game's looks names written as one word (items.tsv's VC_ names), and the words a player reads.
    private static readonly Dictionary<string, string> Compounds = new(StringComparer.OrdinalIgnoreCase)
    {
        ["chincurtain"] = "Chin Curtain", ["muttonchops"] = "Mutton Chops", ["circlebeard"] = "Circle Beard",
        ["soulpatch"] = "Soul Patch", ["longtied"] = "Long Tied", ["frenchcrop"] = "French Crop", ["spacebuns"] = "Space Buns",
        ["widelong"] = "Wide Long", ["hightop"] = "High Top", ["haircap"] = "Hair Cap", ["sideparting"] = "Side Parting",
    };

    private static List<string> Tokens(List<string> parts)
    {
        var list = new List<string>();
        foreach (var part in parts)
        {
            if (IsTier(part) || IsHandedness(part) || IsHexId(part) || Size.IsMatch(part))
            {
                list.Add(Size.IsMatch(part) ? part.ToLowerInvariant() : part);
                continue;
            }
            if (Hander.IsMatch(part)) continue;  // 1Hander, 2Hander: handedness
            foreach (Match m in Camel.Matches(part)) list.Add(m.Value);
        }
        return list;
    }

    private static readonly Regex Hander = new(@"^\d+Hander$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static bool IsTier(string t) => t.Length == 2 && t[0] is 'T' or 't' && char.IsAsciiDigit(t[1]);

    private static bool IsHandedness(string t) => t.Length >= 2 && t[^1] is 'H' or 'h' && t.AsSpan(0, t.Length - 1).IndexOfAnyExceptInRange('0', '9') < 0;

    private static bool IsNumber(string t) => t.Length > 0 && t.AsSpan().IndexOfAnyExceptInRange('0', '9') < 0;

    // "0x8755c335", or eight hexadecimal digits with at least one digit ("1a2b3c4d", "00000099": the catalog's buff_ and
    // skill_ ids, Kiln's item_ fallback); eight letters a-f alone are a word
    private static bool IsHexId(string t)
    {
        if (t.Length > 2 && t[0] == '0' && t[1] is 'x' or 'X') return t.AsSpan(2).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0;
        if (t.Length != 8 || t.AsSpan().IndexOfAnyExcept("0123456789abcdefABCDEF") >= 0) return false;
        return t.AsSpan().IndexOfAnyInRange('0', '9') >= 0;
    }

    private static string Word(string t)
    {
        if (IsHexId(t)) return t.ToLowerInvariant();
        if (Size.IsMatch(t)) return t.ToLowerInvariant();
        if (IsHandedness(t) || IsTier(t)) return t.ToUpperInvariant();
        var upper = t.AsSpan().IndexOfAnyInRange('a', 'z') < 0;
        if (upper && (Roman.IsMatch(t) || t.Length <= 3)) return t;  // III, DPS, NPC, XP
        if (upper) return t[0] + t[1..].ToLowerInvariant();          // CRAFTING-style words
        return char.ToUpperInvariant(t[0]) + t[1..];
    }

    // ---- the choice -----------------------------------------------------------------------------------------------

    private static readonly Regex Markup = new("<[^<>]{1,64}>", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>A text as a name: markup tags out, trimmed; null when nothing is left.</summary>
    internal static string? Clean(string? s)
    {
        if (s is null) return null;
        if (s.IndexOf('<') >= 0) s = Markup.Replace(s, "");
        s = s.Trim();
        return s.Length > 0 ? s : null;
    }

    /// <summary>The first name of the chain (docs/kiln/modding/display-names.md): <paramref name="game"/>,
    /// <paramref name="catalog"/>, <paramref name="mod"/>, else <see cref="FromDebugName"/> of
    /// <paramref name="debugName"/>, else of <paramref name="fallback"/> (an id: "buff_1a2b3c4d"), else "Unnamed". Never
    /// null or empty.</summary>
    internal static (string Name, DisplayNameSource Source) Pick(string? game, string? catalog, string? mod, string? debugName,
        string? fallback = null)
    {
        if (Clean(game) is { } g) return (g, DisplayNameSource.Game);
        if (Clean(catalog) is { } c) return (c, DisplayNameSource.Catalog);
        if (Clean(mod) is { } m) return (m, DisplayNameSource.Mod);
        return (Derived(debugName, fallback), DisplayNameSource.Derived);
    }

    /// <summary><see cref="FromDebugName"/> of <paramref name="debugName"/>, else of <paramref name="fallback"/>, else
    /// "Unnamed".</summary>
    internal static string Derived(string? debugName, string? fallback = null)
    {
        var d = FromDebugName(debugName);
        if (d.Length == 0) d = FromDebugName(fallback);
        return d.Length > 0 ? d : Unnamed;
    }

    // ---- the game's texts -----------------------------------------------------------------------------------------

    /// <summary>Tests: the English catalog's text of a tag (what Kiln.Content's Texts answers on a server); null: Texts.</summary>
    internal static Func<uint, string?>? EnglishOverride;

    private static Func<uint, string?>? _english;
    private static int _englishTried;

    /// <summary>The game's text of a loca tag as a name (no markup, trimmed), in <paramref name="language"/> (null: the
    /// game's text language; "en-us" on a server): the game's own table on a game client; for English, also the English
    /// table of a Kiln catalog (Kiln.Content's <c>Texts</c>: a server's only source, a client's until its own table is
    /// read). Null for tag 0, an unknown tag, a table not read yet (this starts the read), and a server without a catalog.</summary>
    internal static string? GameText(uint tag, string? language = null)
    {
        if (tag == 0) return null;
        var lang = "en-us";
        try
        {
            lang = GameTextStore.Resolve(language);
            if (GameTextStore.Unavailable is null && Clean(GameTextStore.Text(tag, lang)) is { } own) return own;
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or NotSupportedException or KilnUnavailableException)
        {
            // the English catalog below, for English
        }
        return lang is "en" or "en-us" or "en-gb" ? Clean(English(tag)) : null;
    }

    // Kiln.Content's Texts (Texts.Preload, then GetPlain once it is loaded: never waits), found by reflection: Kiln.Content
    // compiles against Kiln.Api, not the other way round (as DefinedNames finds ContentNames).
    private static string? English(uint tag)
    {
        if (EnglishOverride is { } o) return o(tag);
        if (Interlocked.Exchange(ref _englishTried, 1) == 0)
        {
            try
            {
                var texts = Type.GetType("Kiln.Texts, Kiln.Content");
                var preload = texts?.GetMethod("Preload", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static, Type.EmptyTypes);
                var plain = texts?.GetMethod("GetPlain", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static, [typeof(uint)]);
                if (preload != null && plain != null)
                {
                    var load = preload.CreateDelegate<Func<Task<bool>>>();
                    var get = plain.CreateDelegate<Func<uint, string?>>();
                    Volatile.Write(ref _english, t =>
                    {
                        var loaded = load();
                        return loaded.IsCompletedSuccessfully && loaded.Result ? get(t) : null;
                    });
                }
            }
            catch (Exception e) when (e is TypeLoadException or System.IO.FileNotFoundException or System.IO.FileLoadException or ArgumentException
                                           or MemberAccessException or BadImageFormatException)
            {
                Backend.Current.Log(0, LogLevel.Debug, $"display names: the English text catalog is not available: {e.Message}");
            }
        }
        try
        {
            return Volatile.Read(ref _english) is { } f ? f(tag) : null;
        }
        catch (Exception e) when (e is InvalidOperationException or System.IO.IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>A loca-tagged thing's name: the game's text of <paramref name="tag"/>, else derived from
    /// <paramref name="debugName"/> (else <paramref name="fallback"/>).</summary>
    internal static (string Name, DisplayNameSource Source) OfTag(uint tag, string? debugName, string? fallback = null, string? language = null) =>
        Pick(GameText(tag, language), null, null, debugName, fallback);

    // ---- items (Kiln.Items), for the types of services that do not reference it ------------------------------------

    /// <summary>Tests: what Kiln.Items would answer for the item itself (and for the item shown, without
    /// <see cref="ItemAsShownOverride"/>).</summary>
    internal static Func<uint, string?, (string Name, DisplayNameSource Source)?>? ItemOverride;

    /// <summary>Tests: what Kiln.Items would answer for the item a slot or a hand shows (<see cref="ItemAsShown"/>).</summary>
    internal static Func<uint, string?, (string Name, DisplayNameSource Source)?>? ItemAsShownOverride;

    // Resolve all three Kiln.Items readers together on first use. A second caller must not see a partially
    // initialized set and mistake a catalog item for an unknown one.
    private static class ItemReaders
    {
        internal static readonly Func<uint, string?, (string Name, DisplayNameSource Source)?>? Own, Shown;
        internal static readonly Func<uint, string?>? DebugName;

        static ItemReaders()
        {
            try
            {
                const System.Reflection.BindingFlags Any = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public |
                                                           System.Reflection.BindingFlags.NonPublic;
                var names = Type.GetType("Kiln.ItemNames, Kiln.Items");
                Own = names?.GetMethod("Known", Any, [typeof(uint), typeof(string)])?.CreateDelegate<Func<uint, string?, (string, DisplayNameSource)?>>();
                Shown = names?.GetMethod("KnownAsShown", Any, [typeof(uint), typeof(string)])?.CreateDelegate<Func<uint, string?, (string, DisplayNameSource)?>>();
                DebugName = names?.GetMethod("DebugNameOf", Any, [typeof(uint)])?.CreateDelegate<Func<uint, string?>>();
            }
            catch (Exception e) when (e is TypeLoadException or System.IO.FileNotFoundException or System.IO.FileLoadException or ArgumentException
                                           or MemberAccessException or BadImageFormatException)
            {
                Backend.Current.Log(0, LogLevel.Debug, $"display names: item names are not available: {e.Message}");
            }
        }
    }

    /// <summary>An item's name as <c>ItemInfo.DisplayName</c> gives it (Kiln.Items' chain: the game's text, Kiln's shipped name,
    /// the mod's name), else derived from <paramref name="debugName"/> (else <c>item_&lt;id&gt;</c>). It names the item itself
    /// (a placed prop's item, a voxel material's label), never the building tool a slot shows for it: for what sits in a
    /// slot or a hand use <see cref="ItemAsShown"/>. Kiln.Items is found by reflection: the services that name items without
    /// referencing it (Kiln.Build's props, Kiln.Content's voxel materials) use this.</summary>
    internal static (string Name, DisplayNameSource Source) Item(uint id, string? debugName, string? language = null)
    {
        if (id != 0 && ItemLookup(id, language, shown: false) is { } known) return known;
        return (Derived(debugName, id == 0 ? null : $"item_{id:x8}"), DisplayNameSource.Derived);
    }

    /// <summary>The name players see for an item in a slot or a hand (since 0.2.0-dev.32.1): as <see cref="Item"/>, of the item
    /// the game shows for it (Kiln.Items' <c>Items.ShownAs</c>: a building tool's slot holds the shape or brush last picked
    /// with it and is named as the tool), as <c>InventorySlot.DisplayName</c> gives it. Kiln.Players' <c>PlayerItem</c> (a held,
    /// worn or used item) uses this.</summary>
    internal static (string Name, DisplayNameSource Source) ItemAsShown(uint id, string? debugName, string? language = null)
    {
        if (id != 0 && ItemLookup(id, language, shown: true) is { } known) return known;
        return (Derived(debugName, id == 0 ? null : $"item_{id:x8}"), DisplayNameSource.Derived);
    }

    private static (string Name, DisplayNameSource Source)? ItemLookup(uint id, string? language, bool shown)
    {
        if (shown && ItemAsShownOverride is { } so) return so(id, language);
        if (ItemOverride is { } o) return o(id, language);
        try
        {
            var f = shown ? ItemReaders.Shown ?? ItemReaders.Own : ItemReaders.Own;
            return f?.Invoke(id, language);
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or NotSupportedException or KilnUnavailableException)
        {
            return null;
        }
    }

    /// <summary>An item's name when it can name another object. Ignore blank text and derived item ids
    /// so the object can use its own fallback instead.</summary>
    internal static (string Name, DisplayNameSource Source)? KnownItem(ItemId item, string? language = null)
    {
        if (item.IsNone || ItemLookup(item.Value, language, shown: false) is not { } known ||
            known.Source == DisplayNameSource.Derived || Clean(known.Name) is not { } name) return null;
        return (name, known.Source);
    }

    /// <summary>The shipped debug name of the item itself, or null for an unknown id. No world required.</summary>
    internal static string? ItemDebugName(uint id)
    {
        try
        {
            return ItemReaders.DebugName?.Invoke(id);
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or NotSupportedException or KilnUnavailableException)
        {
            return null;
        }
    }

    // ---- buffs and skill nodes -------------------------------------------------------------------------------------

    // Installed by Kiln.Content when active stock buff/perk translations are available.
    // Stock tags remain shared across entries; clones deliberately inherit the unmodified stock tag.
    internal static volatile Func<uint, uint>? StockOriginalTag;
    internal static volatile Func<uint, bool, string, string?>? StockBuffLabel;
    internal static volatile Func<uint, bool, string, string?>? StockPerkLabel;

    internal static void InstallStockTextReaders(
        Func<uint, bool, string, string?> perkLabel,
        Func<uint, bool, string, string?> buffLabel,
        Func<uint, uint> originalTag)
    {
        StockPerkLabel = perkLabel;
        StockBuffLabel = buffLabel;
        StockOriginalTag = originalTag;
        lock (ResourceTags)
        {
            if (ResourceTags.Count > 0)
                foreach (var key in ResourceTags.Keys.ToArray())
                    ResourceTags[key] = originalTag(ResourceTags[key]);
        }
        GameNameTags.Buffs.Rebase(originalTag);
    }

    internal static string? EditedBuff(uint id, bool description, string? language) =>
        StockBuffLabel?.Invoke(id, description, GameTextStore.Resolve(language)) is { } raw &&
        GameTextData.Plain(raw) is { Length: > 0 } plain ? plain : null;

    internal static string? EditedPerk(uint id, bool description, string? language) =>
        StockPerkLabel?.Invoke(id, description, GameTextStore.Resolve(language)) is { } raw &&
        GameTextData.Plain(raw) is { Length: > 0 } plain ? plain : null;

    /// <summary>A buff's name (BuffTypeId <paramref name="id"/>): an active stock-buff registry translation first
    /// (<see cref="DisplayNameSource.Mod"/>), else the game's text of its name tag
    /// (<c>BuffTypeCollectionResource.buffs[].name</c>), else the English name Kiln ships for it (<see cref="GameBuffNames"/>: a
    /// dedicated server's, which has no texts; since 0.2.0-dev.32.37), else "Buff 1a2b3c4d" (the catalog's <c>buff_&lt;id&gt;</c>).</summary>
    internal static (string Name, DisplayNameSource Source) Buff(uint id, string? language = null) =>
        EditedBuff(id, false, language) is { } edited
            ? (edited, DisplayNameSource.Mod)
            : Pick(GameText(GameNameTags.Buffs.Tag(id), language), GameBuffNames.English(id), null, $"buff_{id:x8}");

    /// <summary>A skill node's name (SkillNodeId <paramref name="id"/>): the game's text of its name tag
    /// (<c>SkillTreeResource.nodes[].name</c>), else Kiln's own text of that tag (<see cref="DisplayNameSource.Mod"/>: a
    /// mod's node, or a game node a <c>GameTree.Edit</c> renamed: the served tree names a tag the game's tables do not
    /// hold, kiln#395), else <paramref name="debugName"/> derived, else "Skill 81d8b64f" (the catalog's
    /// <c>skill_&lt;id&gt;</c>).</summary>
    internal static (string Name, DisplayNameSource Source) SkillNode(uint id, string? debugName = null, string? language = null)
    {
        var tag = GameNameTags.Skills.Tag(id);
        var game = GameText(tag, language);
        return Pick(game, null, game is null ? OwnText(tag, language) : null, debugName, $"skill_{id:x8}");
    }

    // Kiln.Content's Texts.Own, found by reflection as English is: the text Kiln itself gives a tag it made, in the language
    // the name is asked in. Any thread, either side; null for the game's tags and without Kiln.Content.
    private static string? OwnText(uint tag, string? language)
    {
        if (tag == 0 || OwnTexts.Own is not { } own) return null;
        try
        {
            return own(tag, GameTextStore.Resolve(language));
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or NotSupportedException or KilnUnavailableException)
        {
            return null;
        }
    }

    // Looked up once, found or not: a server without Kiln.Content has no game text for any node, so every name asks here. In a
    // static constructor, so a second thread waits for the answer instead of missing a mod's name (as ItemReaders).
    private static class OwnTexts
    {
        internal static readonly Func<uint, string?, string?>? Own;

        static OwnTexts()
        {
            try
            {
                Own = Type.GetType("Kiln.Texts, Kiln.Content")?.GetMethod("Own",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static, [typeof(uint), typeof(string)])
                    ?.CreateDelegate<Func<uint, string?, string?>>();
            }
            catch (Exception e) when (e is TypeLoadException or System.IO.FileNotFoundException or System.IO.FileLoadException or ArgumentException
                                           or MemberAccessException or BadImageFormatException)
            {
                Backend.Current.Log(0, LogLevel.Debug, $"display names: the texts mods give are not available: {e.Message}");
            }
        }
    }

    // ---- a resource's own name (perks) -----------------------------------------------------------------------------

    private static readonly Dictionary<(Guid, uint), uint> ResourceTags = new();

    /// <summary>Tests: a resource's name tag; null: the game's resource.</summary>
    internal static Func<Guid, string, uint?>? ResourceTagOverride;

    /// <summary>The loca tag in field <paramref name="field"/> of the game's resource <paramref name="guid"/> of type
    /// <paramref name="type"/> (a keen::Perk's <c>name</c>): a 16-byte LocaTag reference hashed, a 4-byte tag id as it is.
    /// 0 when the resource, the type or the field is not there. Read once per resource (any thread; one resource read).</summary>
    internal static uint ResourceNameTag(Guid guid, string type, string field = "name")
    {
        if (guid == Guid.Empty) return 0;
        if (ResourceTagOverride is { } o) return o(guid, type) ?? 0;
        try
        {
            if (!ResourceStore.Available || !GameTypes.Available || GameTypes.Find(type) is not { } t) return 0;
            lock (ResourceTags)
                if (ResourceTags.TryGetValue((guid, t.Hash), out var known)) return known;
            if (t.Resolved.Field(field) is not { } f || f.Type.Size is not (16 or 4)) return 0;
            if (ResourceStore.Read(new ResourceId(guid, t.Hash, 0)) is not { } bytes) return 0;  // not served (yet): ask again later
            var tag = f.Offset + f.Type.Size > bytes.Length ? 0
                : f.Type.Size == 16 ? GameTextData.Fnv16(bytes.AsSpan(f.Offset, 16))
                : System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(f.Offset));
            if (type == "keen::Perk") tag = StockOriginalTag?.Invoke(tag) ?? tag;
            lock (ResourceTags)
            {
                if (ResourceTags.Count > 50_000) ResourceTags.Clear();
                ResourceTags[(guid, t.Hash)] = tag;
            }
            return tag;
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or NotSupportedException or KilnUnavailableException)
        {
            return 0;
        }
    }

    // ---- registry entries and views (since 0.2.0-dev.32) -------------------------------------------------------------

    /// <summary>What a service knows of one entry of a registry or a view, by its Kiln id (<c>game:material_t1_wood_logs</c>):
    /// the first of the game's text, Kiln's catalog and the mod's name it has, or a name derived from the thing's own debug
    /// name (its case and its words, which a Kiln id lost); null when the service does not know the id (the next step, a
    /// name made from the id, answers). Any thread; it must never wait (a table not read yet answers null and starts the
    /// read). A resolver that throws is caught: that read answers the name made from the id and nothing is remembered.</summary>
    internal delegate (string Name, DisplayNameSource Source)? EntryResolver(string id);

    // the resolvers, by registry or view name (one namespace: a view never has a registry's name unless it is that registry's)
    private sealed record EntryRegistration(EntryResolver Resolve);
    private static readonly Dictionary<string, EntryRegistration> EntryResolvers = new(StringComparer.Ordinal);

    // The services whose start registers a registry's resolver (ServiceTick.AutoStart starts them at the first service tick):
    // asked once for a registry that has none yet (a read before that tick: a GameStart registry callback), so a name never
    // depends on which service a mod happened to load. Each type has a static Register() that only registers resolvers.
    private static readonly Dictionary<string, (string Assembly, string Type)> EntryProviders = new(StringComparer.Ordinal)
    {
        ["items"] = ("Kiln.Items", "Kiln.ItemRegistryNames"),
        ["lore"] = ("Kiln.Registry", "Kiln.Registry.LoreNames"),
        ["loot"] = ("Kiln.Items", "Kiln.ItemRegistryNames"),
        ["stations"] = ("Kiln.Items", "Kiln.ItemRegistryNames"),
        ["itemInfo"] = ("Kiln.Items", "Kiln.ItemRegistryNames"),
        ["creatures"] = ("Kiln.Spawn", "Kiln.TemplateRegistryNames"),
        ["impacts"] = ("Kiln.Spawn", "Kiln.TemplateRegistryNames"),
        ["storage"] = ("Kiln.Spawn", "Kiln.TemplateRegistryNames"),
        ["spawns"] = ("Kiln.Spawn", "Kiln.TemplateRegistryNames"),
        ["movement"] = ("Kiln.Spawn", "Kiln.TemplateRegistryNames"),  // 0.2.0-dev.32.1 (review-movement)
        ["arsenals"] = ("Kiln.Spawn", "Kiln.TemplateRegistryNames"),
        ["drops"] = ("Kiln.Spawn", "Kiln.TemplateRegistryNames"),
        ["template"] = ("Kiln.Spawn", "Kiln.TemplateRegistryNames"),
        ["recipes"] = ("Kiln.Content", "Kiln.ContentRegistryNames"),
        ["perks"] = ("Kiln.Content", "Kiln.ContentRegistryNames"),
        ["perk"] = ("Kiln.Content", "Kiln.ContentRegistryNames"),
        ["buffs"] = ("Kiln.Content", "Kiln.ContentRegistryNames"),
        ["materials"] = ("Kiln.Content", "Kiln.ContentRegistryNames"),
        ["terrainMaterials"] = ("Kiln.Content", "Kiln.ContentRegistryNames"),
        ["mapMarkerLooks"] = ("Kiln.Markers", "Kiln.MarkerRegistryNames"),  // 0.2.0-dev.32.2 (client-looks)
    };

    private static readonly HashSet<string> EntryProvidersTried = new(StringComparer.Ordinal);

    // one answer per (registry, id): the game's text for good, any other for EntryRetryMs (a table not read yet, a service
    // not started yet, a game client's texts not loaded yet: asked again then); nothing is kept of a resolver that threw
    private static readonly Dictionary<(string Registry, string Id), (string Name, DisplayNameSource Source, long At)> EntryCache = new();
    internal const int MaxEntryCache = 16_384;
    internal const long EntryRetryMs = 10_000;

    /// <summary>Tests: the clock of the cache (Environment.TickCount64).</summary>
    internal static Func<long> EntryClock = static () => Environment.TickCount64;

    /// <summary>Tests: false keeps the service providers from being started by reflection.</summary>
    internal static bool EntryProvidersEnabled = true;

    /// <summary>A service's start: <paramref name="resolver"/> answers for the entries of <paramref name="registry"/> (a
    /// registry's or a view's name) from now on. Forgets what was answered for that registry before. Any thread.</summary>
    internal static void RegisterEntries(string registry, EntryResolver resolver)
    {
        ArgumentException.ThrowIfNullOrEmpty(registry);
        ArgumentNullException.ThrowIfNull(resolver);
        lock (EntryCache)
        {
            EntryResolvers[registry] = new EntryRegistration(resolver);
            foreach (var key in EntryCache.Keys.Where(k => k.Registry == registry).ToArray()) EntryCache.Remove(key);
        }
    }

    // Receipt only queues a plan. Client Pre may publish or retire it later without a managed callback.
    // Keep the indexed data behind each resolver, but always consult the active snapshot for these names.
    private static bool LiveEntryName(string registry) => registry switch
    {
        "buffs" => StockBuffLabel != null,
        "perks" or "perk" => StockPerkLabel != null,
        "items" or "loot" or "itemInfo" or "stations" or "recipes" => StockOriginalTag != null,
        "lore" => true,  // a mod's live title is shown the moment it is set (LoreNotes.NameOf)
        _ => false,
    };

    /// <summary>The name of an entry of a registry or a view (Kiln.Registry's entries' and views' <c>DisplayName</c>, since
    /// 0.2.0-dev.32): what the registry's resolver knows (<see cref="EntryResolver"/>: the service of the thing, or the skill
    /// tree's names), else a name made from the id (<see cref="FromId"/>). Never null or empty, never throws, never waits;
    /// except for live stock names, one dictionary read for an id answered before (the game's text for good; another answer for <see cref="EntryRetryMs"/>,
    /// then the resolver is asked again).</summary>
    internal static (string Name, DisplayNameSource Source) Entry(string? registry, string? id)
    {
        if (string.IsNullOrEmpty(id)) return (Unnamed, DisplayNameSource.Derived);
        registry ??= "";
        var live = LiveEntryName(registry);
        var now = EntryClock();
        EntryRegistration? registration;
        lock (EntryCache)
        {
            if (!live && EntryCache.TryGetValue((registry, id), out var known) &&
                (known.Source == DisplayNameSource.Game || now - known.At < EntryRetryMs))
                return (known.Name, known.Source);
            EntryResolvers.TryGetValue(registry, out registration);
        }
        if (registration is null && StartProvider(registry))
            lock (EntryCache) EntryResolvers.TryGetValue(registry, out registration);
        var resolver = registration?.Resolve ?? BuiltIn(registry);
        (string Name, DisplayNameSource Source)? found = null;
        if (resolver is not null)
        {
            try
            {
                found = resolver(id);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                // the lookup guard (displayname32): the name made from the id, and nothing remembered
                return (FromId(id), DisplayNameSource.Derived);
            }
        }
        var answer = found is { } f && Clean(f.Name) is { } name ? (name, f.Source) : (FromId(id), DisplayNameSource.Derived);
        if (live) return answer;
        lock (EntryCache)
        {
            EntryResolvers.TryGetValue(registry, out var current);
            if (!ReferenceEquals(registration, current)) return answer;
            if (EntryCache.Count >= MaxEntryCache) EntryCache.Clear();
            EntryCache[(registry, id)] = (answer.Item1, answer.Item2, now);
        }
        return answer;
    }

    /// <summary>The name of a registry's one entry (balance, world, difficulty, limits, lootRules: <c>game:balance</c>), made
    /// from the registry's name ("lootRules" is "Loot Rules"): there is no game thing to name. Derived. A registry whose name does
    /// not read as one (<see cref="SingletonNames"/>) has its entry's name there.</summary>
    internal static (string Name, DisplayNameSource Source) Singleton(string? registry) =>
        (registry is not null && SingletonNames.TryGetValue(registry, out var named) ? named : FromKilnName(registry), DisplayNameSource.Derived);

    // The one entry of a registry whose name made into words is no name a player reads well (its schema's ids.names says it):
    // difficultyUi (0.2.0-dev.32.2) holds the world settings menu's slider steps.
    private static readonly Dictionary<string, string> SingletonNames = new(StringComparer.Ordinal)
    {
        ["difficultyUi"] = "Difficulty Sliders",
    };

    /// <summary>A Kiln name (a registry's or a view's, lower camel case: <c>lootRules</c>, <c>terrainMaterials</c>,
    /// <c>npcDialog</c>) as words: "Loot Rules", "Terrain Materials", "Npc Dialog". The Derived step for a thing whose only
    /// name is Kiln's own: <see cref="FromDebugName"/>'s designer markers are the game's ("Loot" is one there), never a Kiln
    /// word. "Unnamed" for none.</summary>
    internal static string FromKilnName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return Unnamed;
        var s = name.Trim();
        if (s.Length > MaxDebugName) s = s[..MaxDebugName];
        var sb = new StringBuilder(s.Length + 8);
        var start = true;
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c is '_' or '-' or '.' or ':' or ' ' or '/')
            {
                start = true;
                continue;
            }
            // a word starts after a separator and at an upper-case letter after a lower-case one or a digit (a hex id stays whole)
            if (!start && i > 0 && char.IsAsciiLetterUpper(c) && (char.IsAsciiLetterLower(s[i - 1]) || char.IsAsciiDigit(s[i - 1])))
                start = true;
            if (start && sb.Length > 0) sb.Append(' ');
            sb.Append(start ? char.ToUpperInvariant(c) : c);
            start = false;
        }
        return sb.Length > 0 ? sb.ToString() : Unnamed;
    }

    /// <summary>A readable name made from a Kiln id: its name after the namespace, without a clash suffix
    /// (<c>game:enemy_vukah_melee~1a2b3c4d</c> is "Vukah Melee", <c>my-mod:stout_logs</c> "Stout Logs"); "Unnamed" for none.</summary>
    internal static string FromId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return Unnamed;
        var name = id.AsSpan();
        var colon = name.IndexOf(':');
        if (colon >= 0) name = name[(colon + 1)..];
        var tilde = name.IndexOf('~');
        if (tilde > 0) name = name[..tilde];
        return Derived(name.ToString(), id);
    }

    /// <summary>A game debug name as the registries' ids have it (README "Ids"): lower case, each character other than
    /// a-z, 0-9, '_', '.' and '-' as '_' (<c>Material_T1_Wood_Logs</c> is <c>material_t1_wood_logs</c>).</summary>
    internal static string StableName(string debugName)
    {
        var lower = debugName.ToLowerInvariant();
        if (lower.AsSpan().IndexOfAnyExcept("abcdefghijklmnopqrstuvwxyz0123456789_.-") < 0) return lower;
        var chars = lower.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
            if (chars[i] is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '.' or '-')) chars[i] = '_';
        return new string(chars);
    }

    /// <summary>The 32-bit hex id of a Kiln id <c>game:&lt;prefix&gt;&lt;8 hex digits&gt;</c> (<c>game:skill_4475e8dd</c>),
    /// or null when the id is not of that form.</summary>
    internal static uint? HexId(string id, string prefix)
    {
        var at = "game:".Length + prefix.Length;
        if (id.Length != at + 8 || !id.StartsWith("game:", StringComparison.Ordinal) ||
            string.CompareOrdinal(id, 5, prefix, 0, prefix.Length) != 0) return null;
        return uint.TryParse(id.AsSpan(at), System.Globalization.NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    // the names Kiln.Api has itself: the skill tree's nodes (game:skill_<node id>, the game's text of their name tag)
    private static EntryResolver? BuiltIn(string registry) => registry switch
    {
        "skills" => static id => HexId(id, "skill_") is { } node ? SkillNode(node) : null,
        _ => null,
    };

    // the provider of a registry, started once by reflection (its static Register()); true when one ran
    private static bool StartProvider(string registry)
    {
        if (!EntryProvidersEnabled || !EntryProviders.TryGetValue(registry, out var p)) return false;
        lock (EntryCache)
            if (!EntryProvidersTried.Add(p.Type)) return false;
        try
        {
            var type = Type.GetType($"{p.Type}, {p.Assembly}");
            var register = type?.GetMethod("Register", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public |
                                                       System.Reflection.BindingFlags.NonPublic, Type.EmptyTypes);
            if (register is null) return false;
            register.Invoke(null, null);
            return true;
        }
        catch (Exception e) when (e is TypeLoadException or System.IO.FileNotFoundException or System.IO.FileLoadException or ArgumentException
                                       or MemberAccessException or BadImageFormatException or System.Reflection.TargetInvocationException
                                       or TypeInitializationException)
        {
            Backend.Current.Log(0, LogLevel.Debug, $"display names: the names of {registry} are not available: {e.Message}");
            return false;
        }
    }

    /// <summary>Tests: forget what was read and what the tests set.</summary>
    internal static void ResetForTests()
    {
        EnglishOverride = null;
        ItemOverride = null;
        ItemAsShownOverride = null;
        ResourceTagOverride = null;
        StockOriginalTag = null;
        StockBuffLabel = null;
        StockPerkLabel = null;
        lock (ResourceTags) ResourceTags.Clear();
        GameNameTags.Buffs.ResetForTests();
        GameNameTags.Skills.ResetForTests();
        lock (EntryCache)
        {
            EntryCache.Clear();
            EntryResolvers.Clear();
            EntryProvidersTried.Clear();
        }
        EntryClock = static () => Environment.TickCount64;
        EntryProvidersEnabled = true;
    }
}

/// <summary>The English names of the game's buffs, read from the client's data by <c>tools/kfc/kfc.py buff-names</c> (Data/game-buff-names.tsv): a
/// dedicated server's names for them, as it has no texts of the game's. Names are text only and the table is read by buff id,
/// not by game build: on a newer build a buff the table lacks is named as before ("Buff 1a2b3c4d"), one it has keeps the name it had, and a
/// missing or unreadable table names nothing. The game's own text always wins. Since 0.2.0-dev.32.37.</summary>
internal static class GameBuffNames
{
    private const string Resource = "Kiln.game-buff-names.tsv";
    private static readonly Lazy<Dictionary<uint, string>> Table = new(Load);

    /// <summary>Tests: the table to answer from; null: the shipped one.</summary>
    internal static Dictionary<uint, string>? Override;

    /// <summary>The English name of buff <paramref name="id"/>, or null when the table has none.</summary>
    public static string? English(uint id) => (Override ?? Table.Value).GetValueOrDefault(id);

    /// <summary>How many buffs the shipped table names.</summary>
    internal static int Count => Table.Value.Count;

    internal static Dictionary<uint, string> Parse(TextReader text)
    {
        var d = new Dictionary<uint, string>();
        while (text.ReadLine() is { } line)
        {
            if (line.Length == 0 || line[0] == '#') continue;
            var tab = line.IndexOf('\t');
            if (tab <= 0 || !uint.TryParse(line.AsSpan(0, tab), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var id)) continue;
            var name = line[(tab + 1)..].Trim();
            if (name.Length > 0) d[id] = name;
        }
        return d;
    }

    private static Dictionary<uint, string> Load()
    {
        try
        {
            using var s = typeof(GameBuffNames).Assembly.GetManifestResourceStream(Resource);
            if (s == null) return new();
            using var r = new StreamReader(s, Encoding.UTF8);
            return Parse(r);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or DecoderFallbackException)
        {
            return new();
        }
    }
}

/// <summary>
/// The name tags of one list of the game's data: the elements of a resource's array, by id (a buff's BuffTypeId, a skill
/// node's id) -> the loca tag of its name. The layout comes from the game's reflection (kiln.types); a name field of 16
/// bytes is a LocaTag reference (its tag is FNV-1a-32 of the bytes), one of 4 bytes is the tag id itself. Read once, on a
/// worker, the first time a tag is asked for (answered 0 until then); a read that finds nothing is tried again after 30 s,
/// doubling to 10 minutes. With <paramref name="followServed"/> it is read again when Kiln serves another copy of the resource
/// (looked at once a second at most; the old answers stand until the new ones are read).
/// </summary>
internal sealed class GameNameTags(string resourceType, string arrayField, string idField, string nameField, bool followServed = false)
{
    /// <summary>The game's buffs: <c>keen::BuffTypeCollectionResource.buffs[] {buffTypeId, name}</c>.</summary>
    public static readonly GameNameTags Buffs = new("keen::BuffTypeCollectionResource", "buffs", "buffTypeId", "name");

    /// <summary>The game's skill tree: <c>keen::SkillTreeResource.nodes[] {id, name}</c>. Kiln serves its own copy, with the nodes
    /// mods add and rename, when a world loads the tree: a name may have been asked for before that (kiln#395).</summary>
    public static readonly GameNameTags Skills = new("keen::SkillTreeResource", "nodes", "id", "name", followServed: true);

    /// <summary>The kinds of map markers (since 0.2.0-dev.32.2): <c>keen::MapMarkerRegistryResource.mapMarkers.values[] {markerId,
    /// typeName}</c> (a client's resource; most kinds have no name tag).</summary>
    public static readonly GameNameTags MapMarkers = new("keen::MapMarkerRegistryResource", "mapMarkers.values", "markerId", "typeName");

    private readonly object _gate = new();
    private Dictionary<uint, uint>? _tags;
    private Task? _loading;
    private long _failedAt;
    private int _failures;
    private ResourceId _source;  // the resource _tags was read from
    private nint _sourceAt;      // where its bytes lay (kiln.assets never frees a served copy: another copy, another address); 0: not known
    private long _lookedAt;

    /// <summary>Tests: what a read of the resource gives, and where its bytes lie.</summary>
    internal Func<(Dictionary<uint, uint>? Tags, nint At)>? SourceForTests;

    /// <summary>Tests: how long the served copy is not looked at again.</summary>
    internal long LookEveryMs = 1000;

    /// <summary>Tests: the table to answer from.</summary>
    internal void UseForTests(Dictionary<uint, uint>? tags)
    {
        lock (_gate)
        {
            _tags = tags;
            _loading = null;
            _failedAt = 0;
            _failures = 0;
            _sourceAt = 0;
            _lookedAt = 0;
            SourceForTests = null;
            LookEveryMs = 1000;
        }
    }

    internal void ResetForTests() => UseForTests(null);

    internal void Rebase(Func<uint, uint> original)
    {
        lock (_gate)
        {
            if (_tags is null) return;
            foreach (var key in _tags.Keys.ToArray()) _tags[key] = original(_tags[key]);
        }
    }

    /// <summary>The name tag of element <paramref name="id"/>; 0 when unknown or not read yet (this starts the read).</summary>
    public uint Tag(uint id)
    {
        if (id == 0) return 0;
        lock (_gate)
        {
            if (_loading is null && (_tags is null || Replaced()) &&
                (_failedAt == 0 || Environment.TickCount64 - _failedAt >= RetryDelay.Of(_failures, 30_000, 600_000)))
                _loading = Task.Run(Load);
            return _tags is { } t && t.TryGetValue(id, out var tag) ? tag : 0;
        }
    }

    // Under _gate: whether Kiln serves another copy of the resource than the one _tags was read from.
    private bool Replaced()
    {
        if (!followServed || _sourceAt == 0) return false;
        var now = Environment.TickCount64;
        if (now - _lookedAt < LookEveryMs) return false;
        _lookedAt = now;
        if (SourceForTests is { } test) return test().At != _sourceAt;
        return ResourceStore.TryLocate(_source, out var at) && at != _sourceAt;
    }

    private void Load()
    {
        Dictionary<uint, uint>? tags = null;
        ResourceId source = default;
        nint sourceAt = 0;
        try
        {
            if (SourceForTests is { } test)
                (tags, sourceAt) = test();
            else if (ResourceStore.Available && GameTypes.Find(resourceType) is { } type && Layout(type) is { } layout)
                foreach (var id in ResourceStore.List(type.Hash))
                {
                    if (id.Part != 0) continue;
                    // located before it is read: a copy served in between is seen as another one at the next look
                    if (followServed && ResourceStore.TryLocate(id, out var at)) (source, sourceAt) = (id, at);
                    if (ResourceStore.Read(id) is { } bytes)
                    {
                        tags = Read(bytes, layout);
                        if (tags != null && ReferenceEquals(this, Buffs) && DisplayNames.StockOriginalTag is { } original)
                            foreach (var key in tags.Keys.ToArray()) tags[key] = original(tags[key]);
                        break;
                    }
                }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Backend.Current.Log(0, LogLevel.Debug, $"display names: the names of {resourceType} could not be read: {e.Message}");
            tags = null;
        }
        lock (_gate)
        {
            _loading = null;
            if (tags is { Count: > 0 })
            {
                _tags = tags;
                _source = source;
                _sourceAt = sourceAt;
                _failures = 0;
                _failedAt = 0;
            }
            else  // what was read before stands
            {
                _failedAt = Environment.TickCount64;
                _failures++;
            }
        }
    }

    /// <summary>Where the array and each element's id and name are (offsets in bytes; NameSize 16 or 4).</summary>
    internal readonly record struct TagLayout(int Array, int Stride, int Id, int IdSize, int Name, int NameSize)
    {
        /// <summary>Every read fits its element: the id (4 bytes) and the name (16 or 4).</summary>
        public bool Valid => Array >= 0 && Stride > 0 && Id >= 0 && IdSize == 4 && Name >= 0 && NameSize is 16 or 4 &&
                             Id + 4 <= Stride && Name + NameSize <= Stride;
    }

    /// <summary>The layout from the game's reflection, or null when a type or field is missing or has an unexpected shape. The array
    /// field may be a member of a member (<c>mapMarkers.values</c>): its offset is the sum of the members'.</summary>
    private TagLayout? Layout(GameType type)
    {
        var at = 0;
        var owner = type.Resolved;
        GameType? arrayType = null;
        foreach (var part in arrayField.Split('.'))
        {
            if (arrayType is not null) owner = arrayType;
            if (owner.Field(part) is not { } member) return null;
            at += member.Offset;
            arrayType = member.Type.Resolved;
        }
        if (arrayType is null || arrayType.Kind != GameTypeKind.BlobArray || arrayType.Inner?.Resolved is not { Kind: GameTypeKind.Struct } element) return null;
        if (element.Field(idField) is not { } id || element.Field(nameField) is not { } name) return null;
        var l = new TagLayout(at, element.Size, id.Offset, id.Type.Size, name.Offset, name.Type.Size);
        return l.Valid ? l : null;
    }

    /// <summary>The table of <paramref name="bytes"/> (pure; host-tested): id -> tag, the elements with id 0 or tag 0 left out.</summary>
    internal static Dictionary<uint, uint>? Read(ReadOnlySpan<byte> bytes, TagLayout l)
    {
        if (!l.Valid || !GameTextData.BlobArray(bytes, l.Array, l.Stride, out var start, out var count) || count > 100_000) return null;
        var map = new Dictionary<uint, uint>(count);
        for (var i = 0; i < count; i++)
        {
            var e = start + i * l.Stride;
            if (e + l.Stride > bytes.Length) break;
            var id = l.IdSize == 4 ? System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes[(e + l.Id)..]) : 0;
            var tag = l.NameSize == 16 ? GameTextData.Fnv16(bytes.Slice(e + l.Name, 16))
                : System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes[(e + l.Name)..]);
            if (id != 0 && tag != 0) map.TryAdd(id, tag);
        }
        return map;
    }
}
