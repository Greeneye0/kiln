// SPDX-License-Identifier: MIT
// Proportions of a character's body (since 0.2.0-dev.33.34): the length and thickness of parts of the body and of
// single bones, on top of BodyShape.Height. Part of BodyShape, so part of the look. Kiln.Visuals resolves the parts, the
// names and groups (BodyBoneNames) and BodyShape.Width into one row per bone (Rows), which goes to BoneSinks.Proportions
// and to Kiln clients on kiln:body-proportions (ProportionSync.cs). The saved form is LookProportionsValue, at the end.
using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json.Serialization;

namespace Kiln;

/// <summary>
/// The length and thickness of one part of the body or of one bone, as factors of the game's: 1 is the game's. Since
/// 0.2.0-dev.33.34 (not yet seen in a real game).
/// </summary>
/// <param name="Length">Along the bone: how far the bones that follow it sit from it. A bone with none after it has no
/// length: the toes (<c>Feet</c>), the last bones of the fingers, and the single bones of the face, which the head's own
/// size moves.</param>
/// <param name="Thickness">Across the bone: how thick the body is drawn around it, and how far out to its sides the bones
/// that follow sit (a thick torso sets the shoulders wider). They don't get thicker themselves.</param>
public sealed record BoneSize(float Length = 1f, float Thickness = 1f)
{
    private readonly float _length = Check(Length, nameof(Length));
    private readonly float _thickness = Check(Thickness, nameof(Thickness));

    /// <summary>Along the bone: how far the bones that follow it sit from it, as a factor of the game's. Nothing moves when
    /// none follow (the toes, the last bones of the fingers, single bones of the face).</summary>
    /// <exception cref="ArgumentOutOfRangeException">Set to a value that is not finite or not above 0.</exception>
    public float Length
    {
        get => _length;
        init => _length = Check(value, nameof(Length));
    }

    /// <summary>Across the bone: how thick the body is drawn around it, and how far out to its sides the bones that follow sit,
    /// as a factor of the game's.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Set to a value that is not finite or not above 0.</exception>
    public float Thickness
    {
        get => _thickness;
        init => _thickness = Check(value, nameof(Thickness));
    }

    internal bool IsGameSize => _length == 1f && _thickness == 1f;

    /// <summary>A short description, never null or empty ("length 0.75, thickness 1.3").</summary>
    public string DisplayName => "length " + F(_length) + ", thickness " + F(_thickness);

    /// <summary><see cref="DisplayName"/>.</summary>
    public override string ToString() => DisplayName;

    private static string F(float v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    private static float Check(float v, string name) =>
        BodyShape.Valid(v) ? v : throw new ArgumentOutOfRangeException(name, v, "a bone's size factor is finite and above 0");
}

/// <summary>
/// Sizes of parts of a character's body, on top of <see cref="BodyShape.Height"/> (it is
/// <see cref="BodyShape.Proportions"/>). A part left null has the game's length, and the thickness
/// <see cref="BodyShape.Width"/> gives it (the game's without one). A part that has a <see cref="BoneSize"/> has exactly
/// that size: its thickness replaces the width's, also when it is 1. <see cref="Bones"/> names single bones and groups and
/// wins over the parts. Immutable; equal when the parts and the bones are. Since 0.2.0-dev.33.34 (not yet
/// seen in a real game).
/// </summary>
/// <remarks>Only the drawn body changes: colliders, step height and camera follow <see cref="BodyShape"/>'s factors, not the
/// proportions.</remarks>
/// <example><code>
/// // a dwarf
/// CharacterBody.Set(player.Entity, BodyShape.Uniform(0.8f) with { Proportions = new()
/// {
///     Legs = new(Length: 0.75f, Thickness: 1.3f), Arms = new(0.9f, 1.3f), Torso = new(0.95f, 1.25f), Head = new(1.15f, 1.15f),
/// } });
/// </code></example>
public sealed record BodyProportions
{
    private static readonly IReadOnlyDictionary<string, BoneSize> NoBones = ReadOnlyDictionary<string, BoneSize>.Empty;
    private readonly IReadOnlyDictionary<string, BoneSize> _bones = NoBones;

