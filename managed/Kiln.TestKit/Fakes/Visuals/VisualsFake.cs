// SPDX-License-Identifier: MIT
// Offline TestKit fake of kiln.visuals v2 (native/core/abi/services/kiln_visuals.h) mirroring
// native/services/visuals/visuals_core.cpp priority, layer (local preview, base layer), owner-retire, colour (KEEP mode,
// COLORS flag) and status semantics.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln.TestKit;

internal sealed class VisualsFakeState
{
    public readonly record struct RawKey(ulong Owner, uint EntityId, uint Slot, bool LocalPreview);

    public readonly object Gate = new();
    public readonly Dictionary<RawKey, (VisualsNative.OverrideEntry Entry, VisualsNative.ColorsData Colors)> Entries = new();
    public readonly List<FakeVisualsCall> Calls = [];
    public bool EquipmentHookInstalled = true;
    public bool GliderHookInstalled = true;
    /// <summary>What the test put on the players (HarnessVisuals.Wear, OpenWing).</summary>
    public readonly Dictionary<(EntityId Player, VisualSlot Slot), (ItemId Item, EntityId Entity)> Worn = [];
    public readonly HashSet<EntityId> Unseen = [];
    public string Detail = "equipment and glider hooks active (fake)";
}

internal sealed unsafe class VisualsFake : IKitFake
{
    public string Service => VisualsNative.Service;
    private static VisualsNative.TableV2* _table;

    public void Register()
    {
        if (_table == null)
        {
            // the table up to creature models; the entries of the tails between stay null, which reads as "not there"
            var all = (VisualsNative.TableCreatures*)NativeMemory.AllocZeroed((nuint)sizeof(VisualsNative.TableCreatures));
            var t = &all->Bodies.Models.Visibility.Attach.V2;
            t->V1.Header = new ServiceHeader { Size = (uint)sizeof(VisualsNative.TableCreatures), Version = 2 };
            all->CreatureModels = &CreatureModelsFake.Set;
            all->CreatureModelState = &CreatureModelsFake.State;
            all->ModelGuid = &CreatureModelsFake.ModelGuid;
            t->V1.Set = &Set;
            t->V1.SetBatch = &SetBatch;
            t->V1.ClearSlot = &ClearSlot;
            t->V1.ClearEntity = &ClearEntity;
            t->V1.ClearOwner = &ClearOwner;
            t->V1.GetEffective = &GetEffective;
            t->V1.Status = &Status;
            t->SetEx = &SetEx;
            t->SetBatchEx = &SetBatchEx;
            t->GetEffectiveEx = &GetEffectiveEx;
            _table = t;
        }
        KitBackend.Instance.RegisterTable(Service, (nint)_table);
        FakeTables.Features([Visuals.EquipmentCapability, Visuals.GliderCapability, Visuals.ColorsCapability, Visuals.HeldGlowCapability,
            Visuals.BodyCapability, Visuals.BodyPartsCapability, Visuals.BodyColorsCapability, Visuals.HairColorsCapability,
            global::Kiln.CreatureModels.Capability, PropModels.Capability]);
    }

    public void Start(KilnHarness harness)
    {
        VisualsRuntime.Reset();
        SeenGearWatch.Reset(new KitSeenGearHost(harness));
        VisualsRuntime.ResetGlows();
        VisualsNative.Reset();
        CreatureModelSync.Reset(new KitCreatureModelHost(harness, CreatureModelSync.Live));
        PropModelSync.Sync.Reset(new KitCreatureModelHost(harness, PropModelSync.Sync.Live));
        _ = KitFakes.State<VisualsFakeState>(harness);
    }

    public void BeforeStep(KilnHarness harness, ulong step)
    {
        var state = KitFakes.State<VisualsFakeState>(harness);
        lock (state.Gate) PruneRevokedLocked(harness, state);
        PropModelLayers.Tick();
        if (!CreatureModelSync.Available && !PropModelSync.Sync.Available) return;
        CreatureModelsFake.Draw(harness, KitFakes.State<CreatureModelsFakeState>(harness));
        foreach (var sync in (ReadOnlySpan<ModelSync>)[CreatureModelSync.Sync, PropModelSync.Sync])
        {
            if (!sync.Available) continue;
            sync.ClientTick();
            sync.ServerTick();
        }
    }

