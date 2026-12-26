// SPDX-License-Identifier: MIT
// What a VFX's parameters are and where they sit in its 64-byte block (docs/re/vfx.md 2.6), on any side. The game's VFX: a catalog
// baked from the client's VfxResources (Data/game-vfx-params.tsv, tools/kfc/kfc/vfxparams.py), since a dedicated server has no VFX
// resources and still has to lay a block out for a template, a sequence or an entity. Kiln's own VFX: the one layout every Kiln VFX has
// (native/services/vfx/shaders/kiln_vfx_params.h).
// The catalog lists checked game data builds in its "svn=" header. An update may move a VFX's parameters, and a block laid out from an
// old layout can put a number where a client reads a model's GUID, which ends its game. So in a game whose data build is not one the
// catalog names (or is not known), no game VFX has a layout: every route refuses or leaves its parameters out (fail safe, never a guess).
using System.Collections.Concurrent;
using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Kiln;

/// <summary>The type of a VFX parameter, as the game's data says it (its DsTypeId). Since 0.2.0-dev.32.37.</summary>
public enum VfxParameterType
{
    /// <summary>A type Kiln has no name for: write it only as the whole words (<see cref="VfxLayout.Block"/> keeps the default).</summary>
    Unknown = 0,
    /// <summary>One float (4 bytes): <see cref="VfxParams.Set(string, float)"/>.</summary>
    Float,
    /// <summary>Two floats (8 bytes), most often a min and a max: <see cref="VfxParams.Set(string, Vector2)"/>.</summary>
    Float2,
    /// <summary>Three floats (12 bytes): a position, a direction, a size: <see cref="VfxParams.Set(string, Vector3)"/>.</summary>
    Float3,
    /// <summary>Four floats (16 bytes): <see cref="VfxParams.Set(string, Vector4)"/>.</summary>
    Float4,
    /// <summary>RGBA8, red in the low byte (4 bytes): <see cref="VfxParams.Set(string, Color)"/>.</summary>
    Color,
    /// <summary>A signed integer (4 bytes): <see cref="VfxParams.Set(string, int)"/>.</summary>
    Int,
    /// <summary>An unsigned integer (4 bytes): <see cref="VfxParams.Set(string, int)"/> with a value of 0 or more.</summary>
    UInt,
    /// <summary>0 or 1 in 4 bytes: <see cref="VfxParams.Set(string, bool)"/>.</summary>
    Bool,
    /// <summary>A rotation (16 bytes): <see cref="VfxParams.Set(string, Quaternion)"/>.</summary>
    Quaternion,
    /// <summary>The GUID of a model resource (16 bytes). Kept as the VFX has it: a GUID the client lacks ends its game. Its loaded reference sits beside the
    /// block in the game's component, so a VFX with one gets no block of Kiln's (a clone, a block's carrier, projectile or prop refuse it).</summary>
    Model,
    /// <summary>The GUID of a VFX mesh (16 bytes). Kept as the VFX has it; as <see cref="Model"/>.</summary>
    Mesh,
    /// <summary>The GUID of a joint collection (16 bytes). Kept as the VFX has it; as <see cref="Model"/>.</summary>
    JointCollection,
}

/// <summary>One parameter of a VFX: its name, its type and its bytes in the 64-byte block. Since 0.2.0-dev.32.37.</summary>
/// <param name="Name">The name (<c>"color"</c>, <c>"radius"</c>), or <c>"#1a2b3c4d"</c> (the name's hash) for the game's parameters
/// whose names are not known: every setter takes either form.</param>
/// <param name="NameHash">FNV-1a of the name: what the game matches.</param>
/// <param name="Type">Its type.</param>
/// <param name="TypeId">The game's DsTypeId of the type.</param>
/// <param name="Offset">Its first byte in the block.</param>
/// <param name="Size">Its bytes.</param>
public sealed record VfxParameterInfo(string Name, uint NameHash, VfxParameterType Type, uint TypeId, int Offset, int Size)
{
    /// <summary>What a player reads for it, never null or empty: <c>"Light Radius"</c> for <c>light_radius</c>, <c>"Parameter 1a2b3c4d"</c>
    /// for an unnamed one.</summary>
    public string DisplayName => Name.StartsWith('#') ? $"Parameter {Name[1..]}" : DisplayNames.FromDebugName(Name) is { Length: > 0 } n ? n : Name;
}

