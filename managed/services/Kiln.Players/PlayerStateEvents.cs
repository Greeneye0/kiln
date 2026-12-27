// SPDX-License-Identifier: MIT
// Player state and actions on the event bus: one scan per tick while anyone subscribes (docs/kiln/events.md).
using System.Diagnostics;

namespace Kiln;

/// <summary>Any player state changed: <see cref="State"/> was entered or left. Fires for every state in
/// <see cref="PlayerStates.All"/>, and for states this Kiln has no constant for (a newer game: raw id, <see cref="Name"/>
/// has the game's name). Posted in Pre of the step after the change; on a joined client, for the local player, on the main
/// thread. Observe only.</summary>
public sealed class PlayerStateChangedEvent : KilnEvent
{
    static PlayerStateChangedEvent() => PlayerStateWatch.Start();

    internal PlayerStateChangedEvent(Player p, PlayerStateId state, bool entered, ulong step, PlayerSnapshot snapshot)
    {
        Player = p;
        State = state;
        Entered = entered;
        Step = step;
        Snapshot = snapshot;
    }

    /// <summary>The player whose state changed.</summary>
    public Player Player { get; }
    /// <summary>The state that was entered or left.</summary>
    public PlayerStateId State { get; }
    /// <summary>True: the player entered <see cref="State"/>. False: left it.</summary>
    public bool Entered { get; }
    /// <summary>The player left <see cref="State"/> (<see cref="Entered"/> is false).</summary>
    public bool Left => !Entered;
    /// <summary>The world step the change was seen in.</summary>
    public ulong Step { get; }
    /// <summary>Everything else at that moment (states and action; health only in a read of its own).</summary>
    public PlayerSnapshot Snapshot { get; }
    /// <summary>The game's name of the state.</summary>
    public string Name => PlayerStates.NameOf(State);
    /// <summary>Where the state comes from: the game's enum and field that hold it.</summary>
    public PlayerStateSource Source => PlayerStates.SourceOf(State);

    /// <summary>The player, whether they entered or left, and the state, for a log line.</summary>
    public override string ToString() => $"{Player.Name} {(Entered ? "entered" : "left")} {State} ({Name})";
}

/// <summary>A player started an action: anything the game runs as an action sequence. Every input that does something
/// (attack, dodge, jump, item use, interact, glide, grapple, emote, ...) and every sequence the game starts by itself
/// (hit reaction, death, respawn). <see cref="Trigger"/> says what started it.
/// <para><see cref="CancelableEvent.Cancel"/> stops the sequence before its next event, the way the game ends a sequence
/// whose keep-alive failed: nothing it would do from now on happens. Events in its first step have already run (they are
/// rare: <c>UseItem_Scroll_Meteor</c>, some costs). Server world only (dedicated server and host): on a joined client the server
/// decides, and <see cref="CanCancel"/> is false. The client that started the action played its first frames already;
/// what it shows after a cancel: docs/kiln/services/player-state.md.</para></summary>
public class PlayerActionEvent : CancelableEvent
{
    static PlayerActionEvent() => PlayerStateWatch.Start();

    internal PlayerActionEvent(Player p, PlayerAction action, ulong step, bool canCancel)
    {
        Player = p;
        Action = action;
        Step = step;
        CanCancel = canCancel;
    }

    /// <summary>The player who started the action.</summary>
    public Player Player { get; }
    /// <summary>The action: its sequence, trigger, item and timing.</summary>
    public PlayerAction Action { get; }
    /// <summary>The world step the action was seen starting in.</summary>
    public ulong Step { get; }
    /// <summary>False where a cancel has no effect: a joined client, or a build where the game's reset did not resolve.</summary>
    public bool CanCancel { get; }

    /// <summary>What started it: <see cref="PlayerStateId.ActionPrimary"/>, <see cref="PlayerStateId.ActionEvade"/>,
    /// <see cref="PlayerStateId.ActionGlider"/>, ...</summary>
    public PlayerStateId Trigger => Action.Trigger;
    /// <summary>The input behind it, when one: <see cref="PlayerStateId.InputQuickUse0"/>, ...</summary>
    public PlayerStateId Input => Action.Input;
    /// <summary>The item it uses; <see cref="PlayerItem.IsNone"/> when none.</summary>
    public PlayerItem Item => Action.Item;
    /// <summary>The game's name of what plays: "UseItem_Food_Buff", "Movement_Tool_HangGlider_Start".</summary>
    public string SequenceName => Action.SequenceName;

    /// <summary>The player, the action's sequence and trigger, and the item, for a log line.</summary>
    public override string ToString() => $"{Player.Name} started {SequenceName} ({Trigger}), item {Item}";
}

/// <summary>What a consumable does, by the game's own sequence for it.</summary>
public enum PlayerConsumeKind
{
    /// <summary>A consumable that none of the kinds below describes.</summary>
    Other,
    /// <summary>Food: sequences <c>UseItem_Food_Buff</c>, <c>_Heal_Buff</c>, <c>_Bad</c>.</summary>
    Food,
    /// <summary>Drink: <c>UseItem_Food_Liquid_*</c>. The game treats it as food otherwise.</summary>
    Drink,
    /// <summary>Potions and flasks: <c>UseItem_Potion_*</c>, <c>UseItem_Flask_*</c>.</summary>
    Potion,
    /// <summary><c>UseItem_Bandage_*</c>.</summary>
    Bandage,
    /// <summary><c>UseItem_Scroll_*</c>.</summary>
    Scroll,
}

/// <summary>A player started eating, drinking or using another consumable. Posted before the item is used up: food goes at
/// 0.4 s into its sequence, a drink at 0.05 s, a potion at 0.3 s. <see cref="CancelableEvent.Cancel"/>: no item
/// used, no buff. A hit or dodge can still stop it after this event: for "it really happened" use
/// <see cref="PlayerConsumedEvent"/>. <see cref="PlayerActionEvent"/> handlers get this event too.</summary>
public sealed class PlayerConsumeEvent : PlayerActionEvent
{
    static PlayerConsumeEvent() => PlayerStateWatch.Start();

    internal PlayerConsumeEvent(Player p, PlayerAction action, ulong step, bool canCancel, PlayerConsumeKind kind, IReadOnlyList<PlayerBuff> buffs)
        : base(p, action, step, canCancel)
    {
        Kind = kind;
        Buffs = buffs;
    }

