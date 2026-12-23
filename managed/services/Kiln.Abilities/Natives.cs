// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

/// <summary>A copy of one observed native call (taken on the job thread right after the call).</summary>
internal readonly struct NativeSnapshot
{
    public uint Hash { get; init; }
    public ImpactRef Impact { get; init; }
    public uint Site { get; init; }
    public ulong Step { get; init; }
    public byte Result { get; init; }
    public byte Error { get; init; }
    public uint[] Args { get; init; }
    public uint[] Values { get; init; }
    public byte[] Offsets { get; init; }
    public byte[] Sizes { get; init; }
    public byte[] Payload { get; init; }

    public ReadOnlySpan<byte> Bytes(int i) =>
        i < Offsets.Length && Offsets[i] != 0xFF ? Payload.AsSpan(Offsets[i], Sizes[i]) : ReadOnlySpan<byte>.Empty;
}

/// <summary>A call of a managed Kiln native (tick thread, the step after the program called it). Read and write
/// arguments through the live instance; return the value the program gets.</summary>
public sealed unsafe class NativeInvocation
{
    private readonly uint[] _args;
    private ImpactInstance? _inst;

    internal NativeInvocation(string name, ImpactRef impact, uint site, uint[] args)
    {
        Name = name;
        Impact = impact;
        Site = site;
        _args = args;
    }

    /// <summary>The native's name.</summary>
    public string Name { get; }
    /// <summary>The instance whose program made the call.</summary>
    public ImpactRef Impact { get; }
    /// <summary>The ECALL's call-site id (unique per call site; the editor node id).</summary>
    public uint Site { get; }
    /// <summary>The number of arguments of the call.</summary>
    public int ArgCount => _args.Length;
    /// <summary>The live instance, to read or write the program's variables.</summary>
    public ImpactInstance Instance => _inst ??= new ImpactInstance(Impact.ImpactId);

    /// <summary>Argument i as passed: a handle 0xFFFF0000|index, 0 (not connected) or a raw value.</summary>
    public uint Raw(int i) => _args[i];
    /// <summary>True when argument <paramref name="i"/> is a variable handle (0xFFFF0000|index), not 0 or a raw
    /// value.</summary>
    public bool IsVariable(int i) => (_args[i] & 0xFFFF0000) == 0xFFFF0000;

    /// <summary>The variable argument i names (null for a raw value or a variable index out of range).</summary>
    public ImpactVariable? Variable(int i)
    {
        if (!IsVariable(i)) return null;
        var idx = (int)(_args[i] & 0xFFFF);
        var vars = Instance.Variables;
        return idx < vars.Count ? vars[idx] : null;
    }

    /// <summary>Argument <paramref name="i"/> as an int: the variable's first 4 bytes, or the raw argument when it is
    /// not a variable.</summary>
    public int GetInt(int i) => Variable(i) is { } v && Instance.Read(v) is { Length: >= 4 } b ? BitConverter.ToInt32(b) : (int)_args[i];
    /// <summary>Argument <paramref name="i"/> as a float: the variable's first 4 bytes, or the raw argument when it is
    /// not a variable.</summary>
    public float GetFloat(int i) => Variable(i) is { } v && Instance.Read(v) is { Length: >= 4 } b ? BitConverter.ToSingle(b) : _args[i];
    /// <summary>Argument <paramref name="i"/> as a bool: the variable's first byte is not 0, or the raw argument is not
    /// 0.</summary>
    public bool GetBool(int i) => Variable(i) is { } v && Instance.Read(v) is { Length: >= 1 } b ? b[0] != 0 : _args[i] != 0;
    /// <summary>Argument <paramref name="i"/> as an entity id (read like <see cref="GetInt(int)"/>).</summary>
    public EntityId GetEntity(int i) => new((uint)GetInt(i));
    /// <summary>The bytes of the variable argument <paramref name="i"/> names; null when it is not a
    /// variable.</summary>
    public byte[]? GetBytes(int i) => Variable(i) is { } v ? Instance.Read(v) : null;

    /// <summary>Writes an int into the variable argument <paramref name="i"/> names, converted to its type. False when
    /// it is not a variable or the write was refused.</summary>
    public bool SetInt(int i, int value) => Variable(i) is { } v && Instance.Write(v, ImpactConfigs.Encode(value, v) ?? []);
    /// <summary>Writes a float into the variable argument <paramref name="i"/> names, converted to its type. False when
    /// it is not a variable or the write was refused.</summary>
    public bool SetFloat(int i, float value) => Variable(i) is { } v && Instance.Write(v, ImpactConfigs.Encode(value, v) ?? []);
    /// <summary>Writes a bool into the variable argument <paramref name="i"/> names, converted to its type. False when
    /// it is not a variable or the write was refused.</summary>
    public bool SetBool(int i, bool value) => Variable(i) is { } v && Instance.Write(v, ImpactConfigs.Encode(value, v) ?? []);
    /// <summary>Writes an entity id into the variable argument <paramref name="i"/> names. False when it is not a
    /// variable or the write was refused.</summary>
    public bool SetEntity(int i, EntityId value) => SetInt(i, (int)value.Value);
}

/// <summary>A managed native: returns the value the program's ECALL pushes (0..255).</summary>
public delegate byte NativeHandler(NativeInvocation call);

