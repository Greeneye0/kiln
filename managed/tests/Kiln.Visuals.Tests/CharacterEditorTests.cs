// SPDX-License-Identifier: MIT
// Unit tests for CharacterEditor (KILNX037, 0.2.0-dev.33.18): creator/barber lifecycle events, 3D draft preview
// layering (CharacterEditor.SetPreview over Visuals.SetLocalPreview, auto-clear on close), SetDraft vanilla split
// + client sidecar / barber overlay handoff, native tab registration/update/dispose/mod-unload cleanup, row action
// callback dispatch, RGBA image dedup & release, and non-empty DisplayName on every public type.
using System.Text;
using Kiln;
using Xunit;

namespace VisualsTests;

[Collection("VisualsRuntime")]
public sealed unsafe class CharacterEditorTests : IDisposable
{
    internal sealed class FakeEditorHost : ICharacterEditorHost
    {
        public bool NativeAvailable { get; set; } = true;
        public bool HooksAvailable { get; set; } = true;
        public bool NativeTabsAvailable { get; set; } = true;
        public bool PreviewAvailable { get; set; } = true;
        public bool OpenAvailable { get; set; } = true;
        public bool PreviewShapeAvailable { get; set; } = true;
        public readonly List<DrawnShape> PreviewShapes = [];  // what native was told, in order
        public bool ShowPreviewShape(DrawnShape shape)
        {
            PreviewShapes.Add(shape);
            return true;
        }
        public bool PreviewPartsAvailable { get; set; } = true;
        public bool PartsLeft;  // native still has the last ones on a figure
        public readonly List<FigureParts> PreviewParts = [];  // what native was told, in order
        public bool ShowPreviewParts(FigureParts parts, out bool left)
        {
            PreviewParts.Add(parts);
            left = parts.IsGame && PartsLeft;
            return true;
        }
        public WornParts Worn = WornParts.None;
        public int WornReads;
        public WornParts PartsOf(EntityId character)
        {
            WornReads++;
            return character == LocalPlayer ? Worn : WornParts.None;
        }
        // Mods' presets as tiles, as native's PresetTiles: the last list stands, answers to an older pick are refused.
        public bool PresetTilesAvailable { get; set; } = true;
        public readonly List<PresetTile[]> PresetLists = [];
        public readonly List<(ulong Key, uint Flags)> Marks = [];
        public ulong Pick;
        public PresetTile[] Tiles => PresetLists.Count == 0 ? [] : PresetLists[^1];
        public Func<EntityId, uint> Held = static _ => 0;
        public uint HeldPreset(EntityId player) => Held(player);
        public int SetPresets(ulong owner, ReadOnlySpan<PresetTile> tiles)
        {
            PresetLists.Add(tiles.ToArray());
            return 0;
        }
        public int MarkPreset(ulong key, ulong pick, uint flags)
        {
            if (pick != Pick) return 4;
            Marks.Add((key, flags));
            return 0;
        }
        public int DraftPreset(ReadOnlySpan<byte> setup44, ulong pick) => pick != Pick ? 4 : SetDraft(setup44);

        /// <summary>The player picks a tile while mods' tiles stand in the list: the game has applied the preset the tile's
        /// record names (a mod's: its base), and the event says which tile it was (0: one of the game's).</summary>
        public void PickTile(uint mod, CharacterPresetRef game)
        {
            var bytes = (byte[])DraftSetup.Clone();
            CharacterLook.DecodeComponent(bytes).WithPreset(game).EncodeComponent(bytes);
            DraftSetup = bytes;
            Say(CharacterEditorNative.EvPreset, mod);
        }

        /// <summary>The barber's Reset: the setup the page opened with.</summary>
        public void ResetTo(CharacterLook opened)
        {
            DraftSetup = new byte[CharacterEditorNative.SetupBytes];
            opened.EncodeComponent(DraftSetup);
            Say(CharacterEditorNative.EvReset, 0);
        }

        private void Say(uint kind, uint tile)
        {
            var ev = MakeEvent(kind, Mode, false, CharacterGuid, "", DraftSetup);
            (ev.TabId, ev.RowId, ev.Slot) = (tile, ++Pick, Slot);
            PendingEvents.Enqueue(ev);
        }

        public BodyShape OwnShape { get; set; } = BodyShape.Normal;
        public DrawnShape OwnDrawnShape => DrawnShape.Of(OwnShape);
        public int SessionReads;
        public uint ClientWorldSession { get { SessionReads++; return field; } set; }
        public bool IsDedicatedServer { get; set; }
        public bool IsHosting { get; set; }
        public EntityId LocalPlayer { get; set; } = EntityId.None;

        public CharacterKey LocalCharacter { get; set; }
        public ulong Visit { get; set; }
        public bool ApplyOnHost { get; set; }
        public bool? LastBarberApply;  // what the last ApplyBarberOverlay answered
        public (CharacterKey Key, ulong Visit) IdentityOf(EntityId player) => (LocalCharacter, Visit);

        public uint Mode;
        public Guid CharacterGuid;
        public string Name = "";
        public byte[] DraftSetup = new byte[CharacterEditorNative.SetupBytes];
        public ushort Slot;

        public readonly Dictionary<(ulong Owner, ulong TabKey), EditorTab> Tabs = new();
        public readonly Dictionary<(ulong Owner, uint Layer), CharacterEditorNative.PreviewStruct> Previews = new();
        public readonly Dictionary<(ulong Owner, ulong ImageKey), (int W, int H, byte[] Rgba)> Images = new();
        public int ImageUploadCount;
        public int ImageReleaseCount;
        public int ClearOwnerCount;
        public readonly List<byte[]> DraftWrites = [];
        public readonly List<(Guid Id, LookOverlayValue Overlay)> SavedOverlays = [];
        public readonly List<(LookOverlayValue Overlay, CharacterLook GameLook)> AppliedBarberOverlays = [];
        public readonly Queue<CharacterEditorNative.EventStruct> PendingEvents = new();
        public readonly List<string> Logs = [];

