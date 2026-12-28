// SPDX-License-Identifier: MIT
// ABI mirror of native/core/abi/services/kiln_visuals.h (v1 table, v2 tail: colours, 33.x tail: attachments and bounds) and
// conversion helpers between managed and native overrides.
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

internal static unsafe class VisualsNative
{
    public const string Service = "kiln.visuals";
    public const uint Version = 1;

    public const int SlotCount = 26;
    /// <summary>The slots a kiln:visuals3 frame can carry (Head .. Beard); body parts (13..25) need kiln:visuals4.</summary>
    public const int V3SlotCount = 13;
    /// <summary>The slots a kiln:visuals or kiln:visuals2 frame can carry (Head .. Glider); body slots need kiln:visuals3+.</summary>
    public const int LegacySlotCount = 8;
    /// <summary>The 13 humanoid body-part slots beyond Hair and Beard (<see cref="VisualSlot.BodyHead"/> .. <see cref="VisualSlot.BodyFeet"/>).</summary>
    public const int BodyPartSlotCount = 13;

    /// <summary>Skin, eyebrows, eyes: a colour (KEEP + COLORS, color0) and nothing else.</summary>
    public static bool IsBodyColorSlot(uint slot) => slot is >= (uint)VisualSlot.Skin and <= (uint)VisualSlot.Eyes;

    /// <summary>Hair, beard: a style item, hiding, or a colour (color0; color1 the colour preset whose gradient draws it).</summary>
    public static bool IsBodyStyleSlot(uint slot) => slot is (uint)VisualSlot.Hair or (uint)VisualSlot.Beard;

    /// <summary>The 13 remaining humanoid body-part slots (Head, EyeBrow, Neck..Feet): item or hiding only.</summary>
    public static bool IsBodyPartSlot(uint slot) => slot is >= (uint)VisualSlot.BodyHead and <= (uint)VisualSlot.BodyFeet;

    /// <summary>Maps any <see cref="BodyPartSlot"/> (all 15 humanoid slots) to its <see cref="VisualSlot"/>.</summary>
    public static VisualSlot ToVisualSlot(BodyPartSlot part) => part switch
    {
        BodyPartSlot.Head => VisualSlot.BodyHead,
        BodyPartSlot.Hair => VisualSlot.Hair,
        BodyPartSlot.EyeBrow => VisualSlot.BodyEyeBrow,
        BodyPartSlot.Beard => VisualSlot.Beard,
        BodyPartSlot.Neck => VisualSlot.BodyNeck,
        BodyPartSlot.Collar => VisualSlot.BodyCollar,
        BodyPartSlot.Chest => VisualSlot.BodyChest,
        BodyPartSlot.Waist => VisualSlot.BodyWaist,
        BodyPartSlot.Crotch => VisualSlot.BodyCrotch,
        BodyPartSlot.UpperArms => VisualSlot.BodyUpperArms,
        BodyPartSlot.LowerArms => VisualSlot.BodyLowerArms,
        BodyPartSlot.Hands => VisualSlot.BodyHands,
        BodyPartSlot.UpperLegs => VisualSlot.BodyUpperLegs,
        BodyPartSlot.LowerLegs => VisualSlot.BodyLowerLegs,
        BodyPartSlot.Feet => VisualSlot.BodyFeet,
        _ => throw new ArgumentOutOfRangeException(nameof(part), part, "not a valid BodyPartSlot"),
    };

    /// <summary>Maps one of the 13 extra body-part slots (index 0..12 from <see cref="VisualSlot.BodyHead"/>) back to its
    /// <see cref="BodyPartSlot"/>.</summary>
    public static readonly BodyPartSlot[] ExtraBodyPartSlots =
    [
        BodyPartSlot.Head, BodyPartSlot.EyeBrow, BodyPartSlot.Neck, BodyPartSlot.Collar, BodyPartSlot.Chest,
        BodyPartSlot.Waist, BodyPartSlot.Crotch, BodyPartSlot.UpperArms, BodyPartSlot.LowerArms, BodyPartSlot.Hands,
        BodyPartSlot.UpperLegs, BodyPartSlot.LowerLegs, BodyPartSlot.Feet,
    ];

    public const uint ModeNone = 0;
    public const uint ModeItem = 1;
    public const uint ModeHide = 2;
    public const uint ModeKeep = 3;                   // v2: keep the worn item, change only its dye or colours