/// <summary>A synchronous call of a wrapped vanilla native, on the game's job thread inside the sim step. Read or
/// change the argument variables, then let it run (<see cref="CallOriginal"/>, or nothing: it runs after the last
/// handler) or replace it (<see cref="Return"/> / <see cref="Cancel"/>). Only touch the call itself: no tick-thread
/// API, no blocking; queue other work with <c>Context.Scheduler.Post</c>.</summary>
public unsafe ref struct NativeCall
{
    private readonly AbilitiesNative.NativeCall* _c;
    // Capture the registering mod. Job threads have no ambient mod context.
    private readonly ModContext? _owner;
    // A call of a synchronous Kiln native (RegisterSync): there is no game function to call.
    private readonly bool _sync;

    internal NativeCall(AbilitiesNative.NativeCall* c, ModContext? owner, bool sync = false)
    {
        _c = c;
        _owner = owner;
        _sync = sync;
    }

    internal AbilitiesNative.NativeCall* Record => _c;
    internal ModContext? Owner => _owner;

    /// <summary>The native's hash: FNV-1a-32 of its name (<see cref="Abilities.Natives.NameOf(uint)"/> gives the
    /// name).</summary>
    public uint Native => _c->Hash;
    /// <summary>The number of arguments of the call.</summary>
    public int ArgCount => (int)_c->Argc;
    /// <summary>The id of the instance whose program made the call.</summary>
    public uint ImpactId => _c->ImpactId;
    /// <summary>The id of that instance's program.</summary>
    public uint ProgramId => _c->ProgramId;
    /// <summary>The call-site id of the call in the program.</summary>
    public uint Site => _c->Site;
    /// <summary>The entity the program runs on.</summary>
    public EntityId Self => new(_c->Self);
    /// <summary>The game's native ran (or a handler returned a value): later handlers see the outcome.</summary>
    public bool Decided => _c->OriginalCalled != 0 || _c->OutError != 0xFF;
    // the game's native ran (CallOriginal, or the dispatcher after the Before handlers)
    internal bool OriginalRan => _c->OriginalCalled != 0;
    // a handler replaced the native with 0 (Cancel, or Return(0)) and the game's native has not run: DamageCall.Canceled
    internal bool CanceledByHandler => _c->OriginalCalled == 0 && _c->OutError == 0 && _c->OutValue == 0;
    /// <summary>The value the program gets so far: the game's native's result, or the value a handler
    /// returned.</summary>
    public byte ResultValue => _c->OutValue;

    /// <summary>Argument <paramref name="i"/> as passed: a variable handle (0xFFFF0000|index), 0 (not connected) or a
    /// raw value. Throws <see cref="IndexOutOfRangeException"/> when <paramref name="i"/> is out of range.</summary>
    public uint Raw(int i) => (uint)i < _c->Argc ? _c->Args[i] : throw new IndexOutOfRangeException();
    /// <summary>True when argument <paramref name="i"/> is a variable handle, not 0 or a raw value.</summary>
    public bool IsConnected(int i) => (Raw(i) & 0xFFFF0000) == 0xFFFF0000;

    /// <summary>The bytes of argument i's variable, or empty (not connected, out of range). Writes go to the program.
    /// The handler must belong to a mod. Prefer the typed accessors for known argument types.</summary>
    [AdvancedApi]
    public Span<byte> Bytes(int i) => _owner is not null ? BytesCore(i)
        : throw new InvalidOperationException("NativeCall.Bytes must be called from a mod (on the tick thread or in OnLoad)");

    // The typed accessors below and DamageCall read and write through this, for every mod.
    internal Span<byte> BytesCore(int i)
    {
        var h = Raw(i);
        if ((h & 0xFFFF0000) != 0xFFFF0000) return Span<byte>.Empty;
        var idx = h & 0xFFFF;
        if (idx >= _c->LayoutCount) return Span<byte>.Empty;
        var layout = ImpactVariableLayout.Data.Get();
        if (layout.Why is { } why) { ImpactVariableLayout.Warn(why); return Span<byte>.Empty; }
        var e = _c->Layout + idx * layout.Size;
        var size = *(ushort*)(e + layout.Offsets[0]);
        var off = *(ushort*)(e + layout.Offsets[1]);
        if ((ulong)off + size > _c->DataSize) return Span<byte>.Empty;
        return new Span<byte>(_c->Data + off, size);
    }

    /// <summary>The type hash of the variable argument <paramref name="i"/> names; 0 when it is not a
    /// variable.</summary>
    public uint VariableType(int i)
    {
        var h = Raw(i);
        if ((h & 0xFFFF0000) != 0xFFFF0000 || (h & 0xFFFF) >= _c->LayoutCount) return 0;
        var layout = ImpactVariableLayout.Type.Get();
        if (layout.Why is { } why) { ImpactVariableLayout.Warn(why); return 0; }
        return *(uint*)(_c->Layout + (h & 0xFFFF) * layout.Size + layout.Offsets[0]);
    }

    /// <summary>The variable's first 4 bytes as a float; 0 when the argument is not a variable of at least 4
    /// bytes.</summary>
    public float GetFloat(int i) => BytesCore(i) is { Length: >= 4 } b ? BitConverter.ToSingle(b) : 0;
    /// <summary>The variable's first 4 bytes as an unsigned integer; 0 when the argument is not a variable of at least
    /// 4 bytes.</summary>
    public uint GetU32(int i) => BytesCore(i) is { Length: >= 4 } b ? BitConverter.ToUInt32(b) : 0;
    /// <summary><see cref="GetU32(int)"/> as an entity id.</summary>
    public EntityId GetEntity(int i) => new(GetU32(i));
    /// <summary>Writes a float into a 4-byte variable. False when the argument is not one.</summary>
    public bool SetFloat(int i, float v) => BytesCore(i) is { Length: 4 } b && BitConverter.TryWriteBytes(b, v);
    /// <summary>Writes an unsigned integer into a 4-byte variable. False when the argument is not one.</summary>
    public bool SetU32(int i, uint v) => BytesCore(i) is { Length: 4 } b && BitConverter.TryWriteBytes(b, v);

    /// <summary>Runs the game's native now with the current arguments (once).</summary>
    /// <exception cref="InvalidOperationException">The call is one of a synchronous Kiln native
    /// (<see cref="Abilities.Natives.RegisterSync"/>): there is no game function to run.</exception>
    public void CallOriginal()
    {
        if (_sync) throw new InvalidOperationException("a synchronous Kiln native has no original to call");
        if (_c->OriginalCalled == 0) AbilitiesNative.T->CallOriginal(_c);
    }

    /// <summary>The native does not run; the program gets <paramref name="value"/>.</summary>
    public void Return(byte value) { _c->OutError = 0; _c->OutValue = value; }

    /// <summary>The native does not run and the program gets 0 (applyDamage: no hit; applyBuff: no buff).</summary>
    public void Cancel() => Return(0);
}

/// <summary>A handler of <see cref="Abilities.Natives.Wrap(string, NativeWrapHandler, int)"/>: runs synchronously on
/// the game's job thread for every call of the wrapped native. See <see cref="NativeCall"/> for the rules.</summary>
public delegate void NativeWrapHandler(ref NativeCall call);

/// <summary>A synchronous Kiln native (<see cref="Abilities.Natives.RegisterSync"/>): runs inside the program's ECALL,
/// on the thread that runs the game's Impact programs, and returns the value the ECALL pushes (0..255). Read and write
/// the arguments through <paramref name="call"/>; there is no original (<see cref="NativeCall.CallOriginal"/> throws).
/// An exception answers 0x11 (the program instance stops with Error; the game goes on).</summary>
[AnyThread]
public delegate byte NativeSyncHandler(ref NativeCall call);

/// <summary>What <see cref="Abilities.Natives.RegisterSync"/> did: <see cref="Ok"/> with the native's
/// <see cref="Hash"/>, or the game-state limit that refused it (<see cref="Reason"/>: Kiln's native slots are used up, the
/// name is taken or is a vanilla native's). Since 0.2.0-dev.32.37 the game's native registry no longer limits Kiln's
/// natives: they take no key of it (see <see cref="Abilities.Natives.Usage"/>).</summary>
/// <param name="Ok">The native is registered.</param>
/// <param name="Reason">Why not; null when <paramref name="Ok"/>.</param>
/// <param name="Hash">FNV-1a-32 of the full name (what a program's ECALL names), also when refused.</param>
public sealed record NativeResult(bool Ok, string? Reason, uint Hash) : IKilnResult;

/// <summary>What a native does with an argument (<see cref="NativeArg"/>).</summary>
public enum NativeArgDirection
{
    /// <summary>Reads it.</summary>
    In = 0,
    /// <summary>Writes it (an out variable: what the native gives back).</summary>
    Out = 1,
    /// <summary>Reads and writes it.</summary>
    InOut = 2,
}

/// <summary>One argument of a typed native declaration (<see cref="Abilities.Natives.DeclareTyped"/>),
/// in ECALL order: argument 0 is the value the program pushes last.</summary>
/// <param name="Type">The impact type name of the variable the program must pass: "sint32", "uint32", "float32",
/// "bool", "Time", "ecs.EntityId", "WorldTransform", "float3", ... (the names of tools/impact/data/types.json); "any"
/// for any type.</param>
/// <param name="Direction">What the native does with it (documentation; every argument is checked alike).</param>
/// <param name="Optional">The program may leave it not connected (0).</param>
/// <param name="Raw">It takes a raw integer the program pushes (a literal), not only a variable.</param>
/// <param name="Size">The variable's size in bytes; 0 = the size of <paramref name="Type"/> when Kiln knows it, else
/// any.</param>
public readonly record struct NativeArg(string Type, NativeArgDirection Direction = NativeArgDirection.In, bool Optional = false,
    bool Raw = false, int Size = 0);

/// <summary>Where an attached handler runs in a native call (<see cref="Abilities.Natives.Attach"/>).</summary>
public enum NativeStage
{
    /// <summary>Before the game's native: change the arguments, run it now (<see cref="NativeCall.CallOriginal"/>), or
    /// answer for it (<see cref="NativeCall.Return"/>). Every matching Before runs, highest priority first.</summary>
    Before = 0,

    /// <summary>In place of the game's native, when no Before answered: answer with <see cref="NativeCall.Return"/>
    /// (else the game's native runs). One per native, program and site.</summary>
    Instead = 1,