    public void End(KilnHarness harness)
    {
        var state = KitFakes.State<VisualsFakeState>(harness);
        lock (state.Gate)
        {
            state.Entries.Clear();
            state.Calls.Clear();
            state.Worn.Clear();
            state.Unseen.Clear();
        }
        CreatureModelSync.ClearAll();  // Kiln.Creatures drops its layers with the world
        CreatureModelSync.Reset();
        PropModelSync.Sync.ClearAll();
        PropModelSync.Sync.Reset();
        PropModelLayers.Reset();
        VisualsRuntime.Reset();
        VisualsRuntime.ResetGlows();
        VisualsNative.Reset();
    }

    public void AddCoverage(List<CoverageRow> rows) => rows.Add(new CoverageRow(
        "Visuals",
        CoverageKind.RecordingFake,
        [VisualsNative.Service, Visuals.EquipmentCapability, Visuals.GliderCapability, Visuals.SyncCapability, Visuals.ColorsCapability,
            Visuals.HeldGlowCapability, Visuals.BodyCapability, Visuals.BodyPartsCapability, Visuals.BodyColorsCapability, Visuals.HairColorsCapability,
            global::Kiln.CreatureModels.Capability, PropModels.Capability],
        "Kiln.Visuals' own code on the kit's kiln.visuals v2 table. Models per-owner priority layering, deterministic " +
        "owner tie-breaking, client local preview precedence over normal overrides, the base layer under every other " +
        "entry, Show/Hide/Recolor/Clear/ClearAll, dye, colour and behaviour flags, Effective queries, EffectiveChanged " +
        "events, and automatic mod-unload cleanup, and the body slots' rules (skin, eyebrow and eye colours; hair and beard " +
        "items, hiding and colours; and the 13 humanoid body-part slots' items and hiding). Visuals.Seen and SeenGearChangedEvent on what the test puts on (KilnHarness.Visuals.Wear, TakeOff, OpenWing, CloseWing, SetReadable). " +
        "Capabilities visuals.equipment, " +
        "visuals.glider, visuals.colors, visuals.body and visuals.body_parts can " +
        "be toggled off per test. Not modelled: game binary hooks (ResolveEquipmentVisuals, ResolveSpawnEntityRequest, the " +
        "character render worker's colour and gradient taps), the ItemInfo colour copies, rendered 3D meshes, hide/blend masks, per-item colours (they need kiln.saves' instance " +
        "data and kiln.items' worn items), or remote client transport frames. Creature models (KilnHarness.CreatureModels): " +
        "Kiln.Visuals' rows, states, refusals and CreatureModelChangedEvent on a fake game that draws a new model at the next step. " +
        "Placed pieces' models (PropModels) run on the same fake, with PropModelChangedEvent; Hold, Draw, Refuse and Drawn take a piece too. " +
        "Visuals.Seen and SeenGearChangedEvent: Kiln.Visuals' own watch over what the test puts on a player (Wear, TakeOff, " +
        "OpenWing, CloseWing, SetReadable); an item given or equipped through KilnHarness.Items is not worn by itself."));

    internal static void PruneRevokedLocked(KilnHarness harness, VisualsFakeState state)
    {
        List<VisualsFakeState.RawKey>? dead = null;
        foreach (var key in state.Entries.Keys)
        {
            if (key.Owner != 0 && harness.VisualsOwnerRevoked(key.Owner))
            {
                dead ??= [];
                dead.Add(key);
            }
        }
        if (dead is not null)
        {
            for (var i = 0; i < dead.Count; i++)
                state.Entries.Remove(dead[i]);
        }
    }

    private static bool TryState(out KilnHarness harness, out VisualsFakeState state)
    {
        if (FakeTables.Active(VisualsNative.Service) is { } h)
        {
            harness = h;
            state = KitFakes.State<VisualsFakeState>(h);
            return true;
        }
        harness = null!;
        state = null!;
        return false;
    }