        public int ReadState(out CharacterEditorNative.StateStruct state)
        {
            state = default;
            state.Size = (uint)sizeof(CharacterEditorNative.StateStruct);
            state.Mode = Mode;
            state.Available = (HooksAvailable ? CharacterEditorNative.AvailHooks : 0u) |
                              (NativeTabsAvailable ? CharacterEditorNative.AvailNativeTabs : 0u) |
                              (PreviewAvailable ? CharacterEditorNative.AvailPreview : 0u);
            if (CharacterGuid != Guid.Empty)
            {
                state.HasGuid = 1;
                var gb = CharacterGuid.ToByteArray();
                for (var i = 0; i < 16; i++) state.CharacterGuid[i] = gb[i];
            }
            state.Slot = Slot;
            for (var i = 0; i < CharacterEditorNative.SetupBytes; i++) state.DraftSetup[i] = DraftSetup[i];
            var nb = Encoding.UTF8.GetBytes(Name);
            var n = Math.Min(nb.Length, CharacterEditorNative.NameCap - 1);
            state.NameLen = (ushort)n;
            for (var i = 0; i < n; i++) state.Name[i] = nb[i];
            return 0;
        }

        public int SetTab(ulong owner, ulong tabKey, EditorTab tab)
        {
            Tabs[(owner, tabKey)] = tab;
            return 0;
        }

        public int RemoveTab(ulong owner, ulong tabKey)
        {
            Tabs.Remove((owner, tabKey));
            return 0;
        }

        public int ClearOwner(ulong owner)
        {
            ClearOwnerCount++;
            foreach (var k in Tabs.Keys.Where(k => k.Owner == owner).ToArray()) Tabs.Remove(k);
            foreach (var k in Previews.Keys.Where(k => k.Owner == owner).ToArray()) Previews.Remove(k);
            foreach (var k in Images.Keys.Where(k => k.Owner == owner).ToArray()) Images.Remove(k);
            return 0;
        }

        public int SetPreview(ulong owner, uint layer, in CharacterEditorNative.PreviewStruct preview)
        {
            Previews[(owner, layer)] = preview;
            return 0;
        }

        public int ClearPreview(ulong owner, uint layer)
        {
            Previews.Remove((owner, layer));
            return 0;
        }

        public int SetDraft(ReadOnlySpan<byte> setup44)
        {
            if (Mode == CharacterEditorNative.ModeNone) return 3;
            var copy = setup44[..CharacterEditorNative.SetupBytes].ToArray();
            DraftSetup = copy;
            DraftWrites.Add(copy);
            return 0;
        }

        public int SupplyImage(ulong owner, ulong imageKey, int width, int height, ReadOnlySpan<byte> rgba8)
        {
            ImageUploadCount++;
            Images[(owner, imageKey)] = (width, height, rgba8.ToArray());
            return 0;
        }

        public int SupplyPng(ulong owner, ulong imageKey, ReadOnlySpan<byte> png, int width, int height)
        {
            if (png.IsEmpty || png[0] != 0x89) return CharacterEditorRuntime.ErrInvalidArgument;
            ImageUploadCount++;
            Images[(owner, imageKey)] = (width, height, png.ToArray());
            return 0;
        }

        public int ReleaseImage(ulong owner, ulong imageKey)
        {
            ImageReleaseCount++;
            Images.Remove((owner, imageKey));
            return 0;
        }

        public int PollEvents(Span<CharacterEditorNative.EventStruct> buffer, out int count)
        {
            count = 0;
            while (count < buffer.Length && PendingEvents.Count > 0)
                buffer[count++] = PendingEvents.Dequeue();
            return 0;
        }

        // Opening the barber screen, as kiln.character_editor v2: one request at a time, answered by an event.
        public readonly List<(ulong Owner, ulong Id)> Opens = [];
        public readonly List<ulong> CancelledOpens = [];
        public int OpenResult;
        public bool GameAsked;   // too late to take a request back
        public bool Dead;

        public int Open(ulong owner, out ulong id)
        {
            id = 0;
            if (OpenResult != 0) return OpenResult;
            id = (ulong)Opens.Count + 1;
            Opens.Add((owner, id));
            return 0;
        }

        public int CancelOpen(ulong owner, ulong id)
        {
            if (GameAsked) return 2;
            CancelledOpens.Add(id);
            return 0;
        }

        public Action? CheckDead;
        public bool IsDead(EntityId player)
        {
            CheckDead?.Invoke();
            return Dead;
        }

        public void AnswerOpen(ulong id, uint result)
        {
            if (result == CharacterEditorNative.OpenShown)
            {
                EnqueueOpened(CharacterEditorNative.ModeBarber, Guid.Empty, "", BaseLook());
                Tag(id);
            }
            CharacterEditorNative.EventStruct ev = default;
            ev.Size = (uint)sizeof(CharacterEditorNative.EventStruct);
            ev.Kind = CharacterEditorNative.EvOpenResult;
            ev.TabId = id;
            ev.TabIndex = result;
            PendingEvents.Enqueue(ev);
        }

        /// <summary>The last event queued is about request <paramref name="id"/>'s screen.</summary>
        public void Tag(ulong id)
        {
            var all = PendingEvents.ToArray();
            all[^1].TabId = id;
            PendingEvents.Clear();
            foreach (var ev in all) PendingEvents.Enqueue(ev);
        }

        public void SaveNewCharacterOverlay(Guid characterId, LookOverlayValue overlay) =>
            SavedOverlays.Add((characterId, overlay.Copy()));

        public bool? ApplyBarberOverlay(EntityId player, LookOverlayValue overlay, CharacterLook finalGameLook, bool retry, long opening)
        {
            AppliedBarberOverlays.Add((overlay.Copy(), finalGameLook));
            return LastBarberApply = ApplyOnHost ? AppearanceRuntime.ApplyBarberDraft(player, overlay, finalGameLook, retry, opening) : true;
        }

        public void Log(LogLevel level, string text) => Logs.Add($"{level}: {text}");

        public void EnqueueOpened(uint mode, Guid guid, string name, CharacterLook look)
        {
            Mode = mode;
            CharacterGuid = guid;
            Name = name;
            DraftSetup = new byte[CharacterEditorNative.SetupBytes];
            look.EncodeComponent(DraftSetup);
            ClearNativePreviewsOnOpenOrClose(mode);

            var ev = MakeEvent(CharacterEditorNative.EvOpened, mode, false, guid, name, DraftSetup);
            ev.Slot = Slot;
            ev.RowId = ++Pick;
            PendingEvents.Enqueue(ev);
        }

        public void EnqueueClosed(uint mode, bool applied, Guid guid, string name, CharacterLook? overrideLook = null)
        {
            var setup = DraftSetup;
            if (overrideLook is not null)
            {
                setup = new byte[CharacterEditorNative.SetupBytes];
                overrideLook.EncodeComponent(setup);
            }
            var ev = MakeEvent(applied ? CharacterEditorNative.EvFinished : CharacterEditorNative.EvCancelled,
                mode, applied, guid, name, setup);
            ev.Slot = Slot;
            Mode = CharacterEditorNative.ModeNone;
            CharacterGuid = Guid.Empty;
            Name = "";
            ClearNativePreviewsOnOpenOrClose(mode);
            PendingEvents.Enqueue(ev);
        }