    /// <summary>After the game's native ran (or a handler answered): read its outputs, change the answer.
    /// <see cref="NativeCall.CallOriginal"/> does nothing here. Lowest priority first.</summary>
    After = 2,
}

/// <summary>What <see cref="Abilities.Natives.Attach"/> did: <see cref="Ok"/> with the <see cref="Handle"/> that
/// detaches it, or why not (<see cref="Reason"/>: program not loaded, site not found, a second Instead, no free native
/// slot).</summary>
/// <param name="Ok">The handler is attached.</param>
/// <param name="Reason">Why not; null when <paramref name="Ok"/>.</param>
/// <param name="Handle">Dispose to detach (also when the mod unloads); null when not <paramref name="Ok"/>.</param>
public sealed record AttachResult(bool Ok, string? Reason, NativeAttachment? Handle) : IKilnResult;

/// <summary>How Kiln's natives stand in the game's native registry (<see cref="Abilities.Natives.Usage"/>, since
/// 0.2.0-dev.32.37). Kiln's natives take no key of the registry: their calls go through Kiln's routers, one key per
/// argument count in use.</summary>
/// <param name="KilnNatives">Kiln natives registered now, Kiln's own and every mod's (taken-off ones not counted).</param>
/// <param name="KilnNativeLimit">The slots Kiln has for them (3936), for every mod together; no limit per mod.</param>
/// <param name="Routers">Kiln's routers made: one per argument count that registered programs use; each is a key of the
/// registry once the world's registry has it.</param>
/// <param name="Routes">Call sites of Kiln natives in the programs Kiln registered (each distinct native and site once).</param>
/// <param name="RegistryKeys">Keys in the server world's native registry now (0 before the world).</param>
/// <param name="RegistryKeyLimit">The keys the registry takes (128: half its capacity; the game cannot grow it).</param>
/// <param name="GameKeys">The game's own natives among them (107).</param>
/// <param name="PerMod">Kiln natives per mod id ("kiln" for Kiln's own), from their "&lt;modid&gt;.&lt;Name&gt;" names.</param>
/// <param name="RoutedCalls">Calls the routers handed to a Kiln native so far.</param>
/// <param name="RouteMisses">Router calls with no native to hand them to (a native only declared and not registered yet):
/// answered 0x1F. A native taken off answers 0x1F too, counted as a dead call, not here.</param>
/// <param name="RouteArgcRefused">Router calls of a native registered again with another argument count than the calling
/// program was checked against: answered 0x2C. Kiln's copy of the program keeps the count it was checked against; the
/// program's new bytes go in in the next world (or under a GUID of their own).</param>
public sealed record NativeUsage(int KilnNatives, int KilnNativeLimit, int Routers, int Routes, int RegistryKeys,
    int RegistryKeyLimit, int GameKeys, IReadOnlyDictionary<string, int> PerMod, long RoutedCalls, long RouteMisses,
    long RouteArgcRefused)
{
    /// <summary>Keys the registry still takes: what is left for routers of argument counts no program uses yet.</summary>
    public int RegistryKeysFree => Math.Max(0, RegistryKeyLimit - RegistryKeys);
}

/// <summary>Where a Kiln native stands (<see cref="Abilities.Natives.StateOf"/>).</summary>
public enum NativeState
{
    /// <summary>No Kiln native of this hash.</summary>
    None = 0,
    /// <summary>Registered with Kiln; no server world's registry yet (it goes in at the world's setup).</summary>
    Waiting = 1,
    /// <summary>In the server world's native registry: programs can call it.</summary>
    Live = 2,
    /// <summary>The world's setup refused it (registered before the world): its mod also gets a
    /// <see cref="NativeRegistrationRefusedEvent"/>. Until 0.2.0-dev.32.36 when the world's registry had no room for it
    /// (programs that call it stop with Error). Since 0.2.0-dev.32.37 Kiln's natives take no key of the game's registry
    /// (Kiln's routers carry their calls), so the setup refuses one only when its hash is one of the game's natives,
    /// which the setup is the first to know: the game's native keeps its calls.</summary>
    Refused = 3,
    /// <summary>Taken off (its mod unloaded): its hash answers 0x1F.</summary>
    Dead = 4,
}

/// <summary>Where an attachment stands (<see cref="NativeAttachment.State"/>).</summary>
public enum NativeAttachmentState
{
    /// <summary>Detached, or its mod unloaded.</summary>
    Gone = 0,
    /// <summary>Its program and site are checked when the world's programs are in (also when its program is registered
    /// later); until then it takes the calls that match. On a game client, an attachment made off the server world's thread
    /// (a mod's OnLoad in the main menu) is Pending until a hosted server world's first step attaches it (since
    /// 0.2.0-dev.32.37).</summary>
    Pending = 1,
    /// <summary>Checked: its program calls the native there.</summary>
    Active = 2,
    /// <summary>Its program is not loaded, or does not call the native at that site: it takes no call (checked again
    /// whenever a program is registered). Also an attachment made before the server world that the core then refused (the
    /// mod's log says why; it stays off).</summary>
    Off = 3,
}

/// <summary>A handler attached with <see cref="Abilities.Natives.Attach"/>: its <see cref="State"/>; Dispose to detach.</summary>
public sealed unsafe class NativeAttachment : IDisposable
{
    private readonly AbilitiesDispatch.AttachEntry _entry;

    internal NativeAttachment(AbilitiesDispatch.AttachEntry entry) => _entry = entry;

    /// <summary>Where it stands now (any thread).</summary>
    [AnyThread]
    public NativeAttachmentState State
    {
        get
        {
            if (_entry.Refusal != null) return NativeAttachmentState.Off;  // the core refused it at the server world's step
            if (!_entry.Active) return NativeAttachmentState.Gone;
            if (_entry.Waiting) return NativeAttachmentState.Pending;  // made off the server world's thread: attached at its next step
            var t = AbilitiesNative.V2(nameof(AbilitiesNative.TableV2.NativeAttachStateFn));
            if (t == null || _entry.Native == 0) return NativeAttachmentState.Active;  // an older core, or Natives.Wrap's legacy path
            uint s = 0;
            return t->NativeAttachStateFn(_entry.Native, &s) == AbilitiesNative.Ok ? (NativeAttachmentState)s : NativeAttachmentState.Gone;
        }
    }

    /// <summary>Detaches it: from the next call on the handler is not called.</summary>
    public void Dispose() => AbilitiesDispatch.Detach(_entry);
}

/// <summary>A synchronous native that <see cref="Abilities.Natives.RegisterSync"/> accepted before the server world existed,
/// and that the world's setup then refused (posted in the next tick; tick thread). Until 0.2.0-dev.32.36: the world's
/// native registry had no room for it, and programs that call it stop with Error. Since 0.2.0-dev.32.37 Kiln's natives
/// take no key of the game's registry, so only for a name whose hash is one of the game's natives (an FNV-1a-32
/// collision the setup is the first to see): the game's native keeps its calls.</summary>
public sealed class NativeRegistrationRefusedEvent : KilnEvent
{
    internal NativeRegistrationRefusedEvent(string name, uint hash, string reason)
    {
        Name = name;
        Hash = hash;
        Reason = reason;
    }

    /// <summary>"&lt;modid&gt;.&lt;Name&gt;".</summary>
    public string Name { get; }

    /// <summary>FNV-1a-32 of <see cref="Name"/>.</summary>
    public uint Hash { get; }

    /// <summary>Why.</summary>
    public string Reason { get; }
}

