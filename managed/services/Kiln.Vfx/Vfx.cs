// SPDX-License-Identifier: MIT
// Kiln.Vfx: play the game's VFX from code (Forge: Level.addParticle, ParticleEngine). Native: kiln.vfx
// (native/core/abi/services/kiln_vfx.h). Docs: docs/kiln/services/vfx.md.
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace Kiln;

/// <summary>Which VFX: one of the game's by name, one of a mod's, or a GUID. What <see cref="Vfx"/> takes. A block's
/// <c>VfxRef</c> field says the same plus where it attaches, and lowers to this.</summary>
public readonly record struct VfxId
{
    private readonly Guid _guid;
    private readonly string? _game;

    /// <summary>A VFX by GUID (the same as <see cref="Of(Guid)"/>).</summary>
    public VfxId(Guid guid) => _guid = guid;
    private VfxId(string game) => _game = game;

    /// <summary>No VFX: the default value. Playing it does nothing.</summary>
    public static readonly VfxId None = default;

    /// <summary>The GUID. A game name resolves on first use, on the thread that may read the game's data; <see cref="Guid.Empty"/> until
    /// then (asked from another thread, it is resolved within a step), or when the game has nothing by that name. <see cref="Vfx"/>'s
    /// calls take care of this themselves.</summary>
    public Guid Guid => _game is null ? _guid : VfxNames.Resolve(_game);

    /// <summary>The name given to <see cref="Game"/>, or null.</summary>
    public string? GameName => _game;

    /// <summary>True for <see cref="None"/>: no game name and an empty GUID.</summary>
    public bool IsNone => _game is null && _guid == Guid.Empty;

    /// <summary>One of the game's VFX by name. VFX have no names of their own, so a name is what uses it: a template that carries it
    /// (<c>Explosion_Player_Spell_Fireball_1</c>), or a sequence that plays it (its first VFX event). Also takes a GUID's text.
    /// The constants the local catalog generates (<c>GameVfx.*</c>) are GUIDs, for <see cref="Of(Guid)"/>.</summary>
    public static VfxId Game(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return Guid.TryParse(name, out var g) ? new VfxId(g) : new VfxId(name);
    }

    /// <summary>Any VFX by GUID.</summary>
    public static VfxId Of(Guid guid) => new(guid);

    /// <summary>Any VFX by GUID text.</summary>
    public static VfxId Of(string guid) => new(Guid.Parse(guid));

    /// <summary>The calling mod's VFX <paramref name="name"/>: <c>UUIDv5(&lt;mod&gt;:vfx:&lt;name&gt;)</c>, the rule of every block id.</summary>
    public static VfxId Named(ModContext mod, string name)
    {
        ArgumentNullException.ThrowIfNull(mod);
        return Named(mod.Info.Id, name);
    }

    /// <summary>A VFX of the mod <paramref name="modId"/>, whether or not that mod is here. Unknown to the game means it is ignored.
    /// Since 0.2.0-dev.32.37 the id is also known as a Kiln VFX: <see cref="Vfx.Layout"/> answers its parameters.</summary>
    public static VfxId Named(string modId, string name)
    {
        var g = Derive(modId, "vfx", name);
        VfxLayouts.NoteKiln(g, modId, name);
        return new(g);
    }

    /// <summary>The game name given to <see cref="Game"/>, or the GUID's text.</summary>
    public override string ToString() => _game ?? _guid.ToString();

    private static Guid Derive(string mod, string kind, string name)
    {
        Span<byte> ns = stackalloc byte[16];
        new Guid("6f6d2a44-53c1-5c52-9d51-0a3c6e1f2b77").TryWriteBytes(ns, bigEndian: true, out _);  // as Kiln.Blocks' BlockIds, Kiln.Quests' NativeIds
        var text = Encoding.UTF8.GetBytes($"{mod}:{kind}:{name}");
        var all = new byte[16 + text.Length];
        ns.CopyTo(all);
        text.CopyTo(all, 16);
        var h = SHA1.HashData(all);
        h[6] = (byte)((h[6] & 0x0f) | 0x50);
        h[8] = (byte)((h[8] & 0x3f) | 0x80);
        return new Guid(h.AsSpan(0, 16), bigEndian: true);
    }
}

/// <summary>A running (or finished) VFX. Kiln's id: never reused, safe to keep.</summary>
/// <param name="Value">The handle's number; 0 is <see cref="None"/>. The top bit marks a server-side handle (<see cref="IsRemote"/>).</param>
public readonly record struct VfxHandle(uint Value)
{
    /// <summary>No VFX: the default value, what a play that did not start returns.</summary>
    public static readonly VfxHandle None = default;
    /// <summary>True for <see cref="None"/>.</summary>
    public bool IsNone => Value == 0;

    /// <summary>A server-side handle (the VFX was relayed to Kiln clients): it can be stopped, set and moved, and since 1.0 read back
    /// as the server sent it (<see cref="Vfx.Info"/>, <see cref="Vfx.State"/>, <see cref="Vfx.TryGet(VfxHandle,string,out float)"/>);
    /// no game instance of it exists here.</summary>
    public bool IsRemote => (Value & VfxCore.RemoteBit) != 0;

    /// <summary><c>#n</c>, or <c>remote#n</c> for a server-side handle.</summary>
    public override string ToString() => IsRemote ? $"remote#{Value & ~VfxCore.RemoteBit}" : $"#{Value}";
}

/// <summary>The game's attachment slots (keen::AttachmentSlot). A body that has no bone for a slot plays the effect nowhere.
/// The game maps each slot to a joint of the body's skeleton through its animation graph, so which joint a slot is differs per body.
/// Numbers are stable Kiln identifiers; since 0.2.0-dev.32.15 the game value is resolved by name before client playback.</summary>
// kiln-game-value: not a game value: stable Kiln slot/relay ids; VfxSlots resolves AttachmentSlot by name before native play
public enum Slot : byte
{
    /// <summary>The body's root. The default of <see cref="Vfx.PlayOn"/>.</summary>
    Root = 0,
    /// <summary>The head.</summary>
    Head = 1,
    /// <summary>The chest.</summary>
    Chest = 2,
    /// <summary>The pelvis.</summary>
    Pelvis = 3,
    /// <summary>The left foot.</summary>
    FootL = 4,
    /// <summary>The right foot.</summary>
    FootR = 5,
    /// <summary>The game's second left foot slot, the left one of the <c>FootRL</c> / <c>FootRR</c> pair.</summary>
    FootRL = 6,
    /// <summary>The game's second right foot slot, the right one of the <c>FootRL</c> / <c>FootRR</c> pair.</summary>
    FootRR = 7,
    /// <summary>The right hand.</summary>
    HandR = 8,
    /// <summary>The left hand.</summary>
    HandL = 9,
    /// <summary>The right knee.</summary>
    KneeR = 10,
    /// <summary>The left knee.</summary>
    KneeL = 11,
    /// <summary>The left arm. It has no right counterpart.</summary>
    ArmL = 12,
    /// <summary>The game's <c>Block</c> slot (a joint of the player's skeleton).</summary>
    Block = 13,
    /// <summary>The right palm.</summary>
    HandPalmR = 14,
    /// <summary>The left palm.</summary>
    HandPalmL = 15,
    /// <summary>One of the game's 20 generic slots (<c>Generic00</c>). Which joint, if any, it is depends on the body.</summary>
    Generic00 = 16,
    /// <summary>One of the game's 20 generic slots (<c>Generic01</c>). Which joint, if any, it is depends on the body.</summary>
    Generic01 = 17,
    /// <summary>One of the game's 20 generic slots (<c>Generic02</c>). Which joint, if any, it is depends on the body.</summary>
    Generic02 = 18,
    /// <summary>One of the game's 20 generic slots (<c>Generic03</c>). Which joint, if any, it is depends on the body.</summary>
    Generic03 = 19,
    /// <summary>One of the game's 20 generic slots (<c>Generic04</c>). Which joint, if any, it is depends on the body.</summary>
    Generic04 = 20,
    /// <summary>One of the game's 20 generic slots (<c>Generic05</c>). Which joint, if any, it is depends on the body.</summary>
    Generic05 = 21,
    /// <summary>One of the game's 20 generic slots (<c>Generic06</c>). Which joint, if any, it is depends on the body.</summary>
    Generic06 = 22,
    /// <summary>One of the game's 20 generic slots (<c>Generic07</c>). Which joint, if any, it is depends on the body.</summary>
    Generic07 = 23,
    /// <summary>One of the game's 20 generic slots (<c>Generic08</c>). Which joint, if any, it is depends on the body.</summary>
    Generic08 = 24,
    /// <summary>One of the game's 20 generic slots (<c>Generic09</c>). Which joint, if any, it is depends on the body.</summary>
    Generic09 = 25,
    /// <summary>One of the game's 20 generic slots (<c>Generic10</c>). Which joint, if any, it is depends on the body.</summary>
    Generic10 = 26,
    /// <summary>One of the game's 20 generic slots (<c>Generic11</c>). Which joint, if any, it is depends on the body.</summary>
    Generic11 = 27,
    /// <summary>One of the game's 20 generic slots (<c>Generic12</c>). Which joint, if any, it is depends on the body.</summary>
    Generic12 = 28,
    /// <summary>One of the game's 20 generic slots (<c>Generic13</c>). Which joint, if any, it is depends on the body.</summary>
    Generic13 = 29,
    /// <summary>One of the game's 20 generic slots (<c>Generic14</c>). Which joint, if any, it is depends on the body.</summary>
    Generic14 = 30,
    /// <summary>One of the game's 20 generic slots (<c>Generic15</c>). Which joint, if any, it is depends on the body.</summary>
    Generic15 = 31,
    /// <summary>One of the game's 20 generic slots (<c>Generic16</c>). Which joint, if any, it is depends on the body.</summary>
    Generic16 = 32,
    /// <summary>One of the game's 20 generic slots (<c>Generic17</c>). Which joint, if any, it is depends on the body.</summary>
    Generic17 = 33,
    /// <summary>One of the game's 20 generic slots (<c>Generic18</c>). Which joint, if any, it is depends on the body.</summary>
    Generic18 = 34,
    /// <summary>One of the game's 20 generic slots (<c>Generic19</c>). Which joint, if any, it is depends on the body.</summary>
    Generic19 = 35,
}