    /// <summary>What the consumable is, by the game's sequence for it.</summary>
    public PlayerConsumeKind Kind { get; }
    /// <summary>Buffs the item gives (its applied buff). Empty for items that work through an impact program, such as
    /// health potions.</summary>
    public IReadOnlyList<PlayerBuff> Buffs { get; }
    /// <summary>The consumable is food (<see cref="Kind"/> is <see cref="PlayerConsumeKind.Food"/>).</summary>
    public bool IsFood => Kind == PlayerConsumeKind.Food;
    /// <summary>The consumable is a drink (<see cref="Kind"/> is <see cref="PlayerConsumeKind.Drink"/>).</summary>
    public bool IsDrink => Kind == PlayerConsumeKind.Drink;

    /// <summary>The player, the item and its kind, for a log line.</summary>
    public override string ToString() => $"{Player.Name} consumes {Item} ({Kind})";
}

/// <summary>A consumable was really used: the stack in its slot went down during the use. Posted in Pre of the step after.
/// Items that are not used up (the refillable water pouch) never raise it. Observe only.</summary>
public sealed class PlayerConsumedEvent : KilnEvent
{
    static PlayerConsumedEvent() => PlayerStateWatch.Start();

    internal PlayerConsumedEvent(Player p, PlayerItem item, PlayerConsumeKind kind, IReadOnlyList<PlayerBuff> buffs, int left)
    {
        Player = p;
        Item = item;
        Kind = kind;
        Buffs = buffs;
        Left = left;
    }

    /// <summary>The player who used the consumable.</summary>
    public Player Player { get; }
    /// <summary>The item that was used.</summary>
    public PlayerItem Item { get; }
    /// <summary>What the consumable is, by the game's sequence for it.</summary>
    public PlayerConsumeKind Kind { get; }
    /// <summary>Buffs the item gives. Empty for items that work through an impact program, such as health potions.</summary>
    public IReadOnlyList<PlayerBuff> Buffs { get; }
    /// <summary>What is left in the slot.</summary>
    public int Left { get; }
}

/// <summary>A player's action ended: it finished, was replaced or was canceled. Observe only.</summary>
public sealed class PlayerActionEndedEvent : KilnEvent
{
    static PlayerActionEndedEvent() => PlayerStateWatch.Start();

    internal PlayerActionEndedEvent(Player p, PlayerAction action, TimeSpan seen, bool canceled)
    {
        Player = p;
        Action = action;
        Duration = seen;
        Canceled = canceled;
    }

    /// <summary>The player whose action ended.</summary>
    public Player Player { get; }
    /// <summary>The action that ended.</summary>
    public PlayerAction Action { get; }
    /// <summary>Wall time it was seen running.</summary>
    public TimeSpan Duration { get; }
    /// <summary>A handler of <see cref="PlayerActionEvent"/> canceled it.</summary>
    public bool Canceled { get; }
}

/// <summary>A player jumped. Observe only: cancel the action behind it through <see cref="PlayerActionEvent"/>.</summary>
public sealed class PlayerJumpEvent : KilnEvent
{
    static PlayerJumpEvent() => PlayerStateWatch.Start();

    internal PlayerJumpEvent(Player p, PlayerStateId type, int count)
    {
        Player = p;
        Type = type;
        Count = count;
    }

    /// <summary>The player who jumped.</summary>
    public Player Player { get; }
    /// <summary><see cref="PlayerStateId.JumpDefault"/>, <see cref="PlayerStateId.JumpDoubleDefault"/>, ...</summary>
    public PlayerStateId Type { get; }
    /// <summary>Jumps since the last landing.</summary>
    public int Count { get; }
    /// <summary>The jump was a double jump (<see cref="Type"/> is one of the <c>JumpDouble*</c> states).</summary>
    public bool IsDoubleJump => Type is PlayerStateId.JumpDoubleDefault or PlayerStateId.JumpDoubleSprint or PlayerStateId.JumpDoubleMountain;
}

/// <summary>A player started or stopped gliding. To stop a glide before it starts, cancel the
/// <see cref="PlayerActionEvent"/> with <see cref="PlayerStateId.ActionGlider"/>. Observe only.</summary>
public sealed class PlayerGlideEvent : KilnEvent
{
    static PlayerGlideEvent() => PlayerStateWatch.Start();

    internal PlayerGlideEvent(Player p, bool started, PlayerItem glider, PlayerItem shown, TimeSpan duration)
    {
        Player = p;
        Started = started;
        Glider = glider;
        ShownGlider = shown;
        Duration = duration;
    }

    /// <summary>The player who started or stopped gliding.</summary>
    public Player Player { get; }
    /// <summary>True: the glide started. False: it ended.</summary>
    public bool Started { get; }
    /// <summary>The glide ended (<see cref="Started"/> is false).</summary>
    public bool Ended => !Started;
    /// <summary>The glider in the player's equipment slot: the one that flies, with its stats. What the player is seen with
    /// is <see cref="ShownGlider"/>.</summary>
    public PlayerItem Glider { get; }
    /// <summary>The glider everybody sees: <see cref="Glider"/>, unless a cosmetic glider or a mod's
    /// <c>Visuals.Set</c> shows another one. An effect that belongs to a glider's look goes by this one. It is the wing the
    /// glide opened with, also when the glide ends. Since 1.0.</summary>
    public PlayerItem ShownGlider { get; }
    /// <summary>How long the glide lasted (wall time); zero at the start.</summary>
    public TimeSpan Duration { get; }
}

/// <summary>Something changed in a player's equipment: seen within 4 steps. Observe only.</summary>
public sealed class PlayerEquipmentChangedEvent : KilnEvent
{
    static PlayerEquipmentChangedEvent() => PlayerStateWatch.Start();

    internal PlayerEquipmentChangedEvent(Player p, PlayerEquipSlot slot, PlayerItem before, PlayerItem now)
    {
        Player = p;
        Slot = slot;
        Before = before;
        Now = now;
    }

    /// <summary>The player whose equipment changed.</summary>
    public Player Player { get; }
    /// <summary>The slot that changed.</summary>
    public PlayerEquipSlot Slot { get; }
    /// <summary>The item in the slot before; <see cref="PlayerItem.IsNone"/> when it was empty.</summary>
    public PlayerItem Before { get; }
    /// <summary>The item in the slot now; <see cref="PlayerItem.IsNone"/> when it is empty.</summary>
    public PlayerItem Now { get; }
    /// <summary>The slot holds an item now (<see cref="Now"/> is not none).</summary>
    public bool Equipped => !Now.IsNone;
}

/// <summary>The selected action bar slot or the item in hand changed: seen within 4 steps. Observe only.</summary>
public sealed class PlayerHotbarChangedEvent : KilnEvent
{
    static PlayerHotbarChangedEvent() => PlayerStateWatch.Start();