    /// <summary>The head and everything on it (the group <c>Head</c>). Null: the game's.</summary>
    public BoneSize? Head { get; init; }

    /// <summary>The neck (the group <c>Neck</c>). Null: the game's.</summary>
    public BoneSize? Neck { get; init; }

    /// <summary>The spine and the shoulders (the groups <c>Spine</c> and <c>Shoulders</c>). A thicker one also sets the arms
    /// farther out. Null: the game's.</summary>
    public BoneSize? Torso { get; init; }

    /// <summary>Both arms, without the hands (the group <c>Arms</c>). Null: the game's.</summary>
    public BoneSize? Arms { get; init; }

    /// <summary>Both hands with their fingers (the group <c>Hands</c>). Null: the game's.</summary>
    public BoneSize? Hands { get; init; }

    /// <summary>Both legs, without the feet (the group <c>Legs</c>). Null: the game's.</summary>
    public BoneSize? Legs { get; init; }

    /// <summary>Both feet: the toes' bones (the group <c>Feet</c>). Only the thickness is drawn, as no bone follows them; the foot
    /// up to the toes belongs to <see cref="Legs"/>. Null: the game's.</summary>
    public BoneSize? Feet { get; init; }

    /// <summary>Single bones and groups by name: a bone is <c>j40</c> or <c>j17_Head</c>, as <c>kiln skeleton player</c> writes
    /// it; a group is one of <c>Hips</c>, <c>Spine</c>, <c>Shoulders</c>, <c>Neck</c>, <c>Head</c>, <c>ArmL</c>, <c>ArmR</c>,
    /// <c>HandL</c>, <c>HandR</c>, <c>LegL</c>, <c>LegR</c>, <c>FootL</c>, <c>FootR</c>, <c>Arms</c>, <c>Hands</c>,
    /// <c>Legs</c>, <c>Feet</c> or <c>Body</c>. Names are case-sensitive. A size here wins over the parts above; among these
    /// a narrower group wins over a wider one, and a single bone over every group. Bones of a mod's own are not named here.
    /// Never null; the dictionary is copied.</summary>
    /// <exception cref="ArgumentException">Set with a name that is no bone or group of the player's body, with a null size,
    /// or with two names of one bone (<c>j17</c> and <c>j17_Head</c>).</exception>
    public IReadOnlyDictionary<string, BoneSize> Bones
    {
        get => _bones;
        init => _bones = Copy(value);
    }

    /// <summary>True when every size given is the game's (1, 1), or none is given.</summary>
    public bool IsNormal => Unit(Head) && Unit(Neck) && Unit(Torso) && Unit(Arms) && Unit(Hands) && Unit(Legs) &&
                            Unit(Feet) && _bones.Values.All(b => b.IsGameSize);

    /// <summary>Nothing at all is given (a size of 1, 1 is something: it takes the width's thickness off that part).</summary>
    internal bool IsEmpty => Head is null && Neck is null && Torso is null && Arms is null && Hands is null && Legs is null &&
                             Feet is null && _bones.Count == 0;

    /// <summary>A short description, never null or empty: every part and bone given ("legs (length 0.75, thickness 1.3)"),
    /// or "The game's proportions".</summary>
    public string DisplayName
    {
        get
        {
            var parts = new List<string>();
            Add("head", Head);
            Add("neck", Neck);
            Add("torso", Torso);
            Add("arms", Arms);
            Add("hands", Hands);
            Add("legs", Legs);
            Add("feet", Feet);
            foreach (var (name, size) in _bones.OrderBy(b => b.Key, StringComparer.Ordinal)) Add(name, size);
            return parts.Count == 0 ? "The game's proportions" : string.Join(", ", parts);

            void Add(string name, BoneSize? size)
            {
                if (size is not null) parts.Add(name + " (" + size.DisplayName + ")");
            }
        }
    }

    /// <summary><see cref="DisplayName"/>.</summary>
    public override string ToString() => DisplayName;

