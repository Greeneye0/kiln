// SPDX-License-Identifier: MIT
// The rows behind CharacterCatalog: one model (LookRow, the columns of tools/kfc/kfc/characterlooks.py) for Kiln's shipped
// table and the running game's data, the merge of the two, the typed snapshot (LookCatalogData) and the reader of the
// game's own lists (CharacterCatalogLive, through ReflectedResources: keen::CharacterPresetCollection on both sides,
// FbUiBundle.characterCustomizationOptions on a client).
using System.Globalization;

namespace Kiln;

/// <summary>One row: kind (preset, skin, hair, eyes, eyebrows, colour, voice, hairstyle, beard), the creator's number (0:
/// not offered), id, knowledge query id, then the kind's own columns (see tools/kfc/kfc/characterlooks.py).</summary>
internal readonly record struct LookRow(string Kind, int Number, uint Id, uint Knowledge, string[] Extra)
{
    internal string At(int i) => i < Extra.Length ? Extra[i] : "";
}

/// <summary>A set of rows. <see cref="HasUi"/>: the creator's lists are in it (the shipped table, a client's data); without
/// them (a dedicated server's data) only presets and colours (kind <c>colour</c>) are.</summary>
internal sealed class LookRows(List<LookRow> rows, bool hasUi)
{
    internal List<LookRow> Rows { get; } = rows;
    internal bool HasUi { get; } = hasUi;

    internal static readonly HashSet<string> ColorKinds = ["skin", "hair", "eyes", "eyebrows", "colour"];

    /// <summary>The shipped table's text (comments and malformed lines are skipped).</summary>
    internal static LookRows Parse(string text)
    {
        var rows = new List<LookRow>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0 || line[0] == '#') continue;
            var f = line.Split('\t');
            if (f.Length < 4
                || !int.TryParse(f[1], NumberStyles.None, CultureInfo.InvariantCulture, out var n)
                || !uint.TryParse(f[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var id)
                || !uint.TryParse(f[3], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var q)) continue;
            rows.Add(new LookRow(f[0], n, id, q, f[4..]));
        }
        return new LookRows(rows, hasUi: true);
    }

    /// <summary>The game's rows over the shipped table. A client's data (with the creator's lists) is taken whole, keeping only
    /// the table's item debug names; a server's gives the presets and the colours' values, and the table gives each colour its
    /// list and number, the voices and the styles. Colours of the game the table lacks are added as kind <c>colour</c>.</summary>
    internal static LookRows Merge(LookRows shipped, LookRows live)
    {
        if (live.HasUi)
        {
            var names = shipped.Rows.Where(r => r.Kind is "hairstyle" or "beard").GroupBy(r => r.Id)
                .ToDictionary(g => g.Key, g => g.First().At(0));
            var rows = live.Rows.Select(r => r.Kind is "hairstyle" or "beard" && r.At(0) is "" or "-" && names.TryGetValue(r.Id, out var n)
                ? r with { Extra = [n] } : r).ToList();
            return new LookRows(rows, hasUi: true);
        }
        var livePresets = live.Rows.Where(r => r.Kind == "preset").ToList();
        var liveColors = new Dictionary<uint, LookRow>();
        foreach (var r in live.Rows)
            if (ColorKinds.Contains(r.Kind)) liveColors.TryAdd(r.Id, r);
        var outRows = new List<LookRow>();
        outRows.AddRange(livePresets.Count > 0 ? livePresets : shipped.Rows.Where(r => r.Kind == "preset"));
        var seen = new HashSet<uint>();
        foreach (var r in shipped.Rows)
        {
            if (r.Kind == "preset") continue;
            if (ColorKinds.Contains(r.Kind))
            {
                seen.Add(r.Id);
                if (liveColors.TryGetValue(r.Id, out var g))
                {
                    outRows.Add(r with { Extra = [r.At(0), g.At(1), g.At(2)] });
                    continue;
                }
            }
            outRows.Add(r);
        }
        foreach (var r in live.Rows)
            if (ColorKinds.Contains(r.Kind) && seen.Add(r.Id)) outRows.Add(r with { Kind = "colour", Number = 0 });
        return new LookRows(outRows, hasUi: true);
    }
}

