// SPDX-License-Identifier: MIT
// Markers.Pins: the current player's own map pins (kiln.pins v1, native/core/abi/services/kiln_pins.h; EMBER #15 step 4;
// docs/kiln/services/pins.md). These are the pins the game saves with the character, not Kiln's session markers. The native
// service holds the copied snapshot, the queue and every rule; this wrapper copies records out, turns metres into signed
// 32.32 fixed point and back, refuses what the ABI cannot hold before any native call, and owns one thing native cannot:
// a mod's waiting tasks. Native drops the callbacks of a revoked owner, so a mod's waiting tasks complete Cancelled here
// when it unloads (PinRequests); a callback's user value is a key into that table, never a GCHandle.
using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

/// <summary>The id of one of the player's own map pins (<see cref="Pin.Id"/>): Kiln's epoch and serial, never the game's pool
/// slot. It is valid for the character and session it was read in: a reload, another character or a restart starts a new
/// epoch and every earlier id is stale. Never save it. Since 0.2.0-dev.32.2.</summary>
/// <param name="Value">The id as kiln.pins gives it (<c>epoch &lt;&lt; 32 | serial</c>); 0 names no pin.</param>
public readonly record struct PinId(ulong Value)
{
    /// <summary>The id in hexadecimal with <c>0x</c> (<c>0x100000005</c>), the form the Gate's <c>personalPins</c>
    /// <c>remove</c> takes too.</summary>
    public override string ToString() => $"0x{Value:x}";
}

/// <summary>A pin's colour: the game's 8 pin colour schemes, by the game's names (its "Red" looks pale pink, its "Blue" pale
/// lavender, its "Yellow" gold, its "Black" grey: docs/kiln/services/markers.md, "Map colours"). Since 0.2.0-dev.32.2.</summary>
public enum PinColour
{
    /// <summary>White.</summary>
    White = 0,
    /// <summary>The game's Red (a pale pink).</summary>
    Red = 1,
    /// <summary>Green.</summary>
    Green = 2,
    /// <summary>The game's Blue (a pale lavender).</summary>
    Blue = 3,
    /// <summary>The game's Yellow (gold).</summary>
    Yellow = 4,
    /// <summary>Purple.</summary>
    Purple = 5,
    /// <summary>Turquoise (teal).</summary>
    Turquoise = 6,
    /// <summary>The game's Black (a dark grey).</summary>
    Black = 7,
}

/// <summary>What kiln.pins can do in this process now (<see cref="PinsStatus.Capabilities"/>). Since 0.2.0-dev.32.2.</summary>
[Flags]
public enum PinCapabilities
{
    /// <summary>Nothing: a dedicated server, no kiln.pins, no character yet, or this game build is not checked.</summary>
    None = 0,
    /// <summary><see cref="Markers.Pins.Snapshot"/> has a current copy.</summary>
    Read = 1,
    /// <summary><see cref="Markers.Pins.Subscribe"/> delivers changes.</summary>
    Events = 2,
    /// <summary><see cref="Markers.Pins.CreateAsync"/> can create pins.</summary>
    Create = 4,
    /// <summary><see cref="Markers.Pins.RemoveAsync"/> can remove pins.</summary>
    Remove = 8,
}

/// <summary>kiln.pins' state (<see cref="Markers.Pins.Status"/>). Since 0.2.0-dev.32.2.</summary>
/// <param name="Capabilities">What works now; <see cref="PinCapabilities.None"/> on a dedicated server, without kiln.pins,
/// in menus and before the character's pins were first read.</param>
/// <param name="Epoch">The current id epoch (a new one per character, session or reload); 0 without a current character.</param>
/// <param name="Count">Pins in the current copy; 0 while <see cref="PinCapabilities.Read"/> is off.</param>
/// <param name="Sequence">The last change's sequence number (<see cref="PinEvent.Sequence"/>); 0 before any.</param>
/// <param name="Detail">Why a capability is off; empty when all four are on.</param>
public sealed record PinsStatus(PinCapabilities Capabilities, uint Epoch, int Count, ulong Sequence, string Detail);