    /// <summary>visuals_core.cpp validate_override: <paramref name="ex"/> for set_ex / set_batch_ex (the only calls that
    /// carry colours).</summary>
    private static bool ValidateEntry(VisualsNative.OverrideEntry* entry, VisualsNative.ColorsData* colors, bool ex)
    {
        if (entry == null || entry->Size < (uint)sizeof(VisualsNative.OverrideEntry)) return false;
        if (entry->EntityId == 0 || entry->Slot >= VisualsNative.SlotCount) return false;
        if (entry->Mode > VisualsNative.ModeKeep) return false;
        if ((entry->Flags & ~VisualsNative.AllFlagsMask) != 0) return false;
        if (entry->Mode == VisualsNative.ModeItem && entry->ItemId == 0) return false;
        if (entry->Mode == VisualsNative.ModeKeep && (entry->ItemId != 0 || entry->Slot == (uint)VisualSlot.Glider)) return false;
        if ((entry->Flags & VisualsNative.FlagColors) != 0)
        {
            if (!ex || colors == null || colors->Reserved != 0) return false;
            if (entry->Slot == (uint)VisualSlot.Glider) return false;
            if (entry->Mode is not (VisualsNative.ModeItem or VisualsNative.ModeKeep)) return false;
        }
        if (VisualsNative.IsBodyColorSlot(entry->Slot))
        {
            if (entry->Mode is not (VisualsNative.ModeKeep or VisualsNative.ModeNone)) return false;
            const uint itemFlags = VisualsNative.FlagApplyWhenEmpty | VisualsNative.FlagOverrideDye | VisualsNative.FlagClearDye |
                                   VisualsNative.FlagPreserveAnimSets;
            if ((entry->Flags & itemFlags) != 0) return false;
        }
        if (VisualsNative.IsBodyStyleSlot(entry->Slot) &&
            (entry->Flags & (VisualsNative.FlagPreserveAnimSets | VisualsNative.FlagOverrideDye | VisualsNative.FlagClearDye)) != 0)
            return false;
        if (VisualsNative.IsBodyPartSlot(entry->Slot))
        {
            if (entry->Mode == VisualsNative.ModeKeep) return false;
            const uint forbidden = VisualsNative.FlagOverrideDye | VisualsNative.FlagClearDye |
                                   VisualsNative.FlagPreserveAnimSets | VisualsNative.FlagColors;
            if ((entry->Flags & forbidden) != 0) return false;
        }
        return true;
    }

    private static VisualsNative.OverrideEntry Normalize(in VisualsNative.OverrideEntry entry) =>
        new()
        {
            Size = (uint)sizeof(VisualsNative.OverrideEntry),
            EntityId = entry.EntityId,
            Slot = entry.Slot,
            Mode = entry.Mode,
            ItemId = entry.Mode == VisualsNative.ModeItem ? entry.ItemId : 0u,
            DyeItemId = entry.Mode is VisualsNative.ModeItem or VisualsNative.ModeKeep && (entry.Flags & VisualsNative.FlagOverrideDye) != 0
                ? entry.DyeItemId
                : 0u,
            Flags = entry.Flags,
            Priority = entry.Priority,
        };

    private static (VisualsNative.OverrideEntry, VisualsNative.ColorsData) Stored(in VisualsNative.OverrideEntry entry, VisualsNative.ColorsData* colors) =>
        (Normalize(in entry), (entry.Flags & VisualsNative.FlagColors) != 0 && colors != null ? *colors with { Reserved = 0 } : default);

    private static bool WinsOver(ulong ownerA, in VisualsNative.OverrideEntry a, ulong ownerB, in VisualsNative.OverrideEntry b)
    {
        var aPreview = (a.Flags & VisualsNative.FlagLocalPreview) != 0;
        var bPreview = (b.Flags & VisualsNative.FlagLocalPreview) != 0;
        if (aPreview != bPreview) return aPreview;
        var aBase = (a.Flags & VisualsNative.FlagBaseLayer) != 0;
        var bBase = (b.Flags & VisualsNative.FlagBaseLayer) != 0;
        if (aBase != bBase) return bBase;
        if (a.Priority != b.Priority) return a.Priority > b.Priority;
        return ownerA > ownerB;
    }