    internal PlayerHotbarChangedEvent(Player p, int before, int now, PlayerItem heldBefore, PlayerItem held)
    {
        Player = p;
        Before = before;
        Now = now;
        HeldBefore = heldBefore;
        Held = held;
    }

    /// <summary>The player whose action bar or held item changed.</summary>
    public Player Player { get; }
    /// <summary>The selected action bar slot before; -1 when unknown.</summary>
    public int Before { get; }
    /// <summary>The selected action bar slot now; -1 when unknown.</summary>
    public int Now { get; }
    /// <summary>The item in hand before.</summary>
    public PlayerItem HeldBefore { get; }
    /// <summary>The item in hand now.</summary>
    public PlayerItem Held { get; }
}

/// <summary>A client sent a versioned action: anything the game's menus and input send as a command, named by the game's own
/// field. <c>changeEquipmentAction</c>, <c>inventoryTransferAction</c>, <c>playerCraftingAction</c>, <c>teleportAction</c>,
/// <c>unlockSkillAction</c>, <c>selectDialogOptionAction</c>, <c>triggerEmoteAction</c>, <c>adminSetDaytime</c>: all of them are in
/// <see cref="PlayerStates.ClientActions"/>. Posted in Pre.
/// <para>The game takes a client's input in during the sim step and runs the action in that same step, before any Pre
/// could see it. So while a handler listens, Kiln holds each action <see cref="CanCancel"/> covers for one step, right
/// before the game's programs, and posts it in the next Pre: it has not run yet. Not canceled, the game runs it in that
/// step (one step late: about 17 ms with a client joined). <see cref="CancelableEvent.Cancel"/> marks its version
/// consumed, so the game skips it the way it ignores an old version, and it never runs. The client is not told, and
/// what it shows depends on the action: docs/kiln/services/player-state.md.</para>
/// <para>Where <see cref="CanCancel"/> is false a cancel does nothing, and a client's action has already run when the
/// event comes: a joined client, or a build where Kiln's hold point did not resolve
/// (<see cref="PlayerStateServiceStatus.ClientActionCancel"/>).</para></summary>
public sealed class PlayerClientActionEvent : CancelableEvent
{
    static PlayerClientActionEvent() => PlayerStateWatch.Start();

    internal PlayerClientActionEvent(Player p, PlayerClientActionInfo info, uint version, byte[] payload, bool canCancel, DecisionId decisionId = default)
    {
        Player = p;
        Action = info;
        Version = version;
        Payload = payload;
        CanCancel = canCancel;
        DecisionId = decisionId;
    }

    /// <summary>The decision this held action is part of when a typed equipment handler decides it as well
    /// (<c>PlayerEquippingEvent</c> in Kiln.Items, for <c>changeEquipmentAction</c> and <c>swapEquipmentSetAction</c>):
    /// the same id is on that event and on the <see cref="DecisionCompletedEvent"/> that ends it, and the action is
    /// canceled when this event's handlers OR the typed ones canceled. The default id otherwise (no typed handler
    /// listens, or the action has already run). Since 0.2.0-dev.29.</summary>
    public DecisionId DecisionId { get; }

    /// <summary>The player whose client sent the action.</summary>
    public Player Player { get; }
    /// <summary>Which action it is: its number, the game's field name and the size of its struct.</summary>
    public PlayerClientActionInfo Action { get; }
    /// <summary>The game's field name: "changeEquipmentAction".</summary>
    public string Name => Action.Name;
    /// <summary>The action's version number as the client sent it. A cancel marks it consumed, which is how the game skips it.</summary>
    public uint Version { get; }
    /// <summary>The action's struct as the client sent it (layout: the game's reflection of the field's type).</summary>
    public byte[] Payload { get; }
    /// <summary>True: Kiln holds the action and the game has not run it; a cancel stops it. False: a cancel does nothing
    /// (a joined client, or a build where client actions cannot be held; a client's action has already run).</summary>
    public bool CanCancel { get; }

    /// <summary>The player, the action's name and its version, for a log line.</summary>
    public override string ToString() => $"{Player.Name} sent {Name} v{Version}";
}

/// <summary>The one scan behind the events: runs per tick only while a handler subscribes.</summary>
internal static unsafe class PlayerStateWatch
{
    private const int MaxPlayers = 64;
    private const int ExtraEvery = 6, EquipEvery = 4, RosterEvery = 60, ArmedMs = 60_000;

    private sealed class Slot
    {
        public uint Entity;
        public Player? Player;
        public bool HasPrev;
        public PlayerStates.Native.Snapshot Prev;
        public ushort DerivedOn, DerivedKnown, ActionBits;
        public PlayerAction? Running;
        public long RunningSinceMs;
        public long GlideSinceMs;
        public PlayerItem? GlideShown;   // includes the worn wing when there was no override at the start
        public PlayerStates.Native.Equipment Equip;
        public bool HasEquip;
        // the consumable in use, to see it go
        public ulong UseSlot;
        public uint UseItem, UseStack, UseSequence;
        public long UseTime;
        public int UseGrace;
        public PlayerConsumeKind UseKind;
        public IReadOnlyList<PlayerBuff> UseBuffs = [];
    }

    private static readonly object Lock = new();
    private static IDisposable? _tick;
    private static readonly List<Slot> Slots = new();
    private static readonly HashSet<uint> Extra = new();
    private static ulong _rosterSeq = ulong.MaxValue;
    private static long _armedUntil;
    private static long _ticks;
    private static uint[] _ids = new uint[MaxPlayers];
    private static PlayerStates.Native.Snapshot[] _cur = new PlayerStates.Native.Snapshot[MaxPlayers];
    private static volatile Dictionary<uint, PlayerSnapshot>? _last;
    private static string[]? _equipCheck;
    private static bool? _cancelSupported;
    internal static long LastPumpNs, PumpRuns, PumpTotalNs;

    public static void Start()
    {
        lock (Lock)
        {
            if (_tick is not null) return;
            _tick = ServiceTick.Add("kiln.playerstate events", Pump);
        }
    }

    public static void ArmForOtherThreads()
    {
        Volatile.Write(ref _armedUntil, Environment.TickCount64 + ArmedMs);
        Start();
    }

    public static PlayerSnapshot? LastSnapshot(EntityId e) => _last?.GetValueOrDefault(e.Value);

    public static void WatchExtra(EntityId e, bool on)
    {
        lock (Lock)
        {
            if (on) Extra.Add(e.Value);
            else Extra.Remove(e.Value);
            _rosterSeq = ulong.MaxValue;
        }
        Start();
    }