/// <summary>Where an attached effect sits relative to its slot (keen::ecs::Offset). <paramref name="Local"/> is in the slot's own axes,
/// <paramref name="World"/> in world axes, both in metres. The default is none.</summary>
/// <param name="Local">Metres along the slot's own axes.</param>
/// <param name="World">Metres along the world's axes.</param>
/// <param name="Rotation">The offset's own rotation; null for none.</param>
public readonly record struct Offset(Vector3 Local = default, Vector3 World = default, Quaternion? Rotation = null);

/// <summary>Named parameters of an effect, set when it starts. A name or type the VFX does not have is ignored. Parameters are
/// the VFX's own: <c>radius</c>, <c>duration</c>, <c>color</c>, <c>speed</c>, <c>count</c>, <c>targetPosition</c> are common.
/// <see cref="Vfx.Layout"/> lists what a VFX takes. A name may also be its hash, <c>"#1a2b3c4d"</c>, for the game's parameters whose
/// names are not known (since 0.2.0-dev.32.37). <see cref="TryGet(string, out float)"/> and its overloads read back what was set
/// (since 0.2.0-dev.33.23). A plain value builder, not locked: any thread, one thread at a time.</summary>
/// <seealso cref="Has"/>
public sealed class VfxParams
{
    internal readonly List<VfxParam> Items = [];

    /// <summary>Adds a float parameter. Returns this, to chain.</summary>
    public VfxParams Set(string name, float value)
    {
        Items.Add(VfxParam.Of(name, value));
        return this;
    }

    /// <summary>Adds a vector parameter. Returns this, to chain.</summary>
    public VfxParams Set(string name, Vector3 value)
    {
        Items.Add(VfxParam.Of(name, value));
        return this;
    }

    /// <summary>Adds a colour parameter. Returns this, to chain.</summary>
    public VfxParams Set(string name, Color value)
    {
        Items.Add(VfxParam.Of(name, value));
        return this;
    }

    /// <summary>Adds an integer parameter. Returns this, to chain.</summary>
    public VfxParams Set(string name, int value)
    {
        Items.Add(VfxParam.Of(name, value));
        return this;
    }

    /// <summary>Adds a true-or-false parameter. Returns this, to chain. Since 0.2.0-dev.32.37.</summary>
    public VfxParams Set(string name, bool value)
    {
        Items.Add(VfxParam.Of(name, value));
        return this;
    }

    /// <summary>Adds a two-number parameter (most often a min and a max). Returns this, to chain. Since 0.2.0-dev.32.37.</summary>
    public VfxParams Set(string name, Vector2 value)
    {
        Items.Add(VfxParam.Of(name, value));
        return this;
    }

    /// <summary>Adds a four-number parameter. Returns this, to chain. Since 0.2.0-dev.32.37.</summary>
    public VfxParams Set(string name, Vector4 value)
    {
        Items.Add(VfxParam.Of(name, value));
        return this;
    }

    /// <summary>Adds a rotation parameter. Returns this, to chain. Since 0.2.0-dev.32.37.</summary>
    public VfxParams Set(string name, Quaternion value)
    {
        Items.Add(VfxParam.Of(name, value));
        return this;
    }

    /// <summary>How many values are set.</summary>
    public int Count => Items.Count;

    // ---- reading back what Set wrote (since 0.2.0-dev.33.23) ----

    /// <summary>Whether a value is set under <paramref name="name"/> (or its <c>"#1a2b3c4d"</c> hash, which is the same
    /// parameter). Since 0.2.0-dev.33.23.</summary>
    public bool Has(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var hash = VfxParam.Fnv1a(name);
        return Items.Exists(p => p.Hash == hash);
    }

    /// <summary>The float <see cref="Set(string, float)"/> set under <paramref name="name"/>: the last one when it was set
    /// more than once. False when nothing is set under it, or its last value is of another type (an <c>int</c> one is read
    /// with <see cref="TryGet(string, out int)"/>). Since 0.2.0-dev.33.23.</summary>
    public bool TryGet(string name, out float value)
    {
        var b = Last(name, VfxLayouts.TypeFloat, 4);
        value = b is null ? 0 : BitConverter.ToSingle(b);
        return b != null;
    }

    /// <summary>The vector <see cref="Set(string, Vector3)"/> set under <paramref name="name"/> (the last one); false as
    /// <see cref="TryGet(string, out float)"/>. Since 0.2.0-dev.33.23.</summary>
    public bool TryGet(string name, out Vector3 value)
    {
        var b = Last(name, VfxLayouts.TypeFloat3, 12);
        value = b is null ? default : new Vector3(F(b, 0), F(b, 1), F(b, 2));
        return b != null;
    }

    /// <summary>The colour <see cref="Set(string, Color)"/> set under <paramref name="name"/> (the last one); false as
    /// <see cref="TryGet(string, out float)"/>. Since 0.2.0-dev.33.23.</summary>
    public bool TryGet(string name, out Color value)
    {
        var b = Last(name, VfxLayouts.TypeColor, 4);
        value = b is null ? default : new Color(b[0], b[1], b[2], b[3]);
        return b != null;
    }

    /// <summary>The integer <see cref="Set(string, int)"/> set under <paramref name="name"/> (the last one); false as
    /// <see cref="TryGet(string, out float)"/>. Since 0.2.0-dev.33.23.</summary>
    public bool TryGet(string name, out int value)
    {
        var b = Last(name, VfxLayouts.TypeUInt, 4);
        value = b is null ? 0 : BitConverter.ToInt32(b);
        return b != null;
    }

    /// <summary>The true-or-false value <see cref="Set(string, bool)"/> set under <paramref name="name"/> (the last one);
    /// false as <see cref="TryGet(string, out float)"/>. Since 0.2.0-dev.33.23.</summary>
    public bool TryGet(string name, out bool value)
    {
        var b = Last(name, VfxLayouts.TypeBool, 4);
        value = b is not null && BitConverter.ToInt32(b) != 0;
        return b != null;
    }

    /// <summary>The two numbers <see cref="Set(string, Vector2)"/> set under <paramref name="name"/> (the last one); false
    /// as <see cref="TryGet(string, out float)"/>. Since 0.2.0-dev.33.23.</summary>
    public bool TryGet(string name, out Vector2 value)
    {
        var b = Last(name, VfxLayouts.TypeFloat2, 8);
        value = b is null ? default : new Vector2(F(b, 0), F(b, 1));
        return b != null;
    }

    /// <summary>The four numbers <see cref="Set(string, Vector4)"/> set under <paramref name="name"/> (the last one); false
    /// as <see cref="TryGet(string, out float)"/>. Since 0.2.0-dev.33.23.</summary>
    public bool TryGet(string name, out Vector4 value)
    {
        var b = Last(name, VfxLayouts.TypeFloat4, 16);
        value = b is null ? default : new Vector4(F(b, 0), F(b, 1), F(b, 2), F(b, 3));
        return b != null;
    }

    /// <summary>The rotation <see cref="Set(string, Quaternion)"/> set under <paramref name="name"/> (the last one); false
    /// as <see cref="TryGet(string, out float)"/>. Since 0.2.0-dev.33.23.</summary>
    public bool TryGet(string name, out Quaternion value)
    {
        var b = Last(name, VfxLayouts.TypeQuaternion, 16);
        value = b is null ? default : new Quaternion(F(b, 0), F(b, 1), F(b, 2), F(b, 3));
        return b != null;
    }

    // the bytes of the last value set under the name, when it is of this type; null otherwise
    private byte[]? Last(string name, uint type, int length)
    {
        ArgumentNullException.ThrowIfNull(name);
        var hash = VfxParam.Fnv1a(name);
        for (var i = Items.Count - 1; i >= 0; i--)
            if (Items[i].Hash == hash) return Items[i].Type == type && Items[i].Data.Length == length ? Items[i].Data : null;
        return null;
    }

    private static float F(byte[] b, int i) => BitConverter.ToSingle(b, i * 4);
}

/// <summary>One parameter as the game takes it: FNV-1a of the name, keen::DsTypeId, the bytes.</summary>
internal readonly record struct VfxParam(uint Hash, uint Type, byte[] Data)
{
    // DsTypeIds in the game's VFX data and setters (docs/re/vfx.md 2.6; VfxLayouts has them all). A wrong one is ignored by the game.
    // A whole number goes as the game's unsigned type, as its `count` is (and as Kiln sent it before 0.2.0-dev.32.37); VfxLayout.Block also fits it to a signed one.
    private const uint TypeFloat = VfxLayouts.TypeFloat, TypeFloat3 = VfxLayouts.TypeFloat3, TypeColor = VfxLayouts.TypeColor, TypeInt = VfxLayouts.TypeUInt;

    /// <summary>The name as given, for messages (not sent).</summary>
    public string Name { get; init; } = "";

    public static VfxParam Of(string name, float v) => new(Fnv1a(name), TypeFloat, BitConverter.GetBytes(v)) { Name = name };

    public static VfxParam Of(string name, Vector3 v) => Floats(name, TypeFloat3, v.X, v.Y, v.Z);

    public static VfxParam Of(string name, Vector2 v) => Floats(name, VfxLayouts.TypeFloat2, v.X, v.Y);

    public static VfxParam Of(string name, Vector4 v) => Floats(name, VfxLayouts.TypeFloat4, v.X, v.Y, v.Z, v.W);

    public static VfxParam Of(string name, Quaternion v) => Floats(name, VfxLayouts.TypeQuaternion, v.X, v.Y, v.Z, v.W);

    public static VfxParam Of(string name, Color v) => new(Fnv1a(name), TypeColor, [v.R, v.G, v.B, v.A]) { Name = name };

    public static VfxParam Of(string name, int v) => new(Fnv1a(name), TypeInt, BitConverter.GetBytes(v)) { Name = name };

    public static VfxParam Of(string name, bool v) => new(Fnv1a(name), VfxLayouts.TypeBool, BitConverter.GetBytes(v ? 1 : 0)) { Name = name };

    private static VfxParam Floats(string name, uint type, params float[] f)
    {
        var b = new byte[f.Length * 4];
        for (var i = 0; i < f.Length; i++) BitConverter.TryWriteBytes(b.AsSpan(i * 4), f[i]);
        return new(Fnv1a(name), type, b) { Name = name };
    }

    /// <summary>FNV-1a of the name, as the game hashes it; <c>"#1a2b3c4d"</c> is that hash already.</summary>
    public static uint Fnv1a(string s)
    {
        if (s.Length == 9 && s[0] == '#' && uint.TryParse(s.AsSpan(1), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var given))
            return given;
        var h = 0x811c9dc5u;
        foreach (var b in Encoding.UTF8.GetBytes(s)) h = (h ^ b) * 0x01000193u;
        return h;
    }
}