    /// <summary>Equal when every part is, and the bones hold the same names with the same sizes (in any order).</summary>
    public bool Equals(BodyProportions? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other is null || Head != other.Head || Neck != other.Neck || Torso != other.Torso || Arms != other.Arms ||
            Hands != other.Hands || Legs != other.Legs || Feet != other.Feet || _bones.Count != other._bones.Count)
            return false;
        foreach (var (name, size) in _bones)
            if (!other._bones.TryGetValue(name, out var theirs) || theirs != size) return false;
        return true;
    }

    /// <summary>A hash of the parts and the bones (the same for equal proportions).</summary>
    public override int GetHashCode()
    {
        var bones = 0;
        foreach (var (name, size) in _bones) bones ^= HashCode.Combine(name, size);
        return HashCode.Combine(HashCode.Combine(Head, Neck, Torso, Arms), Hands, Legs, Feet, _bones.Count, bones);
    }

    // The bones whose length moves nothing: none follows them, or they are bones of the face (native moves the head as one
    // block, by j17's factors: body_proportions_core.h).
    private static readonly HashSet<int> Endings =
    [
        5, 9, .. Enumerable.Range(18, 21), 47, 51, 55, 59, 63, 65, 66, 67, 68, 77, 81, 85, 89, 93, 95, 96, 97, 98, 99, 100, 101,
    ];

    /// <summary>The names given a size that changes nothing, each with the reason (for one line in the log): a length on bones
    /// that none follow, and any size on <c>j0</c>, which only carries the character's place.</summary>
    internal IEnumerable<(string Name, string Why)> Idle()
    {
        if (Feet is { Length: not 1f }) yield return ("Feet", NoLength);
        foreach (var (name, size) in _bones)
        {
            var joints = BodyBoneNames.Of(name)!;
            if (joints is [0] && !size.IsGameSize) yield return (name, "it carries the character's place and draws nothing");
            else if (size.Length != 1f && joints.All(Endings.Contains)) yield return (name, NoLength);
        }
    }

    private const string NoLength = "its length moves nothing, as no bones follow it or it is in the face, which the head's own size moves (its thickness is drawn)";

    private static bool Unit(BoneSize? size) => size is null || size.IsGameSize;

    private static IReadOnlyDictionary<string, BoneSize> Copy(IReadOnlyDictionary<string, BoneSize>? bones)
    {
        if (bones is null || bones.Count == 0) return NoBones;
        var copy = new Dictionary<string, BoneSize>(bones.Count, StringComparer.Ordinal);
        var single = new Dictionary<int, string>();
        foreach (var (name, size) in bones)
        {
            if (BodyBoneNames.Of(name) is not { } joints)
                throw new ArgumentException($"no bone or group of the player's body is called '{name}': a bone is j40 or " +
                    "j17_Head as `kiln skeleton player` writes it, a group is Head, Arms, Legs, Body and so on", nameof(Bones));
            if (size is null) throw new ArgumentException($"'{name}' has no size", nameof(Bones));
            if (!BodyBoneNames.Groups.ContainsKey(name) && !single.TryAdd(joints[0], name))
                throw new ArgumentException($"'{single[joints[0]]}' and '{name}' are the same bone", nameof(Bones));
            copy[name] = size;
        }
        return new ReadOnlyDictionary<string, BoneSize>(copy);
    }