    private static void Refresh()
    {
        var seq = Players.LastSequence;
        if (seq == _rosterSeq && _ticks % RosterEvery != 0) return;
        _rosterSeq = seq;
        var keep = new List<Slot>();
        var seen = new HashSet<uint>();
        IReadOnlyList<Player> all = [];
        try
        {
            if (Players.Available) all = Players.All;
        }
        catch (NotSupportedException)
        {
        }
        void Add(uint e, Player? p)
        {
            if (e == 0 || !seen.Add(e)) return;
            var s = Slots.Find(x => x.Entity == e) ?? new Slot { Entity = e };
            s.Player = p ?? s.Player ?? new Player { Entity = new EntityId(e), State = PlayerState.InGame };
            keep.Add(s);
        }
        foreach (var p in all) Add(p.Entity.Value, p);
        lock (Lock)
            foreach (var e in Extra) Add(e, null);
        var t = PlayerStates.T;
        if (t != null && PlayerStates.Native.Has(t, &t->LocalPlayer) && t->LocalPlayer != null)
        {
            var local = t->LocalPlayer();
            if (local != 0) Add(local, null);
        }
        Slots.Clear();
        Slots.AddRange(keep);
        if (Slots.Count > MaxPlayers) Slots.RemoveRange(MaxPlayers, Slots.Count - MaxPlayers);
    }

    private static void Pump(in TickInfo tick)
    {
        var stateSubs = Events.HasSubscribers<PlayerStateChangedEvent>();
        var actionSubs = Events.HasSubscribers<PlayerActionEvent>() || Events.HasSubscribers<PlayerConsumeEvent>() ||
                         Events.HasSubscribers<PlayerActionEndedEvent>() || Events.HasSubscribers<PlayerConsumedEvent>();
        var jumpSubs = Events.HasSubscribers<PlayerJumpEvent>();
        var glideSubs = Events.HasSubscribers<PlayerGlideEvent>();
        var equipSubs = Events.HasSubscribers<PlayerEquipmentChangedEvent>() || Events.HasSubscribers<PlayerHotbarChangedEvent>();
        var clientSubs = Events.HasSubscribers<PlayerClientActionEvent>();
        var typed = ClientActionDecisions.Typed is { On: true } ty ? ty : null;  // Kiln.Items' typed equipment decisions
        var named = ClientActionFilters.Wanted();  // Kiln services' named filters (Kiln.Blocks' station buttons)
        var armed = Volatile.Read(ref _armedUntil) > Environment.TickCount64;
        if (!clientSubs) StopHolding();
        if (typed is null) StopTypedLease();
        if (named.Count == 0) StopNamedLease();
        if (!stateSubs && !actionSubs && !jumpSubs && !glideSubs && !equipSubs && !clientSubs && typed is null && named.Count == 0 && !armed)
        {
            if (Slots.Count > 0)
            {
                Slots.Clear();
                _rosterSeq = ulong.MaxValue;
            }
            _last = null;
            return;
        }
        var t = PlayerStates.T;
        if (t == null) return;
        var t0 = Stopwatch.GetTimestamp();
        _ticks++;
        Refresh();
        var n = Slots.Count;
        if (n == 0) return;
        for (var i = 0; i < n; i++)
        {
            _ids[i] = Slots[i].Entity;
            _cur[i].Size = (uint)sizeof(PlayerStates.Native.Snapshot);
        }
        // Only what someone listens to is read: one component per player for actions alone.
        var extra = (stateSubs || armed) && (_ticks % ExtraEvery == 0 || !Slots[0].HasPrev);
        var want = PlayerStates.Native.WantActor;
        if (stateSubs || jumpSubs || armed) want |= PlayerStates.Native.WantMotion;
        if (stateSubs || clientSubs || typed is not null || named.Count > 0 || armed) want |= PlayerStates.Native.WantInput;
        if (extra) want |= PlayerStates.Native.WantExtra | PlayerStates.Native.WantBaseZone;
        if (armed) want |= PlayerStates.Native.WantVitals;
        int rc;
        fixed (uint* ids = _ids)
        fixed (PlayerStates.Native.Snapshot* cur = _cur)
            rc = t->Scan(ids, (uint)n, want, cur);
        if (rc != PlayerStates.Native.Ok) return;
        _cancelSupported ??= PlayerStates.Status is { Cancel: true };
        var canCancel = _cancelSupported == true && _cur[0].World == 0;
        var holding = clientSubs && Hold(t, n);
        var leased = typed is not null && TypedLease(t, n, typed);
        var namedLeased = named.Count > 0 && NamedLease(t, n, named);
        if (holding || leased || namedLeased) PostHeldClientActions(t, typed, tick.Step);
        for (var i = 0; i < n; i++)
        {
            var s = Slots[i];
            if (_cur[i].Known == 0)
            {
                s.HasPrev = false;
                continue;
            }
            if (clientSubs) PostClientActions(s, in _cur[i], holding, t);
            Process(s, ref _cur[i], want, extra, stateSubs, actionSubs, jumpSubs, glideSubs, canCancel, tick.Step, t);
        }
        if (equipSubs && _ticks % EquipEvery == 0) PumpEquipment(t);
        if (armed)
        {
            var d = new Dictionary<uint, PlayerSnapshot>(n);
            for (var i = 0; i < n; i++)
                if (_cur[i].Known != 0) d[_cur[i].Entity] = new PlayerSnapshot(in _cur[i]);
            _last = d;
        }
        var ns = (Stopwatch.GetTimestamp() - t0) * (1_000_000_000L / Stopwatch.Frequency);
        LastPumpNs = ns;
        PumpTotalNs += ns;
        PumpRuns++;
    }

    // Holding: the server world only, while a handler listens, renewed every Pre (the native side lets everything run and
    // stops holding by itself when that stops).
    private static bool? _holdSupported;
    private static bool _holding;

    private static bool Hold(PlayerStates.Native.Table* t, int n)
    {
        _holdSupported ??= PlayerStates.Status is { ClientActionCancel: true };
        if (_holdSupported != true || _cur[0].World != 0) return false;
        int rc;
        fixed (uint* ids = _ids)
            rc = t->ClientActionHold(ids, (uint)n);
        _holding = rc == PlayerStates.Native.Ok;
        return _holding;
    }

    private static void StopHolding()
    {
        if (!_holding) return;
        _holding = false;
        var t = PlayerStates.T;
        if (t != null) t->ClientActionHold(null, 0);  // what is held runs
    }

    // The typed equipment decisions' own lease (since 0.2.0-dev.29, kiln.playerstate client_action_interest): only the
    // actions the typed side decides, only for the players it asks for, so an equipment listener does not delay any
    // other client action by a step. Renewed every Pre like the legacy hold.
    private static ulong _leaseOwner;
    private static bool _leased;
    private static uint[] _leaseActions = [];
    private static int _leaseActionsOf = -1;