/// <summary>
/// The parameters a VFX takes and their defaults: the layout of its 64-byte parameter block (the game's
/// <c>VfxUserEffectParameterDataBlock</c>), as clients read it from the VFX. <see cref="Vfx.Layout"/> answers it on any side, a dedicated
/// server included: the game's VFX from a catalog Kiln ships, Kiln's own VFX from their one layout. Since 0.2.0-dev.32.37.
/// </summary>
public sealed class VfxLayout
{
    /// <summary>The block's words: 64 bytes.</summary>
    public const int Words = 16;

    private readonly uint[] _defaults;
    private readonly Dictionary<uint, VfxParameterInfo> _byHash;

    internal VfxLayout(Guid vfx, string displayName, DisplayNameSource source, string? carrier, bool kiln, IReadOnlyList<VfxParameterInfo> parameters, uint[] defaults)
    {
        Vfx = vfx;
        DisplayName = displayName;
        DisplayNameSource = source;
        CarrierTemplate = carrier;
        IsKiln = kiln;
        Parameters = parameters;
        _defaults = defaults;
        _byHash = new Dictionary<uint, VfxParameterInfo>();
        foreach (var p in parameters) _byHash.TryAdd(p.NameHash, p);
    }

    /// <summary>The VFX.</summary>
    public Guid Vfx { get; }

    /// <summary>What players call it, never null or empty. VFX have no names of their own: a game VFX is named after a template that carries
    /// it (<c>"Fireball Projectile"</c>), else <c>"Game VFX 1a2b3c4d"</c>; a Kiln VFX after its block (<c>"Frost Burst"</c>).</summary>
    public string DisplayName { get; }

    /// <summary>Where <see cref="DisplayName"/> comes from: <see cref="Kiln.DisplayNameSource.Derived"/> for a game VFX (made from a
    /// template's debug name, or its id), <see cref="Kiln.DisplayNameSource.Mod"/> for a mod's.</summary>
    public DisplayNameSource DisplayNameSource { get; }

    /// <summary>A game template that carries this VFX (its <c>VfxComponentResource</c>), or null: many VFX are played only by sequences
    /// and buffs.</summary>
    public string? CarrierTemplate { get; }

    /// <summary>True for a Kiln VFX (a <c>VfxBlock</c> or <c>Vfx.Define</c>): <c>color</c>, <c>size</c>, <c>speed</c>, <c>brightness</c>,
    /// <c>count</c>.</summary>
    public bool IsKiln { get; }

    /// <summary>Its parameters, in the block's order.</summary>
    public IReadOnlyList<VfxParameterInfo> Parameters { get; }

    /// <summary>The block the VFX plays with when nobody sets anything: 16 words.</summary>
    public IReadOnlyList<uint> Defaults => _defaults;

    /// <summary>The colour parameter a tint sets: the one named <c>color</c>, else the first colour, else null (nothing to tint).</summary>
    public VfxParameterInfo? TintParameter => Find("color") is { Type: VfxParameterType.Color } c ? c : Parameters.FirstOrDefault(p => p.Type == VfxParameterType.Color);

    /// <summary>The parameter a size sets: a Kiln VFX's <c>size</c>; a game VFX's number named <c>scaleMultiplier</c>, <c>scale</c> or <c>size</c>, the first it has; else null.
    /// (<c>radius</c> is a length, not a factor: it is set by name.)</summary>
    public VfxParameterInfo? SizeParameter => new[] { "scaleMultiplier", "scale", "size" }.Select(Find).FirstOrDefault(p => p is { Type: VfxParameterType.Float });

    /// <summary>The parameter by name (<c>"radius"</c>) or hash (<c>"#1a2b3c4d"</c>), or null.</summary>
    public VfxParameterInfo? Find(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        return _byHash.GetValueOrDefault(VfxParam.Fnv1a(name));
    }

