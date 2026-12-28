// SPDX-License-Identifier: MIT
// Managed runtime for CharacterEditor (KILNX037, 0.2.0-dev.33.18): wraps native kiln.character_editor v2, dispatches
// creator/barber lifecycle and native tab row callbacks on UI frames (including main menu), manages custom RGBA image
// uploads, bridges Visuals.SetLocalPreview on body slots into layer 0, splits non-vanilla SetDraft looks via
// AppearanceRuntime.Split, and writes newly created characters' look overlays to the client CharacterSidecar.
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Kiln;

internal interface ICharacterEditorHost
{
    bool NativeAvailable { get; }
    bool HooksAvailable { get; }
    bool NativeTabsAvailable { get; }
    bool PreviewAvailable { get; }
    bool OpenAvailable { get; }
    /// <summary>The game's preview can draw a body shape here.</summary>
    bool PreviewShapeAvailable { get; }
    /// <summary>Draws the preview's figure in this shape. False: native didn't take it.</summary>
    bool ShowPreviewShape(DrawnShape shape);
    /// <summary>The game's preview can wear mods' body parts here.</summary>
    bool PreviewPartsAvailable { get; }
    /// <summary>Puts the parts on the preview's figure. False: native didn't take them. <paramref name="left"/>: the last ones
    /// are not off yet; the call has to come again.</summary>
    bool ShowPreviewParts(FigureParts parts, out bool left);
    /// <summary>What a character of this client's world wears of mods' parts.</summary>
    WornParts PartsOf(EntityId character);
    /// <summary>Mods' presets can be tiles of the game's own list here.</summary>
    bool PresetTilesAvailable { get; }
    /// <summary>The tiles after the game's; the list replaces the last one.</summary>
    int SetPresets(ulong owner, ReadOnlySpan<PresetTile> tiles);
    /// <summary>The tile of the draft's preset (0: none), as the answer to a pick.</summary>
    int MarkPreset(ulong key, ulong pick, uint flags);
    /// <summary><see cref="SetDraft"/> as the answer to a pick: refused once the player picked again.</summary>
    int DraftPreset(ReadOnlySpan<byte> setup44, ulong pick);
    /// <summary>The mod preset a character of this game's own world has (0: none).</summary>
    uint HeldPreset(EntityId player);
    /// <summary>The shape the local player's character has in the world.</summary>
    BodyShape OwnShape { get; }
    /// <summary>The same as it is drawn: a joined client gets the bones resolved.</summary>
    DrawnShape OwnDrawnShape { get; }
    uint ClientWorldSession { get; }
    bool IsDedicatedServer { get; }
    bool IsHosting { get; }
    EntityId LocalPlayer { get; }
    (CharacterKey Key, ulong Visit) IdentityOf(EntityId player);

    int ReadState(out CharacterEditorNative.StateStruct state);
    int SetTab(ulong owner, ulong tabKey, EditorTab tab);
    int RemoveTab(ulong owner, ulong tabKey);
    int ClearOwner(ulong owner);
    int SetPreview(ulong owner, uint layer, in CharacterEditorNative.PreviewStruct preview);
    int ClearPreview(ulong owner, uint layer);
    int SetDraft(ReadOnlySpan<byte> setup44);
    int SupplyImage(ulong owner, ulong imageKey, int width, int height, ReadOnlySpan<byte> rgba8);
    /// <summary>The same from a PNG file's bytes: native reads it and cuts it to that shape. Not on the UI thread.</summary>
    int SupplyPng(ulong owner, ulong imageKey, ReadOnlySpan<byte> png, int width, int height);
    int ReleaseImage(ulong owner, ulong imageKey);
    int PollEvents(Span<CharacterEditorNative.EventStruct> buffer, out int count);
    int Open(ulong owner, out ulong id);
    int CancelOpen(ulong owner, ulong id);
    bool IsDead(EntityId player);

    void SaveNewCharacterOverlay(Guid characterId, LookOverlayValue overlay);
    bool? ApplyBarberOverlay(EntityId player, LookOverlayValue overlay, CharacterLook finalGameLook, bool retry, long opening);
    void Log(LogLevel level, string text);
}

internal static unsafe class CharacterEditorRuntime
{
    private const int Ok = 0;
    internal const int ErrInvalidArgument = 1;
    private const int ErrUnavailable = 3;
    private const int ErrRevoked = 6;
    private const int MaxEventsPerPump = 64;
    // Used only inside Pump while _pumping is held (Pump runs every UI and service tick: no 4 KB array each time).
    private static readonly CharacterEditorNative.EventStruct[] PumpBuffer = new CharacterEditorNative.EventStruct[16];
    private const ulong InternalDraftOwnerFallback = 0x4b494c4e44524146ul; // "KILNDRAF"

    internal static readonly JsonSerializerOptions OverlayJsonOptions = new()
    {
        IncludeFields = true,
        WriteIndented = false,
    };

    private sealed class LiveCharacterEditorHost : ICharacterEditorHost
    {
        public static readonly LiveCharacterEditorHost Instance = new();

        public bool NativeAvailable => CharacterEditorNative.T != null;

        public bool HooksAvailable => ReadAvailBit(CharacterEditorNative.AvailHooks);
        public bool NativeTabsAvailable => ReadAvailBit(CharacterEditorNative.AvailNativeTabs);
        public bool PreviewAvailable => ReadAvailBit(CharacterEditorNative.AvailPreview);
        public bool OpenAvailable => CharacterEditorNative.OpenTable != null && ReadAvailBit(CharacterEditorNative.AvailOpen);
        public uint ClientWorldSession => Client.Available ? Client.ClientWorldSession : 0u;
        public bool PreviewShapeAvailable => PlayerBonesNative.PreviewDrawn;
        public bool ShowPreviewShape(DrawnShape shape) => PlayerBonesNative.ShowInPreview(shape.Height, shape.Bones);

        public bool PreviewPartsAvailable => CharacterEditorPartsNative.T != null && Capabilities.Is(CharacterEditor.PreviewPartsCapability);
        public bool ShowPreviewParts(FigureParts parts, out bool left) => CharacterEditorPartsNative.Show(parts, out left);
        public WornParts PartsOf(EntityId character)
        {
            var items = VisualsRuntime.BodyItemsOn(character);
            var draw = BodyPlacesClient.DrawnOn(character.Value);
            return items.Count == 0 && draw is null ? WornParts.None : new(items, draw);
        }

        public bool PresetTilesAvailable => CharacterEditorNative.OpenTable != null && ReadAvailBit(CharacterEditorNative.AvailPresets);
        public uint HeldPreset(EntityId player) => AppearanceRuntime.HeldPreset(player);

        public int SetPresets(ulong owner, ReadOnlySpan<PresetTile> tiles)
        {
            var t = CharacterEditorNative.OpenTable;
            if (t == null) return ErrUnavailable;
            var rows = new CharacterEditorNative.PresetTileStruct[tiles.Length];
            var names = new GCHandle[tiles.Length];
            try
            {
                for (var i = 0; i < tiles.Length; i++)
                {
                    var name = Encoding.UTF8.GetBytes(tiles[i].Name);
                    names[i] = GCHandle.Alloc(name, GCHandleType.Pinned);
                    rows[i] = new()
                    {
                        Size = (uint)sizeof(CharacterEditorNative.PresetTileStruct),
                        BasePreset = tiles[i].Base,
                        Key = tiles[i].Id,
                        Flags = (tiles[i].Locked ? CharacterEditorNative.TileLocked : 0) | (tiles[i].BaseKnown ? CharacterEditorNative.TileBaseKnown : 0),
                        ImageKey = tiles[i].Image,
                        Name = new() { Ptr = (byte*)names[i].AddrOfPinnedObject(), Len = (nuint)name.Length },
                    };
                }
                fixed (CharacterEditorNative.PresetTileStruct* p = rows) return t->SetPresets(owner, p, (uint)rows.Length);
            }
            finally
            {
                foreach (var name in names)
                    if (name.IsAllocated) name.Free();
            }
        }

        public int MarkPreset(ulong key, ulong pick, uint flags)
        {
            var t = CharacterEditorNative.OpenTable;
            return t == null ? ErrUnavailable : t->MarkPreset(key, pick, flags);
        }

        public int DraftPreset(ReadOnlySpan<byte> setup44, ulong pick)
        {
            var t = CharacterEditorNative.OpenTable;
            if (t == null || setup44.Length < CharacterEditorNative.SetupBytes) return ErrUnavailable;
            fixed (byte* p = setup44) return t->DraftPreset(p, pick);
        }

        public BodyShape OwnShape
        {
            get
            {
                var player = LocalPlayer;
                if (player.IsNone) return BodyShape.Normal;
                return (IsHosting ? AppearanceRuntime.HeldShape(player)
                    : CharacterEditorDraftNet.OwnShape ?? BodyShapeSync.ClientShapeOf(player)) ?? BodyShape.Normal;
            }
        }

        public DrawnShape OwnDrawnShape
        {
            get
            {
                var player = LocalPlayer;
                if (player.IsNone) return DrawnShape.Game;
                return IsHosting ? DrawnShape.Of(AppearanceRuntime.HeldShape(player))
                    : new(BodyShapeSync.ClientShapeOf(player)?.Height ?? 1f, ProportionSync.ClientRowsOf(player));
            }
        }

        public bool IsDedicatedServer => Client.Available && !Client.IsClient;
        public bool IsHosting => Client.Available && Client.IsHosting;
        public EntityId LocalPlayer => Client.Available && Client.HasLocalPlayer ? Client.LocalPlayer : EntityId.None;
        public (CharacterKey Key, ulong Visit) IdentityOf(EntityId player) => LiveAppearanceHost.Instance.IdentityOf(player);

        private static bool ReadAvailBit(uint bit)
        {
            var t = CharacterEditorNative.T;
            if (t == null || t->Status == null) return false;
            CharacterEditorNative.StatusStruct st = default;
            st.Size = (uint)sizeof(CharacterEditorNative.StatusStruct);
            return t->Status(&st) == Ok && (st.Flags & bit) != 0;
        }

        public int ReadState(out CharacterEditorNative.StateStruct state)
        {
            state = default;
            state.Size = (uint)sizeof(CharacterEditorNative.StateStruct);
            var t = CharacterEditorNative.T;
            if (t == null || t->State == null) return ErrUnavailable;
            fixed (CharacterEditorNative.StateStruct* p = &state)
                return t->State(p);
        }