/// <summary>Where a VFX stands.</summary>
public enum VfxState
{
    /// <summary>Unknown or expired handle (finished handles are kept for at least 60 s).</summary>
    None = 0,
    /// <summary>Queued: starts inside the game's next FxController update.</summary>
    Pending = 1,
    /// <summary>The game's FxController holds it. The first play of a VFX can still be loading its pipelines and shows late.</summary>
    Playing = 2,
    /// <summary>Ended (see <see cref="VfxInfo.Reason"/>).</summary>
    Stopped = 3,
    /// <summary>Never started (see <see cref="VfxInfo.Reason"/>).</summary>
    Failed = 4,
}

/// <summary>Why a VFX is <see cref="VfxState.Stopped"/> or <see cref="VfxState.Failed"/>.</summary>
public enum VfxEndReason
{
    /// <summary>No reason: the VFX has not ended.</summary>
    None = 0,
    /// <summary>The FxController dropped it: its lifetime ran out and the instance went.</summary>
    Finished = 1,
    /// <summary>It was stopped: <see cref="Vfx.Stop"/>, <see cref="Vfx.StopAll"/>, or its mod unloading.</summary>
    Stopped = 2,
    /// <summary><see cref="Vfx.PlayOn"/>: the entity is not in the client world (any more).</summary>
    EntityGone = 3,
    /// <summary>The game has no VFX with that GUID: ignored.</summary>
    UnknownVfx = 4,
    /// <summary>The FxController gave no handle (its pool is full).</summary>
    StartFailed = 5,
    /// <summary>Waited 10 s for an FxController update: there is no client world, or the VFX system isn't ready.</summary>
    TimedOut = 6,
    /// <summary>The client world ended. A relayed handle (since 1.0): the hosted server world it played in closed.</summary>
    WorldEnded = 7,
    /// <summary>A game call faulted: kiln.vfx plays nothing more this session.</summary>
    Fault = 8,
    /// <summary>Refused on purpose by a test flag (<c>VfxTestSeams</c>) for a GUID the game knows.</summary>
    Refused = 9,
    /// <summary>No instance after 5 s: the body has no such slot, or the game's instance pool is full.</summary>
    NoInstance = 10,
}

/// <summary>What <see cref="Vfx.Move"/> did with a request (since 0.2.0-dev.32.12).</summary>
public enum VfxMoveResult
{
    /// <summary>Taken: an effect that has not started yet starts at the new place; a playing one moves there at the game's
    /// next update of its effects, and stays there.</summary>
    Moved = 0,
    /// <summary>Server side: sent to the Kiln clients, and moved on this host's own client. A client that does not play this
    /// effect, or has a Kiln older than 0.2.0-dev.32.12, leaves it where it is.</summary>
    Sent = 1,
    /// <summary>No such effect here, or it has ended or been stopped: there is nothing to move.</summary>
    NotFound = 2,
    /// <summary>The effect was played on an entity (<see cref="Vfx.PlayOn"/>) and follows it; it is not moved. A relayed
    /// <see cref="Vfx.PlayOn"/> that played at its position instead (<see cref="VfxInfo.Unmatched"/>) can move.</summary>
    Attached = 3,
    /// <summary>The position is not finite or outside signed 32.32 metres, or the rotation is not a usable quaternion
    /// (not finite, or of length 0).</summary>
    Invalid = 4,
    /// <summary>Effects cannot be moved here: this game build has no move (capability <c>vfx.move</c>), kiln.vfx is older
    /// than 0.2.0-dev.32.12 or missing, or on the server side the relay channel is not open (<see cref="Vfx.MoveAvailable"/>).</summary>
    Unavailable = 5,
}

/// <summary>Details of a VFX. Client: kiln.vfx's handle. Server (since 1.0, a relayed handle, <see cref="VfxHandle.IsRemote"/>):
/// what the server sent: the play, the last move, how it ended; the game's side of it (<paramref name="FxHandle"/>,
/// <paramref name="Instance"/>, <paramref name="Thread"/>, <paramref name="Attached"/>, <paramref name="Unmatched"/>,
/// <paramref name="StartDelay"/>) is each client's own and reads 0, false or null there.</summary>
/// <param name="Handle">The handle asked about.</param>
/// <param name="State">Where it stands.</param>
/// <param name="Reason">Why it ended or never started; <see cref="VfxEndReason.None"/> while it has not ended.</param>
/// <param name="FxHandle">The game's FxController handle for it; 0 for none.</param>
/// <param name="Instance">The game's VFX instance behind it; 0 for none yet (for example an attachment that is not resolved yet).</param>
/// <param name="Thread">The id of the thread that made the game call.</param>
/// <param name="Entity">The entity it was played on (<see cref="Vfx.PlayOn"/>); <see cref="EntityId.None"/> for a play at a position.</param>
/// <param name="Attached">A <see cref="Vfx.PlayOn"/> took effect: the effect is attached to the entity.</param>
/// <param name="Unmatched">The entity could not be verified near the position (a relayed <see cref="Vfx.PlayOn"/>): the effect played at <paramref name="Position"/> without attaching.</param>
/// <param name="StartDelay">Time from the request to the game's start of it; null until it started.</param>
/// <param name="Lifetime">The length the play settled on; <see cref="Vfx.UntilStopped"/> for a loop; null when it is not known (before it started;
/// on the server, a one-shot without a lifetime, whose length only the client's VFX knows).</param>
/// <param name="Position">The position it plays at: a play's, then the last <see cref="Vfx.Move"/>'s. On the server, a relayed
/// <see cref="Vfx.PlayOn"/>'s is the entity's at the play (the effect follows the entity).</param>
public sealed record VfxInfo(
    VfxHandle Handle, VfxState State, VfxEndReason Reason, uint FxHandle, uint Instance, int Thread, EntityId Entity, bool Attached, bool Unmatched,
    TimeSpan? StartDelay, TimeSpan? Lifetime, WorldPosition Position)
{
    /// <summary>The rotation given to <see cref="Vfx.PlayAt"/>, then to the last <see cref="Vfx.Move"/> that gave one, exactly as
    /// given (the game plays it normalized); null when none was given, and for a <see cref="Vfx.PlayOn"/>. Since 1.0.</summary>
    /// <seealso cref="Vfx.PlayAt"/>
    /// <seealso cref="Vfx.Move"/>
    public Quaternion? Rotation { get; init; }

    /// <summary>The scale given to <see cref="Vfx.PlayAt"/>, exactly as given (the game plays 0 or less as 1); 1 for
    /// <see cref="Vfx.PlayFor"/>; null for a <see cref="Vfx.PlayOn"/>, which takes none. <see cref="Vfx.Move"/> keeps it.
    /// Since 1.0.</summary>
    /// <seealso cref="Vfx.PlayAt"/>
    public float? Scale { get; init; }

    /// <summary>The slot given to <see cref="Vfx.PlayOn"/>; null for a play at a position. Since 1.0.</summary>
    /// <seealso cref="Vfx.PlayOn"/>
    public Slot? Slot { get; init; }

    /// <summary>The offset given to <see cref="Vfx.PlayOn"/>, exactly as given (its rotation null when none was given); null for a
    /// play at a position. Since 1.0.</summary>
    /// <seealso cref="Vfx.PlayOn"/>
    public Offset? Offset { get; init; }
}

/// <summary>kiln.vfx's state. On a dedicated server <see cref="Native"/> is false and only the relay's numbers count.</summary>
/// <param name="Available">The same as <see cref="Vfx.Available"/>.</param>
/// <param name="Native">kiln.vfx is in this process (a client).</param>
/// <param name="Guard">The guard is hooked and its map layout checked out.</param>
/// <param name="Controller">An FxController update ran and no world has ended since.</param>
/// <param name="SystemReady">The game's VFX system has entries in its map.</param>
/// <param name="Simulated">A simulated game (labs and tests only).</param>
/// <param name="Registered">How many VFX are in the game's map.</param>
/// <param name="MapCapacity">The capacity of the game's VFX map.</param>
/// <param name="Thread">The thread of the FxController update; 0 when not seen yet.</param>
/// <param name="Live">Kiln's handles that are pending or playing.</param>
/// <param name="Played">Kiln's plays that reached the FxController.</param>
/// <param name="Failed">Kiln's plays that never started.</param>
/// <param name="Refused">Requests the guard refused: ones that would have aborted the game.</param>
/// <param name="Updates">FxController updates seen.</param>
/// <param name="Relay">The relay channel <c>kiln:vfx</c> is open.</param>
/// <param name="RelaySent">Relay messages this process has sent.</param>
/// <param name="RelayReceived">Relay messages this process has received.</param>
public sealed record VfxStatus(
    bool Available, bool Native, bool Guard, bool Controller, bool SystemReady, bool Simulated, uint Registered, uint MapCapacity, int Thread,
    uint Live, ulong Played, ulong Failed, ulong Refused, ulong Updates, bool Relay, long RelaySent, long RelayReceived);