/// <summary>A synchronous applyDamage call (job thread): change it before the game applies it, or cancel it.</summary>
public unsafe ref struct DamageCall
{
    private NativeCall _call;
    internal DamageCall(NativeCall call) => _call = call;

    /// <summary>The attacker (argument 1).</summary>
    public EntityId Attacker => _call.GetEntity(1);
    /// <summary>The target (argument 2).</summary>
    public EntityId Target => _call.GetEntity(2);
    /// <summary>The id of the instance whose program made the call.</summary>
    public uint ImpactId => _call.ImpactId;
    /// <summary>The id of that instance's program.</summary>
    public uint ProgramId => _call.ProgramId;
    /// <summary>The entity the program runs on.</summary>
    public EntityId Self => _call.Self;
    /// <summary>True when this call site passes an AttackMod.</summary>
    public bool HasAttackMod => _call.IsConnected(6);

    /// <summary>The attack multiplier (variable AttackMod, 1.0 by default). Setting it scales this hit only: Kiln
    /// restores the variable after the call.</summary>
    public float AttackMod
    {
        get => _call.IsConnected(6) ? _call.GetFloat(6) : 1f;
        set
        {
            if (!_call.IsConnected(6)) throw new InvalidOperationException("this call site passes no AttackMod");
            _call.SetFloat(6, value);
        }
    }

    /// <summary>The damage setup argument (per-type factors), when connected.</summary>
    public DamageSetup Damage
    {
        get => DamageSetup.From(_call.BytesCore(14));
        set
        {
            var b = _call.BytesCore(14);
            if (b.Length == 52) value.ToBytes().CopyTo(b);
        }
    }

    /// <summary>The hit does not happen: the program gets 0 and the game's applyDamage does not run.</summary>
    /// <seealso cref="Canceled"/>
    public void Cancel() => _call.Cancel();

    /// <summary>True once a handler canceled the hit (<see cref="Cancel"/>, this handler's or an earlier one's): the game's
    /// applyDamage will not run. False while the hit still happens, and after the game's applyDamage ran. Since
    /// 0.2.0-dev.33.23.</summary>
    public bool Canceled => _call.CanceledByHandler;
}

/// <summary>A handler of <see cref="Abilities.OnDamage(DamageHandler, int)"/>: runs synchronously on the game's job
/// thread for every applyDamage call.</summary>
public delegate void DamageHandler(ref DamageCall call);

public static unsafe partial class Abilities
{
    /// <summary>The game's natives and Kiln's: list them, add managed natives, observe or wrap vanilla ones.</summary>
    public static class Natives
    {
        /// <summary>Every native in the server world's registry (the game's 107 plus Kiln's).</summary>
        public static IReadOnlyList<ImpactNativeInfo> All
        {
            get
            {
                var t = AbilitiesNative.T;
                if (t == null) return [];
                var n = t->NativeCount();
                var list = new List<ImpactNativeInfo>((int)n);
                for (uint i = 0; i < n; i++)
                {
                    AbilitiesNative.NativeInfo ni = default;
                    ni.Size = (uint)sizeof(AbilitiesNative.NativeInfo);
                    if (t->NativeAt(i, &ni) != AbilitiesNative.Ok) continue;
                    list.Add(new ImpactNativeInfo(ni.Hash, AbilitiesNative.Text(ni.Name, 64), (int)ni.Argc, (ImpactNativeKind)ni.Kind));
                }
                return list;
            }
        }

        private static readonly ConcurrentDictionary<uint, string> Names = new();

        /// <summary>The name of the native with this hash (the game's or Kiln's); <c>0x&lt;hash&gt;</c> when it is
        /// unknown or kiln.abilities is not loaded.</summary>
        public static string NameOf(uint hash)
        {
            if (Names.TryGetValue(hash, out var n)) return n;
            var t = AbilitiesNative.T;
            if (t == null) return $"0x{hash:x8}";
            AbilitiesNative.NativeInfo ni = default;
            ni.Size = (uint)sizeof(AbilitiesNative.NativeInfo);
            n = t->NativeFind(hash, &ni) == AbilitiesNative.Ok ? AbilitiesNative.Text(ni.Name, 64) : $"0x{hash:x8}";
            Names[hash] = n;
            return n;
        }

        internal sealed class Managed
        {
            public required string Name;
            public required uint Hash;
            public required NativeHandler Handler;
            public required ModContext? Mod;
        }

        internal static readonly ConcurrentDictionary<uint, Managed> ManagedNatives = new();

        /// <summary>Registers a managed native "&lt;modid&gt;.<paramref name="name"/>" (hash = FNV-1a-32 of the full
        /// name; ECALL it from a program). The handler runs on the tick thread the step after the call; the program's
        /// ECALL waits one step and then pushes the returned value. Ends when the mod unloads. Tick thread.</summary>
        /// <exception cref="ArgumentException">Since 0.2.0-dev.32.37: a "kiln.*" name, or a name whose hash is a Kiln
        /// native's.</exception>
        [TickThreadOnly]
        [RequiresCapability(AbilitiesCaps.Service)]
        public static uint Register(string name, int argc, NativeHandler handler)
        {
            ArgumentException.ThrowIfNullOrEmpty(name);
            ArgumentNullException.ThrowIfNull(handler);
            if (argc is < 0 or > 31) throw new ArgumentOutOfRangeException(nameof(argc));
            Game.AssertTickThread();
            AbilitiesDispatch.Ensure();
            var mod = ModContext.CurrentMod;
            var full = FullName(mod, name);
            RefuseKilnOwned(full, nameof(name));
            var t = AbilitiesNative.Require("Abilities.Natives.Register");
            if (ServerWorldLinks.MustWait)
            {
                // a game client's main menu (OnLoad) or client world: the core registers natives on the server world's
                // thread, so this one goes in at a hosted server world's first step (ServerWorldLinks)
                var waiting = AbilitiesNative.Fnv(full);
                WaitForServerWorld("Abilities.Natives.Register", full, waiting, mod,
                    () => _ = RegisterNow(AbilitiesNative.Require("Abilities.Natives.Register"), full, argc, handler, mod));
                return waiting;
            }
            return RegisterNow(t, full, argc, handler, mod);
        }

        private static uint RegisterNow(AbilitiesNative.Table* t, string full, int argc, NativeHandler handler, ModContext? mod)
        {
            var bytes = Encoding.UTF8.GetBytes(full);
            uint hash;
            int rc;
            fixed (byte* p = bytes) rc = t->NativeRegister(mod?.Owner ?? 0, new NativeStr { Ptr = p, Len = (nuint)bytes.Length }, (uint)argc, &hash);
            if (rc != AbilitiesNative.Ok)
                throw new InvalidOperationException($"native {full}: {AbilitiesNative.Describe(rc)} (name taken, invalid, or a vanilla hash)");
            ManagedNatives[hash] = new Managed { Name = full, Hash = hash, Handler = handler, Mod = mod };
            Names[hash] = full;
            if (mod is not null) AbilitiesDispatch.Watch(mod);
            mod?.Log.Info($"abilities: native {full} (0x{hash:x8}, argc {argc}) registered");
            return hash;
        }

        // Natives a game client's mod registered off the server world's thread (its OnLoad in the main menu), by hash: the
        // mod, until the core has them (StateOf answers Waiting meanwhile) or the mod unloads (Unregister).
        private static readonly ConcurrentDictionary<uint, ModContext?> WaitingNatives = new();