    /// <summary>The block with <paramref name="values"/> over <see cref="Defaults"/>: what a template, an entity or a play takes.</summary>
    /// <exception cref="ArgumentException">A value names no parameter of this VFX, or has the wrong type for it (the message says which,
    /// and what it takes).</exception>
    public uint[] Block(VfxParams? values = null) => Apply(_defaults, values);

    /// <summary><paramref name="values"/> written over the block <paramref name="start"/> (16 words; a template's or an entity's own).</summary>
    /// <exception cref="ArgumentException"><paramref name="start"/> is not 16 words, or as <see cref="Block"/>.</exception>
    public uint[] Apply(ReadOnlySpan<uint> start, VfxParams? values)
    {
        if (start.Length != Words) throw new ArgumentException($"a parameter block is {Words} words, not {start.Length}", nameof(start));
        var w = start.ToArray();
        if (values is null) return w;
        foreach (var v in values.Items)
        {
            if (!_byHash.TryGetValue(v.Hash, out var p))
                throw new ArgumentException($"{DisplayName} has no parameter \"{v.Name}\"; it has {Describe()}", nameof(values));
            var data = Convert(v, p) ?? throw new ArgumentException(
                $"\"{v.Name}\" of {DisplayName} is a {Kind(p.Type)}, not a {Kind(TypeOf(v.Type))}", nameof(values));
            if (p.Offset < 0 || p.Offset + data.Length > Words * 4) throw new ArgumentException($"\"{v.Name}\" lies outside the block", nameof(values));
            var bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(w.AsSpan());
            data.CopyTo(bytes[p.Offset..]);
        }
        return w;
    }

    /// <summary>The parameters as "name (type)", for messages.</summary>
    public string Describe() => Parameters.Count == 0 ? "no parameters" : string.Join(", ", Parameters.Select(p => $"{p.Name} ({Kind(p.Type)})"));

    /// <summary>The name and how many parameters.</summary>
    public override string ToString() => $"{DisplayName} ({Vfx}, {Parameters.Count} parameters)";

    internal static string Kind(VfxParameterType t) => t switch
    {
        VfxParameterType.Float => "number",
        VfxParameterType.Float2 => "pair of numbers",
        VfxParameterType.Float3 => "three numbers",
        VfxParameterType.Float4 => "four numbers",
        VfxParameterType.Color => "colour",
        VfxParameterType.Int or VfxParameterType.UInt => "whole number",
        VfxParameterType.Bool => "true or false",
        VfxParameterType.Quaternion => "rotation",
        VfxParameterType.Model => "model",
        VfxParameterType.Mesh => "mesh",
        VfxParameterType.JointCollection => "joint collection",
        _ => "value of a type Kiln can't write",
    };

    internal static VfxParameterType TypeOf(uint typeId) => VfxLayouts.Types.GetValueOrDefault(typeId);

    // The value's bytes for the parameter's type: the same type, or a whole number for a signed, unsigned (from 0), true-or-false (0 or 1) or number one.
    private static byte[]? Convert(VfxParam v, VfxParameterInfo p)
    {
        var from = TypeOf(v.Type);
        if (from is VfxParameterType.Int or VfxParameterType.UInt && v.Data.Length == 4)
        {
            var i = BitConverter.ToInt32(v.Data);
            return p.Type switch
            {
                VfxParameterType.Int => v.Data,
                VfxParameterType.UInt when i >= 0 => v.Data,
                VfxParameterType.Bool when i is 0 or 1 => v.Data,
                VfxParameterType.Float => BitConverter.GetBytes((float)i),
                _ => null,
            };
        }
        if (v.Type == p.TypeId && v.Data.Length == p.Size && from != VfxParameterType.Unknown) return v.Data;
        if (from == VfxParameterType.Bool && p.Type is VfxParameterType.Int or VfxParameterType.UInt) return v.Data;
        return null;
    }
}