    /// <summary>Every bone of a shaped body that isn't the game's size, by joint: the parts, then <see cref="Bones"/> (wider
    /// groups before narrower ones, single bones last), and <see cref="BodyShape.Width"/> against the height as the thickness
    /// of every bone that got no size. Joints 0, 100 and 101 take only a size that names them.</summary>
    internal static BoneSizeRow[] Rows(BodyShape shape)
    {
        var length = new float[BodyBoneNames.Joints];
        var thickness = new float[BodyBoneNames.Joints];
        Array.Fill(length, 1f);
        Array.Fill(thickness, 1f);
        // the height scales the whole body, so the width is what it differs by (a ratio no float holds: the game's)
        var wide = shape.WidthFactor / shape.Height;
        if (!BodyShape.Valid(wide)) wide = 1f;
        foreach (var joint in BodyBoneNames.Groups["Body"]) thickness[joint] = wide;

        if (shape.Proportions is { } p)
        {
            Put(BodyBoneNames.Groups["Head"], p.Head);
            Put(BodyBoneNames.Groups["Neck"], p.Neck);
            Put(BodyBoneNames.Groups["Spine"], p.Torso);
            Put(BodyBoneNames.Groups["Shoulders"], p.Torso);
            Put(BodyBoneNames.Groups["Arms"], p.Arms);
            Put(BodyBoneNames.Groups["Hands"], p.Hands);
            Put(BodyBoneNames.Groups["Legs"], p.Legs);
            Put(BodyBoneNames.Groups["Feet"], p.Feet);
            foreach (var (name, size) in p.Bones
                         .OrderBy(b => BodyBoneNames.Groups.TryGetValue(b.Key, out var g) ? -g.Length : 0)
                         .ThenBy(b => b.Key, StringComparer.Ordinal))
                Put(BodyBoneNames.Of(name)!, size);
        }

        var rows = new List<BoneSizeRow>();
        for (var joint = 0; joint < BodyBoneNames.Joints; joint++)
            if (length[joint] != 1f || thickness[joint] != 1f)
                rows.Add(new BoneSizeRow((ushort)joint, length[joint], thickness[joint]));
        return [.. rows];

        void Put(IReadOnlyList<int> joints, BoneSize? size)
        {
            if (size is null) return;
            foreach (var joint in joints)
            {
                length[joint] = size.Length;
                thickness[joint] = size.Thickness;
            }
        }
    }
}

/// <summary>Proportions as the look overlay saves them. Reading is lenient, as <see cref="LookShapeValue"/>'s: an edited or a
/// newer file's factor that isn't finite and above 0 reads as 1, a name this Kiln doesn't know is left out.</summary>
internal sealed class LookProportionsValue
{
    internal sealed class Size
    {
        public float Length { get; set; } = 1f;
        public float Thickness { get; set; } = 1f;

        internal static Size? From(BoneSize? s) => s is null ? null : new Size { Length = s.Length, Thickness = s.Thickness };

        internal BoneSize ToSize() => new(BodyShape.Valid(Length) ? Length : 1f, BodyShape.Valid(Thickness) ? Thickness : 1f);
    }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Size? Head { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Size? Neck { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Size? Torso { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Size? Arms { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Size? Hands { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Size? Legs { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Size? Feet { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Dictionary<string, Size>? Bones { get; set; }

    /// <summary>A copy with its own bone names, kept as read (also one this Kiln doesn't know). A size is never changed once
    /// read, so the sizes are shared.</summary>
    internal LookProportionsValue Copy()
    {
        var copy = (LookProportionsValue)MemberwiseClone();
        if (Bones is not null) copy.Bones = new Dictionary<string, Size>(Bones, StringComparer.Ordinal);
        return copy;
    }

    internal static LookProportionsValue? From(BodyProportions? p) => p is null ? null : new LookProportionsValue
    {
        Head = Size.From(p.Head), Neck = Size.From(p.Neck), Torso = Size.From(p.Torso), Arms = Size.From(p.Arms),
        Hands = Size.From(p.Hands), Legs = Size.From(p.Legs), Feet = Size.From(p.Feet),
        Bones = p.Bones.Count == 0 ? null : p.Bones.ToDictionary(b => b.Key, b => Size.From(b.Value)!, StringComparer.Ordinal),
    };

    internal BodyProportions ToProportions()
    {
        var bones = new Dictionary<string, BoneSize>(StringComparer.Ordinal);
        var single = new HashSet<int>();
        if (Bones is not null)
            foreach (var (name, size) in Bones)
            {
                if (size is null || BodyBoneNames.Of(name) is not { } joints) continue;
                if (!BodyBoneNames.Groups.ContainsKey(name) && !single.Add(joints[0])) continue;
                bones[name] = size.ToSize();
            }
        return new BodyProportions
        {
            Head = Head?.ToSize(), Neck = Neck?.ToSize(), Torso = Torso?.ToSize(), Arms = Arms?.ToSize(),
            Hands = Hands?.ToSize(), Legs = Legs?.ToSize(), Feet = Feet?.ToSize(), Bones = bones,
        };
    }
}