    private static bool TypedLease(PlayerStates.Native.Table* t, int n, ClientActionDecisions.ITyped typed)
    {
        if (_cur[0].World != 0 || !PlayerStates.Native.Has(t, &t->ClientActionInterest) || t->ClientActionInterest == null || PlayerStates.Status is not { ClientActionCancel: true })
            return false;
        var all = PlayerStates.ClientActions;
        if (_leaseActionsOf != all.Count)
        {
            _leaseActions = all.Where(a => a.CanCancel && typed.KindOf(a.Name) != 0).Select(a => (uint)a.Index).ToArray();
            _leaseActionsOf = all.Count;
        }
        if (_leaseActions.Length == 0) return false;
        if (_leaseOwner == 0) _leaseOwner = Backend.Current.OwnerCreate("kiln.players.typed-hold");
        if (_leaseOwner == 0) return false;
        // every watched player, or those the typed filters name (an id that is no watched player widens to all: the
        // typed event's own filter then picks)
        var interest = typed.Interest();
        var ids = new List<uint>(n);
        var everyone = interest.All || interest.Entities.Any(e => !Slots.Exists(s => s.Entity == e));
        for (var i = 0; i < n; i++)
            if (everyone || Array.BinarySearch(interest.Entities, _ids[i]) >= 0) ids.Add(_ids[i]);
        if (ids.Count == 0)
        {
            StopTypedLease();
            return false;
        }
        int rc;
        var list = ids.ToArray();
        fixed (uint* e = list)
        fixed (uint* a = _leaseActions)
            rc = t->ClientActionInterest(_leaseOwner, e, (uint)list.Length, a, (uint)_leaseActions.Length);
        _leased = rc == PlayerStates.Native.Ok;
        return _leased;
    }

    private static void StopTypedLease()
    {
        if (!_leased) return;
        _leased = false;
        var t = PlayerStates.T;
        if (t != null && PlayerStates.Native.Has(t, &t->ClientActionInterest) && t->ClientActionInterest != null) t->ClientActionInterest(_leaseOwner, null, 0, null, 0);  // what it held runs
    }

    // The named filters' own lease (since 0.2.0-dev.32.17, ClientActionFilters): only the actions they name, for every
    // watched player, so a filter (Kiln.Blocks' station buttons) does not delay any other client action by a step.
    private static ulong _namedOwner;
    private static bool _namedLeased;
    private static uint[] _namedActions = [];
    private static string _namedKey = "";
    private static int _namedOf = -1;

    private static bool NamedLease(PlayerStates.Native.Table* t, int n, IReadOnlyList<string> names)
    {
        if (_cur[0].World != 0 || !PlayerStates.Native.Has(t, &t->ClientActionInterest) || t->ClientActionInterest == null || PlayerStates.Status is not { ClientActionCancel: true })
            return false;
        var all = PlayerStates.ClientActions;
        var key = string.Join(",", names);
        if (_namedOf != all.Count || !string.Equals(_namedKey, key, StringComparison.Ordinal))
        {
            _namedActions = all.Where(a => a.CanCancel && names.Contains(a.Name)).Select(a => (uint)a.Index).ToArray();
            _namedOf = all.Count;
            _namedKey = key;
        }
        if (_namedActions.Length == 0)
        {
            StopNamedLease();
            return false;
        }
        if (_namedOwner == 0) _namedOwner = Backend.Current.OwnerCreate("kiln.players.named-hold");
        if (_namedOwner == 0) return false;
        int rc;
        fixed (uint* e = _ids)
        fixed (uint* a = _namedActions)
            rc = t->ClientActionInterest(_namedOwner, e, (uint)n, a, (uint)_namedActions.Length);
        _namedLeased = rc == PlayerStates.Native.Ok;
        return _namedLeased;
    }

    private static void StopNamedLease()
    {
        if (!_namedLeased) return;
        _namedLeased = false;
        var t = PlayerStates.T;
        if (t != null && PlayerStates.Native.Has(t, &t->ClientActionInterest) && t->ClientActionInterest != null) t->ClientActionInterest(_namedOwner, null, 0, null, 0);  // what it held runs
    }

    /// <summary>Kiln.Players' side of <see cref="ClientActionDecisions"/>, registered at its start.</summary>
    internal sealed class TypedIntake : ClientActionDecisions.IIntake
    {
        public static readonly TypedIntake Instance = new();

        /// <summary>The capability row of the typed equipment verdict (Kiln.Items' PlayerEquippingEvent).</summary>
        public const string EquipRow = "events.equip";

        /// <summary>PlayersStartup: offers the intake to Kiln.Items and, where kiln.playerstate cannot hold an equipment
        /// input without holding every client action (an older kiln-players.dll, no hold point), turns events.equip off
        /// with the reason: the typed verdict is refused rather than widened to every action.</summary>
        public static void Register()
        {
            ClientActionDecisions.SetIntake(Instance);
            if (Instance.WhyNotSelective() is not { } why || PlayerStates.T == null) return;  // no table: kiln.playerstate's own row says so
            if (Capabilities.Get(EquipRow) is { State: CapabilityState.Unavailable }) return;
            Capabilities.Report(EquipRow, CapabilityState.Unavailable, PlayerStates.T != null && PlayerStates.Status is { ClientActionCancel: true } ? CapabilityReason.ServiceOlder : CapabilityReason.SymbolMissing, why);
        }

        public void Start() => PlayerStateWatch.Start();

        public string? WhyNotSelective()
        {
            var t = PlayerStates.T;
            if (t == null) return "kiln.playerstate is not here";
            if (!PlayerStates.Native.Has(t, &t->ClientActionInterest) || t->ClientActionInterest == null)
                return "this kiln-players.dll is older than 0.2.0-dev.29: it cannot hold equipment inputs alone (client_action_interest)";
            if (PlayerStates.Status is not { ClientActionCancel: true })
                return "client actions cannot be held on this build (the hold point did not resolve)";
            return null;
        }

        public string? WhyNotHeld(string action)
        {
            if (WhyNotSelective() is { } why) return why;
            var info = PlayerStates.ClientActions.FirstOrDefault(a => string.Equals(a.Name, action, StringComparison.Ordinal));
            if (info is null) return $"kiln.playerstate does not list the client action {action} on this build";
            return info.CanCancel ? null : $"kiln.playerstate cannot hold the client action {action} on this build";
        }
    }

