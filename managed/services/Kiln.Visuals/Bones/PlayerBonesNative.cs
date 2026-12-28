// SPDX-License-Identifier: MIT
// Native interop for kiln.internal.bone_layer v1 (native/core/abi/services/kiln_bone_layer.h): the sink for the player
// character's own bones. It reads the cooked clips and hands them over, passes on what each character plays, which bones
// code turns and how long and thick each bone is, and reads where a bone is. bone_layer.cpp draws it.
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

internal sealed unsafe class PlayerBonesNative : IBoneSink, IProportionSink
{
    public const string Service = "kiln.internal.bone_layer";
    public const uint Version = 1;
    public const int Ok = 0;
    private const int InvalidArgument = 1;
    internal const long MaxFileBytes = 32 * 1024 * 1024;

    /// <summary>The joints of the player character's skeleton.</summary>
    internal const int Joints = 102;

    /// <summary>The factors native takes (kiln_bone_layer.h, KilnBoneSizeRow).</summary>
    private const float MaxFactor = 1000;

    /// <summary>KilnBoneClipFile (40 B).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct FileRow
    {
        public uint Clip, Set;
        public byte* Bytes;
        public ulong Size;
        public byte* Name;  // UTF-8, for the log
        public ulong NameLength;
    }

    /// <summary>KilnBoneClipRow (48 B).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ClipRow
    {
        public uint Clip;
        public int Order;
        public float Weight, Speed, Place, FadeIn, FadeOut;
        public uint Reserved;
        public long StartMs, EndMs;
    }

    /// <summary>KilnBoneTurnRow (56 B).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct TurnRow
    {
        public uint Set;
        public ushort Joint, Flags;
        public int Order;
        public float Weight;
        public Quaternion Turn;
        public Vector3 Offset, Scale;
    }

    /// <summary>KilnBoneSizeRow (12 B).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct SizeRow
    {
        public ushort Joint, Reserved;
        public float Length, Thickness;
    }

    /// <summary>KilnBoneDrawn (80 B).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct DrawnRow
    {
        public double X, Y, Z;
        public Quaternion Rotation;
        public Vector3 LocalPosition;
        public Quaternion LocalRotation;
        public Vector3 LocalScale;
    }