        public int SetTab(ulong owner, ulong tabKey, EditorTab tab)
        {
            var t = CharacterEditorNative.T;
            if (t == null || t->SetTab == null) return ErrUnavailable;

            // Marshal all UTF-8 strings into pinned byte[] handles kept alive for the single synchronous native call.
            var pinned = new List<GCHandle>(8);
            try
            {
                CharacterEditorNative.KilnStr PinUtf8(string? s)
                {
                    if (string.IsNullOrEmpty(s)) return default;
                    var bytes = Encoding.UTF8.GetBytes(s);
                    var h = GCHandle.Alloc(bytes, GCHandleType.Pinned);
                    pinned.Add(h);
                    return new CharacterEditorNative.KilnStr
                    {
                        Ptr = (byte*)h.AddrOfPinnedObject(),
                        Len = (nuint)bytes.Length,
                    };
                }

                var rowCount = tab.Rows.Count;
                var nativeRows = rowCount > 0 ? new CharacterEditorNative.RowStruct[rowCount] : [];
                var itemArrays = rowCount > 0 ? new CharacterEditorNative.ItemStruct[rowCount][] : [];
                var itemHandles = new List<GCHandle>();

                try
                {
                    for (var i = 0; i < rowCount; i++)
                    {
                        var row = tab.Rows[i];
                        var nr = new CharacterEditorNative.RowStruct
                        {
                            Size = (uint)sizeof(CharacterEditorNative.RowStruct),
                            RowId = HashId(row.Id),
                            Label = PinUtf8(row.Label),
                            Flags = row.Disabled ? CharacterEditorNative.RowFlagDisabled : 0u,
                            SelectedIndex = -1,
                            TileAspect = 1.0f,
                        };

                        switch (row)
                        {
                            case EditorLabelRow lr:
                                nr.Kind = CharacterEditorNative.RowLabel;
                                nr.ColorRgba = lr.Color?.Rgba ?? 0u;
                                if (lr.Small) nr.Flags |= CharacterEditorNative.RowFlagSmall;
                                break;
                            case EditorSwatchesRow sr:
                                nr.Kind = CharacterEditorNative.RowSwatches;
                                nr.Columns = (uint)Math.Clamp(sr.Columns, 1, 16);
                                nr.SelectedIndex = sr.SelectedIndex;
                                if (sr.Swatches.Count > 0)
                                {
                                    var items = new CharacterEditorNative.ItemStruct[sr.Swatches.Count];
                                    for (var j = 0; j < sr.Swatches.Count; j++)
                                    {
                                        items[j] = new CharacterEditorNative.ItemStruct
                                        {
                                            Size = (uint)sizeof(CharacterEditorNative.ItemStruct),
                                            ColorRgba = sr.Swatches[j].Color.Rgba,
                                            ImageKey = 0,
                                            Label = PinUtf8(sr.Swatches[j].Label),
                                        };
                                    }
                                    itemArrays[i] = items;
                                    var ih = GCHandle.Alloc(items, GCHandleType.Pinned);
                                    itemHandles.Add(ih);
                                    nr.Items = (CharacterEditorNative.ItemStruct*)ih.AddrOfPinnedObject();
                                    nr.ItemCount = (uint)items.Length;
                                }
                                break;
                            case EditorTilesRow tr:
                                nr.Kind = CharacterEditorNative.RowTiles;
                                nr.Columns = (uint)Math.Clamp(tr.Columns, 1, 10);  // native draws 1..10 tile columns
                                nr.TileAspect = tr.TileAspect;
                                nr.SelectedIndex = tr.SelectedIndex;
                                if (tr.Tiles.Count > 0)
                                {
                                    var items = new CharacterEditorNative.ItemStruct[tr.Tiles.Count];
                                    for (var j = 0; j < tr.Tiles.Count; j++)
                                    {
                                        items[j] = new CharacterEditorNative.ItemStruct
                                        {
                                            Size = (uint)sizeof(CharacterEditorNative.ItemStruct),
                                            ColorRgba = tr.Tiles[j].Color?.Rgba ?? 0u,
                                            ImageKey = tr.Tiles[j].Image?.ContentKey ?? 0ul,
                                            Label = PinUtf8(tr.Tiles[j].Label),
                                        };
                                    }
                                    itemArrays[i] = items;
                                    var ih = GCHandle.Alloc(items, GCHandleType.Pinned);
                                    itemHandles.Add(ih);
                                    nr.Items = (CharacterEditorNative.ItemStruct*)ih.AddrOfPinnedObject();
                                    nr.ItemCount = (uint)items.Length;
                                }
                                break;
                            case EditorSliderRow sl:
                                nr.Kind = CharacterEditorNative.RowSlider;
                                nr.MinValue = sl.Min;
                                nr.MaxValue = sl.Max;
                                nr.Step = sl.Step;
                                nr.Value = sl.Value;
                                nr.ColorRgba = sl.Color?.Rgba ?? 0u;
                                break;
                            case EditorToggleRow tg:
                                nr.Kind = CharacterEditorNative.RowToggle;
                                nr.Checked = tg.Checked ? 1u : 0u;
                                break;
                            case EditorButtonRow bt:
                                nr.Kind = CharacterEditorNative.RowButton;
                                nr.ColorRgba = bt.Color?.Rgba ?? 0u;
                                break;
                            default:
                                return ErrInvalidArgument;
                        }

                        nativeRows[i] = nr;
                    }

                    fixed (CharacterEditorNative.RowStruct* pRows = nativeRows)
                    {
                        var nt = new CharacterEditorNative.TabStruct
                        {
                            Size = (uint)sizeof(CharacterEditorNative.TabStruct),
                            Modes = (uint)tab.Modes,
                            TabId = tabKey,
                            Title = PinUtf8(tab.Title),
                            Order = tab.Order,
                            Icon = (uint)tab.Icon,
                            Camera = (uint)tab.Camera,
                            IconImageKey = tab.IconImage?.ContentKey ?? 0ul,
                            Rows = rowCount > 0 ? pRows : null,
                            RowCount = (uint)rowCount,
                        };
                        return t->SetTab(owner, &nt);
                    }
                }
                finally
                {
                    foreach (var ih in itemHandles) ih.Free();
                }
            }
            finally
            {
                foreach (var h in pinned) h.Free();
            }
        }

        public int RemoveTab(ulong owner, ulong tabKey)
        {
            var t = CharacterEditorNative.T;
            if (t == null || t->RemoveTab == null) return ErrUnavailable;
            return t->RemoveTab(owner, tabKey);
        }

        public int ClearOwner(ulong owner)
        {
            var t = CharacterEditorNative.T;
            if (t == null || t->ClearOwner == null) return ErrUnavailable;
            return t->ClearOwner(owner);
        }

        public int SetPreview(ulong owner, uint layer, in CharacterEditorNative.PreviewStruct preview)
        {
            var t = CharacterEditorNative.T;
            if (t == null || t->SetPreview == null) return ErrUnavailable;
            var copy = preview;
            copy.Size = (uint)sizeof(CharacterEditorNative.PreviewStruct);
            return t->SetPreview(owner, layer, &copy);
        }

        public int ClearPreview(ulong owner, uint layer)
        {
            var t = CharacterEditorNative.T;
            if (t == null || t->SetPreview == null) return ErrUnavailable;
            return t->SetPreview(owner, layer, null);
        }

        public int SetDraft(ReadOnlySpan<byte> setup44)
        {
            if (setup44.Length < CharacterEditorNative.SetupBytes) return ErrInvalidArgument;
            var t = CharacterEditorNative.T;
            if (t == null || t->SetDraft == null) return ErrUnavailable;
            fixed (byte* p = setup44)
                return t->SetDraft(p);
        }

        public int SupplyPng(ulong owner, ulong imageKey, ReadOnlySpan<byte> png, int width, int height)
        {
            var t = CharacterEditorNative.OpenTable;
            if (t == null) return ErrUnavailable;
            fixed (byte* p = png) return t->SupplyPng(owner, imageKey, p, (ulong)png.Length, (uint)width, (uint)height);
        }

        public int SupplyImage(ulong owner, ulong imageKey, int width, int height, ReadOnlySpan<byte> rgba8)
        {
            var t = CharacterEditorNative.T;
            if (t == null || t->SupplyImage == null) return ErrUnavailable;
            fixed (byte* p = rgba8)
                return t->SupplyImage(owner, imageKey, (uint)width, (uint)height, p, (uint)(width * 4));
        }

        public int ReleaseImage(ulong owner, ulong imageKey)
        {
            var t = CharacterEditorNative.T;
            if (t == null || t->ReleaseImage == null) return ErrUnavailable;
            return t->ReleaseImage(owner, imageKey);
        }

        public int PollEvents(Span<CharacterEditorNative.EventStruct> buffer, out int count)
        {
            count = 0;
            var t = CharacterEditorNative.T;
            if (t == null || t->PollEvents == null) return ErrUnavailable;
            uint n = 0;
            fixed (CharacterEditorNative.EventStruct* p = buffer)
            {
                var rc = t->PollEvents(p, (uint)buffer.Length, &n);
                count = (int)n;
                return rc;
            }
        }

        public int Open(ulong owner, out ulong id)
        {
            id = 0;
            var t = CharacterEditorNative.OpenTable;
            if (t == null) return ErrUnavailable;
            fixed (ulong* p = &id) return t->Open(owner, p);
        }

        public int CancelOpen(ulong owner, ulong id)
        {
            var t = CharacterEditorNative.OpenTable;
            return t == null ? ErrUnavailable : t->CancelOpen(owner, id);
        }

        public bool IsDead(EntityId player) => !player.IsNone && PlayerStates.Is(player, PlayerStateId.Dead);

        public void SaveNewCharacterOverlay(Guid characterId, LookOverlayValue overlay)
        {
            if (characterId == Guid.Empty || overlay.IsEmpty) return;
            try
            {
                // held by another program: its revision is not known, and a lower one would lose to every server's copy
                if (CharacterSidecar.TryLoad(characterId) is not { } existing)
                    throw new IOException("the character's file is held by another program");
                var element = JsonSerializer.SerializeToElement(overlay, OverlayJsonOptions);
                var changes = new Dictionary<string, Dictionary<string, JsonElement?>>(StringComparer.Ordinal)
                {
                    [LiveAppearanceHost.Owner] = new(StringComparer.Ordinal)
                    {
                        [LiveAppearanceHost.KeyName] = element,
                    },
                };
                CharacterSidecar.Apply(characterId, existing.Revision + 1, changes, world: null);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException)
            {
                Log(LogLevel.Warn, $"could not persist look overlay for new character {characterId}: {e.Message}");
            }
        }

        public bool? ApplyBarberOverlay(EntityId player, LookOverlayValue overlay, CharacterLook finalGameLook, bool retry, long opening) =>
            AppearanceRuntime.ApplyBarberDraft(player, overlay, finalGameLook, retry, opening);

        public void Log(LogLevel level, string text) => Backend.Current.Log(0, level, "character_editor: " + text);
    }

    private sealed class RowBinding
    {
        public Action<int>? OnSelect;
        public Action<float>? OnChange;
        public Action<bool>? OnToggle;
        public Action? OnClick;
    }

    private sealed class TabEntry
    {
        public required ulong Owner;
        public required ulong TabKey;
        public required string TabId;
        public required long Token;
        public ModContext? Mod;
        public required Dictionary<ulong, RowBinding> Rows;
        public required HashSet<ulong> ImageKeys;
    }

    private sealed class OwnerPreviewState
    {
        public CharacterLook? Look;
        public long LookSet;  // the higher, the later
        public readonly Dictionary<VisualSlot, VisualOverride> BodySlots = new();
    }

    /// <summary>The handle of a tab that was never registered (a late call): its Dispose matches no tab.</summary>
    private static IDisposable InertTab() => new TabRegistration(0, 0, 0);