    // The actions held in the last step: the game has not run them. Each gets its answer before the next step, once. This is
    // the one reader of kiln.playerstate's held actions (chapter 07 §4.4): an action the typed equipment side decides
    // gets one decision (kind 16 or 17), the generic event first, the typed one in the broker's pump right after, and
    // the game is told "cancel" when either side canceled.
    private static void PostHeldClientActions(PlayerStates.Native.Table* t, ClientActionDecisions.ITyped? typed, ulong step)
    {
        const int Batch = 8;
        var all = PlayerStates.ClientActions;
        var generic = Events.HasSubscribers<PlayerClientActionEvent>();
        var buf = stackalloc PlayerStates.Native.HeldAction[Batch];
        List<(DecisionId Id, ClientActionDecisions.Held Held)>? opened = null;
        while (true)
        {
            for (var k = 0; k < Batch; k++) buf[k].Size = (uint)sizeof(PlayerStates.Native.HeldAction);
            uint count = 0;
            var rc = t->ClientActionHeld(buf, Batch, &count);
            for (var k = 0; k < (int)count; k++)
            {
                ref var h = ref buf[k];
                var cancel = false;
                if (h.Index < (uint)all.Count)
                {
                    var payload = new byte[Math.Min(h.Bytes, (uint)PlayerStates.Native.HeldAction.PayloadBytes)];
                    fixed (byte* src = h.Payload)
                        new ReadOnlySpan<byte>(src, payload.Length).CopyTo(payload);
                    var entity = h.Entity;
                    var info = all[(int)h.Index];
                    var held = BeginTyped(typed, entity, h.Index, h.Version, info.Name, payload, out var id);
                    string? canceledBy = null;
                    if (generic)
                    {
                        var player = Slots.Find(x => x.Entity == entity)?.Player ?? new Player { Entity = new EntityId(entity), State = PlayerState.InGame };
                        var ev = Events.Post(new PlayerClientActionEvent(player, info, h.Version, payload, true, id));
                        cancel = ev.Canceled;
                        canceledBy = ev.CanceledBy;
                    }
                    // the named filters of this action (since 0.2.0-dev.32.17), after the generic event: one verdict
                    var filtered = ClientActionFilters.Decide(info.Name, entity, h.Version, payload, cancel);
                    if (filtered != cancel)
                    {
                        cancel = filtered;
                        canceledBy = filtered ? "kiln" : null;
                    }
                    if (held is not null)
                    {
                        held.GenericCanceled = cancel;
                        held.GenericCanceledBy = canceledBy;
                        (opened ??= []).Add((id, held));
                        continue;  // answered below, after the typed side decided
                    }
                }
                t->ClientActionDecide(h.Entity, h.Index, h.Version, cancel ? 1u : 0u);
            }
            if (rc != PlayerStates.Native.BufferTooSmall) break;
        }
        if (opened is null) return;
        // the decisions just filed are due in this Pre (kind 16/17: one-Pre hold): the broker dispatches them now, and
        // Kiln.Items' producer posts the typed event with the generic vote as its prior
        foreach (var (held, cancel) in ClientActionDecisions.Finish(step, opened))
            t->ClientActionDecide(held.Entity, held.Index, held.Version, cancel ? 1u : 0u);
    }

    // Files the typed decision of one held action (ClientActionDecisions.Begin); a fault leaves the generic answer.
    private static ClientActionDecisions.Held? BeginTyped(ClientActionDecisions.ITyped? typed, uint entity, uint index, uint version, string name,
        byte[] payload, out DecisionId id)
    {
        id = default;
        try
        {
            return ClientActionDecisions.Begin(typed, entity, index, version, name, payload, out id);
        }
        catch (Exception e)
        {
            ModLogOnce($"the typed equipment decision of {name} could not be filed; the generic answer stands: {e.Message}");
            return null;
        }
    }

    // Versions seen in Pre. These have already run: the game took them in and ran them during the last step. While Kiln
    // holds, the actions it can hold come from PostHeldClientActions instead, and only the others are reported here.
    private static void PostClientActions(Slot s, in PlayerStates.Native.Snapshot cur, bool holding, PlayerStates.Native.Table* t)
    {
        var bit = 1u << PlayerStates.Native.KnownClientActions;
        if (!s.HasPrev || (cur.Known & bit) == 0 || (s.Prev.Known & bit) == 0) return;
        var all = PlayerStates.ClientActions;
        fixed (uint* now = cur.ClientVersions)
        fixed (uint* was = s.Prev.ClientVersions)
            for (var i = 0; i < all.Count; i++)
            {
                if (now[i] == was[i]) continue;
                var info = all[i];
                if (holding && info.CanCancel) continue;
                var payload = new byte[info.Bytes];
                fixed (byte* b = payload)
                {
                    uint n = 0;
                    t->ClientActionBytes(cur.Entity, (uint)i, b, (uint)payload.Length, &n);
                }
                var ev = Events.Post(new PlayerClientActionEvent(s.Player!, info, now[i], payload, false));
                if (ev.Canceled) ModLogOnce("a handler canceled a client action that had already run (CanCancel false): nothing changed");
            }
    }

    private static void Process(Slot s, ref PlayerStates.Native.Snapshot cur, uint want, bool extra, bool stateSubs, bool actionSubs, bool jumpSubs, bool glideSubs,
        bool canCancel, ulong step, PlayerStates.Native.Table* t)
    {
        if (!s.HasPrev)
        {
            s.ActionBits = PlayerStates.ActionBits(in cur);
            PlayerStates.ComputeDerived(in cur, s.ActionBits, out s.DerivedOn, out s.DerivedKnown);
            s.Prev = cur;
            s.HasPrev = true;
            s.Running = cur.Action.Sequence != 0 && cur.HasAction != 0 ? PlayerStates.ActionOf(in cur) : null;
            s.RunningSinceMs = Environment.TickCount64;
            return;
        }
        var player = s.Player!;
        var actionChanged = cur.HasAction != 0 && (cur.Action.Sequence != s.Prev.Action.Sequence || cur.Action.TriggerTime != s.Prev.Action.TriggerTime);
        if (actionChanged)
        {
            // what ran before has ended
            if (s.Running is { } was && actionSubs && Events.HasSubscribers<PlayerActionEndedEvent>())
                Events.Post(new PlayerActionEndedEvent(player, was, TimeSpan.FromMilliseconds(Environment.TickCount64 - s.RunningSinceMs), false));
            s.Running = null;
            if (cur.Action.Sequence != 0)
            {
                var action = PlayerStates.ActionOf(in cur);
                s.Running = action;
                s.RunningSinceMs = Environment.TickCount64;
                if (actionSubs && StartAction(s, player, action, ref cur, canCancel, step, t))
                {
                    // canceled: over at once, and the read above still shows the sequence's own state bits
                    if (Events.HasSubscribers<PlayerActionEndedEvent>())
                        Events.Post(new PlayerActionEndedEvent(player, action, TimeSpan.Zero, true));
                    s.Running = null;
                    var e = cur.Entity;
                    cur.Size = (uint)sizeof(PlayerStates.Native.Snapshot);
                    fixed (PlayerStates.Native.Snapshot* c = &cur)
                        t->Scan(&e, 1, want, c);
                }
            }
        }
        if (actionChanged) s.ActionBits = PlayerStates.ActionBits(in cur);
        if (s.UseItem != 0) WatchConsume(s, player, t);
        if (jumpSubs && cur.HasJump != 0 && cur.LastJumpTime != s.Prev.LastJumpTime && cur.LastJumpTime != 0)
        {
            ulong v;
            fixed (ulong* p = cur.Values) v = p[9];
            Events.Post(new PlayerJumpEvent(player, PlayerStates.IdOfRaw(9, v), cur.JumpCount));
        }
        // on ticks without the extra sources those keep their last value, so nothing looks changed
        if (!extra) CarryExtra(ref cur, in s.Prev);
        PlayerStates.ComputeDerived(in cur, s.ActionBits, out var derivedOn, out var derivedKnown);
        if (glideSubs) PostGlide(s, player, in cur, t);
        if (stateSubs) PostChanges(s, player, in cur, derivedOn, derivedKnown, step);
        s.DerivedOn = derivedOn;
        s.DerivedKnown = derivedKnown;
        s.Prev = cur;
    }