/// <summary>One of the player's own map pins, copied: immutable and safe to keep (its <see cref="Id"/> goes stale with its
/// character or session). Since 0.2.0-dev.32.2.</summary>
/// <param name="Id">Kiln's id of the pin, for <see cref="Markers.Pins.RemoveAsync"/>.</param>
/// <param name="Position">Where it is, in metres: the game's signed 32.32 fixed point / 2^32 (exact within ±2^21 m, the
/// nearest double beyond).</param>
/// <param name="Type">The game's marker-type id of its icon (as <see cref="MarkerIcon.Id"/>).</param>
/// <param name="Colour">Its colour scheme.</param>
/// <param name="Name">The name the player gave it (the UTF-8 of its up to 128 bytes, an embedded zero kept); may be empty.</param>
public sealed record Pin(PinId Id, WorldPosition Position, uint Type, PinColour Colour, string Name)
{
    /// <summary>The text to show for the pin: its <see cref="Name"/>, or <c>"Map pin"</c> when that is empty or only white
    /// space. Never null or empty.</summary>
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? "Map pin" : Name;
}

/// <summary>A pin to create (<see cref="Markers.Pins.CreateAsync"/>). Since 0.2.0-dev.32.2.</summary>
/// <param name="Position">Where, in metres: finite and in [-2^31, 2^31) (signed 32.32 fixed point holds no more), rounded to
/// the nearest 2^-32 m. The game has no other range; Kiln adds no map-region rule.</param>
/// <param name="Type">The game's marker-type id of its icon: a type of the game's marker-type list (with or without an icon
/// image, e.g. a <see cref="Markers.Icons"/> icon's <see cref="MarkerIcon.Id"/> or an existing pin's
/// <see cref="Pin.Type"/>). When Kiln cannot read that list, any type but 0 is accepted, which does not make it the game's.</param>
/// <param name="Colour">Its colour scheme (White by default).</param>
/// <param name="Name">Its name: at most 128 bytes of UTF-8; may be empty (the game shows its own label then).</param>
public sealed record PinSpec(WorldPosition Position, uint Type, PinColour Colour = PinColour.White, string Name = "");

/// <summary>What a <see cref="PinEvent"/> reports. Since 0.2.0-dev.32.2.</summary>
public enum PinEventKind
{
    /// <summary>A pin is new in the copy (<see cref="PinEvent.After"/>). A Kiln create raises exactly one.</summary>
    Added = 1,
    /// <summary>Reserved: never raised in this build. An edited pin is <see cref="Removed"/> then <see cref="Added"/> with a
    /// new id (a changed slot cannot be told from a reused one).</summary>
    Changed = 2,
    /// <summary>A pin left the copy (<see cref="PinEvent.Before"/>).</summary>
    Removed = 3,
    /// <summary>The copy started over (a new character, session or reload, or the pins could not be read): every earlier id
    /// is stale; <see cref="Added"/> events for the new copy follow. Neither Before nor After.</summary>
    Reset = 4,
}

/// <summary>One change of the player's own pins, sampled once per client step (an add and remove inside one step is not
/// seen). Immutable. Since 0.2.0-dev.32.2.</summary>
/// <param name="Kind">What changed.</param>
/// <param name="Sequence">kiln.pins' rising sequence number of the change (process-wide, never 0).</param>
/// <param name="Before">The pin before: for <see cref="PinEventKind.Removed"/>; null otherwise.</param>
/// <param name="After">The pin after: for <see cref="PinEventKind.Added"/>; null otherwise.</param>
public sealed record PinEvent(PinEventKind Kind, ulong Sequence, Pin? Before, Pin? After);