/// <summary>The catalog: the game's VFX by GUID, Kiln's layout, the names mods gave their VFX.</summary>
internal static class VfxLayouts
{
    internal const uint TypeFloat = 0x90b5085d, TypeFloat2 = 0x3bfc46bd, TypeFloat3 = 0x3afc452a, TypeFloat4 = 0x35fc3d4b, TypeColor = 0x53039620,
        TypeInt = 0x3a852116, TypeUInt = 0x5655a2c9, TypeBool = 0xa2746cb5, TypeQuaternion = 0x207e5455, TypeModel = 0xee9db7a2,
        TypeMesh = 0x6612ab84, TypeJoints = 0x7cd5146f;

    // DsTypeIds as the game's VFX data uses them: FNV-1a of "VfxEffectParameter<Type>" (Float, Uint, Color, ...; tools/kfc/kfc/vfxparams.py)
    internal static readonly IReadOnlyDictionary<uint, VfxParameterType> Types = new Dictionary<uint, VfxParameterType>
    {
        [TypeFloat] = VfxParameterType.Float, [TypeFloat2] = VfxParameterType.Float2, [TypeFloat3] = VfxParameterType.Float3,
        [TypeFloat4] = VfxParameterType.Float4, [TypeColor] = VfxParameterType.Color, [TypeInt] = VfxParameterType.Int,
        [TypeUInt] = VfxParameterType.UInt, [TypeBool] = VfxParameterType.Bool, [TypeQuaternion] = VfxParameterType.Quaternion,
        [TypeModel] = VfxParameterType.Model, [TypeMesh] = VfxParameterType.Mesh, [TypeJoints] = VfxParameterType.JointCollection,
    };

    private static readonly Dictionary<string, uint> TypeNames = new(StringComparer.Ordinal)
    {
        ["float"] = TypeFloat, ["float2"] = TypeFloat2, ["float3"] = TypeFloat3, ["float4"] = TypeFloat4, ["color"] = TypeColor, ["int"] = TypeInt,
        ["uint"] = TypeUInt, ["bool"] = TypeBool, ["quaternion"] = TypeQuaternion, ["model"] = TypeModel, ["mesh"] = TypeMesh, ["joint-collection"] = TypeJoints,
    };

    private const string Resource = "Kiln.Vfx.game-vfx-params.tsv";
    private static readonly Lazy<(Dictionary<Guid, VfxLayout> ById, IReadOnlyList<VfxLayout> All, string Header, IReadOnlyList<int> DataBuilds)> _game = new(Load);

    /// <summary>True in a game (a server or a client); false in tests and tools, which take the catalog as it is. Tests replace it.</summary>
    internal static Func<bool> Hosted { get; set; } = () => RunningGame.Hosted;

    /// <summary>The running game's data build (svn), null when not known. Tests replace it.</summary>
    internal static Func<int?> RunningDataBuild { get; set; } = () => RunningGame.DataBuild;

    /// <summary>Mods' VFX by GUID: mod id and block name, from <see cref="VfxId.Named(string, string)"/> and the blocks a mod defines.</summary>
    internal static readonly ConcurrentDictionary<Guid, (string Mod, string Name)> KilnNames = new();
    private static readonly ConcurrentDictionary<Guid, VfxLayout> KilnLayouts = new();

    /// <summary>Boot-copied game VFX by copy GUID: base game VFX GUID, defining mod id, and copy name (kiln.resource_copies v1).</summary>
    internal static readonly ConcurrentDictionary<Guid, (Guid Base, string Mod, string Name)> CopyBases = new();
    private static volatile bool _nativeCopiesSynced;

    /// <summary>The game's VFX that take parameters; empty in a game the catalog is not for (<see cref="Unusable"/>).</summary>
    public static IReadOnlyList<VfxLayout> Game => Unusable is null ? _game.Value.All : [];

    /// <summary>The catalog's header line: which game data it was read from; and, in a game it is not for, why it is not used.</summary>
    public static string Source => Unusable is { } why ? $"{_game.Value.Header} (not used here: {why})" : _game.Value.Header;

    /// <summary>The data builds (svn) the catalog is for, from its header's <c>svn=</c>.</summary>
    public static IReadOnlyList<int> DataBuilds => _game.Value.DataBuilds;