    private static void CarryExtra(ref PlayerStates.Native.Snapshot cur, in PlayerStates.Native.Snapshot prev)
    {
        fixed (ulong* c = cur.Values)
        fixed (ulong* p = prev.Values)
            for (var id = 12; id <= 21; id++)
                c[id] = p[id];
        const uint extraMask = 0x3FF000;  // sources 12..21
        cur.Known = (cur.Known & ~extraMask) | (prev.Known & extraMask);
        cur.InBase = prev.InBase;
        cur.HasBuffs = prev.HasBuffs;
        cur.FoodBuffs = prev.FoodBuffs;
        cur.Buffs = prev.Buffs;
        cur.Debuffs = prev.Debuffs;
        cur.RestedBuff = prev.RestedBuff;
        cur.TerrainDebuff = prev.TerrainDebuff;
        cur.Hungry = prev.Hungry;
    }

    // Posts the action's event; true when a handler canceled it and the cancel took.
    private static bool StartAction(Slot s, Player player, PlayerAction action, ref PlayerStates.Native.Snapshot cur, bool canCancel, ulong step, PlayerStates.Native.Table* t)
    {
        var consumable = action.Item.Category == "Consumables" || action.Item.SlotType == "Consumable";
        var isUse = consumable && action.Trigger is PlayerStateId.ActionPrimary or PlayerStateId.ActionPrimary_Tap or PlayerStateId.ActionPrimary_Hold;
        PlayerActionEvent ev;
        if (isUse)
        {
            var kind = KindOf(action.SequenceName);
            var buffs = PlayerStates.BuffsGivenBy(action.Item);
            ev = new PlayerConsumeEvent(player, action, step, canCancel, kind, buffs);
            // watch the stack to see the item go
            uint stack = 0, item = 0;
            if (t->SlotItem(cur.Action.UsedSlot, &item, &stack, null) == PlayerStates.Native.Ok && item == action.Item.Id && stack > 0)
            {
                s.UseSlot = cur.Action.UsedSlot;
                s.UseItem = item;
                s.UseStack = stack;
                s.UseSequence = cur.Action.Sequence;
                s.UseTime = cur.Action.TriggerTime;
                s.UseGrace = 30;
                s.UseKind = kind;
                s.UseBuffs = buffs;
            }
        }
        else
        {
            if (!Events.HasSubscribers<PlayerActionEvent>()) return false;
            ev = new PlayerActionEvent(player, action, step, canCancel);
        }
        Events.Post(ev);
        if (!ev.Canceled) return false;
        if (!canCancel)
        {
            ModLogOnce("a handler canceled a player action where that has no effect (a joined client, or the game's reset did not resolve)");
            return false;
        }
        var rc = t->CancelAction(cur.Entity, cur.Action.Sequence, cur.Action.TriggerTime);
        if (rc == PlayerStates.Native.Ok)
        {
            s.UseItem = 0;
            return true;
        }
        if (rc != PlayerStates.Native.NotFound) ModLogOnce($"stopping a player action failed ({rc})");
        return false;
    }

    private static bool _logged;

    private static void ModLogOnce(string text)
    {
        if (_logged) return;
        _logged = true;
        Backend.Current.Log(0, LogLevel.Warn, "kiln.playerstate: " + text);
    }

    private static PlayerConsumeKind KindOf(string sequence) =>
        sequence.StartsWith("UseItem_Food_Liquid", StringComparison.Ordinal) ? PlayerConsumeKind.Drink :
        sequence.StartsWith("UseItem_Food", StringComparison.Ordinal) ? PlayerConsumeKind.Food :
        sequence.StartsWith("UseItem_Potion", StringComparison.Ordinal) || sequence.StartsWith("UseItem_Flask", StringComparison.Ordinal) ? PlayerConsumeKind.Potion :
        sequence.StartsWith("UseItem_Bandage", StringComparison.Ordinal) ? PlayerConsumeKind.Bandage :
        sequence.StartsWith("UseItem_Scroll", StringComparison.Ordinal) ? PlayerConsumeKind.Scroll :
        PlayerConsumeKind.Other;

    private static void WatchConsume(Slot s, Player player, PlayerStates.Native.Table* t)
    {
        uint item = 0, stack = 0;
        var rc = t->SlotItem(s.UseSlot, &item, &stack, null);
        if (rc != PlayerStates.Native.Ok || item != s.UseItem || stack < s.UseStack)
        {
            var consumed = new PlayerItem(s.UseItem);
            var left = rc == PlayerStates.Native.Ok && item == s.UseItem ? (int)stack : 0;
            s.UseItem = 0;
            if (Events.HasSubscribers<PlayerConsumedEvent>())
                Events.Post(new PlayerConsumedEvent(player, consumed, s.UseKind, s.UseBuffs, left));
            return;
        }
        // the action is over with the stack untouched (hit, dodge, an item that is not used up); a few steps' grace
        if (s.Running is null || s.Running.Sequence != s.UseSequence || s.Running.TriggerTime != s.UseTime)
            if (--s.UseGrace <= 0) s.UseItem = 0;
    }