        // As native: the editor layer goes on every open and close, the Visuals layer (0) too for the creator.
        private void ClearNativePreviewsOnOpenOrClose(uint mode)
        {
            foreach (var k in Previews.Keys.Where(k => k.Layer == CharacterEditorNative.PreviewLayerEditor ||
                                                       mode == CharacterEditorNative.ModeCreator).ToArray())
                Previews.Remove(k);
        }

        public void EnqueueTabChanged(uint mode, uint tabIndex, ulong owner = 0, ulong tabKey = 0)
        {
            CharacterEditorNative.EventStruct ev = default;
            ev.Size = (uint)sizeof(CharacterEditorNative.EventStruct);
            ev.Kind = CharacterEditorNative.EvTabChanged;
            ev.Mode = mode;
            ev.TabIndex = tabIndex;
            ev.Owner = owner;
            ev.TabId = tabKey;
            PendingEvents.Enqueue(ev);
        }

        public void EnqueueRowAction(uint mode, ulong owner, string tabId, string rowId, int itemIndex = -1, bool toggle = false, float slider = 0f)
        {
            CharacterEditorNative.EventStruct ev = default;
            ev.Size = (uint)sizeof(CharacterEditorNative.EventStruct);
            ev.Kind = CharacterEditorNative.EvRowAction;
            ev.Mode = mode;
            ev.Owner = owner;
            ev.TabId = CharacterEditorRuntime.HashId(tabId);
            ev.RowId = CharacterEditorRuntime.HashId(rowId);
            ev.ItemIndex = itemIndex;
            ev.ToggleValue = toggle ? 1u : 0u;
            ev.SliderValue = slider;
            PendingEvents.Enqueue(ev);
        }

        private static CharacterEditorNative.EventStruct MakeEvent(uint kind, uint mode, bool applied, Guid guid, string name, byte[] setup44)
        {
            CharacterEditorNative.EventStruct ev = default;
            ev.Size = (uint)sizeof(CharacterEditorNative.EventStruct);
            ev.Kind = kind;
            ev.Mode = mode;
            ev.Applied = applied ? 1u : 0u;
            if (guid != Guid.Empty)
            {
                ev.HasGuid = 1;
                var gb = guid.ToByteArray();
                for (var i = 0; i < 16; i++) ev.CharacterGuid[i] = gb[i];
            }
            for (var i = 0; i < CharacterEditorNative.SetupBytes; i++) ev.Setup[i] = setup44[i];
            var nb = Encoding.UTF8.GetBytes(name);
            var n = Math.Min(nb.Length, CharacterEditorNative.NameCap - 1);
            ev.NameLen = (ushort)n;
            for (var i = 0; i < n; i++) ev.Name[i] = nb[i];
            return ev;
        }
    }

    private readonly FakeEditorHost _host = new();
    private readonly VisualsRuntimeTests.MockVisualsHost _visuals = new();
    private readonly List<IDisposable> _subs = [];
    private ulong _owner = 101;

    private static readonly Guid NewCharGuid = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
    private const uint ModHairItem = 0xdeadbeefu;

    public CharacterEditorTests()
    {
        CharacterEditorRuntime.ResetForTests(_host);
        CharacterEditorRuntime.CallerOwnerOverride = () => _owner;
        _visuals.IsClient = true;
        _visuals.InGame = false;
        VisualsRuntime.Reset(_visuals);
        VisualsRuntime.CallerOwnerOverride = () => _owner;
    }

    public void Dispose()
    {
        foreach (var s in _subs) s.Dispose();
        CharacterEditorRuntime.ResetForTests(null);
        VisualsRuntime.Reset(null);
    }

    private static CharacterLook BaseLook()
    {
        var p = CharacterCatalog.Presets.First(x => x.Offered);
        return p.Look;
    }

    [Fact]
    public void CreatorLifecycle_SetDraftModHair_KeepsVanillaBytesValid_AndWritesSidecarOnFinish()
    {
        var opened = new List<CharacterEditorOpenedEvent>();
        var finished = new List<CharacterEditorFinishedEvent>();
        _subs.Add(Events.On<CharacterEditorOpenedEvent>(e => opened.Add(e)));
        _subs.Add(Events.On<CharacterEditorFinishedEvent>(e => finished.Add(e)));

        var baseLook = BaseLook();
        _host.EnqueueOpened(CharacterEditorNative.ModeCreator, NewCharGuid, "Aldric", baseLook);
        CharacterEditorRuntime.Pump();

        Assert.Single(opened);
        Assert.Equal(CharacterEditorMode.Creation, opened[0].Mode);
        Assert.Equal(NewCharGuid, opened[0].Character.Id);
        Assert.Equal("Aldric", opened[0].Name);
        Assert.True(CharacterEditor.IsOpen);
        Assert.Equal(CharacterEditorMode.Creation, CharacterEditor.CurrentMode);
        Assert.Equal("Aldric", CharacterEditor.CurrentName);

        // SetDraft with a non-vanilla mod hairstyle: vanilla 44 bytes must keep a valid vanilla hairstyle, while
        // CurrentLook reports the mod hairstyle and a layer-0 preview displays it.
        var desired = baseLook with { Hair = new LookItemRef(ModHairItem) };
        CharacterEditor.SetDraft(desired);

        Assert.Single(_host.DraftWrites);
        var vanillaWritten = CharacterLook.DecodeComponent(_host.DraftWrites[0]);
        Assert.Equal(baseLook.Hair, vanillaWritten.Hair); // valid vanilla style preserved for non-Kiln clients
        Assert.Equal(new LookItemRef(ModHairItem), CharacterEditor.CurrentLook!.Hair);

        // Finish creation -> sidecar gets kiln-looks overlay, Finished event has Applied=true and full look.
        _host.EnqueueClosed(CharacterEditorNative.ModeCreator, applied: true, NewCharGuid, "Aldric");
        CharacterEditorRuntime.Pump();

        Assert.Single(_host.SavedOverlays);
        Assert.Equal(NewCharGuid, _host.SavedOverlays[0].Id);
        Assert.Equal(ModHairItem, _host.SavedOverlays[0].Overlay.Hair);
        Assert.Single(finished);
        Assert.True(finished[0].Applied);
        Assert.Equal(CharacterEditorMode.Creation, finished[0].Mode);
        Assert.Equal(new LookItemRef(ModHairItem), finished[0].Look.Hair);
        Assert.False(CharacterEditor.IsOpen);
        Assert.Null(CharacterEditor.CurrentLook);
    }