        private static void WaitForServerWorld(string api, string full, uint hash, ModContext? mod, Action register)
        {
            WaitingNatives[hash] = mod;
            Names[hash] = full;
            // the mod's: dropped with its handler when the mod unloads first (ServerWorldLinks.Forget, Unregister)
            ServerWorldLinks.Wait(api, () =>
            {
                WaitingNatives.TryRemove(new KeyValuePair<uint, ModContext?>(hash, mod));
                if (mod is { Alive: false }) return false;  // unloaded before the server world
                var outer = ModAttribution.Capture();
                try
                {
                    outer.SwitchTo(mod);
                    register();
                    return true;
                }
                catch (Exception e) when (e is InvalidOperationException or ArgumentException or KilnUnavailableException)
                {
                    var text = $"abilities: native {full} (registered before the server world) could not go in: {e.Message}";
                    if (mod != null) mod.Log.Warn(text);
                    else Backend.Current.Log(0, LogLevel.Warn, text);
                    return false;
                }
                finally
                {
                    outer.Restore();
                }
            }, mod);
            if (mod is not null) AbilitiesDispatch.Watch(mod);
            mod?.Log.Info($"abilities: native {full} (0x{hash:x8}) waits for the server world's thread (a hosted world's first step)");
        }

        /// <summary>Registers a synchronous native "&lt;modid&gt;.<paramref name="name"/>" (hash = FNV-1a-32 of the full
        /// name): <paramref name="handler"/> runs inside the program's ECALL, in the same simulation step, and its return
        /// value is what the ECALL pushes. Use it for quick work on the call's own arguments; <see cref="Register"/> (a
        /// handler on the tick thread, one step later) stays the tool for slow work or tick-thread API.
        /// </summary>
        /// <remarks>The handler runs on the thread that runs the game's Impact programs (the server world's thread on a
        /// dedicated server; never the tick thread's Pre or Post), so it calls no tick-thread API and does not block:
        /// queue other work with <c>Context.Scheduler.Post</c>. It must not block: the whole server step waits for it (a
        /// call over 0.2 ms is logged after it returns, for the first five of the process; one still inside after a second
        /// is named while it is inside). The native ends when the mod unloads: it takes no new call from then on, and
        /// programs that call it stop with Error 0x1F.
        /// A program can call it once it is registered; programs registered earlier wait for it.</remarks>
        /// <param name="name">Name, or the full "&lt;modid&gt;.&lt;Name&gt;" (the mod's own id); Name is
        /// [A-Za-z0-9_].</param>
        /// <param name="argc">Values the ECALL pops, 0..31.</param>
        /// <param name="handler">The native.</param>
        /// <returns>Ok, or <c>Ok = false</c> when a game-state limit refused it (see <see cref="NativeResult"/>).</returns>
        /// <exception cref="ArgumentException">A bad name or argc, a full name with another mod's id, a null
        /// handler, a "kiln.*" name or a name whose hash is a Kiln native's (since 0.2.0-dev.32.37).</exception>
        /// <exception cref="InvalidOperationException">Not called from a mod, or not on the tick thread.</exception>
        /// <exception cref="KilnUnavailableException">Capability <c>abilities.natives.sync</c> is off here.</exception>
        [ServerOnly]
        [TickThreadOnly]
        [RequiresCapability(AbilitiesCaps.NativesSync)]
        public static NativeResult RegisterSync(string name, int argc, NativeSyncHandler handler)
        {
            ArgumentException.ThrowIfNullOrEmpty(name);
            ArgumentNullException.ThrowIfNull(handler);
            if (argc is < 0 or > 31) throw new ArgumentOutOfRangeException(nameof(argc), argc, "argc is 0..31");
            Game.AssertTickThread();
            var mod = ModContext.CurrentMod ?? throw new InvalidOperationException("Natives.RegisterSync must be called from a mod");
            var full = name.Contains('.') ? name : $"{mod.Info.Id}.{name}";
            if (!full.StartsWith(mod.Info.Id + ".", StringComparison.Ordinal))
                throw new ArgumentException($"native {full}: a mod registers natives under its own id ({mod.Info.Id}.<Name>)", nameof(name));
            if (!ValidName(full)) throw new ArgumentException($"native {full}: Name must be [A-Za-z0-9_], 90 bytes in all", nameof(name));
            RefuseKilnOwned(full, nameof(name));
            AbilitiesCaps.Require(AbilitiesCaps.NativesSync);
            var t = AbilitiesNative.V2(nameof(AbilitiesNative.TableV2.NativeRegisterSync));
            if (t == null) throw new KilnUnavailableException(AbilitiesCaps.NativesSync, "kiln.abilities is older than 0.2.0-dev.29");
            AbilitiesDispatch.Ensure();
            if (ServerWorldLinks.MustWait)
            {
                // a game client's main menu (OnLoad, a mod's [ImpactNative] methods) or client world: the core registers
                // natives on the server world's thread, so this one goes in at a hosted server world's first step; a
                // refusal then is logged to the mod's log (ServerWorldLinks)
                var waiting = AbilitiesNative.Fnv(full);
                WaitForServerWorld("Abilities.Natives.RegisterSync", full, waiting, mod, () =>
                {
                    var now = AbilitiesNative.V2(nameof(AbilitiesNative.TableV2.NativeRegisterSync));
                    if (now == null) throw new KilnUnavailableException(AbilitiesCaps.NativesSync, "kiln.abilities is older than 0.2.0-dev.29");
                    var r = RegisterSyncNow(now, full, argc, handler, mod, "name");
                    if (!r.Ok) throw new InvalidOperationException(r.Reason ?? "refused");
                });
                return new NativeResult(true, null, waiting);
            }
            return RegisterSyncNow(t, full, argc, handler, mod, nameof(name));
        }

        private static NativeResult RegisterSyncNow(AbilitiesNative.TableV2* t, string full, int argc, NativeSyncHandler handler, ModContext mod,
            string param)
        {
            var entry = AbilitiesDispatch.AddSync(full, handler, mod);
            var bytes = Encoding.UTF8.GetBytes(full);
            uint hash = 0, refusal = 0;
            int rc;
            fixed (byte* p = bytes)
                rc = t->NativeRegisterSync(mod.Owner, new NativeStr { Ptr = p, Len = (nuint)bytes.Length }, (uint)argc,
                    AbilitiesDispatch.SyncDispatcher, (void*)entry.Id, &hash, &refusal);
            if (rc != AbilitiesNative.Ok)
            {
                AbilitiesDispatch.RemoveSync(entry);
                if (rc == AbilitiesNative.InvalidArgument && refusal != AbilitiesNative.RefusedNone)
                {
                    mod.Log.Warn($"abilities: sync native {full} refused: {AbilitiesNative.Refusal(refusal)}");
                    return new NativeResult(false, AbilitiesNative.Refusal(refusal), hash != 0 ? hash : AbilitiesNative.Fnv(full));
                }
                if (rc == AbilitiesNative.Unavailable) throw new KilnUnavailableException(AbilitiesCaps.NativesSync, "kiln.abilities has no natives on this build");
                if (rc == AbilitiesNative.WrongThread) throw new InvalidOperationException("Natives.RegisterSync: not on the tick thread (or inside a native call)");
                throw new ArgumentException($"native {full}: {AbilitiesNative.Describe(rc)}", param);
            }
            entry.Hash = hash;
            entry.Watched = StateOf(hash) == NativeState.Waiting;  // the world's setup may still refuse it (review P1)
            Names[hash] = full;
            AbilitiesDispatch.Watch(mod);
            mod.Log.Info($"abilities: sync native {full} (0x{hash:x8}, argc {argc}) registered");
            return new NativeResult(true, null, hash);
        }