    private static void PostGlide(Slot s, Player player, in PlayerStates.Native.Snapshot cur, PlayerStates.Native.Table* t)
    {
        var raw = PlayerStates.RawOf(PlayerStateId.HangGliding);
        if (raw < 0 || (cur.Known & 2) == 0 || (s.Prev.Known & 2) == 0) return;
        ulong now, was;
        fixed (ulong* c = cur.Values) now = c[1];
        fixed (ulong* p = s.Prev.Values) was = p[1];
        var on = ((now >> raw) & 1) != 0;
        if (on == (((was >> raw) & 1) != 0)) return;
        var dur = TimeSpan.Zero;
        // the wing is made as the glide starts and stays till its end, whatever is put on meanwhile
        var glider = PlayerStates.EquipmentOf(new EntityId(cur.Entity))?[PlayerEquipSlot.Glider] ?? default;
        if (on)
        {
            s.GlideSinceMs = Environment.TickCount64;
            s.GlideShown = glider;
            try
            {
                if (ShownGlider?.Invoke(new EntityId(cur.Entity)) is { } item && item > 0)
                    s.GlideShown = new PlayerItem(item);
            }
            catch (Exception e) { ModLogOnce($"could not read the glider's look, using the worn glider: {e.Message}"); }
        }
        else if (s.GlideSinceMs != 0) dur = TimeSpan.FromMilliseconds(Environment.TickCount64 - s.GlideSinceMs);
        var shown = s.GlideShown ?? glider;
        if (!on)
        {
            s.GlideShown = null;
            s.GlideSinceMs = 0;
        }
        Events.Post(new PlayerGlideEvent(player, on, glider, shown, dur));
    }

    /// <summary>The item whose wing a player shows in place of the worn glider's, null for none (Kiln.Visuals, which references
    /// this library, sets it).</summary>
    internal static Func<EntityId, uint?>? ShownGlider;

    private static void PostChanges(Slot s, Player player, in PlayerStates.Native.Snapshot cur, ushort derivedOn, ushort derivedKnown, ulong step)
    {
        PlayerSnapshot? snap = null;
        fixed (ulong* cv = cur.Values)
        fixed (ulong* pv = s.Prev.Values)
            for (var src = 1; src < 22; src++)
            {
                if ((cur.Known & (1u << src)) == 0 || (s.Prev.Known & (1u << src)) == 0) continue;
                var was = pv[src];
                var now = cv[src];
                if (was == now) continue;
                snap ??= new PlayerSnapshot(in cur);
                if (IsMaskSource(src))
                {
                    var diff = was ^ now;
                    for (var bit = 0; bit < 64 && diff != 0; bit++, diff >>= 1)
                    {
                        if ((diff & 1) == 0) continue;
                        Post(player, PlayerStates.IdOfRaw(src, (ulong)bit), ((now >> bit) & 1) != 0, step, snap);
                    }
                }
                else
                {
                    PostEnum(player, src, was, false, step, snap);
                    PostEnum(player, src, now, true, step, snap);
                }
            }
        var flips = (ushort)(derivedOn ^ s.DerivedOn);
        if (flips != 0)
            for (var bit = 0; bit < 16; bit++)
            {
                if ((flips & (1 << bit)) == 0 || (derivedKnown & s.DerivedKnown & (1 << bit)) == 0) continue;
                snap ??= new PlayerSnapshot(in cur);
                Post(player, (PlayerStateId)((22 << 8) | bit), (derivedOn & (1 << bit)) != 0, step, snap);
            }
    }

    private static bool IsMaskSource(int src) => src is 1 or 3 or 4 or 5 or 6 or 7 or 18;

    // "Invalid" and "None" of an enum source are the absence of a state: no event of their own.
    private static void PostEnum(Player player, int src, ulong value, bool entered, ulong step, PlayerSnapshot snap)
    {
        var id = PlayerStates.IdOfRaw(src, value);
        var name = PlayerStates.NameOf(id);
        if (name is "Invalid" or "None") return;
        Post(player, id, entered, step, snap);
    }

    private static void Post(Player player, PlayerStateId id, bool entered, ulong step, PlayerSnapshot snap) =>
        Events.Post(new PlayerStateChangedEvent(player, id, entered, step, snap));

    private static void PumpEquipment(PlayerStates.Native.Table* t)
    {
        CheckEquipOrder(t);
        var wantEquip = Events.HasSubscribers<PlayerEquipmentChangedEvent>();
        var wantHot = Events.HasSubscribers<PlayerHotbarChangedEvent>();
        foreach (var s in Slots)
        {
            PlayerStates.Native.Equipment q = default;
            q.Size = (uint)sizeof(PlayerStates.Native.Equipment);
            if (t->GetEquipment(s.Entity, &q) != PlayerStates.Native.Ok) continue;
            if (!s.HasEquip)
            {
                s.Equip = q;
                s.HasEquip = true;
                continue;
            }
            if (wantEquip)
                for (var i = 0; i < q.Count && i < PlayerStates.Native.Slots; i++)
                {
                    var before = s.Equip.Items[i];
                    var now = q.Items[i];
                    if (before != now)
                        Events.Post(new PlayerEquipmentChangedEvent(s.Player!, (PlayerEquipSlot)i, new PlayerItem(before), new PlayerItem(now)));
                }
            if (wantHot && (s.Equip.Hotbar != q.Hotbar || s.Equip.HeldItem != q.HeldItem))
                Events.Post(new PlayerHotbarChangedEvent(s.Player!, s.Equip.Hotbar, q.Hotbar, new PlayerItem(s.Equip.HeldItem), new PlayerItem(q.HeldItem)));
            s.Equip = q;
        }
    }

    // The slots come in the game's field order: refuse to name them if that order is not PlayerEquipSlot's.
    private static void CheckEquipOrder(PlayerStates.Native.Table* t)
    {
        if (_equipCheck != null) return;
        var names = new List<string>();
        var buf = stackalloc byte[64];
        for (uint i = 0; i < PlayerStates.Native.Slots; i++)
        {
            uint len = 0;
            if (t->EquipmentSlotName(i, buf, 64, &len) != PlayerStates.Native.Ok) break;
            names.Add(System.Text.Encoding.UTF8.GetString(buf, (int)Math.Min(len, 63u)));
        }
        _equipCheck = names.ToArray();
        var expected = Enum.GetNames<PlayerEquipSlot>();
        for (var i = 0; i < Math.Min(names.Count, expected.Length); i++)
            if (!string.Equals(names[i], expected[i], StringComparison.OrdinalIgnoreCase))
                Backend.Current.Log(0, LogLevel.Warn, $"kiln.playerstate: the game's equipment slot {i} is {names[i]}, Kiln calls it {expected[i]}: a game update moved them");
    }
}