/// <summary>
/// Play any VFX from code, at a position or attached to an entity's slot.
/// </summary>
/// <remarks>
/// <para><b>Client</b> (the game client, any thread): the call returns a handle at once; the game is called inside its next
/// FxController update. An unknown GUID is ignored with a log line: the guard around the game's own path means no VFX GUID can abort the
/// client.</para>
/// <para><b>Server</b> (dedicated server, or code on a hosting client's server-world tick thread): <see cref="PlayAt"/>,
/// <see cref="PlayOn"/>, <see cref="PlayFor"/>, <see cref="Stop"/> and <see cref="Set(VfxHandle,string,float)"/> are relayed to Kiln clients
/// on the channel <c>kiln:vfx</c> (vanilla clients see nothing new); a host's own client plays them directly. The handle is
/// <see cref="VfxHandle.IsRemote"/>. Prefer data for what every player must see: an effect started by a replicated entity, sequence or
/// buff also reaches joiners and vanilla clients. One relayed play reaches later players too (since 1.0): an effect of a VFX block with decals,
/// which the server sends to a Kiln client that joins or comes in range while it lasts.</para>
/// <para><b>How long.</b> The game has no "finished" signal. A one-shot (<c>lifetime</c> null on PlayAt) is stopped after the length of the
/// effect: for a VFX block, its delay, duration and longest particle life; otherwise what its resource gives (the larger of its kill time and
/// its duration + lifetime parameters, 10 s if it says nothing, 1 to 60 s). After a stop the
/// instance stays for its kill time at most (10 s for almost every game VFX), then goes whatever is alive. Pass
/// <see cref="UntilStopped"/> to keep a loop going. A mod's VFX stop when it unloads.</para>
/// </remarks>
public static unsafe partial class Vfx
{
    /// <summary>As a lifetime: runs until <see cref="Stop"/>.</summary>
    public static readonly TimeSpan UntilStopped = Timeout.InfiniteTimeSpan;

    /// <summary>Client: kiln.vfx can reach the game on this build (capabilities <c>kiln.vfx</c>, <c>vfx.play</c>). Server: a Kiln client
    /// has the relay channel (otherwise nobody would see anything; capability <c>vfx.relay</c>, which <see cref="Capabilities.Why"/>
    /// explains). False: calls return <see cref="VfxHandle.None"/> or relay to nobody.</summary>
    public static bool Available => VfxCore.ServerSide ? VfxRelay.HasListeners : VfxCore.LocalAvailable;

    /// <summary>Plays <paramref name="vfx"/> at <paramref name="at"/>. Server: relayed to Kiln clients within
    /// <paramref name="radius"/> metres (0 = 120, negative = every Kiln client).</summary>
    /// <remarks>A late call (code of a mod that already unloaded: its thread, a timer, an await that resumed after the unload; logged
    /// once) plays nothing, here or on a client, and answers <see cref="VfxHandle.None"/>: no unload would stop it any more.</remarks>
    /// <seealso cref="TryGet(VfxHandle,string,out float)"/>
    /// <seealso cref="VfxInfo.Rotation"/>
    /// <seealso cref="VfxInfo.Scale"/>
    public static VfxHandle PlayAt(VfxId vfx, WorldPosition at, Quaternion? rotation = null, float scale = 1f, VfxParams? parameters = null,
        TimeSpan? lifetime = null, float radius = 0)
    {
        var ns = VfxCore.LifetimeNs(lifetime, loopByDefault: false);
        if (VfxCore.ServerSide)
            return VfxCore.Resolve(vfx, out var g)
                ? VfxRelay.Play(VfxRelay.KindAt, g, at, rotation, scale, EntityId.None, Slot.Root, default, ns, parameters, radius, EntityId.None)
                : VfxHandle.None;
        return VfxCore.PlayLocal(vfx, VfxNative.At, at, rotation, scale, EntityId.None, Slot.Root, default, ns, parameters, "Vfx.PlayAt");
    }

    /// <summary>Attaches <paramref name="vfx"/> to <paramref name="entity"/> at <paramref name="slot"/>. It moves with the entity and ends
    /// with it; without a <paramref name="lifetime"/> it runs until <see cref="Stop"/>. Client: a client-world entity (on a host the ids equal
    /// the server's, and since 1.0 an effect on an entity the host's own game doesn't have yet waits for it, one second at most). Server: relayed with the entity's id and position; a client attaches to its entity of that id when it stands within
    /// 10 m of the position, else plays at the position (ids aren't proven to match on a joined client). Since 0.2.0-dev.33.31, on a body
    /// moving at 20 m/s or more: the 10 m grow by half a second of its travel; with no <paramref name="radius"/> the effect also goes to
    /// the clients it reaches within four seconds; and one that lasts is attached or not played, never left where the body was.</summary>
    /// <remarks>A late call (code of a mod that already unloaded: its thread, a timer, an await that resumed after the unload; logged
    /// once) plays nothing, here or on a client, and answers <see cref="VfxHandle.None"/>: no unload would stop it any more.</remarks>
    /// <seealso cref="TryGet(VfxHandle,string,out float)"/>
    /// <seealso cref="VfxInfo.Slot"/>
    /// <seealso cref="VfxInfo.Offset"/>
    public static VfxHandle PlayOn(VfxId vfx, EntityId entity, Slot slot = Slot.Root, Offset offset = default, VfxParams? parameters = null,
        TimeSpan? lifetime = null, float radius = 0)
    {
        if (entity.IsNone) throw new ArgumentException("no entity", nameof(entity));
        var ns = VfxCore.LifetimeNs(lifetime, loopByDefault: true);
        if (VfxCore.ServerSide)
        {
            if (!VfxCore.Resolve(vfx, out var g)) return VfxHandle.None;
            Services.RequireTickThread("Vfx.PlayOn (server)");
            var at = World.Transform(entity)?.Position ?? throw new ArgumentException($"entity {entity} has no position", nameof(entity));
            return VfxRelay.Play(VfxRelay.KindOn, g, at, null, 1f, entity, slot, offset, ns, parameters, radius, EntityId.None);
        }
        return VfxCore.PlayLocal(vfx, VfxNative.On, default, null, 1f, entity, slot, offset, ns, parameters, "Vfx.PlayOn");
    }

    /// <summary>Server: plays <paramref name="vfx"/> at <paramref name="at"/> for one player (their Kiln client). Client: plays only when
    /// <paramref name="player"/> is the local player.</summary>
    /// <remarks>A late call (code of a mod that already unloaded: its thread, a timer, an await that resumed after the unload; logged
    /// once) plays nothing, here or on a client, and answers <see cref="VfxHandle.None"/>: no unload would stop it any more.</remarks>
    /// <seealso cref="TryGet(VfxHandle,string,out float)"/>
    public static VfxHandle PlayFor(EntityId player, VfxId vfx, WorldPosition at, VfxParams? parameters = null, TimeSpan? lifetime = null)
    {
        var ns = VfxCore.LifetimeNs(lifetime, loopByDefault: false);
        if (VfxCore.ServerSide)
            return VfxCore.Resolve(vfx, out var g)
                ? VfxRelay.Play(VfxRelay.KindFor, g, at, null, 1f, EntityId.None, Slot.Root, default, ns, parameters, 0, player)
                : VfxHandle.None;
        return player == Client.LocalPlayer
            ? VfxCore.PlayLocal(vfx, VfxNative.At, at, null, 1f, EntityId.None, Slot.Root, default, ns, parameters, "Vfx.PlayFor")
            : VfxHandle.None;
    }

    /// <summary>Stops a VFX (any thread on a client; tick thread for server handles). The game's stop: it goes at once when its kill time is
    /// 0, otherwise after that many seconds at most. <paramref name="immediate"/>: the instance is destroyed at the next update.</summary>
    public static void Stop(VfxHandle h, bool immediate = false)
    {
        if (h.IsNone) return;
        if (h.IsRemote)
        {
            VfxRelay.Stop(h, immediate);
            return;
        }
        var t = VfxNative.T;
        if (t != null) t->Stop(h.Value, immediate ? 1 : 0);
    }

    /// <summary>Sets a named parameter of a running VFX. A name or type the VFX does not have is ignored.</summary>
    /// <remarks><c>age</c>, the parameter of a Kiln VFX that says how far into its life an effect starts, is given with the play: set on a
    /// running effect it changes nothing and is logged once per mod (since 1.0).</remarks>
    /// <seealso cref="TryGet(VfxHandle,string,out float)"/>
    public static void Set(VfxHandle h, string parameter, float value) => VfxCore.Set(h, VfxParam.Of(parameter, value));

    /// <inheritdoc cref="Set(VfxHandle,string,float)"/>
    public static void Set(VfxHandle h, string parameter, Vector3 value) => VfxCore.Set(h, VfxParam.Of(parameter, value));

    /// <inheritdoc cref="Set(VfxHandle,string,float)"/>
    public static void Set(VfxHandle h, string parameter, Color value) => VfxCore.Set(h, VfxParam.Of(parameter, value));

    /// <inheritdoc cref="Set(VfxHandle,string,float)"/>
    public static void Set(VfxHandle h, string parameter, int value) => VfxCore.Set(h, VfxParam.Of(parameter, value));

    // ---- reading a parameter back (since 0.2.0-dev.33.28) ----

    /// <summary>The value a parameter of a VFX has now, in the terms <see cref="Set(VfxHandle,string,float)"/> and a play's
    /// <see cref="VfxParams"/> take: what the play's parameters or <see cref="Set(VfxHandle,string,float)"/> gave it, else the VFX's
    /// default. <paramref name="parameter"/> is the name or its <c>"#1a2b3c4d"</c> hash, as for <see cref="VfxParams"/>. A
    /// parameter given at the play in any of <see cref="VfxParams"/>' eight types reads back in the same type. Since 0.2.0-dev.33.28.
    /// <para><b>Client.</b> kiln.vfx keeps its own copy of the 64-byte block each effect it played plays with, and only Kiln
    /// writes that block after the start, so the value is exact: the block the effect started with (the play's values over the
    /// VFX's defaults), then each value set since that the VFX takes. A new instance the game makes of the effect after an
    /// earlier one (from the code: a start it retries; not seen in a client yet) gets those values again. While the effect is
    /// pending (<see cref="VfxState.Pending"/>, before the game's next update of its effects): the last value set under that
    /// name and type; false for anything not set yet, as the VFX's defaults and the names it has are known only once it
    /// started. <c>age</c> of a Kiln VFX is not the value given: it reads how far into its life the effect is now, the age it started
    /// with plus the time since.</para>
    /// <para><b>Server</b> (a relayed handle, <see cref="VfxHandle.IsRemote"/>): the last value the server gave under that name, at
    /// the play or with <see cref="Set(VfxHandle,string,float)"/>, while it can know the effect plays: until <see cref="Stop"/> or its
    /// mod unloading for one that runs until stopped, for its lifetime when the play gave one, and for 60 s at most otherwise (the
    /// server can't know the effect's own length; a one-shot of the game's runs 1 to 60 s; an effect of a VFX block with decals is
    /// the exception, whose length it knows). <c>age</c> of a Kiln VFX reads the age it has now here too: what the play gave plus the
    /// time since. The server keeps at least the 16,384
    /// newest effects it relayed (32,768 at most). It has no VFX: it does not know the defaults, and does not check the name
    /// against the VFX.</para>
    /// <para>False for a name or type the VFX does not have (where <see cref="Set(VfxHandle,string,float)"/> is ignored),
    /// <see cref="VfxHandle.None"/>, an unknown or expired handle, an effect that has ended or been stopped (from the stop on, as
    /// <see cref="State"/> reads it), where kiln.vfx is not here or older or cannot read the VFX's parameters on this game build,
    /// and for a late call of a mod that has unloaded. Any thread; throws only for a null <paramref name="parameter"/>.</para></summary>
    /// <seealso cref="Set(VfxHandle,string,float)"/>
    /// <seealso cref="ParametersOf"/>
    /// <seealso cref="VfxParams.TryGet(string, out float)"/>
    [AnyThread]
    public static bool TryGet(VfxHandle h, string parameter, out float value)
    {
        Span<byte> b = stackalloc byte[4];
        var ok = VfxCore.TryRead(h, parameter, VfxLayouts.TypeFloat, b);
        value = ok ? BitConverter.ToSingle(b) : 0;
        return ok;
    }