/// <summary>The catalog's typed lists and indexes, built once from a set of rows.</summary>
internal sealed class LookCatalogData
{
    internal CharacterPresetInfo[] Presets { get; private set; } = [];
    internal CharacterColorInfo[] AllColors { get; private set; } = [];
    internal VoicePackInfo[] Voices { get; private set; } = [];
    internal BodyPartInfo[] GameParts { get; private set; } = [];
    internal bool FromGame { get; private set; }
    internal Dictionary<uint, CharacterPresetInfo> PresetById { get; } = [];
    internal Dictionary<uint, CharacterColorInfo> ColorById { get; } = [];
    internal Dictionary<uint, VoicePackInfo> VoiceById { get; } = [];
    internal Dictionary<uint, LookItemInfo> StyleById { get; } = [];
    internal Dictionary<uint, BodyPartInfo> GamePartById { get; } = [];
    internal Dictionary<uint, string> StyleDebugNames { get; } = [];
    internal Dictionary<uint, string> PartDebugNames { get; } = [];
    private readonly Dictionary<CharacterColorKind, CharacterColorInfo[]> _colors = [];
    private readonly Dictionary<LookItemKind, LookItemInfo[]> _styles = [];
    private readonly Dictionary<BodyPartSlot, BodyPartInfo[]> _gameParts = [];

    internal IReadOnlyList<CharacterColorInfo> Colors(CharacterColorKind kind) => _colors.GetValueOrDefault(kind) ?? [];
    internal IReadOnlyList<LookItemInfo> Styles(LookItemKind kind) => _styles.GetValueOrDefault(kind) ?? [];
    internal IReadOnlyList<BodyPartInfo> GamePartsFor(BodyPartSlot slot) => _gameParts.GetValueOrDefault(slot) ?? [];

