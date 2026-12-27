// SPDX-License-Identifier: MIT
// The kit's side of creature models (since 0.2.0-dev.33.28) and of placed pieces' models (PropModels, since 1.0.0; the same
// entries with the FIXED flag, their rows apart): the three kiln.visuals entries (mirroring what
// native/services/visuals/creature_model.cpp answers), a game that "draws" one step after a row arrives, and the host
// Kiln.Visuals' own CreatureModelSync runs on, so states, refusals and CreatureModelChangedEvent are the real code's.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Kiln.TestKit;

internal sealed class CreatureModelsFakeState
{
    /// <summary>What the fake game has drawn for a creature: none until it drew a body.</summary>
    public readonly record struct Body(uint Revision, Guid Drawn);

    public readonly object Gate = new();
    /// <summary>The native rows: creature to the model it should have.</summary>
    public readonly Dictionary<uint, Guid> Rows = new();
    /// <summary>The same for placed pieces.</summary>
    public readonly Dictionary<uint, Guid> Fixed = new();
    public Guid? Wanted(uint entity) => Rows.TryGetValue(entity, out var m) || Fixed.TryGetValue(entity, out m) ? m : null;
    public readonly Dictionary<uint, Body> Bodies = new();
    /// <summary>Creatures whose next model isn't loaded yet (<see cref="HarnessCreatureModels.Hold"/>).</summary>
    public readonly HashSet<uint> Held = new();
    public readonly Dictionary<Guid, FakeCreatureModelRefusal> Refused = new();
    /// <summary>References the test refused as unknown: <c>model_guid</c> finds none for them.</summary>
    public readonly HashSet<GameModelRef> Unknown = new();
}

internal static unsafe class CreatureModelsFake
{
    /// <summary>A stable GUID for a name: the model an item or prop draws here, and a template's own model.</summary>
    public static Guid Named(string name) => new(MD5.HashData(Encoding.UTF8.GetBytes("kiln-testkit model " + name)));

    public static Guid OwnOf(Guid template) => Named(template.ToString("D"));

    public static Guid GuidOf(GameModelRef model) =>
        model.Kind == GameModelRefKind.Model ? model.ModelId : Named(model.Key);

    private static bool TryState(out KilnHarness harness, out CreatureModelsFakeState state, string? capability = null)
    {
        if (FakeTables.Active(VisualsNative.Service) is { } h && (capability is not null
                ? !FakeTables.Off(capability)
                : !FakeTables.Off(global::Kiln.CreatureModels.Capability) || !FakeTables.Off(PropModels.Capability)))
        {
            harness = h;
            state = KitFakes.State<CreatureModelsFakeState>(h);
            return true;
        }
        harness = null!;
        state = null!;
        return false;
    }