    /// <inheritdoc cref="TryGet(VfxHandle,string,out float)"/>
    [AnyThread]
    public static bool TryGet(VfxHandle h, string parameter, out Vector3 value)
    {
        Span<byte> b = stackalloc byte[12];
        var ok = VfxCore.TryRead(h, parameter, VfxLayouts.TypeFloat3, b);
        value = ok ? new Vector3(BitConverter.ToSingle(b), BitConverter.ToSingle(b[4..]), BitConverter.ToSingle(b[8..])) : default;
        return ok;
    }

    /// <inheritdoc cref="TryGet(VfxHandle,string,out float)"/>
    [AnyThread]
    public static bool TryGet(VfxHandle h, string parameter, out Color value)
    {
        Span<byte> b = stackalloc byte[4];
        var ok = VfxCore.TryRead(h, parameter, VfxLayouts.TypeColor, b);
        value = ok ? new Color(b[0], b[1], b[2], b[3]) : default;
        return ok;
    }

    /// <summary>The whole-number value of a parameter now: the VFX's unsigned one (what <see cref="Set(VfxHandle,string,int)"/>
    /// writes), else a signed one of that name. Otherwise as <see cref="TryGet(VfxHandle,string,out float)"/>. Since 0.2.0-dev.33.28.</summary>
    /// <seealso cref="Set(VfxHandle,string,int)"/>
    [AnyThread]
    public static bool TryGet(VfxHandle h, string parameter, out int value)
    {
        Span<byte> b = stackalloc byte[4];
        var ok = VfxCore.TryRead(h, parameter, VfxLayouts.TypeUInt, b) || VfxCore.TryRead(h, parameter, VfxLayouts.TypeInt, b);
        value = ok ? BitConverter.ToInt32(b) : 0;
        return ok;
    }

    /// <inheritdoc cref="TryGet(VfxHandle,string,out float)"/>
    [AnyThread]
    public static bool TryGet(VfxHandle h, string parameter, out bool value)
    {
        Span<byte> b = stackalloc byte[4];
        var ok = VfxCore.TryRead(h, parameter, VfxLayouts.TypeBool, b);
        value = ok && BitConverter.ToInt32(b) != 0;
        return ok;
    }

    /// <inheritdoc cref="TryGet(VfxHandle,string,out float)"/>
    [AnyThread]
    public static bool TryGet(VfxHandle h, string parameter, out Vector2 value)
    {
        Span<byte> b = stackalloc byte[8];
        var ok = VfxCore.TryRead(h, parameter, VfxLayouts.TypeFloat2, b);
        value = ok ? new Vector2(BitConverter.ToSingle(b), BitConverter.ToSingle(b[4..])) : default;
        return ok;
    }

    /// <inheritdoc cref="TryGet(VfxHandle,string,out float)"/>
    [AnyThread]
    public static bool TryGet(VfxHandle h, string parameter, out Vector4 value)
    {
        Span<byte> b = stackalloc byte[16];
        var ok = VfxCore.TryRead(h, parameter, VfxLayouts.TypeFloat4, b);
        value = ok ? new Vector4(BitConverter.ToSingle(b), BitConverter.ToSingle(b[4..]), BitConverter.ToSingle(b[8..]), BitConverter.ToSingle(b[12..])) : default;
        return ok;
    }

    /// <inheritdoc cref="TryGet(VfxHandle,string,out float)"/>
    [AnyThread]
    public static bool TryGet(VfxHandle h, string parameter, out Quaternion value)
    {
        Span<byte> b = stackalloc byte[16];
        var ok = VfxCore.TryRead(h, parameter, VfxLayouts.TypeQuaternion, b);
        value = ok ? new Quaternion(BitConverter.ToSingle(b), BitConverter.ToSingle(b[4..]), BitConverter.ToSingle(b[8..]), BitConverter.ToSingle(b[12..])) : default;
        return ok;
    }

    /// <summary>The whole 16-word parameter block a VFX plays with now, as <see cref="VfxCarried.ParametersOf"/> gives an
    /// entity's: the copy <see cref="TryGet(VfxHandle,string,out float)"/> reads. Find a parameter in it with
    /// <see cref="Layout"/> (<see cref="VfxLayout.Find"/>, then <see cref="VfxParameterInfo.Offset"/>). Since 0.2.0-dev.33.28.
    /// <para>Null until the effect has started (<see cref="VfxState.Pending"/>), after it ended or was stopped, for
    /// <see cref="VfxHandle.None"/>, an unknown or expired handle and a server's (relayed) handle (the server has no
    /// instance), where kiln.vfx is not here or older or cannot read the VFX's parameters on this game build, and for a late
    /// call of a mod that has unloaded. A new array each call. Client; any thread.</para></summary>
    /// <seealso cref="TryGet(VfxHandle,string,out float)"/>
    [AnyThread]
    [ClientOnly]
    public static uint[]? ParametersOf(VfxHandle h)
    {
        if (h.IsNone || h.IsRemote || !VfxCore.ReadsFor("Vfx.ParametersOf")) return null;
        var get = VfxNative.GetBlockFn;
        if (get == null) return null;
        var words = new uint[VfxLayout.Words];
        fixed (uint* w = words) return get(h.Value, w) == VfxNative.Ok ? words : null;
    }

    /// <summary>True where <see cref="Move"/> can move effects: in a game client, when its kiln.vfx can (capability
    /// <c>vfx.move</c>, the game's own setter of a live effect's transform on this build); on the server side, while the
    /// relay reaches someone, as <see cref="Available"/>. Since 0.2.0-dev.32.12.</summary>
    public static bool MoveAvailable => VfxCore.ServerSide ? VfxRelay.HasListeners : VfxCore.LocalMoveAvailable;

    /// <summary>Moves an effect played at a position (<see cref="PlayAt"/>, <see cref="PlayFor"/>) to <paramref name="to"/>,
    /// turned to <paramref name="rotation"/> (null keeps its rotation; its scale stays), without restarting it: a light that
    /// follows a thrown torch, a marker that slides. An effect that has not started yet starts there; a playing one moves at
    /// the game's next update of its effects, with the game's own setter of a live effect's transform, and stays there (a new
    /// instance the game makes of it is moved too). Call it as often as the effect should move: once a frame for a smooth
    /// path. An effect played on an entity (<see cref="PlayOn"/>) follows that entity and answers
    /// <see cref="VfxMoveResult.Attached"/>. Client: any thread. Server: tick thread; sent to every Kiln client (a client
    /// that does not play the effect ignores it), answering <see cref="VfxMoveResult.Sent"/>. Check
    /// <see cref="MoveAvailable"/>. Since 0.2.0-dev.32.12.</summary>
    /// <returns>What happened; never throws for a refused move.</returns>
    /// <seealso cref="Info"/>
    /// <seealso cref="VfxInfo.Rotation"/>
    public static VfxMoveResult Move(VfxHandle h, WorldPosition to, Quaternion? rotation = null)
    {
        if (!VfxCore.UsableMovePosition(to)) return VfxMoveResult.Invalid;
        if (rotation is { } q && !VfxCore.UsableRotation(q)) return VfxMoveResult.Invalid;
        if (h.IsNone) return VfxMoveResult.NotFound;
        return h.IsRemote ? VfxRelay.Move(h, to, rotation) : VfxCore.MoveLocal(h, to, rotation);
    }

    /// <summary>Client: keeps the VFX loaded for the session while there is room for it, so its first real play does not start late
    /// (pipelines load in the background on first use); else it loads when it first plays. No effect on a server. A request kiln.vfx
    /// doesn't take (it can't reach the game, or 4,096 other VFX already wait for the game's VFX system) is dropped:
    /// <see cref="IsPreloaded"/> reads false for it.</summary>
    /// <seealso cref="IsPreloaded"/>
    public static void Preload(VfxId vfx)
    {
        var t = VfxNative.T;
        if (t == null) return;
        if (vfx.Guid == Guid.Empty && vfx.GameName is { } name)
        {
            VfxNames.WhenResolved(name, Send);
            return;
        }
        Send(vfx.Guid);

        void Send(Guid g)
        {
            if (g == Guid.Empty) return;
            Span<byte> b = stackalloc byte[16];
            g.TryWriteBytes(b);
            int rc;
            fixed (byte* p = b) rc = t->Preload(p);
            if (rc == VfxNative.Ok) VfxCore.Preloaded.TryAdd(g, 0);
        }
    }

    /// <summary>Client: <see cref="Preload"/> asked kiln.vfx to keep <paramref name="vfx"/> loaded in this session, and it took the request.
    /// Process-wide: kiln.vfx takes each VFX's preload once and never releases it (it has no owner), so this stays true after the
    /// mod that asked unloads, and answers for every mod. It says the request was taken, not that the VFX is loaded: one there is no
    /// room for loads when it first plays, and one the game doesn't have is ignored at the game's next update of its effects, as a
    /// play of it is (see <see cref="IsKnown"/>). False for a request kiln.vfx did not
    /// take (it could not reach the game, or 4,096 VFX already waited for the game's VFX system), on a server (no kiln.vfx), for a
    /// game name not resolved yet (a <see cref="Preload"/> of a name waits for it), and for a late call of a mod that has
    /// unloaded. Any thread. Since 1.0.</summary>
    /// <seealso cref="Preload"/>
    [AnyThread]
    public static bool IsPreloaded(VfxId vfx)
    {
        if (vfx.IsNone || VfxNative.T == null || !VfxCore.ReadsFor("Vfx.IsPreloaded")) return false;
        var g = vfx.Guid;
        return g != Guid.Empty && VfxCore.Preloaded.ContainsKey(g);
    }