    [Fact]
    public void CreatorDraft_QueuedFinishAndNextDraft_KeepEachCharactersPartsSeparate()
    {
        var second = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var game = BaseLook();
        _host.EnqueueOpened(CharacterEditorNative.ModeCreator, NewCharGuid, "Aldric", game);
        CharacterEditorRuntime.Pump();
        CharacterEditor.SetDraft(game.WithPart(BodyPartSlot.Head, new(0xf1234567)));
        _host.EnqueueClosed(CharacterEditorNative.ModeCreator, true, NewCharGuid, "Aldric");
        _host.EnqueueOpened(CharacterEditorNative.ModeCreator, second, "Brenna", game);
        var next = CharacterEditor.CurrentLook!;
        CharacterEditor.SetDraft(next.WithPart(BodyPartSlot.Feet, LookItemRef.None));
        CharacterEditorRuntime.Pump();
        _host.EnqueueClosed(CharacterEditorNative.ModeCreator, true, second, "Brenna");
        CharacterEditorRuntime.Pump();

        Assert.Empty(next.Parts);
        var firstLayer = Assert.Single(_host.SavedOverlays, x => x.Id == NewCharGuid).Overlay;
        Assert.Equal(0xf1234567u, firstLayer.Parts!["Head"]);
        var nextLayer = Assert.Single(_host.SavedOverlays, x => x.Id == second).Overlay;
        Assert.Equal(0u, nextLayer.Parts!["Feet"]);
        Assert.Single(nextLayer.Parts);
    }

    [Fact]
    public void Creators_waiting_for_their_ids_keep_separate_drafts_by_slot()
    {
        var game = BaseLook();
        _host.Slot = 1;
        _host.EnqueueOpened(CharacterEditorNative.ModeCreator, Guid.Empty, "Aldric", game);
        CharacterEditorRuntime.Pump();
        CharacterEditor.SetDraft(game.WithPart(BodyPartSlot.Head, new(0xf1234567)));
        _host.EnqueueClosed(CharacterEditorNative.ModeCreator, false, Guid.Empty, "Aldric");
        _host.Slot = 2;
        _host.EnqueueOpened(CharacterEditorNative.ModeCreator, Guid.Empty, "Brenna", game);
        Assert.Empty(CharacterEditor.CurrentLook!.Parts);
        CharacterEditor.SetDraft(game.WithPart(BodyPartSlot.Feet, LookItemRef.None));
        _host.EnqueueClosed(CharacterEditorNative.ModeCreator, true, NewCharGuid, "Brenna");
        CharacterEditorRuntime.Pump();
        var layer = Assert.Single(_host.SavedOverlays).Overlay;
        Assert.Equal(0u, Assert.Single(layer.Parts!).Value);
        Assert.True(layer.Parts!.ContainsKey("Feet"));
    }

    [Fact]
    public void A_creator_without_an_id_cannot_donate_its_draft_to_an_earlier_queued_finish()
    {
        var game = BaseLook();
        var second = Guid.NewGuid();
        _host.EnqueueOpened(CharacterEditorNative.ModeCreator, NewCharGuid, "Aldric", game);
        CharacterEditorRuntime.Pump();
        _host.EnqueueClosed(CharacterEditorNative.ModeCreator, true, NewCharGuid, "Aldric");
        _host.EnqueueOpened(CharacterEditorNative.ModeCreator, Guid.Empty, "Brenna", game);
        CharacterEditor.SetDraft(game.WithPart(BodyPartSlot.Feet, LookItemRef.None));
        CharacterEditorRuntime.Pump();
        Assert.Empty(_host.SavedOverlays);
        _host.EnqueueClosed(CharacterEditorNative.ModeCreator, true, second, "Brenna");
        CharacterEditorRuntime.Pump();
        var saved = Assert.Single(_host.SavedOverlays);
        Assert.Equal(second, saved.Id);
        Assert.Equal(0u, saved.Overlay.Parts!["Feet"]);
    }

    [Fact]
    public void A_creator_receiving_its_id_on_finish_keeps_its_draft_until_that_event_is_pumped()
    {
        var game = BaseLook();
        var second = Guid.NewGuid();
        _host.EnqueueOpened(CharacterEditorNative.ModeCreator, Guid.Empty, "Aldric", game);
        CharacterEditorRuntime.Pump();
        CharacterEditor.SetDraft(game.WithPart(BodyPartSlot.Head, new(0xf1234567)));
        _host.EnqueueClosed(CharacterEditorNative.ModeCreator, true, NewCharGuid, "Aldric");
        _host.EnqueueOpened(CharacterEditorNative.ModeCreator, second, "Brenna", game);
        Assert.Empty(CharacterEditor.CurrentLook!.Parts);
        CharacterEditor.SetDraft(game.WithPart(BodyPartSlot.Feet, LookItemRef.None));
        CharacterEditorRuntime.Pump();
        Assert.Equal(0xf1234567u, Assert.Single(_host.SavedOverlays).Overlay.Parts!["Head"]);
        Assert.Equal(LookItemRef.None, CharacterEditor.CurrentLook!.Part(BodyPartSlot.Feet));
    }

    [Fact]
    public void CreatorSetDraft_ForNextCharacter_BeforeLastFinishIsPumped_GoesToTheNextCharacterOnly()
    {
        var secondGuid = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var baseLook = BaseLook();
        _host.EnqueueOpened(CharacterEditorNative.ModeCreator, NewCharGuid, "Aldric", baseLook);
        CharacterEditorRuntime.Pump();

        // Aldric is finished and the next creator opens before Kiln pumps either event; a mod drafts the new one.
        _host.EnqueueClosed(CharacterEditorNative.ModeCreator, applied: true, NewCharGuid, "Aldric");
        _host.EnqueueOpened(CharacterEditorNative.ModeCreator, secondGuid, "Brenna", baseLook);
        CharacterEditor.SetDraft(baseLook with { Hair = new LookItemRef(ModHairItem) });

        CharacterEditorRuntime.Pump();
        Assert.Empty(_host.SavedOverlays); // Aldric never had a mod look
        Assert.Equal(new LookItemRef(ModHairItem), CharacterEditor.CurrentLook!.Hair);

        _host.EnqueueClosed(CharacterEditorNative.ModeCreator, applied: true, secondGuid, "Brenna");
        CharacterEditorRuntime.Pump();
        Assert.Single(_host.SavedOverlays);
        Assert.Equal(secondGuid, _host.SavedOverlays[0].Id);
        Assert.Equal(ModHairItem, _host.SavedOverlays[0].Overlay.Hair);
    }