/// <summary>How a pin request ended (<see cref="PinResult.Status"/>). Since 0.2.0-dev.32.2.</summary>
public enum PinResultStatus
{
    /// <summary>Done: a created pin is in the game's data (not yet on disk: the game saves it with the character), a removed
    /// one is gone.</summary>
    Accepted = 0,
    /// <summary>No such live pin: the id is stale, the pin is gone, or its slot holds another pin now. Nothing changed.</summary>
    NotFound = 1,
    /// <summary>The game's pin list is full (1024).</summary>
    Full = 2,
    /// <summary>No current character, or it changed before the request ran.</summary>
    NotReady = 3,
    /// <summary>The request did not run: its character or session ended first, or the mod unloaded before it was answered, or
    /// (since 1.0) the calling mod had already unloaded: a late call, from its thread, a timer or an await.</summary>
    Cancelled = 4,
    /// <summary>The game refused it, or a fault stopped it (<see cref="PinResult.OutcomeUncertain"/> then: it may have
    /// applied).</summary>
    GameRefused = 5,
    /// <summary>1024 requests wait already; nothing was queued. Retry after a later client step.</summary>
    QueueFull = 6,
    /// <summary>kiln.pins cannot do it here (a dedicated server, no character yet, a game build not checked):
    /// <see cref="PinResult.Reason"/> says why, as <see cref="PinsStatus.Detail"/> does.</summary>
    Unavailable = 7,
    /// <summary>The spec breaks a rule (a name over 128 bytes of UTF-8 or not valid Unicode, a colour outside White..Black,
    /// a position that is not finite or outside 32.32, a type the game does not have); nothing was queued.</summary>
    Invalid = 8,
}

/// <summary>What became of a pin request, by Kiln's error rule: a refusal comes back here with <see cref="Ok"/> false and a
/// <see cref="Reason"/>, never as an exception. Since 0.2.0-dev.32.2.</summary>
/// <param name="Status">How it ended.</param>
/// <param name="Pin">Accepted: the created pin, or the removed pin as it was; null otherwise.</param>
/// <param name="Reason">Why not, starting with the status' name (<c>NotFound: ...</c>); null when <see cref="Ok"/>.</param>
/// <param name="NativeResult">The game's own answer to a create (0 accepted, 0x27 its list is full); 0 when the game was not
/// called; <see cref="uint.MaxValue"/> when a fault stopped the call.</param>
public sealed record PinResult(PinResultStatus Status, Pin? Pin, string? Reason, uint NativeResult) : IKilnResult
{
    /// <summary>True when <see cref="Status"/> is <see cref="PinResultStatus.Accepted"/>.</summary>
    public bool Ok => Status == PinResultStatus.Accepted;

    /// <summary>True when a fault stopped the game's call (<see cref="NativeResult"/> is <see cref="uint.MaxValue"/>): it
    /// may have applied in part. Kiln reads the pins again; it never rolls back blindly.</summary>
    public bool OutcomeUncertain => NativeResult == uint.MaxValue;
}

public static unsafe partial class Markers
{
    /// <summary>The current player's own map pins: the pins the game saves with the character (not Kiln's session markers).
    /// Read a copy, watch changes, create and remove them. Client only, a client hosting a world included; a dedicated server
    /// has no player's pins (<see cref="Status"/> says so and requests come back <c>Unavailable</c>). Since
    /// 0.2.0-dev.32.2.</summary>
    /// <remarks>
    /// <para>Pins belong to the player, not to the mod that made them: unloading a mod never removes one, and a created pin
    /// is saved by the game's own character save (Kiln keeps no copy). Sharing pins with other players is a mod's choice.</para>
    /// <para>Requests are queued from any thread and run at a later client step (at most 16 a step; 1024 may wait). The
    /// task completes on the client's main thread, its continuations elsewhere. Results follow Kiln's error rule
    /// (<see cref="PinResult"/>).</para>
    /// </remarks>
    public static class Pins
    {
        private static readonly IReadOnlyList<Pin> Empty = new ReadOnlyCollection<Pin>([]);
        private static readonly UTF8Encoding StrictUtf8 = new(false, true);

        /// <summary>kiln.pins' state now: what works (<see cref="PinsStatus.Capabilities"/>) and why not
        /// (<see cref="PinsStatus.Detail"/>).</summary>
        [AnyThread]
        public static PinsStatus Status => PinRequests.Status();