    internal static LookCatalogData From(LookRows rows, bool fromGame, string? partsText = null)
    {
        var presets = new List<CharacterPresetInfo>();
        var colors = new List<CharacterColorInfo>();
        var voices = new List<VoicePackInfo>();
        var hair = new List<LookItemInfo>();
        var beards = new List<LookItemInfo>();
        var d = new LookCatalogData();
        foreach (var r in rows.Rows)
        {
            switch (r.Kind)
            {
                case "preset":
                    var p = new CharacterPresetInfo(new(r.Id), r.Number, Body(r.At(0)), new(Hex(r.At(1))), new(Hex(r.At(2))),
                        new(Hex(r.At(3))), new(Hex(r.At(4))), new(Hex(r.At(5))), new(Hex(r.At(6))), new(Hex(r.At(7))),
                        new(Hex(r.At(8))));
                    if (d.PresetById.TryAdd(r.Id, p)) presets.Add(p);
                    break;
                case "skin" or "hair" or "eyes" or "eyebrows" or "colour":
                    var kind = r.Kind switch
                    {
                        "skin" => CharacterColorKind.Skin, "hair" => CharacterColorKind.Hair, "eyes" => CharacterColorKind.Eyes,
                        "eyebrows" => CharacterColorKind.EyeBrows, _ => CharacterColorKind.Unknown,
                    };
                    var c = new CharacterColorInfo(new(r.Id), kind, kind == CharacterColorKind.Unknown ? 0 : r.Number,
                        Rgb(r.At(0)), Rgb(r.At(1)), Guid.TryParse(r.At(2), out var g) ? g : Guid.Empty, r.Knowledge);
                    if (d.ColorById.TryAdd(r.Id, c)) colors.Add(c);
                    break;
                case "voice":
                    var v = new VoicePackInfo(new(r.Id), r.Number, Guid.TryParse(r.At(0), out var vg) ? vg : Guid.Empty, r.Knowledge);
                    if (d.VoiceById.TryAdd(r.Id, v)) voices.Add(v);
                    break;
                case "hairstyle" or "beard":
                    var s = new LookItemInfo(new(r.Id), r.Kind == "beard" ? LookItemKind.Beard : LookItemKind.Hair, r.Number, r.Knowledge);
                    (s.Kind == LookItemKind.Beard ? beards : hair).Add(s);
                    d.StyleById.TryAdd(r.Id, s);
                    if (r.At(0) is { Length: > 0 } dn && dn != "-") d.StyleDebugNames.TryAdd(r.Id, dn);
                    break;
            }
        }
        // the creator's colour lists first, each in its order; colours it doesn't list after them
        colors = colors.OrderBy(static c => c.Kind == CharacterColorKind.Unknown ? 1 : 0).ToList();
        foreach (var k in new[] { CharacterColorKind.Skin, CharacterColorKind.Hair, CharacterColorKind.Eyes, CharacterColorKind.EyeBrows })
            d._colors[k] = colors.Where(c => c.Kind == k).OrderBy(c => c.Number).ToArray();
        d._styles[LookItemKind.Hair] = hair.OrderBy(s => s.Number).ToArray();
        d._styles[LookItemKind.Beard] = beards.OrderBy(s => s.Number).ToArray();
        d.Presets = presets.Where(p => p.Offered).OrderBy(p => p.Number).Concat(presets.Where(p => !p.Offered)).ToArray();
        d.AllColors = [.. colors];
        d.Voices = voices.OrderBy(v => v.Number == 0 ? int.MaxValue : v.Number).ToArray();
        BuildGameParts(d, partsText);
        d.FromGame = fromGame;
        return d;
    }

    private static void BuildGameParts(LookCatalogData d, string? partsText)
    {
        var bySlot = new Dictionary<BodyPartSlot, List<BodyPartInfo>>();
        foreach (var slot in Enum.GetValues<BodyPartSlot>()) bySlot[slot] = [];

        foreach (var (kind, slot) in new[] { (LookItemKind.Hair, BodyPartSlot.Hair), (LookItemKind.Beard, BodyPartSlot.Beard) })
        {
            var n = 0;
            foreach (var s in d._styles[kind])
            {
                if (s.Id.IsNone) continue;
                var dbg = d.StyleDebugNames.GetValueOrDefault(s.Id.Value) ?? "";
                var bp = new BodyPartInfo(s.Id, slot, ++n, isMod: false, blockKey: null, debugName: dbg, displayName: null);
                if (d.GamePartById.TryAdd(s.Id.Value, bp))
                {
                    bySlot[slot].Add(bp);
                    if (dbg.Length > 0) d.PartDebugNames.TryAdd(s.Id.Value, dbg);
                }
            }
        }

        if (!string.IsNullOrEmpty(partsText))
        {
            foreach (var raw in partsText.Split('\n'))
            {
                var line = raw.TrimEnd('\r');
                if (line.Length == 0 || line[0] == '#') continue;
                var f = line.Split('\t');
                if (f.Length < 4
                    || !TryParsePartSlot(f[0], out var slot)
                    || !int.TryParse(f[1], NumberStyles.None, CultureInfo.InvariantCulture, out var num)
                    || !uint.TryParse(f[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var id)
                    || id == 0) continue;
                var dbg = f[3] == "-" ? "" : f[3];
                var bp = new BodyPartInfo(new(id), slot, num, isMod: false, blockKey: null, debugName: dbg, displayName: null);
                if (d.GamePartById.TryAdd(id, bp))
                {
                    bySlot[slot].Add(bp);
                    if (dbg.Length > 0) d.PartDebugNames.TryAdd(id, dbg);
                }
            }
        }

        var all = new List<BodyPartInfo>();
        foreach (var slot in Enum.GetValues<BodyPartSlot>())
        {
            var ordered = bySlot[slot].OrderBy(p => p.Number == 0 ? int.MaxValue : p.Number).ToArray();
            d._gameParts[slot] = ordered;
            all.AddRange(ordered);
        }
        d.GameParts = [.. all];
    }

    /// <summary>A <see cref="BodyPartSlot"/> by its name in any case ("chest", "eyeBrow", "UpperArms"); never a number or a
    /// comma list, which <see cref="Enum.TryParse{TEnum}(string, bool, out TEnum)"/> would also take.</summary>
    internal static bool TryParsePartSlot(string name, out BodyPartSlot slot)
    {
        var key = name.Trim();
        if (key.Length > 0 && key.All(char.IsAsciiLetter) && Enum.TryParse(key, ignoreCase: true, out slot) && Enum.IsDefined(slot))
            return true;
        slot = default;
        return false;
    }

    private LookCatalogData() { }

    private static BodyType Body(string s) => s.ToLowerInvariant() switch
    {
        "female" => BodyType.Female,
        "male" => BodyType.Male,
        _ => byte.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var b) ? (BodyType)b : BodyType.Female,
    };