    [Fact]
    public void CreatorCancel_DoesNotWriteSidecar_AndClearsEditorPreview()
    {
        var finished = new List<CharacterEditorFinishedEvent>();
        _subs.Add(Events.On<CharacterEditorFinishedEvent>(e => finished.Add(e)));

        var baseLook = BaseLook();
        _host.EnqueueOpened(CharacterEditorNative.ModeCreator, NewCharGuid, "Aldric", baseLook);
        CharacterEditorRuntime.Pump();

        CharacterEditor.SetDraft(baseLook with { Hair = new LookItemRef(ModHairItem) });
        CharacterEditor.SetPreview(VisualOverride.Recolor(VisualSlot.Skin, VisualColors.All(Color.Cyan)));
        Assert.True(_host.Previews.ContainsKey((_owner, CharacterEditorNative.PreviewLayerEditor)));

        _host.EnqueueClosed(CharacterEditorNative.ModeCreator, applied: false, NewCharGuid, "Aldric");
        CharacterEditorRuntime.Pump();

        Assert.Empty(_host.SavedOverlays);
        Assert.Single(finished);
        Assert.False(finished[0].Applied);
        Assert.False(_host.Previews.ContainsKey((_owner, CharacterEditorNative.PreviewLayerEditor)));
    }

    [Fact]
    public void BarberLifecycle_AppliesOverlayWhenApplied_AndSkipsWhenCancelled()
    {
        var finished = new List<CharacterEditorFinishedEvent>();
        _subs.Add(Events.On<CharacterEditorFinishedEvent>(e => finished.Add(e)));
        _host.IsHosting = true;
        _host.LocalPlayer = new EntityId(1);

        var baseLook = BaseLook();
        _host.EnqueueOpened(CharacterEditorNative.ModeBarber, Guid.Empty, "", baseLook);
        CharacterEditorRuntime.Pump();

        Assert.Equal(CharacterEditorMode.Barber, CharacterEditor.CurrentMode);
        Assert.Equal(CharacterKey.None, CharacterEditor.CurrentCharacter);

        CharacterEditor.SetDraft(baseLook with { Hair = new LookItemRef(ModHairItem) });
        _host.EnqueueClosed(CharacterEditorNative.ModeBarber, applied: true, Guid.Empty, "");
        CharacterEditorRuntime.OnServiceTick(default);

        Assert.Single(_host.AppliedBarberOverlays);
        Assert.Equal(ModHairItem, _host.AppliedBarberOverlays[0].Overlay.Hair);
        Assert.Single(finished);
        Assert.True(finished[0].Applied);
        Assert.Equal(CharacterEditorMode.Barber, finished[0].Mode);

        // If the user picks a vanilla hair in the barber AFTER SetDraft, the vanilla pick replaces the staged overlay hair.
        _host.AppliedBarberOverlays.Clear();
        _host.EnqueueOpened(CharacterEditorNative.ModeBarber, Guid.Empty, "", baseLook);
        CharacterEditorRuntime.Pump();
        CharacterEditor.SetDraft(baseLook with { Hair = new LookItemRef(ModHairItem) });
        var otherVanillaHair = CharacterCatalog.HairStyles.First(h => h.Id != baseLook.Hair).Id;
        _host.EnqueueClosed(CharacterEditorNative.ModeBarber, applied: true, Guid.Empty, "", baseLook with { Hair = otherVanillaHair });
        CharacterEditorRuntime.OnServiceTick(default);

        Assert.Empty(_host.AppliedBarberOverlays);
    }