    private static Guid? TemplateOf(uint entity)
    {
        try { return Spawn.Inspect(new EntityId(entity))?.Template; }
        catch (KilnUnavailableException) { return null; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static int Set(ulong owner, VisualsNative.CreatureModelRowData* rows, uint count, uint rowSize, uint flags)
    {
        try
        {
            var pieces = (flags & VisualsNative.CreatureModelsFixed) != 0;
            if (!TryState(out _, out var state, pieces ? PropModels.Capability : global::Kiln.CreatureModels.Capability))
                return VisualsNative.ErrUnavailable;
            if (owner == 0 || (count != 0 && (rows == null || rowSize < (uint)sizeof(VisualsNative.CreatureModelRowData))))
                return VisualsNative.ErrInvalidArgument;
            lock (state.Gate)
            {
                var table = pieces ? state.Fixed : state.Rows;
                var gone = table.Keys.ToList();
                if ((flags & VisualsNative.CreatureModelsReplace) != 0) table.Clear();
                for (var i = 0; i < count; i++)
                {
                    var row = (VisualsNative.CreatureModelRowData*)((byte*)rows + i * rowSize);
                    var model = row->Model.ToGuid();
                    if (model == Guid.Empty) table.Remove(row->Entity);
                    else table[row->Entity] = model;
                }
                if ((flags & VisualsNative.CreatureModelsDrop) != 0 && (flags & VisualsNative.CreatureModelsReplace) != 0 &&
                    count == 0)
                {
                    // the bodies went with the world
                    if (pieces) foreach (var e in gone) state.Bodies.Remove(e);
                    else state.Bodies.Clear();
                }
            }
            return VisualsNative.Ok;
        }
        catch { return VisualsNative.ErrUnavailable; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static int State(uint entity, VisualsNative.CreatureModelStateData* data)
    {
        try
        {
            if (entity == 0 || data == null || data->Size < (uint)sizeof(VisualsNative.CreatureModelStateData))
                return VisualsNative.ErrInvalidArgument;
            if (!TryState(out _, out var state)) return VisualsNative.ErrUnavailable;
            var template = TemplateOf(entity);
            lock (state.Gate)
            {
                var row = state.Wanted(entity);
                if (template is null && row is null) return VisualsNative.ErrNotFound;
                var own = template is { } t ? OwnOf(t) : Guid.Empty;
                state.Bodies.TryGetValue(entity, out var body);
                var drawn = body.Revision != 0 ? body.Drawn : own;
                var kind = CreatureModelState.Own;
                var reason = 0u;
                if (row is { } want)
                {
                    if (state.Refused.TryGetValue(want, out var why)) (kind, reason) = (CreatureModelState.Refused, (uint)why);
                    else if (want != own) kind = drawn == want ? CreatureModelState.Chosen : CreatureModelState.Loading;
                }
                else if (drawn != own) kind = CreatureModelState.Loading;  // on its way back, as native says it
                data->State = (uint)kind;
                data->Reason = reason;
                data->Revision = body.Revision;
                data->OwnModel = VisualsNative.GuidBytes.Of(own);
                data->DrawnModel = VisualsNative.GuidBytes.Of(drawn);
            }
            return VisualsNative.Ok;
        }
        catch { return VisualsNative.ErrUnavailable; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static int ModelGuid(uint item, NativeStr prop, byte* guid)
    {
        try
        {
            if (guid == null) return VisualsNative.ErrInvalidArgument;
            if (!TryState(out _, out var state)) return VisualsNative.ErrUnavailable;
            var model = item != 0
                ? GameModelRef.Item(new ItemId(item))
                : GameModelRef.Prop(Encoding.UTF8.GetString(prop.Ptr, (int)prop.Len));
            lock (state.Gate)
                if (state.Unknown.Contains(model)) return VisualsNative.ErrNotFound;
            *(VisualsNative.GuidBytes*)guid = VisualsNative.GuidBytes.Of(GuidOf(model));
            return VisualsNative.Ok;
        }
        catch { return VisualsNative.ErrUnavailable; }
    }

    /// <summary>The fake game's frame: every living creature's body wears what its row says, unless the test holds it
    /// or refuses the model. A creature seen for the first time with a row was born with that model.</summary>
    public static void Draw(KilnHarness harness, CreatureModelsFakeState state)
    {
        var alive = new Dictionary<uint, Guid>();
        if (harness.SpawnFake is { } spawn)
            foreach (var s in spawn.Alive)
                if (TemplateOf(s.Entity) is { } template) alive[s.Entity] = template;
        lock (state.Gate)
        {
            foreach (var gone in state.Bodies.Keys.Where(e => !alive.ContainsKey(e)).ToList()) state.Bodies.Remove(gone);
            foreach (var (entity, template) in alive)
            {
                var own = OwnOf(template);
                var target = state.Wanted(entity) is { } model && !state.Refused.ContainsKey(model) ? model : own;
                var has = state.Bodies.TryGetValue(entity, out var body);
                if (target != own && state.Held.Contains(entity)) continue;
                if (!has) state.Bodies[entity] = new CreatureModelsFakeState.Body(1, target);
                else if (body.Drawn != target) state.Bodies[entity] = new CreatureModelsFakeState.Body(body.Revision + 1, target);
            }
        }
    }
}

/// <summary>The game <see cref="ModelSync"/> runs on in a harness: a host that draws through the kit's table.
/// </summary>
internal sealed class KitCreatureModelHost(KilnHarness harness, ModelLiveHost live) : ICreatureModelHost
{
    private ModelLiveHost Live => live;

    public bool Available => Live.Available;
    public bool IsServer => true;
    public bool IsClient => true;
    public uint ClientWorldSession => 1;
    public uint ServerWorldSession => 1;
    public int MaxMessageBytes => CreatureModelWire.MaxMessageBytes;
    public long NowMs => (long)(harness.CurrentStep * 1000 / 24.5);
    public void Broadcast(ushort message, byte[] body) { }
    public void Send(object peer, ushort message, byte[] body) { }
    public int NativeModels(IReadOnlyList<CreatureModelRow> rows, uint flags) => Live.NativeModels(rows, flags);
    public int NativeState(uint entity, out CreatureModelDrawn state) => Live.NativeState(entity, out state);
    public Guid? ModelOf(GameModelRef model) => Live.ModelOf(model);

    public Guid? Template(EntityId entity)
    {
        try { return Spawn.Inspect(entity)?.Template; }
        catch (KilnUnavailableException) { return null; }
    }

    public bool InClientWorld(EntityId entity) => Template(entity) is not null;
    public string? NativeWhy(uint entity) => Live.NativeWhy(entity);
    public void Raise(CreatureModelChangedEvent ev) => Events.Post(ev);
    public void Log(LogLevel level, string text) => Live.Log(level, text);
}