        /// <summary>A copy of the player's own pins now (the copy of the last client step), in the game's list order. Empty
        /// while <see cref="PinCapabilities.Read"/> is off (a dedicated server, a menu, no character yet). The map need not
        /// be open.</summary>
        /// <returns>An immutable list: later changes never show in it.</returns>
        [ClientOnly, AnyThread]
        public static IReadOnlyList<Pin> Snapshot()
        {
            var t = PinsNative.T;
            if (t == null) return Empty;
            uint count = 0;
            var rc = t->Snapshot(null, 0, &count);
            if (rc == PinsNative.Unavailable) return Empty;
            if (rc != PinsNative.Ok) throw Unexpected(rc, nameof(Snapshot));
            if (count == 0) return Empty;
            // a few spare for pins added between the two calls; a short buffer once more is retried at the pool's size
            for (var capacity = Math.Min((int)count + 8, PinsNative.MaxPins); ; capacity = PinsNative.MaxPins)
            {
                var buffer = new PinsNative.Pin[capacity];
                for (var i = 0; i < capacity; i++) buffer[i].Size = (uint)sizeof(PinsNative.Pin);
                fixed (PinsNative.Pin* p = buffer) rc = t->Snapshot(p, (uint)capacity, &count);
                if (rc == PinsNative.BufferTooSmall && capacity < PinsNative.MaxPins) continue;
                if (rc == PinsNative.Unavailable) return Empty;
                if (rc != PinsNative.Ok) throw Unexpected(rc, nameof(Snapshot));
                var pins = new Pin[Math.Min((int)count, capacity)];
                fixed (PinsNative.Pin* p = buffer)
                    for (var i = 0; i < pins.Length; i++) pins[i] = PinsNative.PinOf(p + i);
                return new ReadOnlyCollection<Pin>(pins);
            }
        }

        /// <summary>Calls <paramref name="handler"/> with each change of the player's pins, once per client step after the
        /// game's update, on the client's main thread, as code of the mod that subscribed. No replay: read
        /// <see cref="Snapshot"/> for the state now. A <see cref="PinEventKind.Reset"/> starts each new copy (the first one
        /// included when you subscribed before it). A handler that throws is removed, with faults logged once per mod;
        /// a mod's handlers go when it unloads.</summary>
        /// <param name="handler">The handler.</param>
        /// <returns>Dispose it to stop the handler.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="handler"/> is null.</exception>
        [ClientOnly, AnyThread]
        public static IDisposable Subscribe(Action<PinEvent> handler)
        {
            ArgumentNullException.ThrowIfNull(handler);
            PinEvents.Handlers.Add(handler);
            PinEvents.EnsureSubscribed();
            return new PinEvents.Subscription(handler);
        }

        /// <summary>Queues a new pin for the player; it is made at a later client step, before the game's map copies its
        /// pins. On success the result carries the pin with its <see cref="Pin.Id"/>, and one
        /// <see cref="PinEventKind.Added"/> follows. "Accepted" means in the game's data, not yet on disk: the game saves it
        /// with the character.</summary>
        /// <param name="spec">The pin.</param>
        /// <returns><c>Accepted</c>, or a refusal: <c>Invalid</c> (checked before anything is queued), <c>Unavailable</c>,
        /// <c>QueueFull</c>, <c>Full</c> (the game's 1024), <c>NotReady</c>, <c>Cancelled</c>, <c>GameRefused</c>.</returns>
        /// <remarks>A late call (code of a mod that already unloaded: its thread, a timer, an await that resumed after the
        /// unload; logged once) queues nothing, not even as Kiln: <c>Cancelled</c> at once. A live mod's own thread, timer or
        /// await is the mod's (since 1.0; before, it threw as Kiln's own call).</remarks>
        /// <exception cref="ArgumentNullException"><paramref name="spec"/> or its name is null.</exception>
        /// <exception cref="InvalidOperationException">No mod's code calls it (Kiln's own call), the mod has no native owner,
        /// or code Kiln runs for the mod as it unloads ("the mod is unloading", as before 1.0).</exception>
        [ClientOnly, AnyThread]
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // the calling assembly names the mod
        public static Task<PinResult> CreateAsync(PinSpec spec)
        {
            ArgumentNullException.ThrowIfNull(spec);
            ArgumentNullException.ThrowIfNull(spec.Name, nameof(spec) + ".Name");
            if (PinRequests.Caller(nameof(CreateAsync), System.Reflection.Assembly.GetCallingAssembly()) is not { } mod) return PinRequests.Late;
            if (Check(spec, out var pin) is { } invalid) return Task.FromResult(invalid);
            var t = PinsNative.T;
            if (t == null) return Task.FromResult(PinRequests.Unavailable());
            var request = PinRequests.Begin(mod);
            if (request.Done.Task.IsCompleted) return request.Done.Task;
            ulong ticket = 0;
            var rc = t->Create(mod.Owner, &pin, &PinRequests.OnDone, (void*)(nint)request.Key, &ticket);
            return PinRequests.Admitted(request, rc, nameof(CreateAsync), null);
        }