    /// <summary>Null when the game's layouts may be used here; else why not, for messages: the running game's data build is not
    /// one the catalog was read from (or is not known). Out of a game (tests, tools) the catalog is taken as it is.</summary>
    public static string? Unusable
    {
        get
        {
            if (!Hosted()) return null;
            var builds = DataBuilds;
            if (builds.Count == 0) return "the catalog names no game data build";
            var running = RunningDataBuild();
            if (running is null) return $"Kiln has no record of this game's data build, and the catalog is for {string.Join(", ", builds)}";
            return builds.Contains(running.Value) ? null
                : $"the catalog is for game data {string.Join(", ", builds)}, and this game is {running}: a Kiln update brings the new one";
        }
    }

    public static VfxLayout? OfGame(Guid vfx) => Unusable is null ? _game.Value.ById.GetValueOrDefault(vfx) : null;

    /// <summary>"whose parameters Kiln does not know", and why when the catalog is not used here.</summary>
    public static string Unknown(string what) => Unusable is { } why ? $"{what}: Kiln's catalog of the game's VFX is not used here ({why})" : $"{what}, whose parameters Kiln does not know";

    /// <summary>Why Kiln won't give this VFX a parameter component of its own, or null. A VFX that takes a model, a mesh or a joint collection has them twice:
    /// their GUIDs in the block, and the loaded references beside it in the game's <c>VfxParametersTemplateComponent.vfxResourceReferences</c>, which a
    /// component Kiln adds starts without; what a client does with a block whose references are missing is not known, so Kiln writes none.</summary>
    public static string? Refusal(VfxLayout layout) =>
        layout.Parameters.FirstOrDefault(p => p.Type is VfxParameterType.Model or VfxParameterType.Mesh or VfxParameterType.JointCollection) is { } p
            ? $"{layout.DisplayName} takes a {VfxLayout.Kind(p.Type)} (\"{p.Name}\"), which Kiln can't give a block of its own yet: leave its parameters, tint and size out"
            : null;

    /// <summary>A mod's VFX, by the name it was given.</summary>
    public static void NoteKiln(Guid vfx, string mod, string name) => KilnNames.TryAdd(vfx, (mod, name));

    /// <summary>A mod's boot copy of a game VFX: its parameter layout comes from <paramref name="baseVfx"/> in the game catalog,
    /// never from Kiln's 6-parameter layout even if <see cref="VfxId.Named(string, string)"/> also noted the same GUID.</summary>
    public static void NoteCopy(Guid copyVfx, Guid baseVfx, string mod, string name)
    {
        if (copyVfx == Guid.Empty || baseVfx == Guid.Empty) return;
        CopyBases[copyVfx] = (baseVfx, mod, name);
    }

    /// <summary>True when <paramref name="vfx"/> is a boot copy of a game VFX.</summary>
    public static bool IsCopy(Guid vfx)
    {
        if (vfx == Guid.Empty) return false;
        if (CopyBases.ContainsKey(vfx)) return true;
        EnsureNativeCopiesSynced();
        return CopyBases.ContainsKey(vfx);
    }

    /// <summary>The base game VFX GUID of a boot copy, or null.</summary>
    public static Guid? BaseOf(Guid vfx)
    {
        if (vfx == Guid.Empty) return null;
        if (CopyBases.TryGetValue(vfx, out var c)) return c.Base;
        EnsureNativeCopiesSynced();
        return CopyBases.TryGetValue(vfx, out c) ? c.Base : null;
    }

    /// <summary>Tests: clears noted boot copies and resets the native sync flag.</summary>
    internal static void ClearCopyCacheForTests()
    {
        CopyBases.Clear();
        _nativeCopiesSynced = false;
    }