    private sealed class TabRegistration(ulong owner, ulong tabKey, long token) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            RemoveTabIfToken(owner, tabKey, token);
        }
    }

    // Also CharacterEditorOpening's: a request's id and its events are matched under this one lock.
    internal static readonly object Gate = new();
    private static ICharacterEditorHost _host = LiveCharacterEditorHost.Instance;
    private static bool _started;
    private static int _startGeneration = -1;
    private static bool _uiTickHooked;
    private static IDisposable? _serviceTickSub;
    private static int _pumping;
    private static long _nextToken = 1;
    private static ulong _draftOverlayOwner;

    private static readonly Dictionary<(ulong Owner, ulong TabKey), TabEntry> Tabs = new();
    private static readonly Dictionary<ulong, HashSet<ulong>> OwnerUploadedImages = new();
    private static readonly Dictionary<ulong, OwnerPreviewState> EditorPreviews = new();
    private static readonly Dictionary<ulong, Dictionary<VisualSlot, VisualOverride>> VisualsLocalPreviews = new();
    // World session each owner's layer-0 copy was last set in (Visuals drops its local previews on a session change).
    private static readonly Dictionary<ulong, uint> VisualsLocalPreviewSessions = new();
    private static readonly HashSet<ModContext> WatchedMods = new(ReferenceEqualityComparer.Instance);

    private static volatile CharacterEditorMode _cachedMode;
    private static CharacterKey _cachedCharacter;
    private static string _cachedName = "";
    private static CharacterLook? _cachedLook;
    private static long _screen;  // changes at either edge, including an opening after a missed close
    private static CharacterLook? _openedLook;  // the game's fields when the editor that is open was opened
    // FINISHED for one creator can still be queued when the next character reads or edits its draft.
    private sealed record Draft(LookOverlayValue Overlay, CharacterLook Game);
    private readonly record struct DraftKey(uint Mode, Guid Character, ushort Slot, uint Session = 0,
        EntityId Player = default, bool Hosting = false, (CharacterKey Key, ulong Visit) Occupant = default)
    {
        // The barber has no creator guid. A hosted player id can be reused within a world.
        internal static DraftKey Barber
        {
            get
            {
                var player = _host.LocalPlayer;
                var hosting = _host.IsHosting;
                var now = new DraftKey(CharacterEditorNative.ModeBarber, Guid.Empty, 0, _host.ClientWorldSession, player,
                    hosting, hosting && !player.IsNone ? _host.IdentityOf(player) : default);
                if (!now.Occupant.Key.IsNone && now.Occupant.Visit != 0)
                    MoveDrafts(now with { Occupant = (CharacterKey.None, now.Occupant.Visit) }, now);
                return now;
            }
        }

        // Native state keeps the identity from OPENED until close. A creator is its guid and its slot; FINISHED can
        // supply the guid later.
        internal static DraftKey For(uint mode, Guid character, ushort slot) =>
            mode == CharacterEditorNative.ModeBarber ? Barber : new(mode, character, slot);

        internal static DraftKey For(in CharacterEditorNative.StateStruct st) =>
            For(st.Mode, st.Mode == CharacterEditorNative.ModeCreator ? ReadCharacterKey(in st).Id : Guid.Empty, st.Slot);
    }
    private static readonly Dictionary<DraftKey, Draft> Staged = [];
    private static DraftKey _openedDraft;
    private static long _barberOpening;
    internal static long BarberOpening => Volatile.Read(ref _barberOpening);
    private static (DraftKey Owner, Draft Draft, long Opening)? _pendingBarberDraft;
    // Set with every draft. False: neither a staged nor a finished one, so the ticks need no lock to know.
    private static volatile bool _drafts;

    // The player's character can become known while the barber is open (the world's saved
    // data is read, the id comes). What was staged in this visit before that stays theirs.
    private static void MoveDrafts(DraftKey unknown, DraftKey known)
    {
        lock (Gate)
        {
            if (Staged.Remove(unknown, out var draft)) Staged.TryAdd(known, draft);
            if (_openedDraft == unknown) _openedDraft = known;
            if (_pendingBarberDraft is { } finish && finish.Owner == unknown) _pendingBarberDraft = finish with { Owner = known };
        }
    }

    // Test seams (matched to VisualsRuntime).
    internal static Func<ulong>? CallerOwnerOverride;
    internal static ICharacterEditorHost Host => _host;

    internal static void ResetForTests(ICharacterEditorHost? host = null)
    {
        lock (Gate)
        {
            _serviceTickSub?.Dispose();
            _serviceTickSub = null;
            if (_uiTickHooked)
            {
                try { Ui.Screens.UiTick -= OnUiTick; }
                catch { /* best effort in tests */ }
                _uiTickHooked = false;
            }
            _host = host ?? LiveCharacterEditorHost.Instance;
            _started = false;
            _startGeneration = -1;
            _draftOverlayOwner = 0;
            Tabs.Clear();
            OwnerUploadedImages.Clear();
            EditorPreviews.Clear();
            VisualsLocalPreviews.Clear();
            VisualsLocalPreviewSessions.Clear();
            WatchedMods.Clear();
            _cachedMode = CharacterEditorMode.None;
            _cachedCharacter = CharacterKey.None;
            _cachedName = "";
            _cachedLook = null;
            _openedLook = null;
            Staged.Clear();
            _drafts = false;
            _openedDraft = default;
            _pendingBarberDraft = null;
            CallerOwnerOverride = null;
            CharacterEditorOpening.ResetForTests();
            CharacterEditorShape.ResetForTests();
            CharacterEditorParts.ResetForTests();
            CharacterEditorPresets.ResetForTests();
            CharacterEditorNative.ResetCache();
        }
    }

    internal static void EnsureStarted()
    {
        var gen = ServiceTick.Generation;
        lock (Gate)
        {
            if (_started && _startGeneration == gen) return;
            _started = true;
            _startGeneration = gen;
        }

        if (!ReferenceEquals(_host, LiveCharacterEditorHost.Instance)) return;

        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = null;
        try
        {
            if (!_uiTickHooked)
            {
                try
                {
                    Ui.Screens.UiTick += OnUiTick;
                    _uiTickHooked = true;
                }
                catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
                {
                    // Ui.Screens may not be available in headless/test runs; ServiceTick fallback still covers in-game.
                }
            }
            _serviceTickSub?.Dispose();
            _serviceTickSub = ServiceTick.Add("kiln character editor", OnServiceTick);
        }
        catch (Exception e)
        {
            _host.Log(LogLevel.Warn, $"startup hookup failed: {e.Message}");
        }
        finally
        {
            ModContext.CurrentMod = outer;
        }
    }

    private static void OnUiTick(GameScreen screen) => OnUiFrame(screen.Hud);

    internal static void OnUiFrame(HudScreen hud)
    {
        Pump();
        var mode = _cachedMode;
        if (mode != CharacterEditorMode.None && _drafts && Volatile.Read(ref _draftStandIns) != StandInItems.Version)
            RefreshDraftStyles();
        CharacterEditorPresets.OnUiFrame(mode);
        CharacterEditorShape.OnUiFrame(hud, mode);
        CharacterEditorParts.OnUiFrame(hud, mode);
    }

    /// <summary>The shape the open editor's preview is asked to show: a mod's look in the preview (the one set last), else what
    /// the staged draft names. Null: neither.</summary>
    internal static BodyShape? PreviewedShape()
    {
        lock (Gate)
        {
            if (_host.ReadState(out var st) != Ok || st.Mode == CharacterEditorNative.ModeNone) return null;
            var key = DraftKey.For(in st);
            // a preset's look, say, has no size of its own: the draft's or the character's stays
            if (key == _openedDraft && EditorPreviews.Values.Where(p => p.Look is not null).MaxBy(p => p.LookSet)
                is { Look: { ShapeNamed: true } look }) return look.Shape;
            return Staged.TryGetValue(key, out var draft) && draft.Overlay.Shape is not null ? draft.Overlay.ShapeOf() : null;
        }
    }

    internal static bool SameEditor()
    {
        lock (Gate) return _host.ReadState(out var st) == Ok && st.Mode != CharacterEditorNative.ModeNone &&
            DraftKey.For(in st) == _openedDraft;
    }

    /// <summary>What the player can change in the game's own controls and a mod's parts depend on, with the creator's slot.</summary>
    internal static (uint Preset, uint Hair, uint Beard, ushort Slot) PickedNow()
    {
        if (_host.ReadState(out var st) != Ok || st.Mode == CharacterEditorNative.ModeNone) return default;
        var game = DecodeSetup(st.DraftSetup);
        return (game.Preset.Value, game.Hair.Value, game.Beard.Value, st.Slot);
    }

    /// <summary>The mod preset the open page's draft is (0: one of the game's), where the character has <paramref name="held"/>,
    /// and whether a barber's draft has something the game's own fields don't show.</summary>
    internal static (uint Preset, bool More) ChosenPreset(uint held)
    {
        lock (Gate)
        {
            if (_openedLook is not { } opened || _host.ReadState(out var st) != Ok || st.Mode == CharacterEditorNative.ModeNone) return default;
            var key = DraftKey.For(in st);
            if (key != _openedDraft) return default;
            var game = DecodeSetup(st.DraftSetup);
            var staged = ResolveEffectiveOverlay(Staged.GetValueOrDefault(key), game);
            var preset = staged is { Preset: not 0 } ? staged.Preset : staged is { GamePreset: true } || game.Preset != opened.Preset ? 0 : held;
            return (preset, st.Mode == CharacterEditorNative.ModeBarber && staged is not null);
        }
    }

    // The player picked a tile of the first tab while mods' tiles stand there. The game has applied the tile's own preset
    // already (a mod's tile is its base's for the game), so this lays the rest of the mod's preset over it as a draft.
    private static void OnPresetPicked(in CharacterEditorNative.EventStruct ev)
    {
        var barber = ev.Mode == CharacterEditorNative.ModeBarber;
        var held = barber ? CharacterEditorPresets.Held(_host) : 0;  // before the lock: it takes the look layer's
        var picked = new CharacterPresetRef((uint)ev.TabId);
        CharacterEditorPresets.Picked(ev.TabId, ev.RowId);
        bool staged;
        lock (Gate)
        {
            if (_host.ReadState(out var st) != Ok || st.Mode != ev.Mode) return;
            var key = DraftKey.For(in st);
            if (key != _openedDraft) return;
            var game = DecodeEventSetup(in ev);
            var overlay = new LookOverlayValue();
            if (ModLooks.Preset(picked.Value) is not null && AppearanceRuntime.Split(game.WithPreset(picked), game) is var (split, layer) &&
                CharacterCatalog.IsGamePreset(split.Preset))
            {
                var setup44 = new Span<byte>(st.DraftSetup, CharacterEditorNative.SetupBytes);
                split.EncodeComponent(setup44);
                if (_host.DraftPreset(setup44, ev.RowId) != Ok) return;  // the player picked again: that pick's event follows
                (game, overlay) = (split, layer);
            }
            else overlay.GamePreset = held != 0;  // the game's choice of a preset can be the very base the character's bytes have
            // as with the game's tiles: another preset keeps the size
            if (Staged.GetValueOrDefault(key)?.Overlay is { } was) (overlay.Shape, overlay.NormalShape) = (was.Shape, was.NormalShape);
            staged = !overlay.IsEmpty;
            if (staged) (Staged[key], _drafts) = (new Draft(overlay, game), true);
            else Staged.Remove(key);
            _cachedLook = overlay.Over(game);
            SyncDraftOverlayPreview(overlay);
        }
        DraftChanged(barber, staged);
    }

    // The barber's Reset: the draft is what the page opened with, for the mods' part of it too.
    private static void OnReset(in CharacterEditorNative.EventStruct ev)
    {
        CharacterEditorPresets.Picked(0, ev.RowId);
        lock (Gate)
        {
            Staged.Remove(_openedDraft);
            _cachedLook = DecodeEventSetup(in ev);
            SyncDraftOverlayPreview(null);
        }
        DraftChanged(ev.Mode == CharacterEditorNative.ModeBarber, staged: false);
    }

    private static void DraftChanged(bool barber, bool staged)
    {
        CharacterEditorPresets.Mark(_host);
        CharacterEditorShape.Refresh();
        CharacterEditorParts.Refresh();
        if (barber && !_host.IsHosting) CharacterEditorDraftNet.Staged(BarberOpening, staged);
    }

    /// <summary>The look the open editor's figure shows, for its parts: a mod's in the preview (the one set last), else the
    /// staged draft as it would be applied now. Null: no editor is open, or its opening is not known yet.</summary>
    internal static EditedLook? Edited()
    {
        CharacterLook? previewed;
        CharacterLook game, opened;
        LookOverlayValue? staged;
        bool hair, beard;
        ushort? slot;
        lock (Gate)
        {
            if (_openedLook is not { } first || _host.ReadState(out var st) != Ok || st.Mode == CharacterEditorNative.ModeNone) return null;
            opened = first;
            game = DecodeSetup(st.DraftSetup);
            slot = st.Mode == CharacterEditorNative.ModeCreator ? st.Slot : null;
            var key = DraftKey.For(in st);
            // Native may already be on another character while the UI still holds the last OPENED.
            if (key != _openedDraft) return null;
            staged = ResolveEffectiveOverlay(Staged.GetValueOrDefault(key), game);
            previewed = EditorPreviews.Values.Where(p => p.Look is not null).MaxBy(p => p.LookSet)?.Look;
            hair = Shows(VisualSlot.Hair);
            beard = Shows(VisualSlot.Beard);
        }
        if (previewed is null) return new(slot, staged, game, opened, hair, beard);
        var (shown, layer) = AppearanceRuntime.Split(previewed, game);
        return new(slot, layer.IsEmpty ? null : layer, shown, opened, hair, beard);

        // a style a mod shows on its own (SetPreview(VisualOverride)) is in the game's setup already
        static bool Shows(VisualSlot style) => EditorPreviews.Values.Any(p =>
            p.BodySlots.TryGetValue(style, out var entry) && (entry.Hidden || entry.Item is not null));
    }

    // Visuals can run before the editor service. Decide a finished hosted draft as a
    // whole before the appearance pump treats its game bytes as a separate barber pick.
    internal static bool BeforeAppearance(EntityId player = default)
    {
        if (!_drafts) return true;
        lock (Gate)
            if (_pendingBarberDraft is null && Staged.Count == 0)
            {
                _drafts = false;
                return true;
            }
        if (!_host.IsHosting || (!player.IsNone && player != _host.LocalPlayer)) return true;
        return DispatchBarberDraft(retry: !player.IsNone);
    }

    internal static void OnServiceTick(in TickInfo _)
    {
        DispatchBarberDraft(retry: false);
        CharacterEditorPresets.AskRules(_cachedMode);
    }

    // The game sends Apply before native queues FINISHED (three frames without
    // the page). Until then the staged draft still owns its vanilla update.
    internal static CharacterLook? StagedBarberGame(EntityId player)
    {
        if (!_drafts) return null;
        lock (Gate)
        {
            if ((Staged.Count == 0 && _pendingBarberDraft is null) || !_host.IsHosting || player != _host.LocalPlayer) return null;
            var owner = DraftKey.Barber;
            if (_pendingBarberDraft is { } finish && finish.Owner == owner && finish.Draft.Overlay.OneDecision)
                return finish.Draft.Game;
            if (!Staged.TryGetValue(owner, out var draft) || !draft.Overlay.OneDecision ||
                _host.ReadState(out var state) != Ok || state.Mode != CharacterEditorNative.ModeBarber) return null;
            var game = DecodeSetup(state.DraftSetup);
            // A later vanilla preset or style discards the staged one, as at finish.
            return ResolveEffectiveOverlay(draft, game) is { OneDecision: true } ? game : null;
        }
    }

    private static bool DispatchBarberDraft(bool retry)
    {
        Pump();
        if (!_drafts) return true;
        (DraftKey Owner, Draft Draft, long Opening)? pending;
        DraftKey player = default;
        lock (Gate)
        {
            if (_pendingBarberDraft is not null && _host.IsHosting) player = DraftKey.Barber;   // before the draft is taken: it can move
            pending = _pendingBarberDraft;
            _pendingBarberDraft = null;
        }
        if (pending is { } item && _host.IsHosting && !item.Owner.Player.IsNone && item.Owner == player)
        {
            try
            {
                if (_host.ApplyBarberOverlay(item.Owner.Player, item.Draft.Overlay, item.Draft.Game, retry, item.Opening) is null)
                {
                    // No decision yet. Keep this finish with its owner until the layer
                    // can be read. A newer finish or a different occupant takes priority.
                    lock (Gate)
                    {
                        _pendingBarberDraft ??= item;
                        _drafts = true;
                    }
                    return false;
                }
            }
            catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
            {
                _host.Log(LogLevel.Warn, $"could not apply barber look overlay on host: {e.Message}");
            }
        }
        return true;
    }

    // ---- Availability & live state ----

    internal static bool IsAvailable()
    {
        EnsureStarted();
        return !_host.IsDedicatedServer && _host.NativeAvailable && _host.HooksAvailable;
    }

    internal static bool IsNativeTabsAvailable()
    {
        EnsureStarted();
        return !_host.IsDedicatedServer && _host.NativeAvailable && _host.NativeTabsAvailable;
    }

    internal static bool IsPreviewAvailable()
    {
        EnsureStarted();
        return !_host.IsDedicatedServer && _host.NativeAvailable && _host.PreviewAvailable;
    }

    internal static bool IsPreviewShapeAvailable()
    {
        EnsureStarted();
        return !_host.IsDedicatedServer && _host.PreviewShapeAvailable;
    }

    internal static bool IsPreviewPartsAvailable()
    {
        EnsureStarted();
        return !_host.IsDedicatedServer && _host.PreviewPartsAvailable;
    }

    internal static bool IsPresetTilesAvailable()
    {
        EnsureStarted();
        return CharacterEditorPresets.Available(_host);
    }

    internal static bool IsOpen() => CurrentMode() != CharacterEditorMode.None;

    internal static CharacterEditorMode CurrentMode()
    {
        EnsureStarted();
        if (_host.IsDedicatedServer || !_host.NativeAvailable) return CharacterEditorMode.None;
        if (_host.ReadState(out var st) == Ok)
            return ToMode(st.Mode);
        lock (Gate) return _cachedMode;
    }

    internal static CharacterKey CurrentCharacter()
    {
        EnsureStarted();
        if (_host.IsDedicatedServer || !_host.NativeAvailable) return CharacterKey.None;
        if (_host.ReadState(out var st) == Ok)
            return st.Mode == CharacterEditorNative.ModeCreator ? ReadCharacterKey(in st) : CharacterKey.None;
        lock (Gate) return _cachedCharacter;
    }

    internal static string CurrentName()
    {
        EnsureStarted();
        if (_host.IsDedicatedServer || !_host.NativeAvailable) return "";
        if (_host.ReadState(out var st) == Ok)
            return st.Mode == CharacterEditorNative.ModeCreator ? ReadFixedString(st.Name, st.NameLen) : "";
        lock (Gate) return _cachedName;
    }

    internal static CharacterLook? CurrentLook()
    {
        EnsureStarted();
        if (_host.IsDedicatedServer || !_host.NativeAvailable) return null;
        var own = _host.OwnShape;  // before the lock: it takes the look layer's
        lock (Gate)
        {
            if (_host.ReadState(out var st) != Ok) return _cachedLook;
            if (st.Mode == CharacterEditorNative.ModeNone) return null;
            var game = DecodeSetup(st.DraftSetup);
            var key = DraftKey.For(in st);
            Staged.TryGetValue(key, out var draft);
            var eff = ResolveEffectiveOverlay(draft, game);
            // Once a new preset has been observed the old parts are gone, even
            // if the player subsequently picks the original vanilla base again.
            if (draft is not null && draft.Game.Preset != game.Preset)
            {
                if (eff is null) Staged.Remove(key);
                else Staged[key] = new Draft(eff, game);
            }
            var look = eff is not null ? eff.Over(game) : game;
            // The size the character has: a slider starts there. A draft made from this look names it only when a mod sets one.
            if (st.Mode == CharacterEditorNative.ModeBarber && eff?.Shape is null && !own.IsNormal)
                look = look with { Shape = own, ShapeNamed = false };
            if (st.Mode != CharacterEditorNative.ModeBarber || !_host.IsHosting) return look;
            // A picker can copy CurrentLook to change a colour or proportions.
            // Keep the player's styles distinct from ones the mod supplied.
            return look with
            {
                BarberHair = eff is { Hair: not 0 } ? eff.BarberHair : !CharacterCatalog.IsGameStyle(game.Hair),
                BarberBeard = eff is { Beard: not 0 } ? eff.BarberBeard : !CharacterCatalog.IsGameStyle(game.Beard),
            };
        }
    }

    // ---- Native tabs ----

    internal static IDisposable SetTab(EditorTab tab, Assembly callerAssembly)
    {
        const string api = "CharacterEditor.SetTab";
        if (!ModContext.TryCallerOrRetired(api, out _)) return InertTab();
        ArgumentNullException.ThrowIfNull(tab);
        RequireClientSide(api);
        EnsureStarted();
        var owner = RequireOwner(api, callerAssembly, out var mod);
        ValidateTab(tab, api);

        if (!_host.NativeAvailable || !_host.NativeTabsAvailable)
            throw ServiceCaps.Unavailable(CharacterEditor.NativeTabsCapability, "kiln.character_editor native tabs are unavailable");
        if (Unloaded(api, mod) || !WatchMod(mod)) return InertTab();

        var tabKey = HashId(tab.Id);
        var rows = new Dictionary<ulong, RowBinding>(tab.Rows.Count);
        var neededImages = new Dictionary<ulong, EditorImage>();

        if (tab.IconImage is { } iconImg)
            neededImages[iconImg.ContentKey] = iconImg;

        foreach (var row in tab.Rows)
        {
            var rowKey = HashId(row.Id);
            var binding = new RowBinding();
            switch (row)
            {
                case EditorSwatchesRow sr:
                    binding.OnSelect = sr.OnSelect;
                    break;
                case EditorTilesRow tr:
                    binding.OnSelect = tr.OnSelect;
                    foreach (var tile in tr.Tiles)
                    {
                        if (tile.Image is { } tileImg)
                            neededImages[tileImg.ContentKey] = tileImg;
                    }
                    break;
                case EditorSliderRow sl:
                    binding.OnChange = sl.OnChange;
                    break;
                case EditorToggleRow tg:
                    binding.OnToggle = tg.OnToggle;
                    break;
                case EditorButtonRow bt:
                    binding.OnClick = bt.OnClick;
                    break;
            }
            rows[rowKey] = binding;
        }

        // Hand any new RGBA images for this owner to native before registering the tab. Native keeps the pixels and
        // uploads them once its image pool exists (made for the first image), so this never waits for the pool.
        if (neededImages.Count > 0)
        {
            foreach (var (imgKey, img) in neededImages)
            {
                bool alreadyUploaded;
                lock (Gate)
                    alreadyUploaded = OwnerUploadedImages.TryGetValue(owner, out var set) && set.Contains(imgKey);
                if (!alreadyUploaded)
                {
                    var irc = _host.SupplyImage(owner, imgKey, img.Width, img.Height, img.Rgba8.Span);
                    if (irc == ErrRevoked)
                        throw new InvalidOperationException("the mod is unloading");
                    if (irc == Ok)
                    {
                        lock (Gate)
                        {
                            if (!OwnerUploadedImages.TryGetValue(owner, out var set))
                                OwnerUploadedImages[owner] = set = [];
                            set.Add(imgKey);
                        }
                    }
                }
            }
        }

        var rc = _host.SetTab(owner, tabKey, tab);
        CheckNativeResult(rc, CharacterEditor.NativeTabsCapability, api);

        long token;
        List<ulong>? unusedImages;
        lock (Gate)
        {
            // the mod went while the tab was made (its own thread): keep none of it; native takes back its owner's tab
            if (mod is { Gone: true }) return InertTab();
            token = Interlocked.Increment(ref _nextToken);
            Tabs[(owner, tabKey)] = new TabEntry
            {
                Owner = owner,
                TabKey = tabKey,
                TabId = tab.Id,
                Token = token,
                Mod = mod,
                Rows = rows,
                ImageKeys = [.. neededImages.Keys],
            };
            unusedImages = CollectUnusedOwnerImagesLocked(owner);
        }

        ReleaseImages(owner, unusedImages);
        return new TabRegistration(owner, tabKey, token);
    }

    internal static void RemoveTab(string tabId, Assembly callerAssembly)
    {
        const string api = "CharacterEditor.RemoveTab";
        if (!ModContext.TryCallerOrRetired(api, out _)) return;
        if (string.IsNullOrWhiteSpace(tabId))
            throw new ArgumentException($"{api}: tabId must not be empty", nameof(tabId));
        RequireClientSide(api);
        EnsureStarted();
        var owner = RequireOwner(api, callerAssembly, out var mod);
        if (Unloaded(api, mod) || !WatchMod(mod)) return;

        var tabKey = HashId(tabId);
        List<ulong>? unusedImages;
        lock (Gate)
        {
            Tabs.Remove((owner, tabKey));
            unusedImages = CollectUnusedOwnerImagesLocked(owner);
        }
        if (_host.NativeAvailable)
            _host.RemoveTab(owner, tabKey);
        ReleaseImages(owner, unusedImages);
    }

    private static void RemoveTabIfToken(ulong owner, ulong tabKey, long token)
    {
        List<ulong>? unusedImages = null;
        var removed = false;
        lock (Gate)
        {
            if (Tabs.TryGetValue((owner, tabKey), out var entry) && entry.Token == token)
            {
                Tabs.Remove((owner, tabKey));
                unusedImages = CollectUnusedOwnerImagesLocked(owner);
                removed = true;
            }
        }
        if (removed && _host.NativeAvailable)
            _host.RemoveTab(owner, tabKey);
        ReleaseImages(owner, unusedImages);
    }

    internal static void ClearTabs(Assembly callerAssembly)
    {
        const string api = "CharacterEditor.ClearTabs";
        if (!ModContext.TryCallerOrRetired(api, out _)) return;
        RequireClientSide(api);
        EnsureStarted();
        var owner = RequireOwner(api, callerAssembly, out var mod);
        if (Unloaded(api, mod) || !WatchMod(mod)) return;

        List<ulong> removedTabs = [];
        List<ulong>? unusedImages;
        lock (Gate)
        {
            foreach (var key in Tabs.Keys.ToArray())
            {
                if (key.Owner == owner)
                {
                    Tabs.Remove(key);
                    removedTabs.Add(key.TabKey);
                }
            }
            unusedImages = CollectUnusedOwnerImagesLocked(owner);
        }
        if (_host.NativeAvailable)
        {
            foreach (var tabKey in removedTabs)
                _host.RemoveTab(owner, tabKey);
        }
        ReleaseImages(owner, unusedImages);
    }

    // ---- 3D Draft Preview ----

    private static long Screen()
    {
        lock (Gate) return _screen;
    }

    internal static void SetPreview(CharacterLook? look, Assembly callerAssembly)
    {
        const string api = "CharacterEditor.SetPreview";
        if (!ModContext.TryCallerOrRetired(api, out _)) return;
        RequireClientSide(api);
        EnsureStarted();
        var screen = Screen();
        var owner = RequireOwner(api, callerAssembly, out var mod);
        if (look is null)
        {
            ClearPreviewCore(owner, mod, api, screen);
            return;
        }
        if (!_host.NativeAvailable || !_host.PreviewAvailable)
            throw ServiceCaps.Unavailable(CharacterEditor.PreviewCapability, "kiln.character_editor draft preview is unavailable");
        if (Unloaded(api, mod) || !WatchMod(mod)) return;

        CharacterEditorNative.PreviewStruct native;
        lock (Gate)
        {
            if (mod is { Gone: true } || screen != _screen) return;
            if (!EditorPreviews.TryGetValue(owner, out var state))
                EditorPreviews[owner] = state = new OwnerPreviewState();
            state.Look = look;
            state.LookSet = Interlocked.Increment(ref _nextToken);
            native = BuildPreviewStruct(state.Look, state.BodySlots);
            // Native just copies the row. Keep its write in the same order as the managed choices and clears.
            var rc = _host.SetPreview(owner, CharacterEditorNative.PreviewLayerEditor, in native);
            if (rc == ErrRevoked && mod is { Gone: true }) return;
            CheckNativeResult(rc, CharacterEditor.PreviewCapability, api);
        }
        CharacterEditorShape.Refresh();
        CharacterEditorParts.Refresh();
    }

    internal static void SetPreview(VisualOverride entry, Assembly callerAssembly)
    {
        const string api = "CharacterEditor.SetPreview";
        if (!ModContext.TryCallerOrRetired(api, out _)) return;
        RequireClientSide(api);
        EnsureStarted();
        var screen = Screen();
        var owner = RequireOwner(api, callerAssembly, out var mod);
        if (!IsBodySlot(entry.Slot))
            throw new ArgumentException($"{api}: slot {entry.Slot} is not a character body slot (use Skin, EyeBrows, Eyes, Hair, or Beard)", nameof(entry));

        var isClear = !entry.Hidden && entry.Item is null && entry.Colors is null && entry.GradientColor.IsNone;
        if (!isClear && (!_host.NativeAvailable || !_host.PreviewAvailable))
            throw ServiceCaps.Unavailable(CharacterEditor.PreviewCapability, "kiln.character_editor draft preview is unavailable");

        if (!isClear)
            ValidateBodyOverride(entry, api);
        if (Unloaded(api, mod) || !WatchMod(mod)) return;

        CharacterEditorNative.PreviewStruct native;
        bool hasAny;
        lock (Gate)
        {
            if (mod is { Gone: true } || screen != _screen) return;
            if (!EditorPreviews.TryGetValue(owner, out var state))
            {
                if (isClear) return;
                EditorPreviews[owner] = state = new OwnerPreviewState();
            }

            if (isClear)
                state.BodySlots.Remove(entry.Slot);
            else
                state.BodySlots[entry.Slot] = entry;

            native = BuildPreviewStruct(state.Look, state.BodySlots);
            hasAny = native.Flags != 0;
            if (!hasAny) EditorPreviews.Remove(owner);
            if (!_host.NativeAvailable) return;
            var rc = hasAny
                ? _host.SetPreview(owner, CharacterEditorNative.PreviewLayerEditor, in native)
                : _host.ClearPreview(owner, CharacterEditorNative.PreviewLayerEditor);
            if (rc == ErrRevoked && mod is { Gone: true }) return;
            CheckNativeResult(rc, CharacterEditor.PreviewCapability, api);
        }
        CharacterEditorParts.Refresh();
    }

    internal static void ClearPreview(Assembly callerAssembly)
    {
        const string api = "CharacterEditor.ClearPreview";
        if (!ModContext.TryCallerOrRetired(api, out _)) return;
        RequireClientSide(api);
        EnsureStarted();
        var screen = Screen();
        var owner = RequireOwner(api, callerAssembly, out var mod);
        ClearPreviewCore(owner, mod, api, screen);
    }

    private static void ClearPreviewCore(ulong owner, ModContext? mod, string api, long screen)
    {
        if (Unloaded(api, mod) || !WatchMod(mod)) return;
        lock (Gate)
        {
            if (mod is { Gone: true } || screen != _screen) return;
            EditorPreviews.Remove(owner);
            if (_host.NativeAvailable)
                _host.ClearPreview(owner, CharacterEditorNative.PreviewLayerEditor);
        }
        CharacterEditorShape.Drop(owner);
        CharacterEditorShape.Refresh();
        CharacterEditorParts.Refresh();
    }

    // ---- Visuals.SetLocalPreview bridge (layer 0) ----

    internal static void SyncVisualsLocalPreview(ulong owner, VisualOverride entry)
    {
        if (owner == 0 || !IsBodySlot(entry.Slot)) return;
        var isClear = !entry.Hidden && entry.Item is null && entry.Colors is null && entry.GradientColor.IsNone;

        CharacterEditorNative.PreviewStruct native = default;
        bool hasAny;
        lock (Gate)
        {
            if (!VisualsLocalPreviews.TryGetValue(owner, out var slots))
            {
                if (isClear) return;
                VisualsLocalPreviews[owner] = slots = new Dictionary<VisualSlot, VisualOverride>(5);
            }
            if (isClear) slots.Remove(entry.Slot);
            else slots[entry.Slot] = entry;

            if (slots.Count == 0)
            {
                VisualsLocalPreviews.Remove(owner);
                VisualsLocalPreviewSessions.Remove(owner);
                hasAny = false;
            }
            else
            {
                native = BuildPreviewStruct(null, slots);
                hasAny = native.Flags != 0;
                VisualsLocalPreviewSessions[owner] = _host.ClientWorldSession;
            }
        }

        if (!_host.NativeAvailable || !_host.PreviewAvailable) return;
        if (hasAny) _host.SetPreview(owner, CharacterEditorNative.PreviewLayerVisuals, in native);
        else _host.ClearPreview(owner, CharacterEditorNative.PreviewLayerVisuals);
    }

    internal static void SyncVisualsLocalPreviewClearSlot(ulong owner, VisualSlot slot)
    {
        if (owner == 0 || !IsBodySlot(slot)) return;
        SyncVisualsLocalPreview(owner, VisualOverride.Clear(slot));
    }

    internal static void SyncVisualsLocalPreviewClearOwner(ulong owner)
    {
        if (owner == 0) return;
        bool had;
        lock (Gate)
        {
            had = VisualsLocalPreviews.Remove(owner);
            VisualsLocalPreviewSessions.Remove(owner);
        }
        if (had && _host.NativeAvailable && _host.PreviewAvailable)
            _host.ClearPreview(owner, CharacterEditorNative.PreviewLayerVisuals);
    }

    // Native drops every layer-0 preview when the creator opens and closes; the copies here follow so a later
    // SetLocalPreview for one slot does not bring back the others.
    private static void ForgetVisualsLocalPreviewsLocked()
    {
        VisualsLocalPreviews.Clear();
        VisualsLocalPreviewSessions.Clear();
    }

    // Visuals drops its in-world local previews when the world session changes; native layer 0 does not know sessions.
    // When the barber opens, previews kept from another session are cleared so they do not show on its model.
    private static List<ulong>? TakeOtherSessionVisualsPreviewsLocked(uint session)
    {
        List<ulong>? stale = null;
        foreach (var (owner, setIn) in VisualsLocalPreviewSessions)
        {
            if (setIn != session)
                (stale ??= []).Add(owner);
        }
        if (stale is null) return null;
        foreach (var owner in stale)
        {
            VisualsLocalPreviews.Remove(owner);
            VisualsLocalPreviewSessions.Remove(owner);
        }
        return stale;
    }

    // ---- Live Draft Editing (with vanilla split + sidecar/barber overlay staging) ----

    internal static void SetDraft(CharacterLook look, Assembly callerAssembly)
    {
        const string api = "CharacterEditor.SetDraft";
        if (!ModContext.TryCallerOrRetired(api, callerAssembly, out var mod)) return;
        ArgumentNullException.ThrowIfNull(look);
        RequireClientSide(api);
        EnsureStarted();
        if (!_host.NativeAvailable || !_host.HooksAvailable)
            throw ServiceCaps.Unavailable(CharacterEditor.Capability, "kiln.character_editor is unavailable");

        var screen = Screen();
        if (_host.ReadState(out var st) != Ok || st.Mode == CharacterEditorNative.ModeNone)
            throw new InvalidOperationException($"{api}: no character editor is open");

        var currentGame = DecodeSetup(st.DraftSetup);
        var (gameLook, overlay) = AppearanceRuntime.Split(look, currentGame);
        // A picker may edit a colour or proportions before it adds the first
        // part. Keep the tile's source through those intermediate copies.
        if (st.Mode == CharacterEditorNative.ModeBarber && _host.IsHosting)
        {
            overlay.BarberHair = look.BarberHair;
            overlay.BarberBeard = look.BarberBeard;
        }
        // A copied size isn't a choice. An explicit reset is, even before the server tells us our current size.
        if (!look.ShapeNamed) overlay.Shape = null;
        else if (look.Shape.IsNormal && st.Mode == CharacterEditorNative.ModeBarber)
            (overlay.Shape, overlay.NormalShape) = (new LookShapeValue(), true);
        var key = DraftKey.For(in st);

        // EncodeComponent writes the look fields only. Keep the remaining bytes of the current setup.
        var setup44 = new Span<byte>(st.DraftSetup, CharacterEditorNative.SetupBytes);
        gameLook.EncodeComponent(setup44);
        if (Unloaded(api, mod)) return;

        lock (Gate)
        {
            if (screen != _screen || mod is { Gone: true }) return;
            var rc = _host.SetDraft(setup44);
            CheckNativeResult(rc, CharacterEditor.Capability, api);
            if (overlay.IsEmpty) Staged.Remove(key);
            else (Staged[key], _drafts) = (new Draft(overlay, gameLook), true);
            _cachedLook = overlay.IsEmpty ? gameLook : overlay.Over(gameLook) with
            {
                BarberHair = overlay.BarberHair, BarberBeard = overlay.BarberBeard,
            };
            // Layer 0 shows the draft's styles until a mod previews something on layer 1.
            SyncDraftOverlayPreview(overlay);
        }

        DraftChanged(st.Mode == CharacterEditorNative.ModeBarber, !overlay.IsEmpty);
    }

    private static int _draftStandIns;
    private static uint _shownHair, _shownBeard;

    // Only change the draft's preview when its own items changed. Rewriting an unrelated layer would
    // give it precedence over a newer preview. A later choice in the game's controls still wins.
    private static void RefreshDraftStyles()
    {
        lock (Gate)
        {
            _draftStandIns = StandInItems.Version;
            if (!Staged.TryGetValue(_openedDraft, out var draft) || (draft.Overlay.Hair == 0 && draft.Overlay.Beard == 0) ||
                _host.ReadState(out var st) != Ok || st.Mode == CharacterEditorNative.ModeNone || DraftKey.For(in st) != _openedDraft) return;
            var layer = ResolveEffectiveOverlay(draft, DecodeSetup(st.DraftSetup));
            if (ShownStyle(layer?.Hair ?? 0) != _shownHair || ShownStyle(layer?.Beard ?? 0) != _shownBeard)
                SyncDraftOverlayPreview(layer);
        }
    }

    private static uint ShownStyle(uint item) => StandInItems.Has(item) ? 0 : item;

    private static void SyncDraftOverlayPreview(LookOverlayValue? overlay)
    {
        _draftStandIns = StandInItems.Version;
        if (!_host.NativeAvailable || !_host.PreviewAvailable) return;
        var draftOwner = GetDraftOverlayOwner();
        CharacterEditorNative.PreviewStruct p = default;
        p.Size = (uint)sizeof(CharacterEditorNative.PreviewStruct);
        if (overlay is not null)
        {
            p.HairItem = ShownStyle(overlay.Hair);
            p.BeardItem = ShownStyle(overlay.Beard);
            if (p.HairItem != 0) p.Flags |= CharacterEditorNative.PreviewHairItem;
            if (p.BeardItem != 0) p.Flags |= CharacterEditorNative.PreviewBeardItem;
            // A mod's skin, eyebrow or eye colour, as Kiln draws it in game. A mod's hair or beard colour shows as the game
            // colour the draft's bytes keep for it (the preview takes a game hair colour).
            if (ModLooks.Color(overlay.Skin) is { } skin)
            {
                p.Flags |= CharacterEditorNative.PreviewSkinColor;
                p.SkinRgba = skin.Color.Rgba;
            }
            if (ModLooks.Color(overlay.EyeBrows) is { } brows)
            {
                p.Flags |= CharacterEditorNative.PreviewEyeBrowColor;
                p.EyeBrowRgba = brows.Color.Rgba;
            }
            if (ModLooks.Color(overlay.Eyes) is { } eyes)
            {
                p.Flags |= CharacterEditorNative.PreviewEyeColor;
                p.EyeRgba = eyes.Color.Rgba;
            }
        }
        (_shownHair, _shownBeard) = (p.HairItem, p.BeardItem);
        if (p.Flags == 0)
        {
            _host.ClearPreview(draftOwner, CharacterEditorNative.PreviewLayerVisuals);
            return;
        }
        _host.SetPreview(draftOwner, CharacterEditorNative.PreviewLayerVisuals, in p);
    }

    /// <summary>Kiln's own native owner: the staged draft's preview, and screens a server's mod opens.</summary>
    internal static ulong GetDraftOverlayOwner()
    {
        var o = Volatile.Read(ref _draftOverlayOwner);
        if (o != 0) return o;
        lock (Gate)
        {
            if (_draftOverlayOwner == 0)
            {
                var created = ReferenceEquals(_host, LiveCharacterEditorHost.Instance)
                    ? Backend.Current.OwnerCreate("kiln.character_editor.draft")
                    : InternalDraftOwnerFallback;
                _draftOverlayOwner = created != 0 ? created : InternalDraftOwnerFallback;
            }
            return _draftOverlayOwner;
        }
    }

    // ---- Event Pumping ----

    internal static void Pump()
    {
        if (!_host.NativeAvailable) return;
        if (Interlocked.Exchange(ref _pumping, 1) != 0) return;
        try
        {
            var buf = PumpBuffer;
            var total = 0;
            while (total < MaxEventsPerPump)
            {
                if (_host.PollEvents(buf, out var count) != Ok || count <= 0) break;
                for (var i = 0; i < count; i++)
                    DispatchEvent(in buf[i]);
                total += count;
                if (count < buf.Length) break;
            }
        }
        finally
        {
            Volatile.Write(ref _pumping, 0);
        }
    }

    private static void DispatchEvent(in CharacterEditorNative.EventStruct ev)
    {
        var mode = ToMode(ev.Mode);
        switch (ev.Kind)
        {
            case CharacterEditorNative.EvOpened:
            {
                var key = mode == CharacterEditorMode.Creation ? ReadCharacterKey(in ev) : CharacterKey.None;
                var name = mode == CharacterEditorMode.Creation ? ReadEventName(in ev) : "";
                var look = DecodeEventSetup(in ev);
                List<ulong>? staleVisuals = null;
                var openedBy = mode == CharacterEditorMode.Barber ? CharacterEditorOpening.OnOpened(ev.TabId) : null;
                LookOverlayValue? staged;
                bool replaced;
                lock (Gate)
                {
                    if (mode == CharacterEditorMode.Creation)
                        ForgetVisualsLocalPreviewsLocked();
                    else if (mode == CharacterEditorMode.Barber)
                    {
                        Interlocked.Increment(ref _barberOpening);
                        staleVisuals = TakeOtherSessionVisualsPreviewsLocked(_host.ClientWorldSession);
                    }
                    // A missed close must not leave a draft alive past the next open. Keep entries
                    // staged before their own OPENED was pumped, including a later creator's.
                    var opened = DraftKey.For(ev.Mode, key.Id, ev.Slot);
                    replaced = _cachedMode != CharacterEditorMode.None;
                    if (replaced && _openedDraft != opened) Staged.Remove(_openedDraft);
                    _openedDraft = opened;
                    _screen++;
                    _cachedMode = mode;
                    _cachedCharacter = key;
                    _cachedName = name;
                    _cachedLook = look;
                    _openedLook = look;
                    // A SetDraft already made for this session (its OPENED was still queued) stays.
                    staged = Staged.GetValueOrDefault(opened)?.Overlay;
                    EditorPreviews.Clear();
                }
                if (staleVisuals is not null && _host.PreviewAvailable)
                {
                    foreach (var owner in staleVisuals)
                        _host.ClearPreview(owner, CharacterEditorNative.PreviewLayerVisuals);
                }
                SyncDraftOverlayPreview(staged);
                CharacterEditorPresets.Picked(0, ev.RowId);
                CharacterEditorPresets.Mark(_host);
                if (replaced) CharacterEditorShape.OnClosed();
                else CharacterEditorShape.Refresh();
                CharacterEditorParts.Refresh();
                if (mode == CharacterEditorMode.Barber && !_host.IsHosting) ReportOpened();
                if (Events.HasSubscribers<CharacterEditorOpenedEvent>())
                    Events.Post(new CharacterEditorOpenedEvent(mode, key, name, look, openedBy));
                break;
            }
            case CharacterEditorNative.EvFinished:
            case CharacterEditorNative.EvCancelled:
            {
                var applied = ev.Kind == CharacterEditorNative.EvFinished && ev.Applied != 0;
                var key = mode == CharacterEditorMode.Creation ? ReadCharacterKey(in ev) : CharacterKey.None;
                var name = mode == CharacterEditorMode.Creation ? ReadEventName(in ev) : "";
                var gameLook = DecodeEventSetup(in ev);

                var openedBy = mode == CharacterEditorMode.Barber ? CharacterEditorOpening.OnClosed(ev.TabId) : null;

                LookOverlayValue? effectiveOverlay = null;
                lock (Gate)
                {
                    // Only this session's staged overlay: one staged for the next session (SetDraft ran before this
                    // event was pumped) is neither written into this character nor dropped.
                    var closing = DraftKey.For(ev.Mode, key.Id, ev.Slot);
                    var staleBarber = mode == CharacterEditorMode.Barber && _openedDraft.Mode == ev.Mode && _openedDraft != closing;
                    if (staleBarber) closing = _openedDraft;
                    if (mode == CharacterEditorMode.Creation && _openedDraft.Mode == ev.Mode &&
                        _openedDraft.Character == Guid.Empty && (_openedDraft.Slot == ev.Slot || _openedDraft.Slot == ushort.MaxValue))
                        closing = _openedDraft;
                    if (Staged.Remove(closing, out var draft) && applied && !staleBarber)
                        effectiveOverlay = ResolveEffectiveOverlay(draft, gameLook);
                    // A newer applied vanilla choice also supersedes a waiting draft.
                    if (mode == CharacterEditorMode.Barber && applied && !staleBarber && _host.IsHosting)
                        _pendingBarberDraft = effectiveOverlay is { IsEmpty: false }
                            ? (closing, new Draft(effectiveOverlay, gameLook), BarberOpening) : null;
                    _openedDraft = default;
                    if (mode == CharacterEditorMode.Creation)
                        ForgetVisualsLocalPreviewsLocked();
                    EditorPreviews.Clear();
                    _screen++;
                    _cachedMode = CharacterEditorMode.None;
                    _cachedCharacter = CharacterKey.None;
                    _cachedName = "";
                    _cachedLook = null;
                    _openedLook = null;
                }

                SyncDraftOverlayPreview(null);
                CharacterEditorShape.OnClosed();
                CharacterEditorParts.OnClosed();

                if (mode == CharacterEditorMode.Barber && !_host.IsHosting)
                    fixed (byte* setup = ev.Setup)
                        CharacterEditorDraftNet.Finished(BarberOpening, effectiveOverlay, new(setup, CharacterEditorNative.SetupBytes));

                var finalLook = effectiveOverlay is { IsEmpty: false } ? effectiveOverlay.Over(gameLook) : gameLook;
                if (mode == CharacterEditorMode.Creation && key.Id != Guid.Empty && effectiveOverlay is { IsEmpty: false })
                    _host.SaveNewCharacterOverlay(key.Id, effectiveOverlay);

                if (Events.HasSubscribers<CharacterEditorFinishedEvent>())
                    Events.Post(new CharacterEditorFinishedEvent(mode, applied, key, name, finalLook, openedBy));
                break;
            }
            case CharacterEditorNative.EvPreset:
                OnPresetPicked(in ev);
                break;
            case CharacterEditorNative.EvReset:
                OnReset(in ev);
                break;
            case CharacterEditorNative.EvOpenResult:
                CharacterEditorOpening.OnResult(ev.TabId, ev.TabIndex);
                break;
            case CharacterEditorNative.EvTabChanged:
            {
                string? tabId = null;
                if (ev.TabId != 0)
                {
                    lock (Gate)
                    {
                        if (Tabs.TryGetValue((ev.Owner, ev.TabId), out var entry))
                            tabId = entry.TabId;
                    }
                }
                if (Events.HasSubscribers<CharacterEditorTabChangedEvent>())
                    Events.Post(new CharacterEditorTabChangedEvent(mode, (int)ev.TabIndex, tabId,
                        mode == CharacterEditorMode.Barber ? CharacterEditorOpening.EventOpener() : null));
                break;
            }
            case CharacterEditorNative.EvRowAction:
            {
                TabEntry? tab;
                RowBinding? binding = null;
                lock (Gate)
                {
                    if (Tabs.TryGetValue((ev.Owner, ev.TabId), out tab))
                        tab.Rows.TryGetValue(ev.RowId, out binding);
                }
                if (tab is null || binding is null) break;
                InvokeRowCallback(tab.Mod, binding, in ev);
                break;
            }
        }
    }

    // A draft staged before this event was pumped belongs to the visit that opens here.
    private static void ReportOpened()
    {
        CharacterEditorDraftNet.Opened(BarberOpening);
        bool staged;
        lock (Gate) staged = Staged.TryGetValue(_openedDraft, out var draft) && !draft.Overlay.IsEmpty;
        if (staged) CharacterEditorDraftNet.Staged(BarberOpening, true);
    }

    /// <summary>What a draft names beyond the game's own fields stays with the character that is edited now.</summary>
    internal static bool KeepsWholeDraft()
    {
        if (!IsAvailable()) return false;
        return _host.IsHosting || CurrentMode() == CharacterEditorMode.Creation || _host.ClientWorldSession == 0 ||
            CharacterEditorDraftNet.ServerTakesDrafts;
    }

    private static void InvokeRowCallback(ModContext? mod, RowBinding binding, in CharacterEditorNative.EventStruct ev)
    {
        if (mod is { Alive: false }) return;
        var outer = ModAttribution.Capture();
        try
        {
            using var admission = ModAttribution.Admit(mod);
            if (admission.Refused) return;
            outer.SwitchTo(mod);
            if (binding.OnSelect is { } onSelect)
                onSelect(ev.ItemIndex);
            else if (binding.OnChange is { } onChange)
                onChange(ev.SliderValue);
            else if (binding.OnToggle is { } onToggle)
                onToggle(ev.ToggleValue != 0);
            else if (binding.OnClick is { } onClick)
                onClick();
        }
        catch (Exception e)
        {
            try
            {
                if (mod is not null) mod.Log.Error(e, "CharacterEditor row callback threw");
                else _host.Log(LogLevel.Error, $"CharacterEditor row callback threw: {e.Message}");
            }
            catch
            {
                // Logging must never break event pumping.
            }
        }
        finally
        {
            outer.Restore();
        }
    }

    // ---- Mod retirement ----

    /// <summary>As Kiln.Visuals' own tracker: false for a mod that is already gone, which is never watched.</summary>
    internal static bool WatchMod(ModContext? mod)
    {
        if (mod is null) return true;
        lock (Gate)
        {
            if (WatchedMods.Contains(mod)) return true;
            if (!mod.TryOnRetiring(() => OnModUnloaded(mod))) return false;
            WatchedMods.Add(mod);
            return true;
        }
    }

    /// <summary>A late call since 1.0 (see Kiln.Visuals): asked after 33.23's checks, it does nothing, logged once.</summary>
    internal static bool Unloaded(string api, ModContext? mod) => mod is not null && ModContext.LateCall(api, mod);

    internal static void OnModUnloaded(ModContext mod)
    {
        lock (Gate)
            WatchedMods.Remove(mod);
        OnOwnerUnloaded(mod.Owner);
    }

    internal static void OnOwnerUnloaded(ulong owner)
    {
        if (owner == 0) return;
        CharacterEditorOpening.OnOwnerUnloaded(owner);
        lock (Gate)
        {
            // Staged belongs to the player. Only the temporary previews belong to the mod.
            foreach (var key in Tabs.Keys.ToArray())
            {
                if (key.Owner == owner) Tabs.Remove(key);
            }
            OwnerUploadedImages.Remove(owner);
            EditorPreviews.Remove(owner);
            VisualsLocalPreviews.Remove(owner);
            VisualsLocalPreviewSessions.Remove(owner);
        }
        if (_host.NativeAvailable)
            _host.ClearOwner(owner);
        CharacterEditorShape.Drop(owner);
        CharacterEditorShape.Refresh();
        CharacterEditorParts.Refresh();
    }

    // ---- Helpers ----

    private static LookOverlayValue? ResolveEffectiveOverlay(Draft? draft, CharacterLook currentGame)
    {
        if (draft is null) return null;

        // Mirror AppearanceRuntime.Barber: if the player clicked a vanilla control after SetDraft, drop that field from
        // the staged overlay so the player's newer vanilla choice wins.
        var o = draft.Overlay.Copy();
        var s = draft.Game;
        if (currentGame.Body != s.Body) o.Body = null;
        if (currentGame.Preset != s.Preset)
        {
            o.Preset = 0;
            o.GamePreset = false;  // now the game's own bytes say so
            o.Parts = null;   // a new preset replaces the character's body, its custom parts too (as at the barber)
            o.Places = null;
        }
        if (currentGame.Voice != s.Voice) o.Voice = 0;
        if (currentGame.Hair != s.Hair) o.Hair = 0;
        if (currentGame.Beard != s.Beard) o.Beard = 0;
        if (currentGame.HairColor != s.HairColor) o.HairColor = 0;
        if (currentGame.BeardColor != s.BeardColor) o.BeardColor = 0;
        if (currentGame.Skin != s.Skin) o.Skin = 0;
        if (currentGame.EyeBrows != s.EyeBrows) o.EyeBrows = 0;
        if (currentGame.Eyes != s.Eyes) o.Eyes = 0;
        return o.IsEmpty ? null : o;
    }

    private static CharacterEditorNative.PreviewStruct BuildPreviewStruct(
        CharacterLook? look,
        Dictionary<VisualSlot, VisualOverride> bodySlots)
    {
        CharacterEditorNative.PreviewStruct p = default;
        p.Size = (uint)sizeof(CharacterEditorNative.PreviewStruct);

        if (look is not null)
        {
            p.Flags |= CharacterEditorNative.PreviewLook;
            Span<byte> setup = stackalloc byte[CharacterEditorNative.SetupBytes];
            look.EncodeComponent(setup);
            for (var i = 0; i < CharacterEditorNative.SetupBytes; i++)
                p.Setup[i] = setup[i];

            if (!look.Hair.IsNone && !CharacterCatalog.IsGameStyle(look.Hair))
            {
                p.Flags |= CharacterEditorNative.PreviewHairItem;
                p.HairItem = look.Hair.Value;
            }
            if (!look.Beard.IsNone && !CharacterCatalog.IsGameStyle(look.Beard))
            {
                p.Flags |= CharacterEditorNative.PreviewBeardItem;
                p.BeardItem = look.Beard.Value;
            }
        }

        foreach (var (slot, ov) in bodySlots)
        {
            switch (slot)
            {
                case VisualSlot.Skin:
                    if (ov.Colors is { } skinC)
                    {
                        p.Flags |= CharacterEditorNative.PreviewSkinColor;
                        p.SkinRgba = skinC.Color0.Rgba;
                    }
                    break;
                case VisualSlot.EyeBrows:
                    if (ov.Colors is { } browC)
                    {
                        p.Flags |= CharacterEditorNative.PreviewEyeBrowColor;
                        p.EyeBrowRgba = browC.Color0.Rgba;
                    }
                    break;
                case VisualSlot.Eyes:
                    if (ov.Colors is { } eyeC)
                    {
                        p.Flags |= CharacterEditorNative.PreviewEyeColor;
                        p.EyeRgba = eyeC.Color0.Rgba;
                    }
                    break;
                case VisualSlot.Hair:
                    if (ov.Hidden)
                    {
                        p.Flags &= ~CharacterEditorNative.PreviewHairItem;
                        p.Flags |= CharacterEditorNative.PreviewHairHide;
                        p.HairItem = 0;
                    }
                    else if (ov.Item is { } hairItem)
                    {
                        p.Flags &= ~CharacterEditorNative.PreviewHairHide;
                        p.Flags |= CharacterEditorNative.PreviewHairItem;
                        p.HairItem = hairItem.Value;
                    }
                    var hairCol = ResolveHairColorId(ov);
                    if (hairCol != 0)
                    {
                        p.Flags |= CharacterEditorNative.PreviewHairColorId;
                        p.HairColorId = hairCol;
                    }
                    break;
                case VisualSlot.Beard:
                    if (ov.Hidden)
                    {
                        p.Flags &= ~CharacterEditorNative.PreviewBeardItem;
                        p.Flags |= CharacterEditorNative.PreviewBeardHide;
                        p.BeardItem = 0;
                    }
                    else if (ov.Item is { } beardItem)
                    {
                        p.Flags &= ~CharacterEditorNative.PreviewBeardHide;
                        p.Flags |= CharacterEditorNative.PreviewBeardItem;
                        p.BeardItem = beardItem.Value;
                    }
                    var beardCol = ResolveHairColorId(ov);
                    if (beardCol != 0)
                    {
                        p.Flags |= CharacterEditorNative.PreviewBeardColorId;
                        p.BeardColorId = beardCol;
                    }
                    break;
            }
        }

        return p;
    }

    private static uint ResolveHairColorId(VisualOverride ov)
    {
        if (!ov.GradientColor.IsNone) return ov.GradientColor.Value;
        if (ov.Colors is { } c)
            return CharacterCatalog.Nearest(CharacterColorKind.Hair, c.Color0)?.Id.Value ?? 0u;
        return 0u;
    }

    private static void ValidateTab(EditorTab tab, string api)
    {
        if (string.IsNullOrWhiteSpace(tab.Id))
            throw new ArgumentException($"{api}: tab Id must not be empty", nameof(tab));
        if (tab.Title is null)
            throw new ArgumentException($"{api}: tab Title must not be null", nameof(tab));
        if (tab.Rows is null)
            throw new ArgumentException($"{api}: tab Rows must not be null", nameof(tab));
        if ((tab.Modes & CharacterEditorShow.Both) == 0)
            throw new ArgumentException($"{api}: tab Modes must include Creation and/or Barber", nameof(tab));

        var seenRows = new HashSet<ulong>();
        foreach (var row in tab.Rows)
        {
            if (row is null)
                throw new ArgumentException($"{api}: tab Rows must not contain null entries", nameof(tab));
            if (string.IsNullOrWhiteSpace(row.Id))
                throw new ArgumentException($"{api}: every EditorRow must have a non-empty Id", nameof(tab));
            if (!seenRows.Add(HashId(row.Id)))
                throw new ArgumentException($"{api}: duplicate row Id '{row.Id}' in tab '{tab.Id}'", nameof(tab));

            switch (row)
            {
                case EditorLabelRow:
                    break;
                case EditorSwatchesRow sr:
                    if (sr.Swatches is null)
                        throw new ArgumentException($"{api}: Swatches must not be null on row '{row.Id}'", nameof(tab));
                    break;
                case EditorTilesRow tr:
                    if (tr.Tiles is null)
                        throw new ArgumentException($"{api}: Tiles must not be null on row '{row.Id}'", nameof(tab));
                    break;
                case EditorSliderRow sl:
                    if (!float.IsFinite(sl.Min) || !float.IsFinite(sl.Max) || !float.IsFinite(sl.Value) || !float.IsFinite(sl.Step))
                        throw new ArgumentException($"{api}: slider bounds/value/step must be finite on row '{row.Id}'", nameof(tab));
                    if (sl.Max < sl.Min)
                        throw new ArgumentException($"{api}: slider Max ({sl.Max}) must be >= Min ({sl.Min}) on row '{row.Id}'", nameof(tab));
                    if (sl.Step < 0f)
                        throw new ArgumentException($"{api}: slider Step must be >= 0 on row '{row.Id}'", nameof(tab));
                    break;
                case EditorToggleRow:
                case EditorButtonRow:
                    break;
                default:
                    throw new ArgumentException($"{api}: unsupported EditorRow type {row.GetType().Name}", nameof(tab));
            }
        }
    }

    private static void ValidateBodyOverride(VisualOverride entry, string api)
    {
        if (entry.Slot is VisualSlot.Skin or VisualSlot.EyeBrows or VisualSlot.Eyes)
        {
            if (entry.Hidden || entry.Item is not null)
                throw new ArgumentException($"{api}: {entry.Slot} only accepts a colour override (VisualOverride.Recolor)", nameof(entry));
        }
        if (entry.Hidden && (entry.Item is not null || entry.Colors is not null || !entry.GradientColor.IsNone))
            throw new ArgumentException($"{api}: Hidden cannot be combined with Item or Colors", nameof(entry));
    }

    private static List<ulong>? CollectUnusedOwnerImagesLocked(ulong owner)
    {
        if (!OwnerUploadedImages.TryGetValue(owner, out var uploaded) || uploaded.Count == 0) return null;
        var stillUsed = new HashSet<ulong>();
        foreach (var (key, entry) in Tabs)
        {
            if (key.Owner == owner)
                stillUsed.UnionWith(entry.ImageKeys);
        }
        List<ulong>? toRelease = null;
        foreach (var imgKey in uploaded.ToArray())
        {
            if (!stillUsed.Contains(imgKey))
            {
                uploaded.Remove(imgKey);
                (toRelease ??= []).Add(imgKey);
            }
        }
        if (uploaded.Count == 0) OwnerUploadedImages.Remove(owner);
        return toRelease;
    }

    private static void ReleaseImages(ulong owner, List<ulong>? keys)
    {
        if (keys is null || !_host.NativeAvailable) return;
        foreach (var k in keys)
            _host.ReleaseImage(owner, k);
    }

    internal static bool IsBodySlot(VisualSlot slot) =>
        slot is VisualSlot.Skin or VisualSlot.EyeBrows or VisualSlot.Eyes or VisualSlot.Hair or VisualSlot.Beard;

    internal static ulong HashId(string id)
    {
        var bytes = Encoding.UTF8.GetBytes(id);
        var h = 0xcbf29ce484222325ul;
        for (var i = 0; i < bytes.Length; i++)
            h = (h ^ bytes[i]) * 0x100000001b3ul;
        return h == 0 ? 1ul : h;
    }

    private static CharacterEditorMode ToMode(uint mode) => mode switch
    {
        CharacterEditorNative.ModeBarber => CharacterEditorMode.Barber,
        CharacterEditorNative.ModeCreator => CharacterEditorMode.Creation,
        _ => CharacterEditorMode.None,
    };

    private static CharacterKey ReadCharacterKey(in CharacterEditorNative.StateStruct st)
    {
        if (st.HasGuid == 0) return CharacterKey.None;
        fixed (byte* p = st.CharacterGuid)
        {
            var g = new Guid(new ReadOnlySpan<byte>(p, 16));
            return g == Guid.Empty ? CharacterKey.None : new CharacterKey(0, g);
        }
    }

    private static CharacterKey ReadCharacterKey(in CharacterEditorNative.EventStruct ev)
    {
        if (ev.HasGuid == 0) return CharacterKey.None;
        fixed (byte* p = ev.CharacterGuid)
        {
            var g = new Guid(new ReadOnlySpan<byte>(p, 16));
            return g == Guid.Empty ? CharacterKey.None : new CharacterKey(0, g);
        }
    }

    private static string ReadFixedString(byte* ptr, ushort len)
    {
        if (len == 0) return "";
        var n = Math.Min((int)len, CharacterEditorNative.NameCap - 1);
        return Encoding.UTF8.GetString(new ReadOnlySpan<byte>(ptr, n));
    }

    private static string ReadEventName(in CharacterEditorNative.EventStruct ev)
    {
        fixed (byte* p = ev.Name)
            return ReadFixedString(p, ev.NameLen);
    }

    private static CharacterLook DecodeEventSetup(in CharacterEditorNative.EventStruct ev)
    {
        fixed (byte* p = ev.Setup)
            return DecodeSetup(p);
    }

    private static CharacterLook DecodeSetup(byte* ptr)
    {
        var span = new ReadOnlySpan<byte>(ptr, CharacterEditorNative.SetupBytes);
        return span.IndexOfAnyExcept((byte)0) >= 0 ? CharacterLook.DecodeComponent(span) : new CharacterLook();
    }

    internal static void RequireClientSide(string api)
    {
        if (_host.IsDedicatedServer)
            throw new InvalidOperationException($"{api} is client-only and cannot be called on a dedicated server");
    }

    internal static ulong RequireOwner(string api, Assembly? callerAssembly, out ModContext? mod)
    {
        if (CallerOwnerOverride is { } getOwner)
        {
            mod = ModContext.CurrentMod;
            var testOwner = getOwner();
            if (testOwner == 0)
                throw new InvalidOperationException($"{api}: call it from mod code (character editor state belongs to a mod)");
            return testOwner;
        }

        mod = ModContext.CurrentMod ?? (callerAssembly is not null ? ModAttribution.Calling(api, callerAssembly) : null);
        var owner = mod?.Owner ?? 0;
        if (owner == 0)
            throw new InvalidOperationException($"{api}: call it from mod code (character editor state belongs to a mod)");
        return owner;
    }

    private static void CheckNativeResult(int rc, string capability, string api)
    {
        if (rc == Ok) return;
        switch (rc)
        {
            case ErrRevoked:
                throw new InvalidOperationException("the mod is unloading");
            case ErrUnavailable:
                throw ServiceCaps.Unavailable(capability, $"{api}: kiln.character_editor reported the hook unavailable");
            case ErrInvalidArgument:
                throw new ArgumentException($"{api}: kiln.character_editor rejected the argument as invalid");
            default:
                throw new InvalidOperationException($"{api}: kiln.character_editor failed ({rc})");
        }
    }
}
