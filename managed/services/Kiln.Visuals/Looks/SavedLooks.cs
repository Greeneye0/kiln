// SPDX-License-Identifier: MIT
// What keeps a character's saved look (Kiln's look layer in the character's carried data, "kiln-looks" key "look") from being
// lost. It may only be replaced or emptied by a change made after it was read:
// - One that is read and holds no look (another Kiln's format, an edited file) is never written over: it stays saved, and
//   when another look has to be saved it is kept beside it first, under KeptName. It travels with the character like the
//   look itself.
// - What a mod set before the character was known is joined with the saved look (InitialLayer): the saved look wins.
// - While another look is saved than the one that shows (a handler canceled its arrival), only what a change changes goes
//   into the saved one (WithEdits).
// - Reading it writes nothing (TryRead).
using System.Text.Json;

namespace Kiln;

internal static class SavedLooks
{
    private const string Owner = LiveAppearanceHost.Owner, KeyName = LiveAppearanceHost.KeyName;

    /// <summary>The name a look that can't be read is kept under when another one is saved; the next ones get "-2" and so
    /// on. Kiln 33.x uses the same names.</summary>
    internal const string KeptName = "look-unreadable";

    /// <summary>Looks that can't be read kept beside the saved one at most: they count for the limits of an import.</summary>
    internal const int MaxKept = 4;

    private static readonly JsonSerializerOptions Json = new() { IncludeFields = true };   // as the store's

    /// <summary>Characters whose unreadable look is in the log already (tick thread).</summary>
    private static readonly HashSet<CharacterKey> Told = [], Full = [];

    /// <summary>Reads the saved look. True with null: none is saved. False: one is, and it can't be read (logged once). From
    /// the stored text: the store keeps an object CharacterData.Carried.TryGet gave out and writes that at the next save,
    /// without what this Kiln doesn't know of it.</summary>
    internal static bool TryRead(CharacterKey character, out LookOverlayValue? look)
    {
        look = null;
        CharacterData.EnsureStarted();   // as CharacterData.Carried: looks travel, whichever service started first
        if (Stored(character, KeyName) is not { } json) return true;
        string why;
        try
        {
            var saved = JsonSerializer.Deserialize<LookOverlayValue>(json, Json);
            if (saved is null) return true;
            if (saved.Places?.ContainsValue(null!) != true && saved.Regions?.Contains(null!) != true)
            {
                Told.Remove(character);
                look = saved.Copy();
                return true;
            }
            why = "an entry of it is null";
        }
        catch (JsonException e)
        {
            why = e.Message;
        }
        if (Told.Add(character))
            Log($"the saved look of character {character.Text} can't be read, so it isn't shown. It stays saved as it is ({why})");
        return false;
    }

    /// <summary>Before another look is saved or the saved one is removed: one that can't be read is kept under another name.
    /// False: every such name is taken, and the saved one must stay.</summary>
    internal static bool MakeRoom(CharacterKey character)
    {
        if (TryRead(character, out _) || Stored(character, KeyName) is not { } json) return true;
        for (var n = 1; n <= MaxKept; n++)
        {
            var name = n == 1 ? KeptName : $"{KeptName}-{n}";
            var kept = Stored(character, name);
            if (kept == json) return true;
            if (kept is not null) continue;
            CharacterStore.WriteOwned(CharacterData.CarriedPrefix, character, Owner, name, json);
            Log($"character {character.Text} gets another look; the saved one that can't be read is kept beside it as \"{name}\"");
            return true;
        }
        if (Full.Add(character))
            Log($"a new look of character {character.Text} lasts for this visit only: {MaxKept} saved looks that can't be read are kept already");
        return false;
    }

    private static string? Stored(CharacterKey character, string name) =>
        CharacterStore.ReadOwned(CharacterData.CarriedPrefix, character, Owner, name);

    private static void Log(string text) => Backend.Current.Log(0, LogLevel.Warn, "looks: " + text);

    /// <summary>Two layers hold the same look (null: none).</summary>
    internal static bool Same(LookOverlayValue? a, LookOverlayValue? b) => a is null ? b is null || b.IsEmpty : a.SameAs(b);