    private static void EnsureNativeCopiesSynced()
    {
        if (_nativeCopiesSynced && ResourceCopiesNative.StateOverrideForTests is null) return;
        var json = ResourceCopiesNative.State();
        if (json is null)
        {
            if (ResourceCopiesNative.StateOverrideForTests is null) _nativeCopiesSynced = true;
            return;
        }
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("copies", out var copies) && copies.ValueKind == JsonValueKind.Array)
            {
                foreach (var c in copies.EnumerateArray())
                {
                    if (!c.TryGetProperty("type", out var t) || t.GetString() != "keen::VfxResource") continue;
                    if (!c.TryGetProperty("guid", out var gs) || !Guid.TryParse(gs.GetString(), out var guid)) continue;
                    if (!c.TryGetProperty("base", out var bs) || !Guid.TryParse(bs.GetString(), out var baseGuid)) continue;
                    var mod = c.TryGetProperty("mod", out var m) ? m.GetString() ?? "" : "";
                    var name = c.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                    NoteCopy(guid, baseGuid, mod, name);
                }
            }
            if (ResourceCopiesNative.StateOverrideForTests is null &&
                root.TryGetProperty("applied", out var applied) && applied.ValueKind == JsonValueKind.True)
                _nativeCopiesSynced = true;
        }
        catch (JsonException) { }
    }

    /// <summary>A mod's VFX that was noted: a Kiln VFX, with Kiln's parameters (false for boot-copied game VFX).</summary>
    public static bool IsKilns(Guid vfx) => !IsCopy(vfx) && KilnNames.ContainsKey(vfx);

    public static VfxLayout? Of(Guid vfx)
    {
        if (vfx == Guid.Empty) return null;
        if (OfGame(vfx) is { } g) return g;
        if (!CopyBases.TryGetValue(vfx, out var copy))
        {
            EnsureNativeCopiesSynced();
            CopyBases.TryGetValue(vfx, out copy);
        }
        if (copy.Base != Guid.Empty)
        {
            var baseLayout = OfGame(copy.Base);
            if (baseLayout is null) return null;
            var display = DisplayNames.FromDebugName(copy.Name) is { Length: > 0 } n ? n : copy.Name;
            return new VfxLayout(vfx, display, DisplayNameSource.Mod, baseLayout.CarrierTemplate, false, baseLayout.Parameters, baseLayout.Defaults.ToArray());
        }
        if (!KilnNames.TryGetValue(vfx, out var named)) return null;
        return KilnLayouts.GetOrAdd(vfx, id => Kiln(id, DisplayNames.FromDebugName(named.Name) is { Length: > 0 } n ? n : named.Name));
    }

    /// <summary>The layout every Kiln VFX has: color, size, speed, brightness, count, age, number0..number7, and the word that marks the block as Kiln's.</summary>
    public static VfxLayout Kiln(Guid vfx, string displayName)
    {
        var defaults = new uint[VfxLayout.Words];
        defaults[0] = 0xffffffff;
        defaults[1] = defaults[2] = defaults[3] = defaults[4] = BitConverter.SingleToUInt32Bits(1f);
        defaults[15] = 0x4e4c494b;  // KX_MAGIC_VALUE, "KILN"
        VfxParameterInfo P(string n, uint t, int at) => new(n, VfxParam.Fnv1a(n), Types[t], t, at, 4);
        return new VfxLayout(vfx, displayName, DisplayNameSource.Mod, null, true,
            [P("color", TypeColor, 0), P("size", TypeFloat, 4), P("speed", TypeFloat, 8), P("brightness", TypeFloat, 12), P("count", TypeFloat, 16),
             P("age", TypeFloat, 20),
             // KX_NUMBERS (kiln_vfx_params.h), since 33.28: the effect's own numbers, for its mod's hook
             .. Enumerable.Range(0, 8).Select(i => P($"number{i}", TypeFloat, 24 + 4 * i))], defaults);
    }

    private static (Dictionary<Guid, VfxLayout>, IReadOnlyList<VfxLayout>, string, IReadOnlyList<int>) Load()
    {
        var byId = new Dictionary<Guid, VfxLayout>();
        var all = new List<VfxLayout>();
        var header = "";
        using var s = typeof(VfxLayouts).Assembly.GetManifestResourceStream(Resource);
        if (s is null) return (byId, all, "(no catalog in this build)", []);
        using var r = new StreamReader(s);
        while (r.ReadLine() is { } line)
        {
            if (line.Length == 0) continue;
            if (line[0] == '#')
            {
                if (header.Length == 0) header = line;
                continue;
            }
            if (Parse(line) is { } layout && byId.TryAdd(layout.Vfx, layout)) all.Add(layout);
        }
        return (byId, all, header, DataBuildsOf(header));
    }

    /// <summary>The data builds a header names: <c>svn=1321983</c>, or several, <c>svn=1321983,1330000</c> (a later build whose VFX data
    /// was checked the same).</summary>
    internal static IReadOnlyList<int> DataBuildsOf(string header)
    {
        var m = System.Text.RegularExpressions.Regex.Match(header, @"\bsvn=([0-9]+(?:,[0-9]+)*)(?=[;)\s]|$)");
        if (!m.Success) return [];
        var builds = new List<int>();
        foreach (var x in m.Groups[1].Value.Split(','))
            if (int.TryParse(x, NumberStyles.None, CultureInfo.InvariantCulture, out var b) && b > 0) builds.Add(b);
        return builds;
    }

    /// <summary>One catalog row: guid, carrier template, 16 hex words, then <c>name:type:start:count</c> by commas. Null for a bad row.</summary>
    internal static VfxLayout? Parse(string line)
    {
        var f = line.Split('\t');
        if (f.Length != 4 || !Guid.TryParse(f[0], out var guid) || f[2].Length != VfxLayout.Words * 8) return null;
        var defaults = new uint[VfxLayout.Words];
        for (var i = 0; i < VfxLayout.Words; i++)
            if (!uint.TryParse(f[2].AsSpan(i * 8, 8), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out defaults[i])) return null;
        var ps = new List<VfxParameterInfo>();
        foreach (var item in f[3].Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var p = item.Split(':');
            if (p.Length != 4 || !int.TryParse(p[2], CultureInfo.InvariantCulture, out var start) || !int.TryParse(p[3], CultureInfo.InvariantCulture, out var count)) return null;
            uint typeId;
            if (p[1].StartsWith('#')) { if (!uint.TryParse(p[1].AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out typeId)) return null; }
            else if (!TypeNames.TryGetValue(p[1], out typeId)) return null;
            ps.Add(new VfxParameterInfo(p[0], VfxParam.Fnv1a(p[0]), Types.GetValueOrDefault(typeId), typeId, start, count));
        }
        var carrier = f[1].Length > 0 ? f[1] : null;
        // "VFX_Fireplace_Small" is a "Fireplace Small": every carrier of a VFX is one, so the kind word says nothing
        var bare = carrier is not null && carrier.StartsWith("VFX_", StringComparison.OrdinalIgnoreCase) && carrier.Length > 4 ? carrier[4..] : carrier;
        var name = bare is not null && DisplayNames.FromDebugName(bare) is { Length: > 0 } n ? n : $"Game VFX {guid.ToString("N")[..8]}";
        return new VfxLayout(guid, name, DisplayNameSource.Derived, carrier, false, ps, defaults);
    }
}

