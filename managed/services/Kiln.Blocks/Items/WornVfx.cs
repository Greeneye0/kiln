// SPDX-License-Identifier: MIT
// A skinned piece need not have an entity of its own. Each viewer attaches to the wearer, using
// the same item id the game gets from the definition. Nothing is added to the item or sent on the wire.
using System.Runtime.InteropServices;

namespace Kiln;

internal sealed record WornEffect(VfxTarget Target, Slot[] Slots, VfxParams? Parameters)
{
    internal static WornEffect Lower(BlockContext ctx, VfxRef effect, string owner, string path, CosmeticSlot place)
    {
        // An unqualified name inside a shared look belongs to the mod that wrote it.
        var name = effect.Name?.Trim();
        if (owner != ctx.Mod.Id && !string.IsNullOrEmpty(name) && !name.Contains(':') && !Guid.TryParse(name, out _))
            effect = effect with { Name = $"{owner}:{name}" };
        Slot[] slots = place switch
        {
            CosmeticSlot.Head => [Slot.Head],
            CosmeticSlot.UpperBody or CosmeticSlot.Cloak => [Slot.Chest],
            CosmeticSlot.Arms => [Slot.HandL, Slot.HandR],
            CosmeticSlot.LowerBody => [Slot.KneeL, Slot.KneeR],
            CosmeticSlot.Feet => [Slot.FootL, Slot.FootR],
            _ => throw new ArgumentOutOfRangeException(nameof(place)),
        };
        var target = VfxData.Lower(ctx, effect, path, slots[0]);
        if (effect.Slot != null) slots = [target.Slot];
        if (!effect.Attach) ctx.Warn($"{path}.attach", "an effect on a worn look always follows the wearer");
        var parameters = target.Play == null ? null : VfxData.Parameters(ctx, effect with { Parameters = VfxData.BlockValues(effect) }, path);
        return new(target, slots, parameters);
    }

    // Named game effects take their template's settings. Use the same checked layout as a buff,
    // including type conversions and tint/size aliases, then pass named values to the local play.
    internal VfxParams? PlayParameters(Guid guid, uint[]? start)
    {
        if (Target.Block != null) return Parameters;
        if (!Target.HasBlock && start == null) return null;
        var layout = Vfx.Layout(VfxId.Of(Target.CopyBase ?? guid));
        if (!Target.HasBlock && (layout == null || VfxData.Refusal(layout) != null)) return null;
        var words = VfxData.GameBlock(Target, guid, start, why => new ArgumentException(why));
        var bytes = MemoryMarshal.AsBytes(words.AsSpan());
        var values = new VfxParams();
        foreach (var p in layout!.Parameters)
            if (p.Type != VfxParameterType.Unknown)
                values.Items.Add(new VfxParam(p.NameHash, p.TypeId, bytes.Slice(p.Offset, p.Size).ToArray()) { Name = p.Name });
        return values;
    }
}

internal interface IWornViewer
{
    bool IsClient { get; }
    IDisposable Watch(Action<ulong> tick, Action clear);
    uint Session { get; }
    void Read(ulong owner, ulong step, Dictionary<(EntityId, CosmeticSlot), uint> visible);
    VfxHandle Play(Guid effect, EntityId wearer, Slot slot, Offset offset, VfxParams? parameters);
    VfxEndReason End(VfxHandle handle);
    void Stop(VfxHandle handle);
}

internal static class WornVfx
{
    private sealed record Piece(ModBlocks Mod, WornEffect Effect, Guid Id, VfxParams? Parameters)
    {
        // The wearer may come from a different mod than its glow. A reload of the latter
        // stops the old handle, but the piece remains defined and can use the glow again.
        internal ModBlocks? WaitingFor;

        internal bool Ready()
        {
            if (Mod.Revoked || Mod.StagesFor != null && !Mod.Promoted) return false;
            if (WaitingFor is not { } provider) return true;
            var name = Effect.Target.Text[(provider.Id.Length + 1)..];
            if (Effect.Target.Block != null
                ? !provider.Handles.TryGetValue(name, out var h) || h is not BlockHandle<VfxBlock> || h.Guid != Id
                : !provider.ResourceCopies.TryGetValue(name, out var copy) || copy.Guid != Id ||
                  copy.Type != ResourceCopies.VfxType || copy.Base != Effect.Target.CopyBase) return false;
            WaitingFor = null;
            return true;
        }
    }
    private readonly record struct Key(EntityId Wearer, CosmeticSlot Place, Slot Bone);
    // Also serializes the viewer's event callbacks with the last subscription being disposed.
    internal static readonly object Gate = new();
    private static readonly Dictionary<(uint Item, CosmeticSlot Place), Piece> Pieces = [];
    private static readonly Dictionary<(EntityId Wearer, CosmeticSlot Place), uint> Visible = [];
    private static readonly Dictionary<Key, (Piece Piece, VfxHandle Handle)> Playing = [];
    private static readonly List<Key> Removed = [];
    private static IDisposable? _watch;
    private static uint _session;
    internal static IWornViewer Viewer = new WornViewer();