    private static uint Hex(string s) =>
        uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v) ? v : 0;

    private static Color Rgb(string s) =>
        s.Length == 6 && uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v)
            ? new Color((byte)(v >> 16), (byte)(v >> 8), (byte)v)
            : new Color(0, 0, 0);
}

/// <summary>Reads the game's own look lists through ReflectedResources: the preset collection (both sides) and the UI bundle's
/// customization lists (client). Null while the game's data can't be read yet; throws when it can but doesn't have them.</summary>
internal static class CharacterCatalogLive
{
    internal static readonly Guid CollectionGuid = Guid.Parse("a1bea7fc-2122-4dd3-a471-2b815a65134b");
    internal static readonly Guid UiBundleGuid = Guid.Parse("46e14df6-fb8f-4f66-9463-e23b9e19e48e");
    private const string Ui = "characterCustomizationOptions";

    internal static LookRows? Read()
    {
        if (!ReflectedResources.Available) return null;
        var coll = ReflectedResources.Get(CollectionGuid, "keen::CharacterPresetCollection")
            ?? throw new InvalidDataException("the game has no character preset collection");
        var ui = ReflectedResources.Get(UiBundleGuid, "keen::FbUiBundle");
        var rows = new List<LookRow>();

        // presets: the creator's order is the UI list on a client; on a server the collection's player presets in its order
        // (the same order in every build measured: client 27410447)
        var ids = coll.GetAll<uint>("presets", "presetId.value");
        var offered = coll.GetAll<bool>("presets", "references.isPlayerCustomizationOption");
        var gender = coll.GetAll<long>("presets", "gender");
        string[][] fields = [.. new[]
        {
            "voicePackId.value", "hair.value", "beard.value", "hairColorPresetId.value", "beardColorPresetId.value",
            "skinColorPresetId.value", "eyeBrowColorPresetId.value", "eyeColorPresetId.value",
        }.Select(f => coll.GetAll<uint>("presets", f).Select(LookApi.Hex).ToArray())];
        var number = new Dictionary<uint, int>();
        if (ui is not null)
            foreach (var g in ui.GetAll<Guid>($"{Ui}.presets", "presetObject")) number.TryAdd(LookApi.IdOf(g), number.Count + 1);
        else
            for (var i = 0; i < ids.Length; i++)
                if (offered[i]) number.TryAdd(ids[i], number.Count + 1);
        var presetRows = new List<LookRow>();
        for (var i = 0; i < ids.Length; i++)
            presetRows.Add(new LookRow("preset", number.GetValueOrDefault(ids[i]), ids[i], 0,
                [gender[i] == 1 ? "male" : gender[i] == 0 ? "female" : gender[i].ToString(CultureInfo.InvariantCulture),
                 .. fields.Select(f => f[i])]));
        rows.AddRange(presetRows.Where(r => r.Number > 0).OrderBy(r => r.Number));
        rows.AddRange(presetRows.Where(r => r.Number == 0));

        // colours: the collection's values (tint, gradient) for every colour
        var cids = coll.GetAll<uint>("colors", "colorPresetId.value");
        var tints = Colors(coll, "colors", "color");
        var grads = coll.GetAll<Guid>("colors", "colorGradient");
        var tintOf = new Dictionary<uint, (string Tint, string Gradient)>();
        for (var i = 0; i < cids.Length; i++) tintOf.TryAdd(cids[i], (tints[i], grads[i] == Guid.Empty ? "-" : grads[i].ToString()));
        if (ui is null)
        {
            for (var i = 0; i < cids.Length; i++)
                rows.Add(new LookRow("colour", 0, cids[i], 0, [tints[i], tints[i], tintOf[cids[i]].Gradient]));
            return new LookRows(rows, hasUi: false);
        }
        foreach (var (kind, list) in new[] { ("skin", "skinColors"), ("hair", "hairColors"), ("eyes", "eyeColors"), ("eyebrows", "eyeBrowColors") })
        {
            var path = $"{Ui}.{list}";
            var lids = ui.GetAll<uint>(path, "colorPresetId.value");
            var know = ui.GetAll<uint>(path, "knowledgeRequirementQuery.knowledgeOrQueryId.value");
            var swatch = Colors(ui, path, "uiDisplayColor");
            for (var i = 0; i < lids.Length; i++)
            {
                var (tint, grad) = tintOf.TryGetValue(lids[i], out var t) ? t : ("000000", "-");
                rows.Add(new LookRow(kind, i + 1, lids[i], know[i], [swatch[i], tint, grad]));
            }
        }
        var voices = ui.GetAll<Guid>($"{Ui}.voices", "voice");
        var vknow = ui.GetAll<uint>($"{Ui}.voices", "knowledgeRequirementQuery.knowledgeOrQueryId.value");
        for (var i = 0; i < voices.Length; i++)
            rows.Add(new LookRow("voice", i + 1, LookApi.IdOf(voices[i]), vknow[i], [voices[i].ToString()]));
        foreach (var (kind, list) in new[] { ("hairstyle", "hairItems"), ("beard", "beardItems") })
        {
            var path = $"{Ui}.{list}";
            var items = ui.GetAll<Guid>(path, "itemReference");
            var know = ui.GetAll<uint>(path, "knowledgeRequirementQuery.knowledgeOrQueryId.value");
            for (var i = 0; i < items.Length; i++)
                rows.Add(new LookRow(kind, i + 1, LookApi.IdOf(items[i]), know[i], ["-"]));
        }
        return new LookRows(rows, hasUi: true);
    }

    /// <summary>A list's <c>keen::HdrColorRgb</c> field as RRGGBB (channel × intensity, clamped), as the creator draws it.</summary>
    private static string[] Colors(ReflectedResource r, string list, string field)
    {
        var red = r.GetAll<double>(list, $"{field}.red");
        var green = r.GetAll<double>(list, $"{field}.green");
        var blue = r.GetAll<double>(list, $"{field}.blue");
        var k = r.GetAll<double>(list, $"{field}.intensity");
        var o = new string[red.Length];
        for (var i = 0; i < o.Length; i++)
        {
            var s = k[i] == 0 ? 1 : k[i];
            o[i] = $"{B(red[i] * s):x2}{B(green[i] * s):x2}{B(blue[i] * s):x2}";
        }
        return o;
        static int B(double v) => (int)Math.Round(Math.Clamp(v, 0, 1) * 255, MidpointRounding.ToEven);
    }
}
