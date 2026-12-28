// SPDX-License-Identifier: MIT
// P/Invoke & function-pointer bindings for native kiln.character_editor v2 (native/core/abi/services/kiln_character_editor.h).
using System.Runtime.InteropServices;

namespace Kiln;

internal static unsafe class CharacterEditorNative
{
    public const string ServiceName = "kiln.character_editor";
    public const uint ServiceVersion = 1;

    public const int SetupBytes = 44;
    public const int NameCap = 128;

    public const uint ModeNone = 0;
    public const uint ModeBarber = 1;
    public const uint ModeCreator = 2;

    public const uint RowLabel = 1;
    public const uint RowSwatches = 2;
    public const uint RowTiles = 3;
    public const uint RowSlider = 4;
    public const uint RowToggle = 5;
    public const uint RowButton = 6;

    public const uint RowFlagDisabled = 1;
    public const uint RowFlagSmall = 2;

    public const uint PreviewLayerVisuals = 0;
    public const uint PreviewLayerEditor = 1;

    public const uint PreviewLook = 1u << 0;
    public const uint PreviewSkinColor = 1u << 1;
    public const uint PreviewEyeBrowColor = 1u << 2;
    public const uint PreviewEyeColor = 1u << 3;
    public const uint PreviewHairItem = 1u << 4;
    public const uint PreviewHairHide = 1u << 5;
    public const uint PreviewHairColorId = 1u << 6;
    public const uint PreviewBeardItem = 1u << 7;
    public const uint PreviewBeardHide = 1u << 8;
    public const uint PreviewBeardColorId = 1u << 9;

    public const uint AvailHooks = 1u << 0;
    public const uint AvailNativeTabs = 1u << 1;
    public const uint AvailPreview = 1u << 2;
    public const uint AvailImages = 1u << 3;
    public const uint AvailOpen = 1u << 4;  // v2
    public const uint AvailPresets = 1u << 5;  // v2: mods' presets as tiles

    public const uint EvNone = 0;
    public const uint EvOpened = 1;
    public const uint EvFinished = 2;
    public const uint EvCancelled = 3;
    public const uint EvRowAction = 4;
    public const uint EvTabChanged = 5;
    public const uint EvOpenResult = 6;  // v2: Owner, TabId = the request's id, TabIndex = Open*
    // v2. RowId is the pick (as in EvOpened): MarkPreset and DraftPreset name it, and an answer to an older one is refused.
    public const uint EvPreset = 7;  // TabId = the mod's tile picked, 0: one of the game's while mods' stand beside it
    public const uint EvReset = 8;   // the barber's Reset

    public const uint TileLocked = 1;
    public const uint TileBaseKnown = 2;  // the running game's data has the base, though its creator doesn't list it
    public const uint DraftHasMore = 1;   // MarkPreset: the barber's Apply is on

    // How an Open request ended (v2). CharacterEditorOpenRefusal has the same numbers.
    public const uint OpenShown = 0;
    public const uint OpenNotInWorld = 1;
    public const uint OpenHudHidden = 2;
    public const uint OpenOtherScreen = 3;
    public const uint OpenNotSeen = 4;
    public const uint OpenBusy = 5;
    public const uint OpenUnavailable = 6;