        /// <summary>Queues the removal of one of the player's pins by its id; it runs at a later client step, after Kiln has
        /// checked that the id still names that pin in that slot. On success the result carries the pin as it was, and one
        /// <see cref="PinEventKind.Removed"/> follows.</summary>
        /// <param name="id">The pin's id (<see cref="Pin.Id"/>), never a slot.</param>
        /// <returns><c>Accepted</c>, or a refusal: <c>NotFound</c> (a stale or unknown id: nothing queued, or the pin went
        /// before the request ran), <c>Unavailable</c>, <c>QueueFull</c>, <c>NotReady</c>, <c>Cancelled</c>,
        /// <c>GameRefused</c>.</returns>
        /// <remarks>A late call (code of a mod that already unloaded: its thread, a timer, an await that resumed after the
        /// unload; logged once) removes nothing, not even as Kiln: <c>Cancelled</c> at once. A live mod's own thread, timer or
        /// await is the mod's (since 1.0; before, it threw as Kiln's own call).</remarks>
        /// <exception cref="ArgumentException"><paramref name="id"/> is <c>default(PinId)</c>.</exception>
        /// <exception cref="InvalidOperationException">No mod's code calls it (Kiln's own call), the mod has no native owner,
        /// or code Kiln runs for the mod as it unloads ("the mod is unloading", as before 1.0).</exception>
        [ClientOnly, AnyThread]
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // the calling assembly names the mod
        public static Task<PinResult> RemoveAsync(PinId id)
        {
            if (id.Value == 0) throw new ArgumentException("the id must not be default(PinId): use a Pin.Id", nameof(id));
            if (PinRequests.Caller(nameof(RemoveAsync), System.Reflection.Assembly.GetCallingAssembly()) is not { } mod) return PinRequests.Late;
            var t = PinsNative.T;
            if (t == null) return Task.FromResult(PinRequests.Unavailable());
            var request = PinRequests.Begin(mod);
            if (request.Done.Task.IsCompleted) return request.Done.Task;
            ulong ticket = 0;
            var rc = t->Remove(mod.Owner, id.Value, &PinRequests.OnDone, (void*)(nint)request.Key, &ticket);
            return PinRequests.Admitted(request, rc, nameof(RemoveAsync), id);
        }

        // ---- the spec's rules that need no game data (before anything is queued) ----

        private static PinResult? Check(PinSpec spec, out PinsNative.Pin pin)
        {
            pin = default;
            pin.Size = (uint)sizeof(PinsNative.Pin);
            if (!PinsNative.ToFixed(spec.Position.X, out pin.X) || !PinsNative.ToFixed(spec.Position.Y, out pin.Y) ||
                !PinsNative.ToFixed(spec.Position.Z, out pin.Z))
                return Invalid($"the position {spec.Position.X:R}, {spec.Position.Y:R}, {spec.Position.Z:R} is not finite or outside " +
                               "[-2147483648, 2147483648) metres (signed 32.32 fixed point)");
            if ((uint)spec.Colour > (uint)PinColour.Black)
                return Invalid($"colour {(int)spec.Colour} is not one of the game's 8 pin colours (White to Black)");
            byte[] name;
            try
            {
                name = StrictUtf8.GetBytes(spec.Name);
            }
            catch (EncoderFallbackException)
            {
                return Invalid("the name is not valid Unicode (it has a lone surrogate)");
            }
            if (name.Length > PinsNative.MaxName)
                return Invalid($"the name is {name.Length} bytes of UTF-8; at most {PinsNative.MaxName} (the game would drop a longer one)");
            pin.Type = spec.Type;
            pin.Colour = (byte)spec.Colour;
            pin.NameLen = (byte)name.Length;
            for (var i = 0; i < name.Length; i++) pin.Name[i] = name[i];
            return null;
        }

        private static PinResult Invalid(string why) => new(PinResultStatus.Invalid, null, "Invalid: " + why, 0);