    /// <summary>The handle's state. Client: kiln.vfx's. Server (since 1.0, a relayed handle): as the server knows it,
    /// <see cref="VfxState.Playing"/> until <see cref="Stop"/>, its mod unloading, its hosted world closing
    /// (<see cref="VfxEndReason.WorldEnded"/>) or its lifetime (60 s for a one-shot without one: the server has no VFX to ask its
    /// length), then <see cref="VfxState.Stopped"/> for 60 s (less when the server relayed so many effects that it holds more
    /// than 32,768: the ended ones go first), then <see cref="VfxState.None"/>; <see cref="VfxState.None"/> as well for a late call of a mod
    /// that has unloaded. Any thread.</summary>
    /// <seealso cref="Stop"/>
    [AnyThread]
    public static VfxState State(VfxHandle h)
    {
        if (h.IsRemote) return VfxCore.ReadsFor("Vfx.State") ? VfxRelay.StateOf(h.Value) : VfxState.None;
        var t = VfxNative.T;
        if (t == null || h.IsNone) return VfxState.None;
        return (VfxState)t->State(h.Value);
    }

    /// <summary>True while the VFX is queued or held by the FxController (false once it ended, after <see cref="Stop"/>, and for unknown
    /// handles). A server handle: while <see cref="State"/> says it plays (since 1.0; before, always false).</summary>
    [AnyThread]
    public static bool IsPlaying(VfxHandle h) => State(h) is VfxState.Pending or VfxState.Playing;

    /// <summary>Details of a handle, null when unknown. Client: kiln.vfx's, with what the play gave and the last move (since 1.0).
    /// Server (since 1.0, a relayed handle): what the server sent, as <see cref="State"/> knows it; null as well for a late call
    /// of a mod that has unloaded.</summary>
    /// <seealso cref="PlayAt"/>
    /// <seealso cref="PlayOn"/>
    /// <seealso cref="Move"/>
    [AnyThread]
    public static VfxInfo? Info(VfxHandle h)
    {
        if (h.IsRemote) return VfxCore.ReadsFor("Vfx.Info") ? VfxRelay.InfoOf(h) : null;
        var t = VfxNative.T;
        if (t == null || h.IsNone) return null;
        var i = new VfxNative.Info { Size = (uint)sizeof(VfxNative.Info) };
        if (t->GetInfo(h.Value, &i) != VfxNative.Ok) return null;
        var info = new VfxInfo(h, (VfxState)i.State, (VfxEndReason)i.Reason, i.FxHandle, i.Instance, (int)i.Thread, new EntityId(i.Entity), (i.Flags & 1) != 0, (i.Flags & 2) != 0,
            i.StartedMs != 0 ? TimeSpan.FromMilliseconds(i.StartedMs - i.QueuedMs) : null,
            i.LifetimeNs > 0 ? TimeSpan.FromTicks(i.LifetimeNs / 100) : i.LifetimeNs < 0 ? UntilStopped : null,
            i.Position.ToPosition());
        return i.Size >= sizeof(VfxNative.Info) ? VfxCore.WithGiven(info, &i) : info;
    }

    /// <summary>Stops every VFX the calling mod started (client).</summary>
    public static int StopAll(bool immediate = false)
    {
        var t = VfxNative.T;
        return t == null ? 0 : (int)t->StopOwner(Services.CallerOwner, immediate ? 1 : 0);
    }

    /// <summary>Client: the game has this VFX registered. False for an unknown one and when the VFX system isn't known yet
    /// (see <see cref="VfxStatus.SystemReady"/>).</summary>
    public static bool IsKnown(VfxId vfx)
    {
        var t = VfxNative.T;
        if (t == null || vfx.IsNone) return false;
        var g = vfx.Guid;
        if (g == Guid.Empty) return false;
        Span<byte> b = stackalloc byte[16];
        g.TryWriteBytes(b);
        fixed (byte* p = b) return t->IsRegistered(p) == 1;
    }

    /// <summary>kiln.vfx's and the relay's state.</summary>
    [AnyThread]
    public static VfxStatus Status()
    {
        VfxStartup.Ensure();
        var relay = VfxRelay.Open;
        var t = VfxNative.T;
        if (t == null)
            return new VfxStatus(Available, false, false, false, false, false, 0, 0, 0, 0, 0, 0, 0, 0, relay, VfxRelay.Sent, VfxRelay.ReceivedCount);
        var s = new VfxNative.Status { Size = (uint)sizeof(VfxNative.Status) };
        t->GetStatus(&s);
        return new VfxStatus(Available, true, (s.Flags & VfxNative.HasGuard) != 0, (s.Flags & VfxNative.Controller) != 0, (s.Flags & VfxNative.SystemReady) != 0,
            (s.Flags & VfxNative.Sim) != 0, s.Registered, s.MapCapacity, (int)s.Thread, s.Live, s.Played, s.Failed, s.Refused, s.Updates, relay, VfxRelay.Sent, VfxRelay.ReceivedCount);
    }

    /// <summary>
    /// Client: the game's VFX resources for this process, all mods together (chapter 17's budget). The game's VFX system holds a
    /// fixed number of them, and registering one more than that aborts the game, so Kiln refuses a mod that would not fit.
    /// <para><b>The numbers say what fits from the next start on.</b> The game lists its VFX once, before mods load, so a VFX
    /// defined now is there after a restart, and Kiln makes the game's table larger only at a start whose mods need it. A count
    /// of the running start alone would refuse what the next one has room for.</para>
    /// <para><see cref="CapacityInfo.Capacity"/> is the most VFX one start can hold on this game and Kiln: 4,096, or 2,048 (the
    /// game's own table) where the larger one is off. <c>Capabilities.Why("vfx.expanded_room")</c> says why it is off: the
    /// player's <c>"expandedRoom": false</c> in <c>kiln/config/vfx.json</c>, a game build it is not checked on, or a table that
    /// did not come out as Kiln asked. <see cref="CapacityInfo.Expanded"/> says <i>this</i> start's table is the larger one.
    /// <see cref="CapacityInfo.GameUsed"/> is the game's own VFX (1,611 on client 27410447, counted in its archive), which leaves
    /// mods 2,485, or 437. <see cref="CapacityInfo.KilnUsed"/> is Kiln's VFX of loaded mods that the game's table holds with the
    /// bytes Kiln served. <see cref="CapacityInfo.Reserved"/> is the rest that is spoken for: VFX of a mod that is no longer
    /// loaded (they stay until the process ends), other loaders' resources, and new VFX already accepted for the next start
    /// (<c>Blocks.Define(name, VfxBlock, options)</c>). <see cref="CapacityInfo.Available"/> is what still fits, from the next
    /// start on. If the larger table turns out to be off after a VFX was accepted, those that no longer fit are refused, and
    /// their <c>Blocks.GetVfxRegistration</c> says why.</para>
    /// <para>Ready once kiln.vfx has read the table, at the first update of a client world (the main menu has none); before that
    /// <c>NotReady</c>, with no counts: nothing is assumed. <c>UnknownExternalUsage</c> when the game's own count could not be
    /// read from its archive, <c>AccountingMismatch</c> when the table's counts do not add up. A change posts
    /// <see cref="CapacityChangedEvent"/> (<c>Quota</c> <c>vfx.budget</c>) at a later step while something listens.</para>
    /// <para>A snapshot kiln.vfx keeps: any thread, never a read of the game's memory. Not run in a game client yet (guided check
    /// <c>17-vfx-budget.before</c> and <c>17-vfx-budget.after</c>).</para>
    /// </summary>
    /// <exception cref="KilnUnavailableException"><c>vfx.budget</c>: no kiln.vfx here (a dedicated server has no VFX), one older
    /// than 0.2.0-dev.29, or one that cannot read the game's VFX table on this game build.</exception>
    [ClientOnly]
    [AnyThread]
    [RequiresCapability(VfxCaps.BudgetRow)]
    public static CapacityQueryResult ResourceBudget
    {
        get
        {
            var t = VfxNative.Has(VfxNative.Member.ResourceBudget);
            if (t == null)
                throw VfxCaps.Off(VfxCaps.BudgetRow, VfxNative.T == null
                    ? "kiln.vfx is not here (a dedicated server has no VFX)"
                    : "this kiln.vfx has no resource budget (update Kiln)");
            var n = KilnCapacityInfo.New();
            var rc = t->ResourceBudget(&n);
            if (rc == VfxNative.Unavailable) throw VfxCaps.Off(VfxCaps.BudgetRow, "kiln.vfx cannot read the game's VFX table on this game build");
            if (rc != VfxNative.Ok) throw new InvalidOperationException($"Vfx.ResourceBudget: kiln.vfx answered {rc}");
            return VfxBudgetWatch.Seen(CapacityMapping.ToResult(n));
        }
    }

    /// <summary>Diagnostics as JSON (status and recent handles, client).</summary>
    [AnyThread]
    public static string StatusJson()
    {
        var t = VfxNative.T;
        if (t == null) return "{\"available\":false}";
        nuint n = 0;
        t->StatusJson(null, 0, &n);
        var buf = new byte[(int)n + 256];
        fixed (byte* p = buf)
            if (t->StatusJson(p, (nuint)buf.Length, &n) != VfxNative.Ok) return "{}";
        return Encoding.UTF8.GetString(buf, 0, (int)n);
    }
}