    internal static void Register(ModBlocks mod, uint item, CosmeticSlot place, WornEffect effect)
    {
        var generation = mod.Authored.WornGeneration;
        if (effect.Target.Known is { } guid) Install(guid, null);
        else BlockRuntime.AddVfxLate(mod, new VfxLate(effect.Target, r => Install(r.Vfx, r.Parameters)));

        void Install(Guid id, uint[]? start)
        {
            var parameters = effect.PlayParameters(id, start);  // late game names are checked on both sides
            if (!Viewer.IsClient) return;
            lock (Gate)
            {
                if (mod.Revoked || generation != mod.Authored.WornGeneration) return;
                Pieces[(item, place)] = new(mod, effect, id, parameters);
                _watch ??= Viewer.Watch(Tick, Clear);
            }
        }
    }

    internal static void Forget(ModBlocks mod)
    {
        lock (Gate)
        {
            mod.WornGeneration++;
            if (Pieces.Count == 0) return;
            foreach (var (key, piece) in Pieces.ToArray())
                if (piece.Mod.Authored == mod || piece.Mod == mod)
                    Pieces.Remove(key);
                else if (piece.Effect.Target.Text.StartsWith(mod.Id + ":", StringComparison.Ordinal))
                    piece.WaitingFor = mod;
            Prune();
            UnwatchIfEmpty();
        }
    }

    private static void UnwatchIfEmpty()
    {
        if (Pieces.Count != 0) return;
        _watch?.Dispose();
        _watch = null;
        Visible.Clear();
        _session = 0;
    }

    private static void Clear()
    {
        lock (Gate)
        {
            Visible.Clear();
            Prune();
            _session = 0;
        }
    }

    private static Piece? Look(EntityId wearer, CosmeticSlot place) =>
        Visible.TryGetValue((wearer, place), out var item) && Pieces.TryGetValue((item, place), out var piece) &&
            piece.WaitingFor == null && piece.Ready() ? piece : null;

    internal static void Retire(EntityId who)
    {
        lock (Gate) Prune(who);
    }

    // Stop the old piece first, including a replacement on the same bone and a vanity piece with no VFX.
    private static void Prune(EntityId? retiring = null)
    {
        foreach (var (key, live) in Playing)
        {
            // A body can be replaced while the new visible set is still being read. Leave all other wearers alone.
            if (retiring is { } who ? key.Wearer != who : ReferenceEquals(live.Piece, Look(key.Wearer, key.Place))) continue;
            if (!live.Handle.IsNone) Viewer.Stop(live.Handle);
            Removed.Add(key);
        }
        foreach (var key in Removed) Playing.Remove(key);
        Removed.Clear();
    }

    private static void Tick(ulong step)
    {
        lock (Gate)
        {
            if (Pieces.Count == 0) return;
            ulong? owner = null;
            var revoked = false;
            foreach (var (key, piece) in Pieces)
            {
                if (piece.Mod.Revoked)
                {
                    Pieces.Remove(key);
                    revoked = true;
                }
                else owner ??= piece.Mod.Owner;
            }
            if (revoked)
            {
                Prune();
                UnwatchIfEmpty();
            }
            if (owner == null) return;
            var session = Viewer.Session;
            if (_session != session) Clear();
            _session = session;
            if (session == 0) return;
            Visible.Clear();
            Viewer.Read(owner.Value, step, Visible);
            Prune();
            foreach (var ((wearer, place), item) in Visible)
            {
                if (!Pieces.TryGetValue((item, place), out var piece) || !piece.Ready()) continue;
                foreach (var slot in piece.Effect.Slots)
                {
                    var key = new Key(wearer, place, slot);
                    if (Playing.TryGetValue(key, out var old))
                    {
                        // Remember a completed one-shot until the piece changes. A lost entity, on the other
                        // hand, can be a teleport or a player who just came back into range.
                        if (old.Handle.IsNone) continue;
                        var end = Viewer.End(old.Handle);
                        if (end == VfxEndReason.None) continue;
                        if (end == VfxEndReason.NoInstance) Warn(piece, slot);
                        if (end is not (VfxEndReason.EntityGone or VfxEndReason.WorldEnded or VfxEndReason.TimedOut or VfxEndReason.StartFailed))
                        {
                            Playing[key] = (piece, VfxHandle.None);
                            continue;
                        }
                        Playing.Remove(key);
                    }
                    var handle = Viewer.Play(piece.Id, wearer, slot, new Offset(piece.Effect.Target.Offset), piece.Parameters);
                    if (!handle.IsNone) Playing[key] = (piece, handle);
                }
            }
        }
    }

    private static void Warn(Piece piece, Slot slot)
    {
        var mod = piece.Mod;
        var target = piece.Effect.Target;
        var text = $"block {target.Owner}, {target.Path}: no effect appeared at {slot}. The body may lack that slot or the game's effect pool may be full.";
        lock (mod.Warnings)
        {
            if (mod.Warnings.Contains(text)) return;
            mod.Warnings.Add(text);
        }
        mod.ReportDirty = true;
        BlocksBridge.Log(LogLevel.Warn, $"blocks: {mod.Id}: {text}");
    }
}