        internal static InvalidOperationException Unexpected(int rc, string api) =>
            new($"Markers.Pins.{api}: kiln.pins answered {rc}");
    }
}

/// <summary>Kiln.Markers' side of pin requests: each waiting task by a key of its own (the native callback's user value),
/// the mods it watches for their unload, and the answers by the error rule.</summary>
internal static unsafe class PinRequests
{
    internal sealed class Request(ulong key, ModContext mod)
    {
        public readonly ulong Key = key;
        public readonly ModContext Mod = mod;
        public readonly TaskCompletionSource<PinResult> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static readonly object Lock = new();
    private static readonly Dictionary<ulong, Request> Waiting = new();
    private static readonly HashSet<ModContext> Watched = new(ReferenceEqualityComparer.Instance);
    private static ulong _next;

    internal static int WaitingCount
    {
        get
        {
            lock (Lock) return Waiting.Count;
        }
    }

    /// <summary>The calling mod, as Markers' binding asks for it; null for a late call (code of a mod that already unloaded:
    /// its thread, a timer, an await; logged once): the request answers <see cref="Late"/> and nothing is queued. Before 1.0
    /// that call threw "the mod is unloading" (and a boot author's code after its OnBoot acted). The retired instance's own
    /// call (Kiln running its code as it unloads) still throws "the mod is unloading", as in 0.2.0-dev.33.23 (R6, For R6 A9).
    /// A live mod's own thread, timer or await is the mod's (its calling code, <paramref name="calling"/>, or its flow; R6,
    /// decision 3): before 1.0 it threw "must be called from a mod's code".</summary>
    internal static ModContext? Caller(string api, System.Reflection.Assembly calling)
    {
        if (!ModContext.TryCallerOrRetired($"Markers.Pins.{api}", calling, out var mod)) return null;
        if (mod is null) throw new InvalidOperationException($"Markers.Pins.{api} must be called from a mod's code");
        if (!mod.Alive)
        {
            if (ModContext.RunsHere(mod)) throw new InvalidOperationException($"Markers.Pins.{api}: the mod {mod.Info.Id} is unloading");
            ModContext.LateCall($"Markers.Pins.{api}", mod);  // it went since its lookup, on a thread of its own
            return null;
        }
        if (mod.Owner == 0) throw new InvalidOperationException($"Markers.Pins.{api}: the mod {mod.Info.Id} has no native owner (no Kiln core in this process)");
        return mod;
    }

    /// <summary>A late request's answer: nothing queued.</summary>
    internal static Task<PinResult> Late => Task.FromResult(new PinResult(PinResultStatus.Cancelled, null,
        "Cancelled: the calling mod has unloaded (a late call); nothing was queued", 0));

    /// <summary>A new waiting request of <paramref name="mod"/>, registered before the native call (its answer can come on the
    /// client's thread before that call returns).</summary>
    internal static Request Begin(ModContext mod)
    {
        lock (Lock)
        {
            var request = new Request(++_next, mod);
            Waiting.Add(request.Key, request);
            // Caller checked before the spec/service lookup; the mod may have gone since. TryOnRetiring refuses a gone mod
            // (a cleanup stored then would never run): its request is answered Cancelled here, with nothing queued.
            if (!Watched.Contains(mod))
            {
                if (mod.TryOnRetiring(() => Retire(mod))) Watched.Add(mod);
                else Retire(mod);
            }
            // Retirement may have taken its cleanup snapshot since then: register first, then recheck under the same lock as
            // Retire so no request misses both cleanup paths.
            if (!mod.Alive) Retire(mod);
            return request;
        }
    }

    private static Request? Take(ulong key)
    {
        lock (Lock) return Waiting.Remove(key, out var request) ? request : null;
    }