/// <summary>Test seams, for mods/tests/vfx-test. The guard ones skip Kiln's own check on purpose, so the guard in the game's path has to
/// catch the GUID; both refuse a GUID the game knows. Not for mods: a mod has <see cref="Vfx"/>.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("KILNX001", UrlFormat = "https://github.com/Kiln-Team/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx001")]
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public static unsafe class VfxTestSeams
{
    /// <summary>Through the FxController, the way data-driven VFX go: the guard at the start must empty it.</summary>
    public static VfxHandle GuardThroughFxController(Guid unknown, WorldPosition at) =>
        VfxCore.PlayLocal(unknown, VfxNative.At | VfxNative.TestFx, at, null, 1f, EntityId.None, Slot.Root, default, 0, null);

    /// <summary>Straight into RenderCreateVfx, the way the callers without a controller go: the guard on VfxCreateInstance must return 0.</summary>
    public static VfxHandle GuardThroughCreateInstance(Guid unknown) =>
        VfxCore.PlayLocal(unknown, VfxNative.TestCreate, default, null, 1f, EntityId.None, Slot.Root, default, 0, null);

    /// <summary>The mirror's sizes, which must equal the C header's.</summary>
    public static (int Play, int Info, int Status, int Table) NativeSizes => VfxNative.Sizes;

    /// <summary>The relay's receive side in this process: encodes a PlayOn as the server would, decodes it and plays it. Returns the local handle.</summary>
    public static VfxHandle LoopbackPlay(Guid vfx, WorldPosition at, float scale, EntityId entity, Slot slot, Offset offset, long lifetimeNs, VfxParams? parameters) =>
        VfxRelay.Loopback(vfx, at, scale, entity, slot, offset, lifetimeNs, parameters);

    /// <summary>The relay's stop, on a handle from <see cref="LoopbackPlay"/>.</summary>
    public static void LoopbackStop(VfxHandle local) => VfxRelay.LoopbackStop(local);
}

/// <summary>Shared plumbing of Vfx and the relay.</summary>
internal static unsafe class VfxCore
{
    public const uint RemoteBit = 0x8000_0000;
    private static readonly object Lock = new();
    private static readonly HashSet<ModContext> Watched = new(ReferenceEqualityComparer.Instance);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> WarnedAttachments = new(StringComparer.Ordinal);
    private static int _warnedOff;

    static VfxCore() => VfxStartup.Ensure();

    /// <summary>Client playback works: the guard is on and play reaches the game.</summary>
    public static bool LocalAvailable => CanPlay(0, LocalFlags());

    private static uint LocalFlags()
    {
        var t = VfxNative.T;
        if (t == null) return 0;
        var s = new VfxNative.Status { Size = (uint)sizeof(VfxNative.Status) };
        return t->GetStatus(&s) == VfxNative.Ok ? s.Flags : 0;
    }

    // An older v1 table silently falls back to a stationary play even without AT. Never queue a persistent loop there.
    internal static bool CanPlay(uint flags, uint available)
    {
        var required = VfxNative.HasPlay | VfxNative.HasGuard;
        if ((flags & (VfxNative.On | VfxNative.Verify | VfxNative.At)) == (VfxNative.On | VfxNative.Verify))
            required |= VfxNative.HasStrictAttach;
        return (available & required) == required;
    }

    private static bool Simulated
    {
        get
        {
            var t = VfxNative.T;
            if (t == null) return false;
            var s = new VfxNative.Status { Size = (uint)sizeof(VfxNative.Status) };
            return t->GetStatus(&s) == VfxNative.Ok && (s.Flags & VfxNative.Sim) != 0;
        }
    }

    /// <summary>The call is server code: a dedicated server, or a hosting client's server-world tick thread. A simulated game (labs) counts as a client.</summary>
    public static bool ServerSide => !Simulated && (Client.IsDedicatedServer || (Client.IsHosting && Game.IsTickThread && !Client.IsClientThread));

    public static long LifetimeNs(TimeSpan? t, bool loopByDefault)
    {
        if (t is null) return loopByDefault ? -1 : 0;
        if (t == Vfx.UntilStopped) return -1;
        return Math.Max(1, t.Value.Ticks * 100);
    }

    /// <summary>The GUID of <paramref name="vfx"/>, with one warning when a name finds nothing.</summary>
    public static bool Resolve(VfxId vfx, out Guid guid)
    {
        guid = vfx.Guid;
        return guid != Guid.Empty;
    }

    /// <summary>Plays on this client. A name only another thread can resolve doesn't hold the caller up: the handle comes at once and the
    /// entry waits for its GUID, as every request waits for the game's next update.</summary>
    /// <param name="api">The mod's member (<c>Vfx.PlayAt</c>, ...): a late call of it plays nothing (see the Guid overload). Null: Kiln's
    /// own play (the relay's copy on a hosting client, checked by the relay; the test seams).</param>
    public static VfxHandle PlayLocal(VfxId vfx, uint flags, WorldPosition at, Quaternion? rotation, float scale, EntityId entity, Slot slot, Offset offset,
        long lifetimeNs, VfxParams? parameters, string? api = null)
    {
        var g = vfx.Guid;
        if (g != Guid.Empty || vfx.GameName is not { } name)
            return g == Guid.Empty ? VfxHandle.None : PlayLocal(g, flags, at, rotation, scale, entity, slot, offset, lifetimeNs, parameters, api: api);
        if (!VfxNames.OnlyElsewhere(name)) return VfxHandle.None;  // this thread may ask, and the answer was no
        var h = PlayLocal(Guid.Empty, flags | VfxNative.WaitGuid, at, rotation, scale, entity, slot, offset, lifetimeNs, parameters, api: api);
        if (!h.IsNone)
            VfxNames.WhenResolved(name, resolved =>
            {
                var t = VfxNative.T;
                if (t == null) return;
                Span<byte> b = stackalloc byte[16];
                resolved.TryWriteBytes(b);
                fixed (byte* p = b) t->BindGuid(h.Value, p);
            });
        return h;
    }

    /// <summary>The calling mod (null outside one), watched so that its effects stop when it unloads: kiln.vfx's, and the ones
    /// it relayed from server code (<see cref="VfxRelay.Retire"/>; the relay watches it here too since 0.2.0-dev.33.28, as a dedicated
    /// server never plays one itself). The watch subscribes with <c>ModContext.TryOnRetiring</c>: a mod that is already
    /// gone (a late call) is not watched, so no cleanup is left stored on it and the static set never holds it (since 1.0).</summary>
    public static ModContext? Caller()
    {
        var mod = ModContext.CurrentMod;
        if (mod is null) return null;
        lock (Lock)
        {
            if (!Watched.Contains(mod) && mod.TryOnRetiring(() =>
                {
                    var t = VfxNative.T;
                    if (t != null)
                    {
                        var n = t->StopOwner(mod.Owner, 0);
                        if (n > 0) VfxLog.Info($"{mod.Info.Id} unloaded: {n} VFX stopped");
                    }
                    VfxRelay.Retire(mod);
                    lock (Lock) Watched.Remove(mod);
                }))
                Watched.Add(mod);
        }
        return mod;
    }

    /// <summary>Plays on this client, as the calling mod's (its owner; watched, so that its effects stop when it unloads).</summary>
    /// <param name="api">The mod's member: a late call of it (code of a mod that already unloaded: its thread, a timer, an await; logged
    /// once) plays nothing and answers none, as kiln.vfx would take the gone mod's owner, which no unload stops any more (a loop would
    /// stay for good). Null: Kiln's own play.</param>
    public static VfxHandle PlayLocal(Guid g, uint flags, WorldPosition at, Quaternion? rotation, float scale, EntityId entity, Slot slot, Offset offset,
        long lifetimeNs, VfxParams? parameters, float verifyRadius = 0, string? api = null)
    {
        var caller = Caller();
        if (api is not null && ModContext.LateCall(api, caller)) return VfxHandle.None;
        var t = VfxNative.T;
        var available = LocalFlags();
        if (t == null || !CanPlay(flags, available))
        {
            if (CanPlay(0, available)) return VfxHandle.None;  // table predates strict attachment
            if (Interlocked.Exchange(ref _warnedOff, 1) == 0)
                VfxLog.Warn("kiln.vfx is not available here (service off, or its signatures did not resolve on this game build): nothing plays");
            return VfxHandle.None;
        }
        uint nativeSlot = 0;
        if ((flags & VfxNative.On) != 0 && !VfxSlots.TryNative(slot, out nativeSlot, out var slotWhy))
        {
            if (WarnedAttachments.TryAdd(slotWhy, 0))
                VfxLog.Warn($"VFX attachment refused: {slotWhy}");
            return VfxHandle.None;
        }
        // Parameters go into the block the VFX starts with (kiln.vfx), so what it spawns at once has them. The play waits until they are all
        // queued: the update that starts it may run on another thread between Play and SetParam. A play that already waits for its GUID
        // (a name resolved at the next tick) is released later anyway.
        var hold = parameters is { Items.Count: > 0 } && (flags & VfxNative.WaitGuid) == 0 && g != Guid.Empty;
        var p = new VfxNative.Play
        {
            Size = (uint)sizeof(VfxNative.Play),
            Flags = hold ? flags | VfxNative.WaitGuid : flags,
            Position = new VfxNative.Vec3(at),
            Scale = scale,
            Entity = entity.Value,
            Slot = nativeSlot,
            VerifyRadius = verifyRadius,
            LifetimeNs = lifetimeNs,
        };
        VfxNative.WriteGuid(g, p.Vfx);
        if (rotation is { } r)
        {
            p.Rotation[0] = r.X;
            p.Rotation[1] = r.Y;
            p.Rotation[2] = r.Z;
            p.Rotation[3] = r.W;
        }
        p.Local[0] = offset.Local.X;
        p.Local[1] = offset.Local.Y;
        p.Local[2] = offset.Local.Z;
        p.World[0] = offset.World.X;
        p.World[1] = offset.World.Y;
        p.World[2] = offset.World.Z;
        if (offset.Rotation is { } o)
        {
            p.OffsetRotation[0] = o.X;
            p.OffsetRotation[1] = o.Y;
            p.OffsetRotation[2] = o.Z;
            p.OffsetRotation[3] = o.W;
        }
        var h = new VfxHandle(t->Play(caller?.Owner ?? 0, &p));
        if (!h.IsNone && parameters is not null)
        {
            foreach (var param in parameters.Items) SetLocal(h, param);
            if (hold) t->BindGuid(h.Value, p.Vfx);
        }
        return h;
    }

    public static void Set(VfxHandle h, VfxParam param)
    {
        if (h.IsNone) return;
        if (h.IsRemote) VfxRelay.Set(h, param);
        else SetLocal(h, param);
    }