    [StructLayout(LayoutKind.Sequential)]
    public struct ServiceHeader
    {
        public uint Size;
        public uint Version;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct KilnStr
    {
        public byte* Ptr;
        public nuint Len;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct StatusStruct
    {
        public uint Size;
        public uint Flags;
        public uint TabCount;
        public uint Mode;
        public ulong Frames;
        public fixed byte Reason[160];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct StateStruct
    {
        public uint Size;
        public uint Mode;
        public uint Available;
        public uint ActiveTabIndex;
        public ulong ActiveModTabId;
        public ulong ActiveModTabOwner;
        public ushort Slot;
        public ushort NameLen;
        public uint HasGuid;
        public fixed byte CharacterGuid[16];
        public fixed byte DraftSetup[SetupBytes];
        public fixed byte Name[NameCap];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ItemStruct
    {
        public uint Size;
        public uint ColorRgba;
        public ulong ImageKey;
        public KilnStr Label;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RowStruct
    {
        public uint Size;
        public uint Kind;
        public ulong RowId;
        public KilnStr Label;
        public uint ColorRgba;
        public uint Columns;
        public float TileAspect;
        public int SelectedIndex;
        public float MinValue;
        public float MaxValue;
        public float Step;
        public float Value;
        public uint Checked;
        public uint Flags;
        public ItemStruct* Items;
        public uint ItemCount;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct TabStruct
    {
        public uint Size;
        public uint Modes;
        public ulong TabId;
        public KilnStr Title;
        public int Order;
        public uint Icon;
        public uint Camera;
        public uint Reserved0;
        public ulong IconImageKey;
        public RowStruct* Rows;
        public uint RowCount;
        public uint Reserved1;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PreviewStruct
    {
        public uint Size;
        public uint Flags;
        public fixed byte Setup[SetupBytes];
        public uint SkinRgba;
        public uint EyeBrowRgba;
        public uint EyeRgba;
        public uint HairItem;
        public uint HairColorId;
        public uint BeardItem;
        public uint BeardColorId;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct EventStruct
    {
        public uint Size;
        public uint Kind;
        public uint Mode;
        public uint Applied;
        public ulong Owner;
        public ulong TabId;
        public ulong RowId;
        public uint TabIndex;
        public int ItemIndex;
        public uint ToggleValue;
        public float SliderValue;
        public ushort Slot;
        public ushort NameLen;
        public uint HasGuid;
        public fixed byte CharacterGuid[16];
        public fixed byte Setup[SetupBytes];
        public fixed byte Name[NameCap];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PresetTileStruct
    {
        public uint Size;
        public uint BasePreset;
        public ulong Key;
        public uint Flags;
        public uint Reserved;
        public ulong ImageKey;
        public KilnStr Name;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<StatusStruct*, int> Status;
        public delegate* unmanaged[Cdecl]<StateStruct*, int> State;
        public delegate* unmanaged[Cdecl]<ulong, TabStruct*, int> SetTab;
        public delegate* unmanaged[Cdecl]<ulong, ulong, int> RemoveTab;
        public delegate* unmanaged[Cdecl]<ulong, int> ClearOwner;
        public delegate* unmanaged[Cdecl]<ulong, uint, PreviewStruct*, int> SetPreview;
        public delegate* unmanaged[Cdecl]<byte*, int> SetDraft;
        public delegate* unmanaged[Cdecl]<ulong, ulong, uint, uint, byte*, uint, int> SupplyImage;
        public delegate* unmanaged[Cdecl]<ulong, ulong, int> ReleaseImage;
        public delegate* unmanaged[Cdecl]<EventStruct*, uint, uint*, int> PollEvents;
        // v2 (1.0): read only through OpenTable, which checks that Header.Size covers them
        public delegate* unmanaged[Cdecl]<ulong, ulong*, int> Open;
        public delegate* unmanaged[Cdecl]<ulong, ulong, int> CancelOpen;
        public delegate* unmanaged[Cdecl]<ulong, PresetTileStruct*, uint, int> SetPresets;
        public delegate* unmanaged[Cdecl]<ulong, ulong, uint, int> MarkPreset;
        public delegate* unmanaged[Cdecl]<byte*, ulong, int> DraftPreset;
        public delegate* unmanaged[Cdecl]<ulong, ulong, byte*, ulong, uint, uint, int> SupplyPng;
    }

    internal static readonly int V1Size = (int)Marshal.OffsetOf<Table>(nameof(Table.Open));

    /// <summary>The table with its v2 members, or null with an older kiln-core.</summary>
    internal static Table* OpenTable
    {
        get
        {
            var t = T;
            return t != null && t->Header.Size >= (uint)sizeof(Table) && t->Open != null && t->CancelOpen != null ? t : null;
        }
    }

    private static nint _cached;
    private static object? _cachedBackend;

    internal static Table* T
    {
        get
        {
            var backend = Backend.Current;
            var p = Volatile.Read(ref _cached);
            if (p != 0 && ReferenceEquals(Volatile.Read(ref _cachedBackend), backend)) return (Table*)p;
            var found = backend.Service(ServiceName, ServiceVersion);
            if (found != 0 && ((Table*)found)->Header.Size >= (uint)V1Size)
            {
                Volatile.Write(ref _cachedBackend, backend);
                Volatile.Write(ref _cached, found);
                return (Table*)found;
            }
            return null;
        }
    }

    internal static void ResetCache()
    {
        Volatile.Write(ref _cached, 0);
        Volatile.Write(ref _cachedBackend, null);
    }
}