    /// <summary>The saved look joined with what a mod set before the character was known (<paramref name="pending"/>): every
    /// field the saved look has stays, what it doesn't have comes from the mod, and what either hides is hidden. Of two
    /// presets the saved one stays with its own body and colours: parts of two bodies aren't mixed.</summary>
    internal static LookOverlayValue? InitialLayer(LookOverlayValue? pending, LookOverlayValue? carried)
    {
        if (pending is null || pending.IsEmpty) return carried;
        if (carried is null || carried.IsEmpty) return pending.Copy();
        var o = carried.Copy();
        var add = pending.Copy();
        if (o.Preset == 0 || add.Preset == 0)
        {
            static uint Or(uint saved, uint set) => saved != 0 ? saved : set;
            o.Body ??= add.Body;
            o.Preset = Or(o.Preset, add.Preset);
            o.Voice = Or(o.Voice, add.Voice);
            o.Hair = Or(o.Hair, add.Hair);
            o.Beard = Or(o.Beard, add.Beard);
            o.HairColor = Or(o.HairColor, add.HairColor);
            o.BeardColor = Or(o.BeardColor, add.BeardColor);
            o.Skin = Or(o.Skin, add.Skin);
            o.EyeBrows = Or(o.EyeBrows, add.EyeBrows);
            o.Eyes = Or(o.Eyes, add.Eyes);
            foreach (var (slot, item) in add.Parts ?? []) (o.Parts ??= new(StringComparer.OrdinalIgnoreCase)).TryAdd(slot, item);
            foreach (var (place, part) in add.Places ?? []) (o.Places ??= new(StringComparer.Ordinal)).TryAdd(place, part);
        }
        o.Shape ??= add.Shape;
        if (add.Regions is { Count: > 0 } hidden) o.Regions = [.. (o.Regions ?? []).Union(hidden, StringComparer.Ordinal)];
        return o;
    }

    /// <summary><paramref name="layer"/> with what changed between <paramref name="before"/> and <paramref name="now"/>, and
    /// without what the change picked as a game value: a field that shows something else afterwards
    /// (<paramref name="shown"/>, <paramref name="shows"/>; null: the layers alone tell). Null when nothing is left. A new
    /// preset replaces the parts and places, as at the barber.</summary>
    internal static LookOverlayValue? WithEdits(LookOverlayValue? layer, LookOverlayValue? before, LookOverlayValue? now,
        CharacterLook? shown = null, CharacterLook? shows = null)
    {
        var (was, has) = (before ?? new(), now ?? new());
        bool Picked<T>(Func<CharacterLook, T> field) =>
            shown is not null && shows is not null && !EqualityComparer<T>.Default.Equals(field(shown), field(shows));
        var o = AppearanceRuntime.WithRegionEdits(layer, was.Regions, has.Regions)?.Copy() ?? new();
        static uint Edit(uint kept, uint was, uint has, bool picked) => picked || has != was ? has : kept;
        if (has.Body != was.Body || Picked(l => l.Body)) o.Body = has.Body;
        o.Preset = Edit(o.Preset, was.Preset, has.Preset, Picked(l => l.Preset));
        o.Voice = Edit(o.Voice, was.Voice, has.Voice, Picked(l => l.Voice));
        o.Hair = Edit(o.Hair, was.Hair, has.Hair, Picked(l => l.Hair));
        o.Beard = Edit(o.Beard, was.Beard, has.Beard, Picked(l => l.Beard));
        o.HairColor = Edit(o.HairColor, was.HairColor, has.HairColor, Picked(l => l.HairColor));
        o.BeardColor = Edit(o.BeardColor, was.BeardColor, has.BeardColor, Picked(l => l.BeardColor));
        o.Skin = Edit(o.Skin, was.Skin, has.Skin, Picked(l => l.Skin));
        o.EyeBrows = Edit(o.EyeBrows, was.EyeBrows, has.EyeBrows, Picked(l => l.EyeBrows));
        o.Eyes = Edit(o.Eyes, was.Eyes, has.Eyes, Picked(l => l.Eyes));
        if (has.ShapeOf() != was.ShapeOf()) o.Shape = has.Shape;
        var body = has.Preset != was.Preset || Picked(l => l.Preset);
        o.Parts = Edited(o.Parts, was.Parts, has.Parts, body, StringComparer.OrdinalIgnoreCase, static (a, b) => a == b);
        o.Places = Edited(o.Places, was.Places, has.Places, body, StringComparer.Ordinal, static (a, b) => a.SameAs(b));
        return o.IsEmpty ? null : o.Copy();
    }

    private static Dictionary<string, T>? Edited<T>(Dictionary<string, T>? kept, Dictionary<string, T>? was, Dictionary<string, T>? has,
        bool all, StringComparer names, Func<T, T, bool> same)
    {
        if (all) return has;
        var d = new Dictionary<string, T>(kept ?? [], names);
        foreach (var name in (was ?? []).Keys)
            if (has?.ContainsKey(name) != true) d.Remove(name);
        foreach (var (name, v) in has ?? [])
            if (was is null || !was.TryGetValue(name, out var w) || !same(w, v)) d[name] = v;
        return d.Count == 0 ? null : d;
    }
}