    public static void SetLocal(VfxHandle h, VfxParam param)
    {
        var t = VfxNative.T;
        if (t == null) return;
        int rc;
        fixed (byte* d = param.Data) rc = t->SetParam(h.Value, param.Hash, param.Type, d, (nuint)param.Data.Length);
        if (rc == VfxNative.InvalidArgument && IsAge(param)) RefuseAge();
    }

    /// <summary>Kiln's play parameter <c>age</c>, by name and type.</summary>
    public static bool IsAge(VfxParam param) => param.Hash == AgeHash && param.Type == VfxLayouts.TypeFloat;

    /// <summary>Kiln's play parameter <c>speed</c>, by name and type.</summary>
    public static bool IsSpeed(VfxParam param) => param.Hash == SpeedHash && param.Type == VfxLayouts.TypeFloat;

    private static readonly uint AgeHash = VfxParam.Fnv1a("age"), SpeedHash = VfxParam.Fnv1a("speed");
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> AgeRefused = new();

    /// <summary>A Set of <c>age</c> on a running Kiln effect changes nothing: the modules read it when the effect starts. Once per mod.</summary>
    public static void RefuseAge()
    {
        var mod = Caller()?.Info.Id ?? "kiln";
        if (AgeRefused.TryAdd(mod, 0))
            VfxLog.Warn($"{mod}: Vfx.Set of \"age\" changes nothing on a running effect: give it at the start (VfxParams on the play). TryGet reads the age it has now.");
    }

    /// <summary>A read of a live effect may go on for its caller: false (one log line per mod) for a late call of a mod that has
    /// unloaded (since 1.0).</summary>
    public static bool ReadsFor(string api) => ModContext.TryCaller(api, out _);

    /// <summary>The VFX kiln.vfx took a <see cref="Vfx.Preload"/> of in this process (<see cref="Vfx.IsPreloaded"/>, since 1.0): a
    /// preload is for the session, whoever asked.</summary>
    internal static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, byte> Preloaded = new();

    /// <summary>kiln.vfx's info tail (since 1.0): the play's own values as given, a move's rotation over its own. A play at a position
    /// gives a rotation (all zero: none) and a scale; one on an entity a slot and an offset.</summary>
    public static VfxInfo WithGiven(VfxInfo info, VfxNative.Info* i)
    {
        if ((i->PlayFlags & VfxNative.On) != 0)
            return info with
            {
                Slot = VfxSlots.TryKiln(i->Slot, out var slot) ? slot : null,
                Offset = new Offset(new Vector3(i->Local[0], i->Local[1], i->Local[2]), new Vector3(i->World[0], i->World[1], i->World[2]),
                    QuaternionOf(i->OffsetRotation)),
            };
        if ((i->PlayFlags & VfxNative.At) != 0) return info with { Rotation = QuaternionOf(i->Rotation), Scale = i->Scale };
        return info;
    }

    private static Quaternion? QuaternionOf(float* q) =>
        q[0] == 0 && q[1] == 0 && q[2] == 0 && q[3] == 0 ? null : new Quaternion(q[0], q[1], q[2], q[3]);

    /// <summary><see cref="Vfx.TryGet(VfxHandle,string,out float)"/>: the bytes of a parameter of that type now, as many as
    /// <paramref name="into"/> holds (the type's size): kiln.vfx's copy of a client effect's block, or the relay's last value
    /// sent for a server handle (since 0.2.0-dev.33.28).</summary>
    public static bool TryRead(VfxHandle h, string parameter, uint type, Span<byte> into)
    {
        ArgumentNullException.ThrowIfNull(parameter);
        if (h.IsNone || !ReadsFor("Vfx.TryGet")) return false;
        var hash = VfxParam.Fnv1a(parameter);
        if (h.IsRemote) return VfxRelay.TryRead(h.Value, hash, type, into);
        var get = VfxNative.GetParamFn;
        if (get == null) return false;
        fixed (byte* p = into) return get(h.Value, hash, type, p, (nuint)into.Length) == VfxNative.Ok;
    }

    /// <summary>This game client's kiln.vfx can move effects: it has the member (0.2.0-dev.32.12) and says it can reach the
    /// game's setter (KILN_VFX_HAS_MOVE: feature vfx.move).</summary>
    public static bool LocalMoveAvailable
    {
        get
        {
            var t = VfxNative.T;
            if (t == null || VfxNative.MoveFn == null) return false;
            var s = new VfxNative.Status { Size = (uint)sizeof(VfxNative.Status) };
            return t->GetStatus(&s) == VfxNative.Ok && (s.Flags & VfxNative.HasPlay) != 0 && (s.Flags & VfxNative.HasMove) != 0;
        }
    }

    // Signed 32.32 metres: conversion to the game's int64 position must not overflow; reject before relaying too.
    public static bool UsableMovePosition(WorldPosition p) =>
        p.X >= int.MinValue && p.X < -(double)int.MinValue &&
        p.Y >= int.MinValue && p.Y < -(double)int.MinValue &&
        p.Z >= int.MinValue && p.Z < -(double)int.MinValue;

    public static bool UsableRotation(Quaternion q) =>
        float.IsFinite(q.X) && float.IsFinite(q.Y) && float.IsFinite(q.Z) && float.IsFinite(q.W) && q.LengthSquared() > 1e-12f;

    /// <summary>kiln.vfx's answer to a move. The position and the rotation are checked before (<see cref="Vfx.Move"/>), so
    /// its invalid-argument answer is the effect that follows an entity.</summary>
    public static VfxMoveResult MoveResultOf(int rc) => rc switch
    {
        VfxNative.Ok => VfxMoveResult.Moved,
        VfxNative.NotFound => VfxMoveResult.NotFound,
        VfxNative.InvalidArgument => VfxMoveResult.Attached,
        _ => VfxMoveResult.Unavailable,
    };

    public static VfxMoveResult MoveLocal(VfxHandle h, WorldPosition to, Quaternion? rotation)
    {
        var move = VfxNative.MoveFn;
        if (move == null) return VfxMoveResult.Unavailable;
        var at = new VfxNative.Vec3(to);
        if (rotation is not { } q) return MoveResultOf(move(h.Value, &at, null));
        var r = stackalloc float[4] { q.X, q.Y, q.Z, q.W };
        return MoveResultOf(move(h.Value, &at, r));
    }
}

/// <summary>Game names to GUIDs. VFX have no names of their own (docs/re/vfx.md section 1). The game's data answers only on its world's
/// thread, so a question from any other thread waits for the next service tick.</summary>
internal static class VfxNames
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Guid> Known = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> Warned = new();
    private static readonly System.Collections.Concurrent.ConcurrentQueue<(string Name, Action<Guid>? Then)> Asked = new();

    /// <summary>The GUID when it's known or this thread may look it up. Off the data's thread: <see cref="Guid.Empty"/>, and the name is
    /// looked up at the next tick.</summary>
    public static Guid Resolve(string name)
    {
        if (Known.TryGetValue(name, out var g)) return g;
        g = Lookup(name, out var wrongThread);
        if (wrongThread)
        {
            VfxStartup.Ensure();
            Asked.Enqueue((name, null));
            return Guid.Empty;
        }
        if (g != Guid.Empty) Known[name] = g;
        else if (GameDataMirror.Available && Warned.TryAdd(name, 0))
            VfxLog.Warn($"no game VFX named '{name}' (a template carrying one, or a sequence playing one), or the game's data isn't there yet");
        return g;
    }

    /// <summary>True when this thread can't tell: only the data's thread can answer for <paramref name="name"/>.</summary>
    public static bool OnlyElsewhere(string name)
    {
        if (Known.ContainsKey(name)) return false;
        Lookup(name, out var wrongThread);
        return wrongThread;
    }

    /// <summary>Calls <paramref name="then"/> with the GUID (<see cref="Guid.Empty"/>: no such name) at the next tick, on the tick's thread.</summary>
    public static void WhenResolved(string name, Action<Guid> then)
    {
        VfxStartup.Ensure();
        Asked.Enqueue((name, then));
    }

    /// <summary>A service tick: on the thread the game's data answers on.</summary>
    public static void Drain(in TickInfo tick)
    {
        while (Asked.TryDequeue(out var q))
        {
            var g = Resolve(q.Name);
            if (g == Guid.Empty && OnlyElsewhere(q.Name))
            {
                Asked.Enqueue(q);  // not this tick's thread after all (a client between worlds); a waiting play times out by itself
                return;
            }
            try
            {
                q.Then?.Invoke(g);
            }
            catch (Exception e)
            {
                VfxLog.Warn($"name '{q.Name}': {e.Message}");
            }
        }
    }

    private static Guid Lookup(string name, out bool wrongThread)
    {
        wrongThread = false;
        try
        {
            var json = GameDataMirror.Read(GameDataMirror.SectionTemplates, name, "VfxComponentResource.vfx", out var rc);
            if (rc == GameDataMirror.WrongThread)
            {
                wrongThread = true;
                return Guid.Empty;
            }
            var g = FromJson(json);
            return g != Guid.Empty ? g : FromJson(GameDataMirror.Read(GameDataMirror.SectionSequences, name, "events[VfxNotifierEvent#0].vfx", out _));
        }
        catch (Exception e)
        {
            VfxLog.Debug($"name lookup '{name}': {e.Message}");
            return Guid.Empty;
        }
    }

    // kiln.gamedata's answer: [{ "path":…, "type":…, "value": "<guid>" … }]. An empty reference is no VFX.
    private static Guid FromJson(string? json)
    {
        if (string.IsNullOrEmpty(json)) return Guid.Empty;
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var e = doc.RootElement;
        if (e.ValueKind == System.Text.Json.JsonValueKind.Array)
        {
            if (e.GetArrayLength() == 0) return Guid.Empty;
            e = e[0];
        }
        if (e.ValueKind != System.Text.Json.JsonValueKind.Object || !e.TryGetProperty("value", out var v)) return Guid.Empty;
        return v.ValueKind == System.Text.Json.JsonValueKind.String && Guid.TryParse(v.GetString(), out var g) ? g : Guid.Empty;
    }
}

internal static class VfxLog
{
    public static void Info(string text) => Backend.Current.Log(0, LogLevel.Info, "vfx: " + text);
    public static void Warn(string text) => Backend.Current.Log(0, LogLevel.Warn, "vfx: " + text);
    public static void Debug(string text) => Backend.Current.Log(0, LogLevel.Debug, "vfx: " + text);
}