    [Fact]
    public void A_queued_barber_finish_cannot_apply_a_draft_to_the_next_hosted_world()
    {
        _host.IsHosting = true;
        _host.LocalPlayer = new EntityId(1);
        _host.ClientWorldSession = 1;
        var game = BaseLook();
        _host.EnqueueOpened(CharacterEditorNative.ModeBarber, Guid.Empty, "", game);
        CharacterEditorRuntime.Pump();
        CharacterEditor.SetDraft(game.WithPart(BodyPartSlot.Head, new(0xf1234567)));
        _host.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "");
        _host.ClientWorldSession = 2;
        _host.EnqueueOpened(CharacterEditorNative.ModeBarber, Guid.Empty, "", game);
        var next = CharacterEditor.CurrentLook!;
        CharacterEditor.SetDraft(game.WithPart(BodyPartSlot.Feet, LookItemRef.None));
        CharacterEditorRuntime.OnServiceTick(default);
        Assert.Empty(_host.AppliedBarberOverlays);
        Assert.Empty(next.Parts);
        _host.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "");
        CharacterEditorRuntime.OnServiceTick(default);
        var applied = Assert.Single(_host.AppliedBarberOverlays).Overlay;
        Assert.True(applied.TryGetPart(BodyPartSlot.Feet, out var feet) && feet == 0);
        Assert.False(applied.TryGetPart(BodyPartSlot.Head, out _));
    }

    [Fact]
    public void A_queued_barber_finish_cannot_apply_a_draft_to_another_local_player()
    {
        _host.IsHosting = true;
        _host.LocalPlayer = new EntityId(1);
        _host.ClientWorldSession = 1;
        var game = BaseLook();
        _host.EnqueueOpened(CharacterEditorNative.ModeBarber, Guid.Empty, "", game);
        CharacterEditorRuntime.Pump();
        CharacterEditor.SetDraft(game.WithPart(BodyPartSlot.Head, new(0xf1234567)));
        _host.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "");
        _host.LocalPlayer = new EntityId(2);
        CharacterEditorRuntime.OnServiceTick(default);
        Assert.Empty(_host.AppliedBarberOverlays);
    }

    [Fact]
    public void BarberDraft_HandsOverACopiedTileAsThePlayersPick_AndAStyleTheModSetsAsTheMods()
    {
        _host.IsHosting = true;
        _host.LocalPlayer = new EntityId(1);
        var baseLook = CharacterCatalog.Presets
            .First(x => x.Offered && CharacterCatalog.IsGameStyle(x.Hair) && CharacterCatalog.IsGameStyle(x.Beard)).Look;
        var hairColor = CharacterCatalog.HairColors.First(c => c.Id != baseLook.HairColor).Id;
        LookOverlayValue Visit(Func<CharacterLook, CharacterLook> draft)
        {
            _host.AppliedBarberOverlays.Clear();
            _host.EnqueueOpened(CharacterEditorNative.ModeBarber, Guid.Empty, "", baseLook);
            CharacterEditorRuntime.Pump();
            // The player picks a mod's hairstyle in the barber's list (Kiln clients list them): the game's bytes name it.
            _host.DraftSetup = new byte[CharacterEditorNative.SetupBytes];
            (baseLook with { Hair = new LookItemRef(ModHairItem) }).EncodeComponent(_host.DraftSetup);
            CharacterEditor.SetDraft(draft(CharacterEditor.CurrentLook!));
            _host.EnqueueClosed(CharacterEditorNative.ModeBarber, applied: true, Guid.Empty, "");
            CharacterEditorRuntime.Pump();
            CharacterEditorRuntime.OnServiceTick(default);  // 1.0: the finished draft is handed over on the service tick
            return Assert.Single(_host.AppliedBarberOverlays).Overlay;
        }

        // A mod copies CurrentLook to change a colour, twice: the tile stays the player's pick.
        var copied = Visit(cur =>
        {
            Assert.True(cur.BarberHair);
            Assert.False(cur.BarberBeard);
            CharacterEditor.SetDraft(cur with { HairColor = hairColor });
            Assert.True(CharacterEditor.CurrentLook!.BarberHair);
            return CharacterEditor.CurrentLook! with { BeardColor = hairColor };
        });
        Assert.Equal(ModHairItem, copied.Hair);
        Assert.True(copied.BarberHair);
        Assert.False(copied.BarberBeard);

        // A mod that sets the style itself gives it, even the same one.
        var given = Visit(cur => cur.WithPart(BodyPartSlot.Hair, new LookItemRef(ModHairItem)));
        Assert.Equal(ModHairItem, given.Hair);
        Assert.False(given.BarberHair);

        // Only a hosted barber marks tiles: a joined server takes the vanilla fields alone.
        _host.IsHosting = false;
        _host.EnqueueOpened(CharacterEditorNative.ModeBarber, Guid.Empty, "", baseLook with { Hair = new LookItemRef(ModHairItem) });
        CharacterEditorRuntime.Pump();
        Assert.False(CharacterEditor.CurrentLook!.BarberHair);
    }

    [Fact]
    public void BarberDraft_CustomBodyParts_StayWithThePreset_AndGoWhenThePlayerPicksAnotherPreset()
    {
        _host.IsHosting = true;
        _host.LocalPlayer = new EntityId(1);
        var baseLook = BaseLook();
        const uint modChest = 0x51a0c0deu;

        // the draft's custom chest is staged in the overlay and applied when the barber closes with the same preset
        _host.EnqueueOpened(CharacterEditorNative.ModeBarber, Guid.Empty, "", baseLook);
        CharacterEditorRuntime.Pump();
        CharacterEditor.SetDraft(baseLook.WithPart(BodyPartSlot.Chest, new LookItemRef(modChest)));
        Assert.Equal(new LookItemRef(modChest), CharacterEditor.CurrentLook!.Part(BodyPartSlot.Chest));
        _host.EnqueueClosed(CharacterEditorNative.ModeBarber, applied: true, Guid.Empty, "");
        CharacterEditorRuntime.OnServiceTick(default);
        var applied = Assert.Single(_host.AppliedBarberOverlays).Overlay;
        Assert.True(applied.TryGetPart(BodyPartSlot.Chest, out var chest) && chest == modChest);

        // a vanilla preset picked after SetDraft replaces the body: the staged parts go with the old preset
        _host.AppliedBarberOverlays.Clear();
        _host.EnqueueOpened(CharacterEditorNative.ModeBarber, Guid.Empty, "", baseLook);
        CharacterEditorRuntime.Pump();
        CharacterEditor.SetDraft(baseLook.WithPart(BodyPartSlot.Chest, new LookItemRef(modChest)));
        var otherPreset = CharacterCatalog.Presets.First(p => p.Offered && p.Id != baseLook.Preset);
        _host.EnqueueClosed(CharacterEditorNative.ModeBarber, applied: true, Guid.Empty, "", baseLook.WithPreset(otherPreset.Id));
        CharacterEditorRuntime.OnServiceTick(default);
        Assert.Empty(_host.AppliedBarberOverlays);
    }

    [Fact]
    public void DraftPreview_ShowsAModsSkinAndEyeColour_AndClearsWhenTheDraftHasNoModLook()
    {
        const ulong draftOwner = 0x4b494c4e44524146ul;   // the runtime's draft owner without a live backend ("KILNDRAF")
        CharacterCatalog.ResetForTests();
        ModLooks.ResetForTests();
        try
        {
            ModLooksTests.RegisterRaces();
            var baseLook = BaseLook();
            _host.EnqueueOpened(CharacterEditorNative.ModeCreator, NewCharGuid, "Aldric", baseLook);
            CharacterEditorRuntime.Pump();

            // A mod's skin and eye colour: the draft's bytes keep game colours, the model shows the mod's.
            CharacterEditor.SetDraft(baseLook with { Skin = new(ModLooksTests.Ember), Eyes = new(ModLooksTests.Gold) });
            Assert.True(_host.Previews.TryGetValue((draftOwner, CharacterEditorNative.PreviewLayerVisuals), out var l0));
            Assert.Equal(CharacterEditorNative.PreviewSkinColor | CharacterEditorNative.PreviewEyeColor, l0.Flags);
            Assert.Equal(ModLooksTests.EmberRgb.Rgba, l0.SkinRgba);
            Assert.Equal(ModLooks.Color(ModLooksTests.Gold)!.Color.Rgba, l0.EyeRgba);
            var written = CharacterLook.DecodeComponent(_host.DraftWrites[^1]);
            Assert.True(CharacterCatalog.IsGameColor(written.Skin));
            Assert.True(CharacterCatalog.IsGameColor(written.Eyes));

            // With a mod hairstyle too, both show; back to the game's look, the draft preview is gone.
            CharacterEditor.SetDraft(baseLook with { Hair = new LookItemRef(ModHairItem), Skin = new(ModLooksTests.Ember) });
            Assert.True(_host.Previews.TryGetValue((draftOwner, CharacterEditorNative.PreviewLayerVisuals), out l0));
            Assert.Equal(CharacterEditorNative.PreviewHairItem | CharacterEditorNative.PreviewSkinColor, l0.Flags);
            Assert.Equal(ModHairItem, l0.HairItem);
            CharacterEditor.SetDraft(baseLook);
            Assert.False(_host.Previews.ContainsKey((draftOwner, CharacterEditorNative.PreviewLayerVisuals)));
        }
        finally
        {
            ModLooks.ResetForTests();
            CharacterCatalog.ResetForTests();
        }
    }

    [Fact]
    public void PreviewLayering_VisualsLocalPreviewForwardsToLayer0_AndEditorPreviewUsesLayer1()
    {
        // Body-slot Visuals.SetLocalPreview works even while main-menu Character Creator is open (InGame == false)
        // and forwards into CharacterEditor layer 0.
        Visuals.SetLocalPreview(VisualOverride.Recolor(VisualSlot.Skin, VisualColors.All(Color.Green)));
        Assert.True(_host.Previews.TryGetValue((_owner, CharacterEditorNative.PreviewLayerVisuals), out var l0));
        Assert.Equal(CharacterEditorNative.PreviewSkinColor, l0.Flags);
        Assert.Equal(Color.Green.Rgba, l0.SkinRgba);

        // CharacterEditor.SetPreview writes to layer 1 (which native resolves above layer 0) and accumulates multiple body slots.
        var hairColor = CharacterCatalog.HairColors[0].Id;
        CharacterEditor.SetPreview(VisualOverride.Recolor(VisualSlot.Skin, VisualColors.All(Color.Red)));
        CharacterEditor.SetPreview(VisualOverride.HairColor(VisualSlot.Hair, hairColor));

        Assert.True(_host.Previews.TryGetValue((_owner, CharacterEditorNative.PreviewLayerEditor), out var l1));
        Assert.Equal(CharacterEditorNative.PreviewSkinColor | CharacterEditorNative.PreviewHairColorId, l1.Flags);
        Assert.Equal(Color.Red.Rgba, l1.SkinRgba);
        Assert.Equal(hairColor.Value, l1.HairColorId);

        // Clearing editor preview removes layer 1 while leaving layer 0 intact.
        CharacterEditor.ClearPreview();
        Assert.False(_host.Previews.ContainsKey((_owner, CharacterEditorNative.PreviewLayerEditor)));
        Assert.True(_host.Previews.ContainsKey((_owner, CharacterEditorNative.PreviewLayerVisuals)));

        // Clearing Visuals local preview clears layer 0.
        Visuals.ClearLocalPreview(VisualSlot.Skin);
        Assert.False(_host.Previews.ContainsKey((_owner, CharacterEditorNative.PreviewLayerVisuals)));

        // Non-body slot rejected by CharacterEditor.SetPreview.
        Assert.Throws<ArgumentException>(() => CharacterEditor.SetPreview(VisualOverride.Hide(VisualSlot.Head)));
    }

    [Fact]
    public void VisualsLayer0_ClearedByTheCreator_IsNotBroughtBackByTheNextSetLocalPreview()
    {
        var hairColor = CharacterCatalog.HairColors[0].Id;
        _host.EnqueueOpened(CharacterEditorNative.ModeCreator, NewCharGuid, "Aldric", BaseLook());
        CharacterEditorRuntime.Pump();
        Visuals.SetLocalPreview(VisualOverride.Recolor(VisualSlot.Skin, VisualColors.All(Color.Green)));
        Visuals.SetLocalPreview(VisualOverride.HairColor(VisualSlot.Hair, hairColor));
        Assert.True(_host.Previews.ContainsKey((_owner, CharacterEditorNative.PreviewLayerVisuals)));

        // Native drops layer 0 when the creator closes; a later SetLocalPreview for one slot shows only that slot.
        _host.EnqueueClosed(CharacterEditorNative.ModeCreator, applied: true, NewCharGuid, "Aldric");
        CharacterEditorRuntime.Pump();
        Assert.False(_host.Previews.ContainsKey((_owner, CharacterEditorNative.PreviewLayerVisuals)));
        Visuals.SetLocalPreview(VisualOverride.Recolor(VisualSlot.Skin, VisualColors.All(Color.Red)));
        Assert.True(_host.Previews.TryGetValue((_owner, CharacterEditorNative.PreviewLayerVisuals), out var l0));
        Assert.Equal(CharacterEditorNative.PreviewSkinColor, l0.Flags);
        Assert.Equal(Color.Red.Rgba, l0.SkinRgba);
    }

    [Fact]
    public void VisualsLayer0_FromAnotherWorldSession_IsClearedWhenTheBarberOpens()
    {
        _host.ClientWorldSession = 1;
        Visuals.SetLocalPreview(VisualOverride.Recolor(VisualSlot.Skin, VisualColors.All(Color.Green)));
        Assert.True(_host.Previews.ContainsKey((_owner, CharacterEditorNative.PreviewLayerVisuals)));

        // Same session: the barber shows it.
        _host.EnqueueOpened(CharacterEditorNative.ModeBarber, Guid.Empty, "", BaseLook());
        CharacterEditorRuntime.Pump();
        Assert.True(_host.Previews.ContainsKey((_owner, CharacterEditorNative.PreviewLayerVisuals)));
        _host.EnqueueClosed(CharacterEditorNative.ModeBarber, applied: false, Guid.Empty, "");
        CharacterEditorRuntime.Pump();

        // Another world: Visuals dropped its previews, so the barber's model does not show the old one.
        _host.ClientWorldSession = 2;
        _host.EnqueueOpened(CharacterEditorNative.ModeBarber, Guid.Empty, "", BaseLook());
        CharacterEditorRuntime.Pump();
        Assert.False(_host.Previews.ContainsKey((_owner, CharacterEditorNative.PreviewLayerVisuals)));
    }

    [Fact]
    public void NativeTabs_SetUpdateDispose_RowCallbacks_ImageDedup_AndOwnerUnload()
    {
        var swatchPick = -1;
        var tilePick = -1;
        var sliderVal = -1f;
        var toggleVal = false;
        var clicks = 0;

        var tabIcon = EditorImage.FromSolid(16, 16, Color.Orange);
        var tileImg = EditorImage.FromSolid(24, 24, Color.Cyan);

        var tab = new EditorTab(
            Id: "looks-tab",
            Title: "Mod Looks",
            Icon: CharacterEditorTabIcon.Hair,
            IconImage: tabIcon,
            Camera: CharacterEditorCamera.Head,
            Rows:
            [
                new EditorLabelRow("hdr", "Custom Colours"),
                new EditorSwatchesRow("sw", "Tint", [new EditorSwatch(Color.Red, "Crimson"), new EditorSwatch(Color.Cyan, "Frost")],
                    SelectedIndex: 0, OnSelect: i => swatchPick = i),
                new EditorTilesRow("tl", "Styles", [new EditorTile("Wave", Color.Gray, tileImg)], OnSelect: i => tilePick = i),
                new EditorSliderRow("sl", "Strength", 0f, 100f, 50f, Step: 5f, OnChange: v => sliderVal = v),
                new EditorToggleRow("tg", "Enabled", false, OnToggle: b => toggleVal = b),
                new EditorButtonRow("bt", "Reset", OnClick: () => clicks++),
            ]);

        var handle1 = CharacterEditor.SetTab(tab);
        Assert.Single(_host.Tabs);
        Assert.Equal(2, _host.ImageUploadCount); // tabIcon + tileImg uploaded once

        // Updating the same tab reuses the already uploaded images (0 extra uploads).
        var handle2 = CharacterEditor.SetTab(tab with { Title = "Mod Looks v2" });
        Assert.Single(_host.Tabs);
        Assert.Equal(2, _host.ImageUploadCount);

        // Disposing the superseded handle1 must NOT remove the newer handle2 registration.
        handle1.Dispose();
        Assert.Single(_host.Tabs);

        // Dispatch row actions & tab-changed event.
        var tabChanges = new List<CharacterEditorTabChangedEvent>();
        _subs.Add(Events.On<CharacterEditorTabChangedEvent>(e => tabChanges.Add(e)));

        _host.EnqueueTabChanged(CharacterEditorNative.ModeCreator, 10, _owner, CharacterEditorRuntime.HashId("looks-tab"));
        _host.EnqueueRowAction(CharacterEditorNative.ModeCreator, _owner, "looks-tab", "sw", itemIndex: 1);
        _host.EnqueueRowAction(CharacterEditorNative.ModeCreator, _owner, "looks-tab", "tl", itemIndex: 0);
        _host.EnqueueRowAction(CharacterEditorNative.ModeCreator, _owner, "looks-tab", "sl", slider: 75f);
        _host.EnqueueRowAction(CharacterEditorNative.ModeCreator, _owner, "looks-tab", "tg", toggle: true);
        _host.EnqueueRowAction(CharacterEditorNative.ModeCreator, _owner, "looks-tab", "bt");
        CharacterEditorRuntime.Pump();

        Assert.Single(tabChanges);
        Assert.Equal("looks-tab", tabChanges[0].TabId);
        Assert.Equal(10, tabChanges[0].TabIndex);
        Assert.Equal(1, swatchPick);
        Assert.Equal(0, tilePick);
        Assert.Equal(75f, sliderVal);
        Assert.True(toggleVal);
        Assert.Equal(1, clicks);

        // Disposing handle2 removes the tab and releases both images.
        handle2.Dispose();
        Assert.Empty(_host.Tabs);
        Assert.Equal(2, _host.ImageReleaseCount);

        // Re-register and verify OnOwnerUnloaded cleans up tabs + previews + images.
        CharacterEditor.SetTab(tab);
        CharacterEditor.SetPreview(BaseLook());
        Assert.Single(_host.Tabs);
        CharacterEditorRuntime.OnOwnerUnloaded(_owner);
        Assert.Empty(_host.Tabs);
        Assert.Empty(_host.Previews);
        Assert.Empty(_host.Images);
        Assert.Equal(1, _host.ClearOwnerCount);
    }

    [Fact]
    public void DedicatedServer_ReportsUnavailable_AndRefusesMutations()
    {
        _host.IsDedicatedServer = true;
        Assert.False(CharacterEditor.Available);
        Assert.False(CharacterEditor.NativeTabsAvailable);
        Assert.False(CharacterEditor.PreviewAvailable);
        Assert.False(CharacterEditor.IsOpen);
        Assert.Equal(CharacterEditorMode.None, CharacterEditor.CurrentMode);
        Assert.Null(CharacterEditor.CurrentLook);

        Assert.Throws<InvalidOperationException>(() =>
            CharacterEditor.SetTab(new EditorTab("id", "Title", [new EditorLabelRow("r", "Hi")])));
        Assert.Throws<InvalidOperationException>(() => CharacterEditor.SetPreview(BaseLook()));
        Assert.Throws<InvalidOperationException>(() => CharacterEditor.SetDraft(BaseLook()));
    }

    [Fact]
    public void PublicTypes_DisplayNameIsNeverNullOrEmpty()
    {
        var img = EditorImage.FromSolid(4, 4, Color.White);
        Assert.False(string.IsNullOrWhiteSpace(img.DisplayName));
        Assert.False(string.IsNullOrWhiteSpace(new EditorSwatch(Color.Red).DisplayName));
        Assert.False(string.IsNullOrWhiteSpace(new EditorSwatch(Color.Red, "Red").DisplayName));
        Assert.False(string.IsNullOrWhiteSpace(new EditorTile("").DisplayName));
        Assert.False(string.IsNullOrWhiteSpace(new EditorTile("Preset").DisplayName));
        Assert.False(string.IsNullOrWhiteSpace(new EditorLabelRow("l", "").DisplayName));
        Assert.False(string.IsNullOrWhiteSpace(new EditorSwatchesRow("s", "", []).DisplayName));
        Assert.False(string.IsNullOrWhiteSpace(new EditorTilesRow("t", "", []).DisplayName));
        Assert.False(string.IsNullOrWhiteSpace(new EditorSliderRow("sl", "", 0, 1, 0).DisplayName));
        Assert.False(string.IsNullOrWhiteSpace(new EditorToggleRow("tg", "", false).DisplayName));
        Assert.False(string.IsNullOrWhiteSpace(new EditorButtonRow("b", "").DisplayName));
        Assert.False(string.IsNullOrWhiteSpace(new EditorTab("id", "", []).DisplayName));
        Assert.False(string.IsNullOrWhiteSpace(new CharacterEditorOpenedEvent(CharacterEditorMode.Creation, CharacterKey.None, "", BaseLook()).DisplayName));
        Assert.False(string.IsNullOrWhiteSpace(new CharacterEditorFinishedEvent(CharacterEditorMode.Barber, true, CharacterKey.None, "", BaseLook()).DisplayName));
        Assert.False(string.IsNullOrWhiteSpace(new CharacterEditorTabChangedEvent(CharacterEditorMode.Creation, 2, null).DisplayName));
    }
}