    public const uint FlagNone = 0;
    public const uint FlagApplyWhenEmpty = 1u << 0;
    public const uint FlagOverrideDye = 1u << 1;
    public const uint FlagClearDye = 1u << 2;
    public const uint FlagPreserveAnimSets = 1u << 3;
    public const uint FlagLocalPreview = 1u << 4;
    public const uint FlagColors = 1u << 5;           // v2: the entry's ColorsData replace its dye's colours
    public const uint FlagBaseLayer = 1u << 6;        // v2: below every entry without it (Kiln's per-item colours)

    public const uint PublicFlagsMask = FlagApplyWhenEmpty | FlagClearDye | FlagPreserveAnimSets;
    public const uint SyncFlagsMask = FlagApplyWhenEmpty | FlagOverrideDye | FlagClearDye | FlagPreserveAnimSets;
    public const uint SyncFlagsMaskV2 = SyncFlagsMask | FlagColors;
    public const uint AllFlagsMask = SyncFlagsMaskV2 | FlagLocalPreview | FlagBaseLayer;

    public const int Ok = 0;
    public const int ErrInvalidArgument = 1;
    public const int ErrNotFound = 2;
    public const int ErrUnavailable = 3;
    public const int ErrWrongThread = 4;
    public const int ErrBufferTooSmall = 5;
    public const int ErrRevoked = 6;
    public const int ErrInternal = 7;

    [StructLayout(LayoutKind.Sequential)]
    public struct OverrideEntry
    {
        public uint Size;
        public uint EntityId;
        public uint Slot;
        public uint Mode;
        public uint ItemId;
        public uint DyeItemId;
        public uint Flags;
        public int Priority;
    }