    /// <summary>The admission's answer: queued (the task completes with the native answer), or a refusal now (no native
    /// callback follows: its request goes), or the exception for a misuse. <c>removing</c>: the id of a remove; null for a
    /// create.</summary>
    internal static Task<PinResult> Admitted(Request request, int rc, string api, PinId? removing)
    {
        if (rc == PinsNative.Ok) return request.Done.Task;
        Take(request.Key);
        return rc switch
        {
            PinsNative.Unavailable => Task.FromResult(Unavailable()),
            PinsNative.BufferTooSmall => Task.FromResult(new PinResult(PinResultStatus.QueueFull, null,
                "QueueFull: 1024 pin requests wait for the next client steps; nothing was queued (retry after a later step)", 0)),
            PinsNative.NotFound => Task.FromResult(new PinResult(PinResultStatus.NotFound, null,
                $"NotFound: no live pin {removing}: the id is stale (ids end with their character or session) or the pin is gone", 0)),
            PinsNative.Revoked => Task.FromResult(new PinResult(PinResultStatus.Cancelled, null,
                $"Cancelled: the mod {request.Mod.Info.Id} is unloading; nothing was queued", 0)),
            // create: the one rule kiln.pins checks with game data (the spec is otherwise valid by construction)
            PinsNative.InvalidArgument when removing is null => Task.FromResult(new PinResult(PinResultStatus.Invalid, null,
                "Invalid: the type is not one of the game's marker types (or it is 0)", 0)),
            PinsNative.InvalidArgument => throw new ArgumentException("kiln.pins refused the id", "id"),
            PinsNative.WrongThread => throw new InvalidOperationException($"Markers.Pins.{api}: kiln.pins does not allow this call on this thread"),
            _ => throw Markers.Pins.Unexpected(rc, api),
        };
    }

    /// <summary>Status now, by the native answer (OK or UNAVAILABLE both fill it).</summary>
    internal static PinsStatus Status()
    {
        var t = PinsNative.T;
        if (t == null) return new PinsStatus(PinCapabilities.None, 0, 0, 0, "kiln.pins is not loaded (kiln-markers.dll)");
        PinsNative.Status s = default;
        s.Size = (uint)sizeof(PinsNative.Status);
        var rc = t->Status(&s);
        if (rc != PinsNative.Ok && rc != PinsNative.Unavailable) throw Markers.Pins.Unexpected(rc, nameof(Status));
        var detail = MarkersNative.Text(s.Detail, 255).TrimEnd(' ', ';');
        if (rc != PinsNative.Ok)
            return new PinsStatus(PinCapabilities.None, s.Epoch, 0, s.Sequence, detail.Length > 0 ? detail : "kiln.pins is unavailable");
        return new PinsStatus((PinCapabilities)(s.Capabilities & 15), s.Epoch, (int)s.Count, s.Sequence, detail);
    }

    /// <summary>A refusal for a request kiln.pins cannot take here, with its reason.</summary>
    internal static PinResult Unavailable()
    {
        var detail = Status().Detail;
        return new PinResult(PinResultStatus.Unavailable, null,
            "Unavailable: " + (detail.Length > 0 ? detail : "kiln.pins cannot change pins now"), 0);
    }

    private static readonly string[] Names = ["Accepted", "NotFound", "Full", "NotReady", "Cancelled", "GameRefused"];

    /// <summary>A native completion as a <see cref="PinResult"/>.</summary>
    internal static PinResult Of(PinsNative.Result* r)
    {
        var status = r->Status <= PinsNative.GameRefused ? (PinResultStatus)r->Status : PinResultStatus.GameRefused;
        if (status == PinResultStatus.Accepted) return new PinResult(status, PinsNative.PinOf(&r->Pin), null, r->NativeResult);
        var text = MarkersNative.Text(r->Reason, 255);
        var name = Names[(int)status];
        return new PinResult(status, null, name + ": " + (text.Length > 0 ? text : $"kiln.pins answered status {r->Status}"), r->NativeResult);
    }

    // The native completion, on the client's main thread at its Pre step (never under a native lock). Its user value is
    // the request's key: a key no longer waiting (its mod unloaded) is ignored.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    internal static void OnDone(PinsNative.Result* r, void* user)
    {
        try
        {
            if (Take((ulong)(nint)user) is not { } request) return;
            request.Done.TrySetResult(r != null && r->Size >= (uint)sizeof(PinsNative.Result)
                ? Of(r)
                : new PinResult(PinResultStatus.GameRefused, null, "GameRefused: kiln.pins gave no result", uint.MaxValue));
        }
        catch (Exception x)
        {
            try { Backend.Current.Log(0, LogLevel.Error, $"kiln.pins: a request's answer could not be delivered: {x.Message}"); }
            catch { /* nothing left to say */ }
        }
    }