    internal static bool TryFindEffectiveLocked(VisualsFakeState state, uint entityId, uint slot, out VisualsNative.OverrideEntry winner) =>
        TryFindEffectiveLocked(state, entityId, slot, out winner, out _);

    internal static bool TryFindEffectiveLocked(VisualsFakeState state, uint entityId, uint slot, out VisualsNative.OverrideEntry winner,
        out VisualsNative.ColorsData colors)
    {
        winner = default;
        colors = default;
        var hasBest = false;
        ulong bestOwner = 0;
        // Hair and beard layer their style and colour apart, as native kiln.visuals does: the best entry with an item or
        // hiding gives the style, the best entry with colours (not hiding) the colour.
        var styleSlot = VisualsNative.IsBodyStyleSlot(slot);
        bool hasStyle = false, hasColor = false;
        ulong styleOwner = 0, colorOwner = 0;
        VisualsNative.OverrideEntry style = default, color = default;
        VisualsNative.ColorsData colorColors = default;
        foreach (var (k, v) in state.Entries)
        {
            if (k.EntityId != entityId || k.Slot != slot) continue;
            if (!hasBest || WinsOver(k.Owner, in v.Entry, bestOwner, in winner))
            {
                hasBest = true;
                bestOwner = k.Owner;
                winner = v.Entry;
                colors = v.Colors;
            }
            if (!styleSlot) continue;
            if (v.Entry.Mode is VisualsNative.ModeItem or VisualsNative.ModeHide &&
                (!hasStyle || WinsOver(k.Owner, in v.Entry, styleOwner, in style)))
            {
                hasStyle = true;
                styleOwner = k.Owner;
                style = v.Entry;
            }
            if (v.Entry.Mode != VisualsNative.ModeHide && (v.Entry.Flags & VisualsNative.FlagColors) != 0 &&
                (!hasColor || WinsOver(k.Owner, in v.Entry, colorOwner, in color)))
            {
                hasColor = true;
                colorOwner = k.Owner;
                color = v.Entry;
                colorColors = v.Colors;
            }
        }
        if (hasStyle)
        {
            winner = style;
            colors = default;
            winner.Flags &= ~VisualsNative.FlagColors;
            if (style.Mode == VisualsNative.ModeItem && hasColor)
            {
                winner.Flags |= VisualsNative.FlagColors;
                colors = colorColors;
            }
        }
        else if (hasColor)
        {
            winner = color;
            colors = colorColors;
        }
        return hasBest;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Set(ulong owner, VisualsNative.OverrideEntry* entry) => SetCore(owner, entry, null, ex: false);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetEx(ulong owner, VisualsNative.OverrideEntry* entry, VisualsNative.ColorsData* colors) =>
        SetCore(owner, entry, colors, ex: true);

    private static int SetCore(ulong owner, VisualsNative.OverrideEntry* entry, VisualsNative.ColorsData* colors, bool ex)
    {
        if (owner == 0 || !ValidateEntry(entry, colors, ex)) return VisualsNative.ErrInvalidArgument;
        if (!TryState(out var harness, out var state)) return VisualsNative.ErrUnavailable;

        lock (state.Gate)
        {
            PruneRevokedLocked(harness, state);
            if (harness.VisualsOwnerRevoked(owner)) return VisualsNative.ErrRevoked;

            var localPreview = (entry->Flags & VisualsNative.FlagLocalPreview) != 0;
            var key = new VisualsFakeState.RawKey(owner, entry->EntityId, entry->Slot, localPreview);
            if (entry->Mode == VisualsNative.ModeNone)
            {
                state.Entries.Remove(key);
            }
            else
            {
                state.Entries[key] = Stored(in *entry, colors);
            }
            state.Calls.Add(new FakeVisualsCall(
                harness.CurrentStep,
                FakeVisualsCallKind.Set,
                owner,
                new EntityId(entry->EntityId),
                (VisualSlot)entry->Slot,
                entry->Mode == VisualsNative.ModeNone
                    ? VisualOverride.Clear((VisualSlot)entry->Slot)
                    : VisualsNative.FromNative(in *entry, colors != null ? *colors : default),
                localPreview));
            return VisualsNative.Ok;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetBatch(ulong owner, VisualsNative.OverrideEntry* entries, uint count) =>
        SetBatchCore(owner, entries, null, count, ex: false);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetBatchEx(ulong owner, VisualsNative.OverrideEntry* entries, VisualsNative.ColorsData* colors, uint count) =>
        SetBatchCore(owner, entries, colors, count, ex: true);

    private static int SetBatchCore(ulong owner, VisualsNative.OverrideEntry* entries, VisualsNative.ColorsData* colors, uint count, bool ex)
    {
        if (owner == 0 || (count > 0 && entries == null)) return VisualsNative.ErrInvalidArgument;
        for (uint i = 0; i < count; i++)
        {
            if (!ValidateEntry(&entries[i], colors != null ? &colors[i] : null, ex)) return VisualsNative.ErrInvalidArgument;
        }
        if (!TryState(out var harness, out var state)) return VisualsNative.ErrUnavailable;

        lock (state.Gate)
        {
            PruneRevokedLocked(harness, state);
            if (harness.VisualsOwnerRevoked(owner)) return VisualsNative.ErrRevoked;

            for (uint i = 0; i < count; i++)
            {
                var e = entries[i];
                var localPreview = (e.Flags & VisualsNative.FlagLocalPreview) != 0;
                var key = new VisualsFakeState.RawKey(owner, e.EntityId, e.Slot, localPreview);
                var c = colors != null ? &colors[i] : null;
                if (e.Mode == VisualsNative.ModeNone) state.Entries.Remove(key);
                else state.Entries[key] = Stored(in e, c);

                state.Calls.Add(new FakeVisualsCall(
                    harness.CurrentStep,
                    FakeVisualsCallKind.SetBatch,
                    owner,
                    new EntityId(e.EntityId),
                    (VisualSlot)e.Slot,
                    e.Mode == VisualsNative.ModeNone
                        ? VisualOverride.Clear((VisualSlot)e.Slot)
                        : VisualsNative.FromNative(in e, c != null ? *c : default),
                    localPreview));
            }
            return VisualsNative.Ok;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ClearSlot(ulong owner, uint entityId, uint slot, uint flags)
    {
        if (owner == 0 || entityId == 0 || slot >= VisualsNative.SlotCount || (flags & ~VisualsNative.AllFlagsMask) != 0)
            return VisualsNative.ErrInvalidArgument;
        if (!TryState(out var harness, out var state)) return VisualsNative.ErrUnavailable;

        lock (state.Gate)
        {
            PruneRevokedLocked(harness, state);
            if (harness.VisualsOwnerRevoked(owner)) return VisualsNative.ErrRevoked;

            var localPreview = (flags & VisualsNative.FlagLocalPreview) != 0;
            state.Entries.Remove(new VisualsFakeState.RawKey(owner, entityId, slot, localPreview));
            state.Calls.Add(new FakeVisualsCall(
                harness.CurrentStep,
                FakeVisualsCallKind.ClearSlot,
                owner,
                new EntityId(entityId),
                (VisualSlot)slot,
                null,
                localPreview));
            return VisualsNative.Ok;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ClearEntity(ulong owner, uint entityId, uint flags)
    {
        if (owner == 0 || entityId == 0 || (flags & ~VisualsNative.AllFlagsMask) != 0)
            return VisualsNative.ErrInvalidArgument;
        if (!TryState(out var harness, out var state)) return VisualsNative.ErrUnavailable;

        lock (state.Gate)
        {
            PruneRevokedLocked(harness, state);
            if (harness.VisualsOwnerRevoked(owner)) return VisualsNative.ErrRevoked;

            var localPreview = (flags & VisualsNative.FlagLocalPreview) != 0;
            List<VisualsFakeState.RawKey>? toRemove = null;
            foreach (var k in state.Entries.Keys)
            {
                if (k.Owner == owner && k.EntityId == entityId && k.LocalPreview == localPreview)
                {
                    toRemove ??= [];
                    toRemove.Add(k);
                }
            }
            if (toRemove is not null)
            {
                for (var i = 0; i < toRemove.Count; i++) state.Entries.Remove(toRemove[i]);
            }
            state.Calls.Add(new FakeVisualsCall(
                harness.CurrentStep,
                FakeVisualsCallKind.ClearEntity,
                owner,
                new EntityId(entityId),
                null,
                null,
                localPreview));
            return VisualsNative.Ok;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ClearOwner(ulong owner)
    {
        if (owner == 0) return VisualsNative.ErrInvalidArgument;
        if (!TryState(out var harness, out var state)) return VisualsNative.ErrUnavailable;

        lock (state.Gate)
        {
            PruneRevokedLocked(harness, state);
            if (harness.VisualsOwnerRevoked(owner)) return VisualsNative.ErrRevoked;

            List<VisualsFakeState.RawKey>? toRemove = null;
            foreach (var k in state.Entries.Keys)
            {
                if (k.Owner == owner)
                {
                    toRemove ??= [];
                    toRemove.Add(k);
                }
            }
            if (toRemove is not null)
            {
                for (var i = 0; i < toRemove.Count; i++) state.Entries.Remove(toRemove[i]);
            }
            state.Calls.Add(new FakeVisualsCall(
                harness.CurrentStep,
                FakeVisualsCallKind.ClearOwner,
                owner,
                EntityId.None,
                null,
                null,
                false));
            return VisualsNative.Ok;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetEffective(uint entityId, uint slot, VisualsNative.OverrideEntry* outEntry) =>
        GetEffectiveCore(entityId, slot, outEntry, null);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetEffectiveEx(uint entityId, uint slot, VisualsNative.OverrideEntry* outEntry, VisualsNative.ColorsData* outColors) =>
        GetEffectiveCore(entityId, slot, outEntry, outColors);

    private static int GetEffectiveCore(uint entityId, uint slot, VisualsNative.OverrideEntry* outEntry, VisualsNative.ColorsData* outColors)
    {
        if (outColors != null) *outColors = default;
        if (outEntry == null || outEntry->Size < (uint)sizeof(VisualsNative.OverrideEntry) || entityId == 0 || slot >= VisualsNative.SlotCount)
            return VisualsNative.ErrInvalidArgument;
        var callerSize = outEntry->Size;
        *outEntry = new VisualsNative.OverrideEntry { Size = callerSize, EntityId = entityId, Slot = slot };

        if (!TryState(out var harness, out var state)) return VisualsNative.ErrUnavailable;

        lock (state.Gate)
        {
            PruneRevokedLocked(harness, state);
            if (!TryFindEffectiveLocked(state, entityId, slot, out var winner, out var winnerColors))
                return VisualsNative.ErrNotFound;
            winner.Size = callerSize;
            *outEntry = winner;
            if (outColors != null) *outColors = winnerColors;
            return VisualsNative.Ok;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Status(VisualsNative.StatusData* outStatus)
    {
        if (outStatus == null || outStatus->Size < (uint)sizeof(VisualsNative.StatusData))
            return VisualsNative.ErrInvalidArgument;
        var callerSize = outStatus->Size;
        *outStatus = new VisualsNative.StatusData { Size = callerSize };

        if (!TryState(out var harness, out var state)) return VisualsNative.ErrUnavailable;

        lock (state.Gate)
        {
            PruneRevokedLocked(harness, state);
            var entities = new HashSet<uint>();
            foreach (var k in state.Entries.Keys) entities.Add(k.EntityId);
            outStatus->EquipmentHookInstalled = state.EquipmentHookInstalled && !FakeTables.Off(Visuals.EquipmentCapability) ? 1u : 0u;
            outStatus->GliderHookInstalled = state.GliderHookInstalled && !FakeTables.Off(Visuals.GliderCapability) ? 1u : 0u;
            outStatus->ActiveEntities = (uint)entities.Count;
            outStatus->ActiveEntries = (uint)state.Entries.Count;
            var bytes = Encoding.UTF8.GetBytes(state.Detail);
            var copy = Math.Min(bytes.Length, 127);
            for (var i = 0; i < copy; i++) outStatus->Detail[i] = bytes[i];
            outStatus->Detail[copy] = 0;
            return VisualsNative.Ok;
        }
    }
}