    /// <summary>KilnBoneLayerApi v1 (72 B; <see cref="OldBytes"/> before 1.0's silhouette and the preview).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<ulong, FileRow*, uint, uint, int> Clips;
        public delegate* unmanaged[Cdecl]<ulong, uint, ClipRow*, uint, uint, int> Playing;
        public delegate* unmanaged[Cdecl]<ulong, uint, TurnRow*, uint, uint, int> Turns;
        public delegate* unmanaged[Cdecl]<uint, uint, DrawnRow*, int> Drawn;
        public delegate* unmanaged[Cdecl]<ulong, uint, SizeRow*, uint, uint, int> Proportions;
        public delegate* unmanaged[Cdecl]<void*, int> Status;
        public void* Silhouette;  // 1.0's row: empty here
        public delegate* unmanaged[Cdecl]<ulong, float, SizeRow*, uint, uint, int> Preview;
    }

    internal const uint OldBytes = 56;

    private static readonly PlayerBonesNative Instance = new(null);
    private readonly Table* _given;  // tests give their own
    private Table* _found;
    private bool _looked;
    private readonly object _gate = new();
    private ulong _owner;
    private IReadOnlyList<BoneClipFile> _clips = [];

    static PlayerBonesNative() => ServiceCaps.WhenFound(Service, () => Instance.Found());

    internal PlayerBonesNative(Table* table) => _given = table;

    /// <summary>Called as kiln.visuals starts: from here on the player's bones and proportions go to native. A dedicated
    /// server draws nothing.</summary>
    internal static void EnsureStarted()
    {
        if (Client.Available && !Client.IsClient) return;
        BoneSinks.Player = Instance;
        BoneSinks.Proportions = Instance;
    }

    private Table* T
    {
        get
        {
            if (_given != null) return _given;
            if (!_looked)
            {
                var t = Services.Get<Table>(Service, Version);
                _found = t != null && t->Header.Version >= Version && t->Header.Size >= OldBytes ? t : null;
                _looked = true;
            }
            return _found;
        }
    }

    private ulong Owner => _owner != 0 ? _owner : _owner = Backend.Current.OwnerCreate("kiln.visuals.player_bones");

    // The service's table came after the first look: the clips given meanwhile are given now.
    private void Found()
    {
        lock (_gate)
        {
            _looked = false;
            SendClips();
        }
    }

    // bone sets are a mod's own bones: the other sink's
    public void Sets(IReadOnlyList<BoneSetFile> sets)
    {
    }

    public void Clips(IReadOnlyList<BoneClipFile> clips)
    {
        lock (_gate)
        {
            _clips = clips;
            SendClips();
        }
    }

    public void Playing(uint entity, IReadOnlyList<BoneClipRow> rows)
    {
        var t = T;
        if (t == null || entity == 0) return;
        var native = new ClipRow[rows.Count];
        for (var i = 0; i < native.Length; i++)
        {
            var r = rows[i];
            native[i] = new ClipRow
            {
                Clip = r.Clip, Order = r.Order, Weight = r.Weight, Speed = r.Speed, Place = r.Place, FadeIn = r.FadeIn,
                FadeOut = r.FadeOut, StartMs = r.StartMs, EndMs = r.EndMs,
            };
        }
        fixed (ClipRow* p = native)
            if (t->Playing(Owner, entity, p, (uint)native.Length, (uint)sizeof(ClipRow)) == InvalidArgument)
                Refused("clips", entity, rows.Select(r => BoneCatalog.FindClip(r.Clip)?.Full ?? $"number {r.Clip}"));
    }

    public void Turns(uint entity, IReadOnlyList<BoneTurnRow> rows)
    {
        var t = T;
        if (t == null || entity == 0) return;
        // other sets are a mod's own bones, which the other sink turns
        var kept = rows.Where(r => r.Set == 0 && r.Joint < Joints).OrderBy(r => r.Order).ToList();
        var native = new TurnRow[kept.Count];
        for (var i = 0; i < native.Length; i++)
        {
            var r = kept[i];
            native[i] = new TurnRow
            {
                Joint = r.Joint, Flags = r.Flags, Order = r.Order, Weight = r.Weight, Turn = r.Turn, Offset = r.Offset,
                Scale = r.Scale,
            };
        }
        fixed (TurnRow* p = native)
            if (t->Turns(Owner, entity, p, (uint)native.Length, (uint)sizeof(TurnRow)) == InvalidArgument)
                Refused("turned bones", entity, kept.Select(r => $"bone {r.Joint}"));
    }

    public bool Drawn(uint entity, uint set, uint joint, out BoneDrawnRow bone)
    {
        bone = default;
        var t = T;
        if (t == null || entity == 0 || set != 0 || joint >= Joints) return false;
        var row = default(DrawnRow);
        if (t->Drawn(entity, joint, &row) != Ok) return false;
        bone = new BoneDrawnRow(new WorldPosition(row.X, row.Y, row.Z), row.Rotation, row.LocalPosition, row.LocalRotation,
            row.LocalScale);
        return true;
    }

    public void Proportions(uint entity, IReadOnlyList<BoneSizeRow> rows)
    {
        var t = T;
        if (t == null || entity == 0) return;
        // native takes a list whole or not at all: a row it would refuse is left out here, and said
        var native = rows.Where(Usable).Select(r => new SizeRow { Joint = r.Joint, Length = r.Length, Thickness = r.Thickness }).ToArray();
        if (native.Length != rows.Count)
            Refused("proportions", entity, rows.Where(r => !Usable(r)).Select(r => $"bone {r.Joint} ({r.Length} long, {r.Thickness} thick)"));
        fixed (SizeRow* p = native) t->Proportions(Owner, entity, p, (uint)native.Length, (uint)sizeof(SizeRow));
    }

    /// <summary>The shape of the figure in the game's own character preview: the height and every bone that isn't the game's
    /// size (1 and none: the game's body). False: this Kiln or this game build doesn't draw it.</summary>
    internal static bool ShowInPreview(float height, IReadOnlyList<BoneSizeRow> rows) => Instance.Preview(height, rows);

    /// <summary>True when <see cref="ShowInPreview"/> is drawn here.</summary>
    internal static bool PreviewDrawn => Instance.PreviewTable != null &&
        Capabilities.Get(CharacterEditor.PreviewShapeCapability).State == CapabilityState.Available;

    /// <summary>Whether the bone layer's table is here, and whether it has the preview's shape.</summary>
    internal static (bool Here, bool Preview) Served => (Instance.T != null, Instance.PreviewTable != null);

    private Table* PreviewTable => T is var t && t != null && t->Header.Size >= (uint)sizeof(Table) && t->Preview != null ? t : null;

    internal bool Preview(float height, IReadOnlyList<BoneSizeRow> rows)
    {
        var t = PreviewTable;
        if (t == null) return false;
        var native = rows.Where(Usable).Select(r => new SizeRow { Joint = r.Joint, Length = r.Length, Thickness = r.Thickness }).ToArray();
        if (native.Length != rows.Count || height > MaxFactor)
            BoneRuntime.Once("player:preview", LogLevel.Warn,
                $"visuals: the character preview leaves out sizes over {MaxFactor}: height {height}, " +
                string.Join(", ", rows.Where(r => !Usable(r)).Take(8).Select(r => $"bone {r.Joint} ({r.Length} long, {r.Thickness} thick)")));
        fixed (SizeRow* p = native)
            return t->Preview(Owner, height > MaxFactor ? 1 : height, p, (uint)native.Length, (uint)sizeof(SizeRow)) == Ok;
    }

    private static bool Usable(BoneSizeRow r) => r.Joint is > 0 and < Joints && r.Length is > 0 and <= MaxFactor && r.Thickness is > 0 and <= MaxFactor;

    // Native leaves out a file that is no clip and says so; the ones that can't be read are left out here.
    private void SendClips()
    {
        var t = T;
        if (t == null) return;
        var read = new List<(BoneClipFile File, byte[] Bytes, byte[] Name)>();
        foreach (var file in _clips)
        {
            if (file.Clip == 0) Warn($"{file.Path} is left out: it has no number");
            else if (ReadFile(file.Path) is { } bytes)
                read.Add((file, bytes, Encoding.UTF8.GetBytes(BoneCatalog.FindClip(file.Clip)?.Full ?? Path.GetFileName(file.Path))));
        }
        var pins = new GCHandle[read.Count * 2];
        var rows = new FileRow[read.Count];
        try
        {
            for (var i = 0; i < read.Count; i++)
            {
                pins[i * 2] = GCHandle.Alloc(read[i].Bytes, GCHandleType.Pinned);
                pins[i * 2 + 1] = GCHandle.Alloc(read[i].Name, GCHandleType.Pinned);
                rows[i] = new FileRow
                {
                    Clip = read[i].File.Clip, Set = read[i].File.Set, Bytes = (byte*)pins[i * 2].AddrOfPinnedObject(),
                    Size = (ulong)read[i].Bytes.Length, Name = (byte*)pins[i * 2 + 1].AddrOfPinnedObject(),
                    NameLength = (ulong)read[i].Name.Length,
                };
            }
            fixed (FileRow* p = rows) t->Clips(Owner, p, (uint)rows.Length, (uint)sizeof(FileRow));
        }
        finally
        {
            foreach (var pin in pins)
                if (pin.IsAllocated) pin.Free();
        }
    }

    // The files come from mods: one that is empty, too big or unreadable is left out and said.
    private static byte[]? ReadFile(string path)
    {
        try
        {
            var length = new FileInfo(path).Length;
            if (length is > 0 and <= MaxFileBytes) return File.ReadAllBytes(path);
            Warn($"{path} is left out: it is empty or bigger than {MaxFileBytes >> 20} MiB");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Warn($"{path} can't be read: {e.Message}");
        }
        return null;
    }

    // Native takes a list whole or not at all, and refuses one with a number in it that is none or beyond any body.
    private static void Refused(string what, uint entity, IEnumerable<string> names) => BoneRuntime.Once($"player:{what}:{entity}", LogLevel.Warn,
        $"visuals: bones: the {what} of character {entity} are not drawn, a number in them can't be used: {string.Join(", ", names.Distinct().Take(8))}");

    private static void Warn(string text) => Backend.Current.Log(0, LogLevel.Warn, "visuals: bones: " + text);
}