        /// <summary>Kiln's own synchronous native "kiln.&lt;Name&gt;" (since 0.2.0-dev.32.37: kiln.AimPoint), registered by
        /// the core's owner 0, which alone may take the reserved prefix (abilities.cpp t_native_register_sync). Its typed
        /// declaration first, so programs that pass another type are refused. No mod owns it: it stays for the process,
        /// and a world's setup puts it into each new native registry. Tick thread, not inside a native call.</summary>
        /// <returns>Ok, or why the core refused it (registry full, no slot, a name taken).</returns>
        /// <exception cref="KilnUnavailableException"><c>abilities.natives.sync</c> is off here.</exception>
        internal static NativeResult RegisterKiln(string full, NativeSyncHandler handler, params NativeArg[] args)
        {
            if (!full.StartsWith("kiln.", StringComparison.Ordinal) || !ValidName(full))
                throw new ArgumentException($"native {full}: Kiln's own natives are kiln.<Name>", nameof(full));
            Game.AssertTickThread();
            AbilitiesCaps.Require(AbilitiesCaps.NativesSync);
            var t = AbilitiesNative.V2(nameof(AbilitiesNative.TableV2.NativeRegisterSync));
            if (t == null) throw new KilnUnavailableException(AbilitiesCaps.NativesSync, "kiln.abilities is older than 0.2.0-dev.29");
            DeclareTypedCore(full, args);
            AbilitiesDispatch.Ensure();
            var entry = AbilitiesDispatch.AddSync(full, handler, null);
            var bytes = Encoding.UTF8.GetBytes(full);
            uint hash = 0, refusal = 0;
            int rc;
            fixed (byte* p = bytes)
                rc = t->NativeRegisterSync(0, new NativeStr { Ptr = p, Len = (nuint)bytes.Length }, (uint)args.Length,
                    AbilitiesDispatch.SyncDispatcher, (void*)entry.Id, &hash, &refusal);
            if (rc != AbilitiesNative.Ok)
            {
                AbilitiesDispatch.RemoveSync(entry);
                var why = refusal != AbilitiesNative.RefusedNone ? AbilitiesNative.Refusal(refusal)
                    : rc == AbilitiesNative.InvalidArgument ? "this kiln.abilities takes no Kiln-owned natives (older than 0.2.0-dev.32.37)"
                    : AbilitiesNative.Describe(rc);
                Backend.Current.Log(0, LogLevel.Warn, $"kiln.abilities: Kiln's native {full} was not registered: {why}");
                return new NativeResult(false, why, hash != 0 ? hash : AbilitiesNative.Fnv(full));
            }
            entry.Hash = hash;
            Names[hash] = full;
            Backend.Current.Log(0, LogLevel.Info, $"kiln.abilities: Kiln's native {full} (0x{hash:x8}, argc {args.Length}) registered");
            return new NativeResult(true, null, hash);
        }

        /// <summary>Where the Kiln native <paramref name="hash"/> stands (any thread): one registered before the server
        /// world existed waits for it (<see cref="NativeState.Waiting"/>), then is <see cref="NativeState.Live"/>, or
        /// <see cref="NativeState.Refused"/> when the world's setup refuses it: before 0.2.0-dev.32.37 for room, since then
        /// only when its hash is one of the game's natives.</summary>
        [AnyThread]
        public static NativeState StateOf(uint hash)
        {
            if (WaitingNatives.ContainsKey(hash)) return NativeState.Waiting;  // a game client's, for the server world's thread
            var t = AbilitiesNative.V2(nameof(AbilitiesNative.TableV2.NativeStateFn));
            if (t == null) return NativeState.None;
            uint s = 0;
            return t->NativeStateFn(hash, &s) == AbilitiesNative.Ok ? (NativeState)s : NativeState.None;
        }