    /// <summary>KilnVisualColors (v2): three keen::Color values (0xAABBGGRR, red in the low byte) and a reserved 0.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public readonly record struct ColorsData(uint Color0, uint Color1, uint Color2, uint Reserved = 0)
    {
        public static ColorsData From(in VisualColors c) => new(Keen(c.Color0), Keen(c.Color1), Keen(c.Color2));

        public VisualColors ToPublic() => new(FromKeen(Color0), FromKeen(Color1), FromKeen(Color2));

        /// <summary>Kiln.Color as keen::Color: 0xAABBGGRR.</summary>
        public static uint Keen(Color c) => c.R | ((uint)c.G << 8) | ((uint)c.B << 16) | ((uint)c.A << 24);

        public static Color FromKeen(uint v) => new((byte)v, (byte)(v >> 8), (byte)(v >> 16), (byte)(v >> 24));
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct StatusData
    {
        public uint Size;
        public uint EquipmentHookInstalled;
        public uint GliderHookInstalled;
        public uint ActiveEntities;
        public uint ActiveEntries;
        public fixed byte Detail[128];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<ulong, OverrideEntry*, int> Set;
        public delegate* unmanaged[Cdecl]<ulong, OverrideEntry*, uint, int> SetBatch;
        public delegate* unmanaged[Cdecl]<ulong, uint, uint, uint, int> ClearSlot;
        public delegate* unmanaged[Cdecl]<ulong, uint, uint, int> ClearEntity;
        public delegate* unmanaged[Cdecl]<ulong, int> ClearOwner;
        public delegate* unmanaged[Cdecl]<uint, uint, OverrideEntry*, int> GetEffective;
        public delegate* unmanaged[Cdecl]<StatusData*, int> Status;
    }

    /// <summary>The v2 table: the v1 table and its tail (since 0.2.0-dev.32.35). Read through <see cref="T2"/>, which checks
    /// the header's size: <see cref="Services.Get{T}"/> keeps asking for the v1 size so an older core still serves v1.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct TableV2
    {
        public Table V1;
        public delegate* unmanaged[Cdecl]<ulong, OverrideEntry*, ColorsData*, int> SetEx;
        public delegate* unmanaged[Cdecl]<ulong, OverrideEntry*, ColorsData*, uint, int> SetBatchEx;
        public delegate* unmanaged[Cdecl]<uint, uint, OverrideEntry*, ColorsData*, int> GetEffectiveEx;
    }

    // ---- since 33.x (api-geometry): creature attachments (KilnVisualsAttachment*, kiln_visuals.h) ----
    public const uint AttachRigid = 1u << 2;
    public const uint AttachServerSlot = 1u << 4;
    public const uint AttachDynamic = 1u << 5;

    public const uint AttachOk = 0;
    public const uint AttachNoWorld = 1;
    public const uint AttachIncarnation = 2;
    public const uint AttachLayout = 3;
    public const uint AttachServices = 4;
    public const uint AttachNotFound = 5;
    public const uint AttachNotACreature = 6;
    public const uint AttachModel = 8;

    /// <summary>KilnVisualsAttachment (232 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct AttachmentData
    {
        public uint Size;
        public uint Child;
        public uint Incarnation;
        public uint Parent;
        public uint ParentIncarnation;
        public uint Slot;
        public uint Flags;
        public uint Reserved;
        public ulong Session;
        public fixed byte TemplateGuid[16];
        public fixed byte ModelGuid[16];
        public fixed byte Point[32];
        public fixed byte TemplateName[128];
    }

    /// <summary>KilnVisualsAttachmentList (24 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct AttachmentList
    {
        public uint Size;
        public uint Ok;
        public uint Reason;
        public uint Total;
        public uint Skipped;
        public uint Reserved;
    }

    /// <summary>The table with its 0.2.0-dev.33.3 tail (the header's version stays 2; read through <see cref="TAttach"/>, which checks
    /// the header's size).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct TableAttach
    {
        public TableV2 V2;
        public delegate* unmanaged[Cdecl]<uint, AttachmentData*, uint, AttachmentList*, int> CreatureAttachments;
    }

    /// <summary>The table with creature attachments, or null when kiln.visuals is missing or older (before 0.2.0-dev.33.3).</summary>
    public static TableAttach* TAttach
    {
        get
        {
            var t = T;
            return t != null && t->Header.Version >= 2 && t->Header.Size >= (uint)sizeof(TableAttach) &&
                   ((TableAttach*)t)->CreatureAttachments != null ? (TableAttach*)t : null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct AttachmentHide
    {
        public AttachmentData Attachment;
        public uint RemainingMs;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct TableVisibility
    {
        public TableAttach Attach;
        public delegate* unmanaged[Cdecl]<uint, AttachmentData*, uint, AttachmentList*, int> CreatureDrawables;
        public delegate* unmanaged[Cdecl]<AttachmentData*, int> AttachmentCurrent;
        public delegate* unmanaged[Cdecl]<ulong, uint, AttachmentHide*, uint, int> HideAttachments;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ModelBox
    {
        public Vector3 Min;
        public Vector3 Max;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct TableModels
    {
        public TableVisibility Visibility;
        public delegate* unmanaged[Cdecl]<uint, NativeStr, ModelBox*, int> ModelBounds;
    }

    public static bool TryGetModelBounds(GameModelRef model, out Vector3 min, out Vector3 max)
    {
        min = max = default;
        if (model.Kind is not (GameModelRefKind.Item or GameModelRefKind.Prop)) return false;
        var t = T;
        if (t == null || t->Header.Version < 2 || t->Header.Size < sizeof(TableModels)) return false;
        var read = ((TableModels*)t)->ModelBounds;
        if (read == null) return false;

        NativeStr key = default;
        byte* bytes = stackalloc byte[GameModelRef.MaxPropKeyBytes];
        if (model.PropKey is { } name)
        {
            int n = Encoding.UTF8.GetBytes(name, new Span<byte>(bytes, GameModelRef.MaxPropKeyBytes));
            key = new NativeStr { Ptr = bytes, Len = (nuint)n };
        }
        ModelBox box = default;
        if (read(model.ItemId.Value, key, &box) != Ok ||
            !Ordered(box.Min.X, box.Max.X) || !Ordered(box.Min.Y, box.Max.Y) || !Ordered(box.Min.Z, box.Max.Z))
            return false;
        min = box.Min;
        max = box.Max;
        return true;

        static bool Ordered(float lo, float hi) => float.IsFinite(lo) && float.IsFinite(hi) && lo <= hi;
    }

    /// <summary>KilnVisualsBodyShape: one entity's drawn body factors (char-1b-body). All 1: the entity is removed.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct BodyRow
    {
        public uint Entity;
        public float Height;
        public float Width;
        public float Labels;

        /// <summary>The drawn factors of a sent shape (part 1: height, width, labels; part 2 adds its own).</summary>
        public static BodyRow Of(BodyShapeRow r) => new()
        {
            Entity = r.Entity, Height = r.Shape.Height, Width = r.Shape.WidthFactor, Labels = r.Shape.LabelFactor,
        };
    }

    /// <summary>body_shapes' flag: the caller's rows become exactly the rows given (KILN_VISUALS_BODY_REPLACE).</summary>
    public const uint BodyReplace = 1;

    /// <summary>The table with body shapes (appended at 128 in 0.2.0-dev.33.18, char-1b-body; the version stays 2).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct TableBodies
    {
        public TableModels Models;
        public delegate* unmanaged[Cdecl]<ulong, BodyRow*, uint, uint, uint, int> BodyShapes;
    }

    /// <summary>The table with body shapes, or null when kiln.visuals is missing or older.</summary>
    public static TableBodies* TBodies
    {
        get
        {
            var t = T;
            return t != null && t->Header.Version >= 2 && t->Header.Size >= (uint)sizeof(TableBodies) &&
                   ((TableBodies*)t)->BodyShapes != null ? (TableBodies*)t : null;
        }
    }

    /// <summary>KilnVisualsCreatureModel: one creature's model. A zero model takes the row away.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct CreatureModelRowData
    {
        public uint Entity;
        public GuidBytes Template;
        public GuidBytes Model;
    }

    /// <summary>KilnVisualsCreatureModelState.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct CreatureModelStateData
    {
        public uint Size;
        public uint State;
        public uint Reason;
        public uint Revision;
        public GuidBytes OwnModel;
        public GuidBytes DrawnModel;
    }

    /// <summary>16 bytes in the game's order (Guid.ToByteArray's). Packed to 4: inside a row it follows a u32 with no
    /// gap, as the C struct's byte array does.</summary>
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public struct GuidBytes
    {
        public ulong Low, High;

        public static GuidBytes Of(Guid g)
        {
            GuidBytes b;
            g.TryWriteBytes(new Span<byte>(&b, sizeof(GuidBytes)));
            return b;
        }

        public readonly Guid ToGuid()
        {
            var copy = this;
            return new Guid(new ReadOnlySpan<byte>(&copy, sizeof(GuidBytes)));
        }
    }

    public const uint CreatureModelsReplace = 1, CreatureModelsDrop = 2;
    /// <summary>KILN_VISUALS_CREATURE_MODELS_FIXED (since 1.0.0): the rows are placed pieces, a table of their own.</summary>
    public const uint CreatureModelsFixed = 4;

    /// <summary>The table with creature models (appended at 136 in 0.2.0-dev.33.28; the version stays 2).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct TableCreatures
    {
        public TableBodies Bodies;
        public delegate* unmanaged[Cdecl]<ulong, CreatureModelRowData*, uint, uint, uint, int> CreatureModels;
        public delegate* unmanaged[Cdecl]<uint, CreatureModelStateData*, int> CreatureModelState;
        public delegate* unmanaged[Cdecl]<uint, NativeStr, byte*, int> ModelGuid;
    }

    /// <summary>The table with creature models, or null when kiln.visuals is missing or older.</summary>
    public static TableCreatures* TCreatures
    {
        get
        {
            var t = T;
            return t != null && t->Header.Version >= 2 && t->Header.Size >= (uint)sizeof(TableCreatures) &&
                   ((TableCreatures*)t)->CreatureModels != null ? (TableCreatures*)t : null;
        }
    }

    // ---- since 0.2.0-dev.33.34: parts in mods' places (KilnVisualsPlaced*, kiln_visuals.h) ----

    /// <summary>KilnVisualsPlacedModel (24 bytes): one variant of a part.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct PlacedModelData
    {
        public uint Fits;
        public GuidBytes Model;
        public uint BoneSet;
    }

    /// <summary>KilnVisualsPlacedPartDef (56 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct PlacedPartDefData
    {
        public uint Item, Place, HiddenWith, HiddenBy, HiddenFor, Flags, Hides, AddsFits;
        public PlacedModelData* Models;
        public uint ModelCount, RegionCount;
        public GuidBytes* Regions;
    }

    /// <summary>KilnVisualsPlacedPart (24 bytes). The colours are the game's values (0xAABBGGRR).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct PlacedPartData
    {
        public uint Place, Item, Flags, Color0, Color1, Color2;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    internal struct RigidPartData
    {
        internal PlacedPartData Part;
        internal GuidBytes Model;
        internal uint Joint;
        internal System.Numerics.Vector3 Offset;
        internal System.Numerics.Quaternion Rotation;
        internal float Scale;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    internal struct WingData
    {
        internal uint Player;
        internal GuidBytes Template;
        internal System.Numerics.Quaternion Rotation;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct TableWings
    {
        internal TablePlaced Placed;
        internal delegate* unmanaged[Cdecl]<ulong, WingData*, uint, int> Wings;
    }

    /// <summary>KilnVisualsPlacedPartState (32 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct PlacedStateData
    {
        public uint Place, Item, State, BoneSet;
        public GuidBytes Model;
    }

    /// <summary>The table with parts in mods' places (appended at 160 in 0.2.0-dev.33.34; the version stays 2).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct TablePlaced
    {
        public TableCreatures Creatures;
        public delegate* unmanaged[Cdecl]<ulong, PlacedPartDefData*, uint, uint, int> PlacedPartDefs;
        public delegate* unmanaged[Cdecl]<ulong, uint, PlacedPartData*, uint, uint, GuidBytes*, uint, int> PlacedParts;
        public delegate* unmanaged[Cdecl]<uint, PlacedStateData*, uint, uint*, int> PlacedPartState;
    }

    /// <summary>The table with parts in mods' places, or null when kiln.visuals is missing or older.</summary>
    public static TablePlaced* TPlaced
    {
        get
        {
            var t = T;
            return t != null && t->Header.Version >= 2 && t->Header.Size >= (uint)sizeof(TablePlaced) &&
                   ((TablePlaced*)t)->PlacedParts != null ? (TablePlaced*)t : null;
        }
    }

    public static TableVisibility* TVisibility
    {
        get
        {
            var t = (TableVisibility*)TAttach;
            return t != null && t->Attach.V2.V1.Header.Size >= sizeof(TableVisibility) &&
                   t->CreatureDrawables != null && t->AttachmentCurrent != null && t->HideAttachments != null ? t : null;
        }
    }

    /// <summary>A KilnVisualsAttachmentList reason as words.</summary>
    public static string AttachReasonText(uint reason) => reason switch
    {
        AttachNoWorld => "no server world runs in this process (a joined client or the menu): the server lists attachments",
        AttachIncarnation => "the entity incarnation ledger does not cover the server world now (world.entity_incarnation)",
        AttachLayout => "this game build lacks the slot layout or slot catalog",
        AttachServices => "kiln.spawn, kiln.world or kiln.internal.model_ref is missing",
        AttachNotFound => "the creature is not loaded (or ended while it was read)",
        AttachNotACreature => "not a creature or NPC (players, props and other entities have no creature attachments)",
        AttachModel => "a child's model could not be told now (the model resolver is not ready)",
        _ => $"kiln.visuals answered reason {reason}",
    };

    private static Table* _table;
    private static bool _looked;

    static VisualsNative() => ServiceCaps.WhenFound(Service, Reset);

    public static Table* T
    {
        get
        {
            if (!_looked)
            {
                _table = Services.Get<Table>(Service, Version);
                _looked = true;
            }
            return _table;
        }
    }

    /// <summary>The v2 table, or null when kiln.visuals is missing or older than v2 (no colours).</summary>
    public static TableV2* T2
    {
        get
        {
            var t = T;
            return t != null && t->Header.Size >= (uint)sizeof(TableV2) ? (TableV2*)t : null;
        }
    }

    public static void Reset()
    {
        _table = null;
        _looked = false;
    }

    public static bool TryStatus(out StatusData status)
    {
        status = new StatusData { Size = (uint)sizeof(StatusData) };
        var t = T;
        if (t == null || t->Status == null) return false;
        fixed (StatusData* p = &status)
            return t->Status(p) == Ok;
    }

    public static string DetailText(in StatusData status)
    {
        fixed (byte* p = status.Detail)
        {
            var len = 0;
            while (len < 128 && p[len] != 0) len++;
            return len == 0 ? "" : Encoding.UTF8.GetString(p, len);
        }
    }

    public static OverrideEntry ToNative(EntityId entity, VisualOverride entry, bool localPreview, string api) =>
        ToNative(entity, entry, localPreview, api, out _);

    /// <summary>The native entry of <paramref name="entry"/> and its colours (<see cref="FlagColors"/> set when it has
    /// <see cref="VisualOverride.Colors"/>; <paramref name="colors"/> default otherwise).</summary>
    public static OverrideEntry ToNative(EntityId entity, VisualOverride entry, bool localPreview, string api, out ColorsData colors)
    {
        colors = default;
        if (entity.IsNone)
            throw new ArgumentException($"{api}: entity must not be EntityId.None", nameof(entity));
        if (!Enum.IsDefined(entry.Slot))
            throw new ArgumentException($"{api}: slot {(int)entry.Slot} is not a valid VisualSlot", nameof(entry));
        var rawPublicFlags = (uint)entry.Flags;
        if ((rawPublicFlags & ~PublicFlagsMask) != 0)
            throw new ArgumentException($"{api}: flags 0x{rawPublicFlags:x} contain unsupported VisualOverrideFlags bits", nameof(entry));
        if (entry.Colors is not null)
        {
            if (entry.Slot == VisualSlot.Glider)
                throw new ArgumentException($"{api}: a glider override cannot carry Colors (gliders have no tint colours)", nameof(entry));
            if (entry.Hidden)
                throw new ArgumentException($"{api}: a hidden override cannot also carry Colors", nameof(entry));
        }
        var slotValue = (uint)entry.Slot;
        if (IsBodyColorSlot(slotValue) && (entry.Item is not null || entry.Hidden || entry.Dye is not null || rawPublicFlags != 0))
        {
            throw new ArgumentException($"{api}: {entry.Slot} takes a colour only (VisualOverride.Recolor): no item, hiding, dye or " +
                "flags", nameof(entry));
        }
        if (IsBodyStyleSlot(slotValue) &&
            (entry.Dye is not null || (rawPublicFlags & (FlagClearDye | FlagPreserveAnimSets)) != 0))
        {
            throw new ArgumentException($"{api}: {entry.Slot} takes no dye, ClearDye or PreserveAnimationSets (its colour is " +
                "VisualOverride.Colors)", nameof(entry));
        }
        if (IsBodyPartSlot(slotValue))
        {
            if (entry.Colors is not null)
                throw new ArgumentException($"{api}: {entry.Slot} cannot carry Colors (body parts take the character's skin, eyebrow and eye colours)", nameof(entry));
            if (entry.Dye is not null || (rawPublicFlags & (FlagClearDye | FlagPreserveAnimSets)) != 0)
                throw new ArgumentException($"{api}: {entry.Slot} takes no dye, ClearDye or PreserveAnimationSets", nameof(entry));
        }

        if (entry.Hidden)
        {
            if (entry.Item is not null)
                throw new ArgumentException($"{api}: a hidden override cannot also specify an Item", nameof(entry));
            var flags = rawPublicFlags | (localPreview ? FlagLocalPreview : 0u);
            return new OverrideEntry
            {
                Size = (uint)sizeof(OverrideEntry),
                EntityId = entity.Value,
                Slot = (uint)entry.Slot,
                Mode = ModeHide,
                ItemId = 0,
                DyeItemId = 0,
                Flags = flags,
                Priority = entry.Priority,
            };
        }

        if (entry.Item is null && entry.Colors is null)
        {
            return new OverrideEntry
            {
                Size = (uint)sizeof(OverrideEntry),
                EntityId = entity.Value,
                Slot = (uint)entry.Slot,
                Mode = ModeNone,
                ItemId = 0,
                DyeItemId = 0,
                Flags = localPreview ? FlagLocalPreview : 0u,
                Priority = 0,
            };
        }

        if (entry.Item is { IsNone: true })
            throw new ArgumentException($"{api}: item must not be ItemId.None (use VisualOverride.Clear to remove an override)", nameof(entry));

        uint dyeId = 0;
        var nativeFlags = rawPublicFlags | (localPreview ? FlagLocalPreview : 0u);
        if (entry.Dye is { } dye)
        {
            if (dye.IsNone)
                throw new ArgumentException($"{api}: dye must not be ItemId.None (pass null to keep the worn dye or set VisualOverrideFlags.ClearDye)", nameof(entry));
            if ((rawPublicFlags & FlagClearDye) == 0)
            {
                dyeId = dye.Value;
                nativeFlags |= FlagOverrideDye;
            }
        }
        if (entry.Colors is { } c)
        {
            colors = BodyColors(slotValue, in c, entry.GradientColor, entry.Fallback) ?? ColorsData.From(in c);
            nativeFlags |= FlagColors;
        }

        return new OverrideEntry
        {
            Size = (uint)sizeof(OverrideEntry),
            EntityId = entity.Value,
            Slot = (uint)entry.Slot,
            Mode = entry.Item is not null ? ModeItem : ModeKeep,
            ItemId = entry.Item?.Value ?? 0u,
            DyeItemId = dyeId,
            Flags = nativeFlags,
            Priority = entry.Priority,
        };
    }

    public static VisualOverride? FromNative(in OverrideEntry raw) => FromNative(in raw, default);

    public static VisualOverride? FromNative(in OverrideEntry raw, in ColorsData colors)
    {
        if (raw.Slot >= VisualsRuntime.ManagedSlotCount) return null;
        var slot = (VisualSlot)raw.Slot;
        var publicFlags = (VisualOverrideFlags)(raw.Flags & PublicFlagsMask);
        var dye = (raw.Flags & FlagOverrideDye) != 0 && raw.DyeItemId != 0 ? new ItemId(raw.DyeItemId) : (ItemId?)null;
        var body = IsBodyColorSlot(raw.Slot) || IsBodyStyleSlot(raw.Slot);
        VisualColors? publicColors = (raw.Flags & FlagColors) == 0 ? null
            : body ? VisualColors.All(ColorsData.FromKeen(colors.Color0)) : colors.ToPublic();
        // hair and beard: a game colour's gradient (color2 0), or Kiln's own from color0 to color2 (color1: the fallback)
        var exact = IsBodyStyleSlot(raw.Slot) && publicColors is not null && colors.Color2 != 0;
        if (exact) publicColors = new VisualColors(ColorsData.FromKeen(colors.Color0), ColorsData.FromKeen(colors.Color0), ColorsData.FromKeen(colors.Color2));
        var gradient = IsBodyStyleSlot(raw.Slot) && publicColors is not null && !exact ? new CharacterColorRef(colors.Color1) : default;
        var fallback = exact ? new CharacterColorRef(colors.Color1) : default;
        return raw.Mode switch
        {
            ModeHide => new VisualOverride(slot, null, true, null, publicFlags, raw.Priority),
            ModeItem when raw.ItemId != 0 => new VisualOverride(slot, new ItemId(raw.ItemId), false, dye, publicFlags, raw.Priority)
            {
                Colors = publicColors,
                GradientColor = gradient,
                Fallback = fallback,
            },
            ModeKeep when publicColors is not null => new VisualOverride(slot, null, false, dye, publicFlags, raw.Priority)
            {
                Colors = publicColors,
                GradientColor = gradient,
                Fallback = fallback,
            },
            _ => null,
        };
    }

    /// <summary>A body slot's native colours: the colour in color0. Hair and beard: with <paramref name="gradient"/> (a game
    /// hair colour) that colour's gradient draws it (color1, color2 0); without, a free colour: color0 at the root, color2
    /// (the colours' <see cref="VisualColors.Color2"/>) at the tips, and color1 the game colour whose gradient draws it
    /// (<paramref name="fallback"/>, else the game's hair colour closest to color0, 0 when none is known). The native tap
    /// reads color1 only: color2 is there for Kiln-made gradients later. Null for the other slots.</summary>
    public static ColorsData? BodyColors(uint slot, in VisualColors c, CharacterColorRef gradient, CharacterColorRef fallback = default)
    {
        if (IsBodyColorSlot(slot)) return new ColorsData(ColorsData.Keen(c.Color0), 0, 0);
        if (!IsBodyStyleSlot(slot)) return null;
        if (!gradient.IsNone) return new ColorsData(ColorsData.Keen(c.Color0), gradient.Value, 0);
        var preset = !fallback.IsNone ? fallback.Value
            : CharacterCatalog.Nearest(CharacterColorKind.Hair, c.Color0)?.Id.Value ?? 0u;
        return new ColorsData(ColorsData.Keen(c.Color0), preset, ColorsData.Keen(c.Color2));
    }
}