/// <summary>Mirror of native/core/abi/services/kiln_resource_copies.h (kiln.resource_copies v1).</summary>
internal static unsafe class ResourceCopiesNative
{
    public const int Ok = 0, BufferTooSmall = 5;

    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<byte*, nuint, nuint*, int> State;
    }

    private static Table* _table;
    private static bool _checked;

    /// <summary>Tests: injects fake kiln.resource_copies JSON without a native service.</summary>
    internal static Func<string?>? StateOverrideForTests;

    public static Table* T
    {
        get
        {
            if (_table != null || _checked) return _table;
            _checked = true;
            _table = Services.Get<Table>("kiln.resource_copies", 1);
            if (_table != null && _table->Header.Size < sizeof(Table)) _table = null;
            return _table;
        }
    }

    public static bool Here => StateOverrideForTests is not null || T != null;

    /// <summary>The state JSON; null when the table is not here or does not answer.</summary>
    public static string? State()
    {
        if (StateOverrideForTests is { } fake) return fake();
        var t = T;
        if (t == null) return null;
        var cap = 16384;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var buf = new byte[cap];
            nuint len = 0;
            int rc;
            fixed (byte* b = buf) rc = t->State(b, (nuint)buf.Length, &len);
            if (rc == Ok) return Encoding.UTF8.GetString(buf, 0, (int)len);
            if (rc != BufferTooSmall) return null;
            cap = (int)len + 1;
        }
        return null;
    }
}