        /// <summary>Lab use: the review's retirement counters (retirements that found calls inside and finished later,
        /// those waiting now in the core and in Kiln.Abilities, watchdog reports), or null without the table.</summary>
        [System.Diagnostics.CodeAnalysis.Experimental("KILNX001")]
        [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
        public static (ulong Deferred, uint PendingCore, int PendingManaged, ulong Watchdog)? LabRetire =>
            AbilitiesNative.Counters() is { } c ? (c.RetireDeferred, c.RetirePending, AbilitiesDispatch.DeferredCount, c.WatchdogReports) : null;

        /// <summary>How Kiln's natives stand in the game's native registry (any thread), or null without a
        /// kiln.abilities of 0.2.0-dev.32.37 or later. The registry takes 128 keys and cannot grow; 107 are the game's
        /// own. Kiln's natives take none of them: each call of one, in a program Kiln registered, goes through Kiln's
        /// router for its argument count (one key per argument count in use, "kiln.Route&lt;argc&gt;"). So there is no
        /// limit per mod; Kiln has <see cref="NativeUsage.KilnNativeLimit"/> slots for every mod's natives together, and
        /// a program whose natives need a router the registry has no room for (more than 21 argument counts in use) is
        /// refused when it is registered. Since 0.2.0-dev.32.37.</summary>
        [AnyThread]
        public static NativeUsage? Usage
        {
            get
            {
                if (AbilitiesNative.Counters() is not { } c || c.KilnNativeLimit == 0) return null;
                var perMod = new SortedDictionary<string, int>(StringComparer.Ordinal);
                foreach (var n in All)
                {
                    if (n.Kind is not (ImpactNativeKind.Managed or ImpactNativeKind.Sync or ImpactNativeKind.Builtin)) continue;
                    if (Routers.Contains(n.Name)) continue;  // a router: not a native
                    var dot = n.Name.LastIndexOf('.');
                    var mod = dot > 0 ? n.Name[..dot] : n.Name;
                    perMod[mod] = perMod.GetValueOrDefault(mod) + 1;
                }
                return new NativeUsage((int)c.KilnNatives, (int)c.KilnNativeLimit, (int)c.Routers, (int)c.Routes,
                    (int)c.RegistryKeys, (int)c.RegistryKeyLimit, (int)c.RegistryGameKeys, perMod,
                    (long)c.RoutedCalls, (long)c.RouteMisses, (long)c.RouteArgcRefused);
            }
        }

        /// <summary>Lab use: hook visits that gave up on kiln.abilities' lock after its bound (createImpactInstance,
        /// runImpact, managed calls, events), or null without the counter.</summary>
        [System.Diagnostics.CodeAnalysis.Experimental("KILNX001")]
        [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
        public static ulong? LabLockBypass => AbilitiesNative.Counters() is { } c ? c.LockBypass : null;

        /// <summary>Kiln's routers "kiln.Route0".."kiln.Route31": keys, not natives (Usage leaves them out). Before
        /// <see cref="KilnOwned"/>, which a static initializer builds from it in this order.</summary>
        internal static readonly string[] Routers = [.. Enumerable.Range(0, 32).Select(a => $"kiln.Route{a}")];

        /// <summary>The natives Kiln registers itself (owner 0; natives_core.h kKilnOwnedNatives: kiln.AimPoint, kiln.ZoneGround, kiln.Summon, and since
        /// 0.2.0-dev.33.23 kiln.ZoneLine and Kiln.Blocks' kiln.MaxHealthShare) and its routers
        /// "kiln.Route0".."kiln.Route31" (natives_core.h router_hash: the keys its natives' calls go through). Since
        /// 0.2.0-dev.32.37.</summary>
        internal static readonly string[] KilnOwned = ["kiln.AimPoint", "kiln.ZoneGround", "kiln.Summon", "kiln.ZoneLine", "kiln.MaxHealthShare", .. Routers];

        // Since 0.2.0-dev.32.37: a mod neither registers nor declares a "kiln.*" name, nor a name whose hash is a Kiln
        // native's or a router's (an FNV-1a-32 collision, e.g. "spoof.XxHpgN7" for kiln.AimPoint, "spoof.dFmadsX" for
        // kiln.Route1): programs that call Kiln's natives get Kiln's.
        internal static void RefuseKilnOwned(string full, string param)
        {
            if (full.StartsWith("kiln.", StringComparison.Ordinal))
                throw new ArgumentException($"native {full}: \"kiln.*\" names are Kiln's own", param);
            var hash = AbilitiesNative.Fnv(full);
            foreach (var k in KilnOwned)
                if (AbilitiesNative.Fnv(k) == hash)
                    throw new ArgumentException($"native {full}: its hash 0x{hash:x8} is Kiln's native {k}'s; pick another name", param);
        }

        // natives_core.h valid_native_name: "<modid>.<Name>", Name [A-Za-z0-9_], 90 bytes at most
        internal static bool ValidName(string full)
        {
            var dot = full.LastIndexOf('.');
            if (dot <= 0 || dot + 1 >= full.Length || Encoding.UTF8.GetByteCount(full) > 90) return false;
            for (var i = 0; i < dot; i++)
                if (!char.IsAsciiLetterLower(full[i]) && !char.IsAsciiDigit(full[i]) && full[i] is not ('.' or '_' or '-')) return false;
            for (var i = dot + 1; i < full.Length; i++)
                if (!char.IsAsciiLetterOrDigit(full[i]) && full[i] != '_') return false;
            return true;
        }

        /// <summary>Lab use: the native thunks' counters (sync calls, faults, calls over budget, calls of a removed
        /// native, attachment callbacks entered and filters that skipped a call), or null without a dev.29
        /// kiln.abilities.</summary>
        [System.Diagnostics.CodeAnalysis.Experimental("KILNX001")]
        [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
        public static (ulong SyncCalls, ulong SyncFaults, ulong SyncSlow, ulong DeadCalls, uint Inflight, ulong AttachEntered, ulong AttachSkipped, ulong TypedRefused, ulong TypedUnconnected)? LabCounters =>
            AbilitiesNative.Counters() is { } c
                ? (c.SyncCalls, c.SyncFaults, c.SyncSlow, c.DeadCalls, c.Inflight, c.AttachEntered, c.AttachSkipped, c.TypedRefused, c.TypedUnconnected)
                : null;

        /// <summary>Attaches <paramref name="handler"/> to the calls of the game's native <paramref name="native"/> made
        /// by program <paramref name="program"/> (at call site <paramref name="site"/>), at <paramref name="stage"/>,
        /// without cloning the program: the program in the registry stays the game's own. The filter is compared in
        /// native code, so the calls of other programs and sites never enter managed code. The handler runs inside the
        /// call on the thread that runs the game's Impact programs (see <see cref="NativeCall"/> for the rules). Dispose
        /// <see cref="AttachResult.Handle"/> to detach it; it also ends when the mod unloads.</summary>
        /// <remarks>Attached before the server world has loaded its programs, the program and site are checked when it
        /// has: one that is not there is logged and the handler stays off. A game update that rebuilds a program
        /// changes its site ids: the attachment then reports "site not found".</remarks>
        /// <param name="program">The calling program's id (FNV-1a-32 of its GUID); 0 = every program.</param>
        /// <param name="native">The game's native: its node name ("getTransform", "applyDamage") or "0x" and its
        /// hash.</param>
        /// <param name="stage">Before, Instead or After the game's native.</param>
        /// <param name="handler">The handler.</param>
        /// <param name="site">The ECALL's call-site id in that program; 0 = every site.</param>
        /// <param name="priority">Before and Instead: highest first; After: lowest first; ties in registration order.</param>
        /// <returns>Ok with the handle, or <c>Ok = false</c> and why (see <see cref="AttachResult"/>).</returns>
        /// <exception cref="ArgumentException">A native name that is neither a node name nor "0x" and a hash, a null
        /// handler, an unknown stage.</exception>
        /// <exception cref="InvalidOperationException">Not called from a mod, or not on the tick thread.</exception>
        /// <exception cref="KilnUnavailableException">Capability <c>abilities.natives.attach</c> is off here.</exception>
        [ServerOnly]
        [TickThreadOnly]
        [RequiresCapability(AbilitiesCaps.NativesAttach)]
        public static AttachResult Attach(uint program, string native, NativeStage stage, NativeWrapHandler handler,
            uint site = 0, int priority = 0)
        {
            ArgumentException.ThrowIfNullOrEmpty(native);
            ArgumentNullException.ThrowIfNull(handler);
            if (!Enum.IsDefined(stage)) throw new ArgumentOutOfRangeException(nameof(stage), stage, "Before, Instead or After");
            if (!NativeNameFormat(native))
                throw new ArgumentException($"native '{native}': a node name ([A-Za-z][A-Za-z0-9_]*) or 0x and a hash", nameof(native));
            Game.AssertTickThread();
            var mod = ModContext.CurrentMod ?? throw new InvalidOperationException("Natives.Attach must be called from a mod");
            AbilitiesCaps.Require(AbilitiesCaps.NativesAttach);
            if (AbilitiesNative.V2(nameof(AbilitiesNative.TableV2.NativeDetach)) == null)
                throw new KilnUnavailableException(AbilitiesCaps.NativesAttach, "kiln.abilities is older than 0.2.0-dev.29");
            return AbilitiesDispatch.Attach(Resolve(native), program, site, stage, priority, handler, mod);
        }

        // a name known already, else the hash: no lookup in the core (a job thread's log line)
        internal static string CachedName(uint hash) => Names.TryGetValue(hash, out var n) ? n : $"0x{hash:x8}";

        internal static bool NativeNameFormat(string native)
        {
            if (native.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                return native.Length is > 2 and <= 10 && native.Skip(2).All(char.IsAsciiHexDigit);
            return char.IsAsciiLetter(native[0]) && native.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
        }

        /// <summary>Declares Kiln native <paramref name="fullName"/> with the type of each argument (since 0.2.0-dev.29;
        /// what a <c>"sync": true</c> entry of a mod's impact/natives.json declares when Kiln starts), replacing an earlier
        /// declaration. A program registered from then on is refused (<c>E_ARGTYPE</c>, an <see cref="ArgumentException"/>
        /// from <see cref="Programs"/>' Register) when the values it pushes right before the ECALL with constant pushes
        /// show a variable of another type or size, a raw value for a variable argument, or nothing for a required one;
        /// values the program computes are not known when it registers. Every call of the native, also by a program
        /// registered earlier and with computed values, is checked before its handler runs: a mismatch answers 0x2C, a
        /// required argument not connected 0x18 (the instance stops with Error; the handler is not called). Any
        /// thread.</summary>
        /// <param name="fullName">"&lt;modid&gt;.&lt;Name&gt;".</param>
        /// <param name="args">The arguments, argument 0 first (the last value the program pushes); at most 31.</param>
        /// <exception cref="ArgumentException">A bad name, more than 31 arguments, an empty type, a size outside
        /// 0..65535, the hash of a vanilla native, or (since 0.2.0-dev.32.37) a "kiln.*" name or the hash of a Kiln
        /// native: Kiln declares its own.</exception>
        /// <exception cref="KilnUnavailableException">Capability <c>abilities.natives.sync</c> is off here.</exception>
        [RequiresCapability(AbilitiesCaps.NativesSync)]
        public static void DeclareTyped(string fullName, params NativeArg[] args)
        {
            ArgumentException.ThrowIfNullOrEmpty(fullName);
            ArgumentNullException.ThrowIfNull(args);
            if (!ValidName(fullName)) throw new ArgumentException($"native {fullName}: \"<modid>.<Name>\", Name [A-Za-z0-9_]", nameof(fullName));
            RefuseKilnOwned(fullName, nameof(fullName));
            DeclareTypedCore(fullName, args);
        }

        // DeclareTyped without the name rules for mods: Kiln's own natives (RegisterKiln) come through here.
        private static void DeclareTypedCore(string fullName, NativeArg[] args)
        {
            if (args.Length > 31) throw new ArgumentException($"native {fullName}: at most 31 arguments", nameof(args));
            var raw = new AbilitiesNative.NativeArgRaw[args.Length];
            for (var i = 0; i < args.Length; i++)
            {
                var a = args[i];
                if (string.IsNullOrEmpty(a.Type)) throw new ArgumentException($"native {fullName}: argument {i} has no type", nameof(args));
                if (a.Size is < 0 or > 0xFFFF) throw new ArgumentException($"native {fullName}: argument {i}'s size {a.Size} is not 0..65535", nameof(args));
                var any = a.Type == "any";
                raw[i] = new AbilitiesNative.NativeArgRaw
                {
                    Type = any ? 0 : AbilitiesNative.Fnv(a.Type),
                    Size = (ushort)(a.Size != 0 ? a.Size : any ? 0 : ImpactTypeSize(a.Type)),
                    Dir = (byte)a.Direction,
                    Flags = (byte)((a.Optional ? AbilitiesNative.ArgOptional : 0) | (a.Raw ? AbilitiesNative.ArgRaw : 0)),
                };
            }
            AbilitiesCaps.Require(AbilitiesCaps.NativesSync);
            var t = AbilitiesNative.V2(nameof(AbilitiesNative.TableV2.NativeDeclareTyped));
            if (t == null) throw new KilnUnavailableException(AbilitiesCaps.NativesSync, "kiln.abilities is older than 0.2.0-dev.29");
            int rc;
            fixed (AbilitiesNative.NativeArgRaw* p = raw) rc = t->NativeDeclareTyped(AbilitiesNative.Fnv(fullName), (uint)raw.Length, p);
            if (rc == AbilitiesNative.InvalidArgument) throw new ArgumentException($"native {fullName}: refused (the hash of a vanilla native?)", nameof(fullName));
            if (rc != AbilitiesNative.Ok) throw new InvalidOperationException($"Natives.DeclareTyped({fullName}): {AbilitiesNative.Describe(rc)}");
        }

        // The size of an impact value type by name (tools/impact/data/types.json; natives_json.h impact_type_size).
        internal static int ImpactTypeSize(string type) => type switch
        {
            "sint32" or "uint32" or "float32" or "ecs.EntityId" => 4,
            "bool" or "uint8" or "sint8" => 1,
            "uint16" or "sint16" => 2,
            "Time" or "uint64" or "sint64" or "float2" => 8,
            "float3" => 12,
            "float4" => 16,
            "impact.DamageSetup" => 52,
            "WorldTransform" => 56,
            _ => 0,
        };

        /// <summary>Declares a native from a mod's impact/natives.json before it is registered, so programs that call
        /// it pass the verifier now. Any thread.</summary>
        /// <exception cref="ArgumentException">Since 0.2.0-dev.32.37: a "kiln.*" name, or a name whose hash is a Kiln
        /// native's (Kiln declares its own).</exception>
        [RequiresCapability(AbilitiesCaps.Service)]
        public static void Declare(string fullName, int argc)
        {
            ArgumentException.ThrowIfNullOrEmpty(fullName);
            RefuseKilnOwned(fullName, nameof(fullName));
            var t = AbilitiesNative.Require("Abilities.Natives.Declare");
            t->NativeDeclare(AbilitiesNative.Fnv(fullName), (uint)argc);
        }

        internal static string FullName(ModContext? mod, string name)
        {
            if (name.Contains('.')) return name;
            var id = mod?.Info.Id ?? throw new InvalidOperationException("Natives.Register must be called from a mod");
            return $"{id}.{name}";
        }

        internal static void Unregister(ModContext mod)
        {
            // still waiting for the server world (a client's menu): StateOf no longer says Waiting (its link was dropped)
            foreach (var kv in WaitingNatives)
                if (ReferenceEquals(kv.Value, mod)) WaitingNatives.TryRemove(kv);
            foreach (var kv in ManagedNatives)
                if (ReferenceEquals(kv.Value.Mod, mod) && ManagedNatives.TryRemove(kv.Key, out _))
                    if (AbilitiesNative.T is var t && t != null && Game.IsTickThread) t->NativeUnregister(kv.Key);
            AbilitiesDispatch.RemoveSyncs(mod);
        }

        /// <summary>Observes a vanilla native: its calls arrive as <see cref="ImpactNativeEvent"/> (applyDamage,
        /// applyBuff and spawnEntity are observed by default). Tick thread.</summary>
        [RequiresCapability(AbilitiesCaps.Service)]
        public static void Observe(string nameOrHash)
        {
            var t = AbilitiesNative.Require("Abilities.Natives.Observe");
            var rc = t->NativeObserve(Resolve(nameOrHash), 1);
            if (rc != AbilitiesNative.Ok) throw new InvalidOperationException($"Natives.Observe({nameOrHash}): {AbilitiesNative.Describe(rc)}");
        }

        internal static uint Resolve(string nameOrHash)
        {
            if (nameOrHash.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                return Convert.ToUInt32(nameOrHash[2..], 16);
            foreach (var n in All)
                if (string.Equals(n.Name, nameOrHash, StringComparison.OrdinalIgnoreCase)) return n.Hash;
            // vanilla hashes are FNV-1a of the PascalCase node name ("ApplyDamage")
            var pascal = char.ToUpperInvariant(nameOrHash[0]) + nameOrHash[1..];
            return AbilitiesNative.Fnv(pascal);
        }

        /// <summary>Wraps a vanilla native: <paramref name="handler"/> runs synchronously on the game's job thread for
        /// every call, before the game's function (see <see cref="NativeCall"/> for the rules). Several handlers run by
        /// <paramref name="priority"/> (highest first). Dispose the handle, or it ends when the mod unloads.</summary>
        /// <remarks>Since 1.0, a call from a mod that has unloaded wraps nothing: the handle it answers does
        /// nothing.</remarks>
        [TickThreadOnly]
        [RequiresCapability(AbilitiesCaps.Service)]
        [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
        public static IDisposable Wrap(string nameOrHash, NativeWrapHandler handler, int priority = 0)
        {
            var calling = Assembly.GetCallingAssembly();
            ArgumentNullException.ThrowIfNull(handler);
            return AbilitiesDispatch.AddWrap(Resolve(nameOrHash), handler, priority, "Abilities.Natives.Wrap", calling);
        }
    }

    /// <summary>Synchronous applyDamage hook (job thread): scale or cancel a program's hit before the game computes it
    /// (armour, crit and resistances still apply after). <see cref="DamageCall.AttackMod"/> changes only this call. Since
    /// 1.0, a call from a mod that has unloaded hooks nothing: the handle it answers does nothing.</summary>
    [TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static IDisposable OnDamage(DamageHandler handler, int priority = 0)
    {
        var calling = Assembly.GetCallingAssembly();
        ArgumentNullException.ThrowIfNull(handler);
        return AbilitiesDispatch.AddWrap(DamageHash, DamageWrap(handler), priority, "Abilities.OnDamage", calling, handler);
    }

    internal const uint DamageHash = 0xb04d0e7a;  // applyDamage

    // The wrap OnDamage registers: its DamageCall reads and writes through NativeCall's internal core, so an ordinary
    // mod's damage handler works although NativeCall.Bytes is gated.
    internal static NativeWrapHandler DamageWrap(DamageHandler handler) =>
        (ref NativeCall c) =>
        {
            var before = c.IsConnected(6) ? c.GetFloat(6) : 1f;
            var d = new DamageCall(c);
            handler(ref d);
            if (c.IsConnected(6) && !c.Decided && c.GetFloat(6) != before)
            {
                // run the hit with the changed multiplier, then restore the program's own value
                c.CallOriginal();
                c.SetFloat(6, before);
            }
        };

    /// <summary>Holds only instances of these programs for <see cref="ImpactStartingEvent"/> (the union over all
    /// callers; no filter = every new instance is held while anyone subscribes). Dispose to drop the filter.</summary>
    /// <remarks>Since 1.0, a call from a mod that has unloaded holds nothing: the handle it answers does
    /// nothing.</remarks>
    /// <seealso cref="HeldPrograms"/>
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static IDisposable HoldPrograms(params uint[] programIds) =>
        AbilitiesDispatch.AddHoldFilter(programIds, Assembly.GetCallingAssembly());
}