    // A mod unloads: native drops its waiting work and never calls it again, so its tasks complete here, now.
    private static void Retire(ModContext mod)
    {
        Request[] mine;
        lock (Lock)
        {
            mine = Waiting.Values.Where(r => ReferenceEquals(r.Mod, mod)).ToArray();
            foreach (var r in mine) Waiting.Remove(r.Key);
            Watched.Remove(mod);
        }
        foreach (var r in mine)
            r.Done.TrySetResult(new PinResult(PinResultStatus.Cancelled, null,
                $"Cancelled: the mod {mod.Info.Id} unloaded before kiln.pins answered (a request already running then may have applied; read Markers.Pins.Snapshot)", 0));
    }

    /// <summary>Tests: forget every request and watch.</summary>
    internal static void ForgetAll()
    {
        lock (Lock)
        {
            Waiting.Clear();
            Watched.Clear();
        }
    }
}

/// <summary>Markers.Pins' events: one native subscription for the process (an owner of Kiln's own), whose callback copies
/// each change and raises the handlers, each as code of the mod that added it (as Markers.Changed).</summary>
internal static unsafe class PinEvents
{
    internal static readonly MarkerHandlers<Action<PinEvent>> Handlers = new("Markers.Pins", logFaultOncePerMod: true);

    internal sealed class Subscription(Action<PinEvent> handler) : IDisposable
    {
        private Action<PinEvent>? _handler = handler;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _handler, null) is { } h) Handlers.Remove(h);
        }
    }

    private static readonly object SubscribeLock = new();
    private static ulong _subscription;
    private static long _subscribedEpoch = -1;
    private static ulong _owner;
    private static long _ownerEpoch = -1;

    /// <summary>Subscribes to kiln.pins once per process (again under a new registry binding: the test kit's next harness).
    /// Not subscribed while kiln.pins says no (a dedicated server): the next Subscribe asks again.</summary>
    internal static void EnsureSubscribed()
    {
        var t = PinsNative.T;
        if (t == null) return;
        var epoch = Capabilities.CurrentBinding.Epoch;
        lock (SubscribeLock)
        {
            if (_subscription != 0 && _subscribedEpoch == epoch) return;
            // One process owner per binding, including while Subscribe is unavailable. OwnerCreate allocates a new
            // native row on every call: retrying must not leak another owner each time a mod subscribes in menus/server.
            if (_ownerEpoch != epoch)
            {
                _owner = 0;
                _ownerEpoch = epoch;
            }
            if (_owner == 0) _owner = Backend.Current.OwnerCreate("kiln.pins");
            if (_owner == 0) return;  // no core in this process
            ulong h = 0;
            if (t->Subscribe(_owner, &OnEvent, null, &h) != PinsNative.Ok) return;
            _subscription = h;
            _subscribedEpoch = epoch;
        }
    }

    /// <summary>Tests: forget the subscription and the handlers (the fake table is gone).</summary>
    internal static void Forget()
    {
        lock (SubscribeLock)
        {
            _subscription = 0;
            _subscribedEpoch = -1;
            _owner = 0;
            _ownerEpoch = -1;
        }
        Handlers.Clear();
    }

    internal static PinEvent Of(PinsNative.Event* e)
    {
        var kind = e->Kind is >= PinsNative.Added and <= PinsNative.Reset ? (PinEventKind)e->Kind : PinEventKind.Reset;
        var before = kind is PinEventKind.Removed or PinEventKind.Changed ? PinsNative.PinOf(&e->Before) : null;
        var after = kind is PinEventKind.Added or PinEventKind.Changed ? PinsNative.PinOf(&e->After) : null;
        return new PinEvent(kind, e->Sequence, before, after);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnEvent(PinsNative.Event* e, void* user)
    {
        try
        {
            if (e == null || e->Size < (uint)sizeof(PinsNative.Event)) return;
            var ev = Of(e);
            Handlers.Raise(h => h(ev));
        }
        catch (Exception x)
        {
            try { Backend.Current.Log(0, LogLevel.Error, $"kiln.pins: a change could not be delivered: {x.Message}"); }
            catch { /* nothing left to say */ }
        }
    }
}
